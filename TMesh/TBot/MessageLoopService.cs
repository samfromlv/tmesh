using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Models;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Timers;
using TBot.Analytics;
using TBot.Bot;
using TBot.Database.Models;
using TBot.Models;
using TBot.Models.MeshMessages;
using TBot.Models.Queue;
using TBot.Models.Uplink;
using TBot.Services;
using TBot.Services.Voting;

namespace TBot;

public class MessageLoopService(
    ILogger<MessageLoopService> logger,
    LocalMessageQueueService localMessageQueueService,
    MqttService mqttService,
    MapMqttService mapMqttService,
    MeshtasticService meshtasticService,
    IOptions<TBotOptions> options,
    IServiceProvider services,
    SimpleScheduler scheduler,
    BotCache botCache,
    UptimeService uptimeService,
    PongService pongService) : IHostedService
{
    public const int GatewayActivityRefreshEveryHours = 1;
    private readonly TBotOptions _options = options.Value;
    private System.Timers.Timer _serviceInfoTimer;
    private DateTime _lastVirtualNodeInfoSent = DateTime.MinValue;
    private DateTime _lastGatewayCleanup = DateTime.MinValue;
    private readonly ConcurrentDictionary<long, DateTime> _gatewayLastSeen = services.GetRequiredKeyedService<ConcurrentDictionary<long, DateTime>>("GatewaysLastSeen");

    private BlockingCollection<AckMessage> _ackQueue;
    private readonly SemaphoreSlim _ackQueueSemaphore = new(0);
    private Task _ackWorker;
    private Dictionary<long, (int networkId, UplinkPrivacyMode privacyMode)> _gatewayLookup;
    private Dictionary<int, PublicChannel> _primaryChannels;
    private HashSet<long> _registeredGatewayIds;
    private HashSet<long> _newGatewayIds;
    private CancellationTokenSource _stopCancellationTokenSource;
    private HashSet<Task> _runningTasks = new HashSet<Task>();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var (valid, nodeId) = meshtasticService.ValidateNodeIdMatchPublicKeyIfSignEnabled();
        if (!valid)
        {
            throw new InvalidOperationException($"Meshtastic node ID {_options.MeshtasticNodeId} does not match the public key in the configuration. Required node id - {nodeId}. When EnableBroadcastSigning is enabled, the node ID must be CRC32 of the public key.");
        }

        _stopCancellationTokenSource = new CancellationTokenSource();

        uptimeService.Reset();

        using var scope = services.CreateScope();

        await FillGatewayIds(scope);
        await FillPrimaryChannels(scope);
        await botCache.Start(scope);
        mqttService.TelegramUpdateReceivedAsync += HandleTelegramUpdate;
        mqttService.MeshtasticMessageReceivedAsync += HandleMeshtasticMessage;
        mqttService.MessageSent += HandleMessageSent;
        using var cts = new CancellationTokenSource(30_000);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);
        await mqttService.ConnectAsync(linkedCts.Token);
        mapMqttService.MeshtasticMessageReceivedAsync += HandleMapMqttMessageAsync;
        await mapMqttService.StartAsync(scope, cancellationToken);
        localMessageQueueService.SendMessage += LocalMessageQueueService_SendMessage;
        localMessageQueueService.Start();
        StartServiceInfoInfoTimer();

#pragma warning disable IDE0028 // Simplify collection initialization
        _ackQueue = new BlockingCollection<AckMessage>();
#pragma warning restore IDE0028 // Simplify collection initialization
        _ackWorker = AckWorker(_ackQueue);
        await SendVirtualNodeInfo(scope);
        await PublishStats(scope);
    }

    private async Task SendVirtualNodeInfo(IServiceScope scope)
    {
        _lastVirtualNodeInfoSent = DateTime.UtcNow;
        var regService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var nodeInfoChannels = await regService.GetAllNodeInfoChannelsCached();
        foreach (var channel in nodeInfoChannels)
        {
            meshtasticService.SendVirtualNodeInfo(channel.Name, channel, hopLimit: int.MaxValue);
        }
    }

    private async Task HandleMessageSent(DataEventArgs<long> args)
    {
        using var scope = services.CreateScope();
        var botService = scope.ServiceProvider.GetRequiredService<MeshtasticBotMsgStatusTracker>();
        await botService.ProcessMessageSent(args.Data);
    }

    private void StartServiceInfoInfoTimer()
    {
        _serviceInfoTimer = new System.Timers.Timer(120 * 1000);
        _serviceInfoTimer.Elapsed += ServiceInfoTimer_Elapsed;
        _serviceInfoTimer.AutoReset = true;
        _serviceInfoTimer.Enabled = true;
    }

    private bool _isHandlingServiceInfoTimer = false;
    private async void ServiceInfoTimer_Elapsed(object sender, ElapsedEventArgs e)
    {
        try
        {
            if (_isHandlingServiceInfoTimer)
            {
                return;
            }
            _isHandlingServiceInfoTimer = true;

            var start = DateTime.UtcNow;

            var scope = services.CreateScope();
            if ((DateTime.UtcNow - _lastVirtualNodeInfoSent).TotalSeconds >= _options.SentTBotNodeInfoEverySeconds)
            {
                await SendVirtualNodeInfo(scope);

            }

            await PublishStats(scope);

            if (_options.InactiveGatewayCleanupDays > 0
                && (DateTime.UtcNow - _lastGatewayCleanup).TotalHours >= GatewayActivityRefreshEveryHours)
            {
                _lastGatewayCleanup = DateTime.UtcNow;
                await CheckGatewayActivity(scope);
            }

            await SendScheduledMessages(scope);

            var nextUpdate = start.AddMilliseconds(_serviceInfoTimer.Interval);
            await ProcessVotes(scope, nextUpdate);

            await RefreshAnalytics(scope);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in ServiceInfo timer");
        }
        finally
        {
            _isHandlingServiceInfoTimer = false;
        }
    }

    private async Task ProcessVotes(IServiceScope scope, DateTime nextUpdate)
    {

        var voteService = scope.ServiceProvider.GetService<VoteService>();
        if (voteService == null)
        {
            return;
        }
        try
        {
            await voteService.ProcessVotes(nextUpdate);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing votes");
        }
    }

    private async Task SendScheduledMessages(IServiceScope scope)
    {
        try
        {
            var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
            var now = DateTime.UtcNow;

            await registrationService.ApplyScheduledMessageStatusUpdatesAsync(now);

            var due = await registrationService.GetDueScheduledMessagesAsync(now);
            if (due.Count == 0)
                return;

            var sent = new List<ScheduledMessage>(due.Count);
            foreach (var (msg, channel, variants) in due)
            {
                if (channel == null)
                {
                    logger.LogWarning("ScheduledMessage #{Id}: public channel #{ChannelId} not found, skipping", msg.Id, msg.PublicChannelId);
                    continue;
                }

                try
                {
                    var text = await registrationService.AdvanceScheduledMessageVariantAsync(msg, variants);

                    var newMsgId = MeshtasticService.GetNextMeshtasticMessageId();
                    botCache.StoreMessageSentByOurNode(newMsgId);
                    meshtasticService.SendPublicTextMessage(
                        newMsgId,
                        text,
                        relayGatewayIds: null,
                        hopLimit: int.MaxValue,
                        publicChannelName: channel.Name,
                        recipient: channel);

                    sent.Add(msg);
                    logger.LogInformation("ScheduledMessage #{Id} sent to channel \"{Channel}\" (variantIndex={VariantIndex})", msg.Id, channel.Name, msg.LastSentVariantIndex);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error sending ScheduledMessage #{Id}", msg.Id);
                }
            }

            if (sent.Count > 0)
            {
                await registrationService.UpdateScheduledMessageLastSentAsync(sent, now);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing scheduled messages");
        }
    }

    public DateTime? GetGatewayLastSeen(long gatewayId)
    {
        if (_gatewayLastSeen.TryGetValue(gatewayId, out var lastSeen))
        {
            return lastSeen;
        }
        return null;
    }


    private async Task CheckGatewayActivity(IServiceScope scope)
    {
        try
        {
            var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
            await NotifyInactiveGateways(scope, registrationService);

            await RefreshGatewayActivityInDb(registrationService);

            var threshold = DateTime.UtcNow.AddDays(-_options.InactiveGatewayCleanupDays);
            var demoted = await registrationService.UnregisterInactiveGatewaysAsync(threshold);
            if (demoted.Count == 0)
            {
                return;
            }

            logger.LogInformation("Auto-demoted {Count} inactive gateway(s): {Ids}",
                demoted.Count,
                string.Join(", ", demoted.Select(d => MeshtasticService.GetMeshtasticNodeHexId(d.DeviceId))));

            await FillGatewayIds(scope);

            var botService = scope.ServiceProvider.GetRequiredService<TgBotService>();
            foreach (var (deviceId, nodeName) in demoted)
            {
                await botService.NotifyGatewayDemotedDueToInactivity(deviceId, nodeName);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error during inactive gateway cleanup");
        }
    }

    private async Task NotifyInactiveGateways(IServiceScope scope, RegistrationService registrationService)
    {
        var inactiveNotificationTo = DateTime.UtcNow.AddHours(-_options.InactiveGatewayNotificationHours);
        var inactiveNotificationFrom = inactiveNotificationTo
            .AddHours(-GatewayActivityRefreshEveryHours * 2)
            .AddMinutes(10);

        var inactiveNotificationGateways = await registrationService.GetInactiveGateways(inactiveNotificationFrom, inactiveNotificationTo);

        if (inactiveNotificationGateways.Count == 0) { return; }

        var tgSender = scope.ServiceProvider.GetRequiredService<TgMessageSender>();

        foreach (var gatewayId in inactiveNotificationGateways)
        {
            var regs = await registrationService.GetChatsByDeviceIdCached(gatewayId);
            if (regs == null || regs.Count == 0)
                continue;

            var device = await registrationService.GetDeviceAsync(gatewayId);
            var msg = $"⚠️ Gateway {device?.NodeName ?? MeshtasticService.GetMeshtasticNodeHexId(gatewayId)} has been inactive for more than {_options.InactiveGatewayNotificationHours} hours and is not sending packets via MQTT to mqtt.tmesh.ru. Please check the gateway settings and internet connectivity. If you no longer plan to use this node as TMesh gateway, consider removing it with /demote_from_gateway {MeshtasticService.GetMeshtasticNodeHexId(gatewayId)} command. Inactive gateways are automatically demoted after {_options.InactiveGatewayCleanupDays} days of inactivity.";
            foreach (var chatId in regs)
            {
                await tgSender.TrySendMessage(chatId, msg);
            }
            if (device?.PublicKey != null)
            {
                var meshShortMsg = $"TMesh is not receiving information from your gateway via MQTT. Please check the setup or remove the gateway.";
                meshtasticService.SendDirectTextMessage(
                    gatewayId,
                    device.NetworkId,
                    device.PublicKey,
                    meshShortMsg,
                    replyToMessageId: null,
                    relayGatewayIds: null,
                    hopLimit: int.MaxValue);
            }
        }
    }

    private async Task RefreshGatewayActivityInDb(RegistrationService registrationService)
    {
        foreach (var gatewayId in _registeredGatewayIds)
        {
            if (_gatewayLastSeen.TryGetValue(gatewayId, out var lastSeen))
            {
                if ((DateTime.UtcNow - lastSeen).TotalHours < GatewayActivityRefreshEveryHours)
                {
                    await registrationService.UpdateGatewayLastSeenAsync(gatewayId, lastSeen);
                }
            }
        }
    }

    private async Task LocalMessageQueueService_SendMessage(DataEventArgs<QueuedMessage> arg)
    {
        meshtasticService.StoreNoDup(arg.Data.Message.Packet.Id);

        if (arg.Data.RelayThroughGatewayIds != null)
        {
            foreach (var gwId in arg.Data.RelayThroughGatewayIds)
            {
                if (!_gatewayLookup.ContainsKey(gwId))
                {
                    continue;
                }
                await mqttService.PublishMeshtasticMessage(
                    arg.Data.NetworkId,
                    arg.Data.Message,
                    gwId);
            }

            return;
        }
        else
        {
            await mqttService.PublishMeshtasticMessage(
               arg.Data.NetworkId,
               arg.Data.Message,
               null);
        }

        if (
            mapMqttService.UplinkEnabled
            && !arg.Data.Message.Packet.ViaMqtt
            && !arg.Data.NoUplink)
        {
            await PerhapsUplinkEnvelopeToMap(arg.Data.NetworkId,
                privacyMode: UplinkPrivacyMode.Default,
                MeshtasticService.DefaultOkToMqtt,
                arg.Data.Message,
                overrideChannelId: null);
        }
    }

    private DateTime _last_analyticsRefresh;

    private async ValueTask RefreshAnalytics(IServiceScope scope)
    {
        var analyticsService = scope.ServiceProvider.GetService<AnalyticsService>();
        if (analyticsService == null)
        {
            return;
        }

        if (DateTime.UtcNow.Subtract(_last_analyticsRefresh).TotalMinutes < 15)
        {
            return;
        }
        _last_analyticsRefresh = DateTime.UtcNow;
        await analyticsService.Aggregates15MinRefresh();
    }

    private async Task PublishStats(IServiceScope scope)
    {
        var now = DateTime.UtcNow;
        var min5ago = now.AddMinutes(-5);
        var min15ago = now.AddMinutes(-15);
        var hour1ago = now.AddHours(-1);
        var hours24ago = now.AddHours(-24);
        var hours48ago = now.AddHours(-48);

        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();

        // Include all networks from database, not just those with stats
        var networks = await registrationService.GetNetworksCached();

        var allStats = new List<NetworkStats>(networks.Count);
        var analyticsService = scope.ServiceProvider.GetService<AnalyticsService>();

        foreach (var network in networks)
        {
            var networkStats = new NetworkStats
            {
                Id = network.Id,
                Name = network.Name,
                Mesh5Min = meshtasticService.AggregateStartFrom(network.Id, min5ago),
                Mesh15Min = meshtasticService.AggregateStartFrom(network.Id, min15ago),
                Mesh1Hour = meshtasticService.AggregateStartFrom(network.Id, hour1ago),
                DeviceChatRegistrations = await registrationService.GetDeviceRegistrationsCountByNetwork(network.Id),
                ChannelChatRegistrations = await registrationService.GetChannelRegistrationsCountByNetwork(network.Id),
                Devices = await registrationService.GetDevicesCountByNetwork(network.Id),
                Devices24h = await registrationService.GetActiveDevicesCountByNetwork(network.Id, hours24ago),
                Devices48h_ByChannel = (await registrationService.GetActiveDeviceCountByPublicChannel(network.Id, hours48ago)),
                GatewaysLastSeen = await GetGatewaysLastSeenStatByNetwork(now, registrationService, network.Id)
            };

            if (analyticsService != null && network.SaveAnalytics)
            {
                networkStats.TelemetrySaved24H = await analyticsService.GetStatisticsByNetwork(network.Id, hours24ago);

                var activeVotes = await analyticsService.GetActiveNetworkVotesLatestStats(network.Id);

                networkStats.ActiveVotes = [.. activeVotes.Where(x => x.LastUpdate.HasValue).GroupBy(x => new { x.VoteId, LastUpdateTs = x.LastUpdate.Value.ToUnixTimeSeconds() })
                    .Select(v => new ActiveVoteStats
                    {
                        VoteId = v.Key.VoteId,
                        LastUpdateTimestampSec = v.Key.LastUpdateTs,
                        Stats = [.. v.Select(v => new VoteChoice
                        {
                            Id = v.OptionId,
                            ActiveCount = v.ActiveCount,
                        })]
                    })];

            }

            allStats.Add(networkStats);
        }

        var botStats = new BotStats
        {
            Networks = allStats,
            LastUpdate = now,
            Started = uptimeService.Started,
            TgChats = await registrationService.GetTelegramChatsCount(),
            ApprovedChannels = await registrationService.GetApprovedChannelsCount(),
            ApprovedDevices = await registrationService.GetApprovedDevicesCount(),
            ActiveChatSessions = await registrationService.GetActiveChatSessionsCount(),
            MapMqtt = mapMqttService.GetStatus(),
        };

        await mqttService.PublishStatus(botStats);
    }

    private async ValueTask<Dictionary<string, DateTime?>> GetGatewaysLastSeenStatByNetwork(DateTime utcNow, RegistrationService regService, int networkId)
    {
        var stat = new Dictionary<string, DateTime?>();
        var gatewaysInNetwork = _gatewayLookup.Where(g => g.Value.networkId == networkId).Select(g => g.Key);
        foreach (var gwId in gatewaysInNetwork.OrderBy(x => x))
        {
            if (!_gatewayLastSeen.TryGetValue(gwId, out var lastSeen))
            {
                lastSeen = DateTime.MinValue;
            }
            stat[MeshtasticService.GetMeshtasticNodeHexId(gwId)] = lastSeen == DateTime.MinValue ? null : lastSeen;
        }
        return stat;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopCancellationTokenSource.Cancel();
        meshtasticService.Stop();
        scheduler.Dispose();
        _ackQueue.CompleteAdding();
        _ackQueueSemaphore.Release();
        await _ackWorker;
        _ackQueue.Dispose();
        _ackQueue = null;
        _ackWorker = null;
        _serviceInfoTimer.Enabled = false;
        await localMessageQueueService.Stop();
        localMessageQueueService.SendMessage -= LocalMessageQueueService_SendMessage;
        mqttService.TelegramUpdateReceivedAsync -= HandleTelegramUpdate;
        mqttService.MeshtasticMessageReceivedAsync -= HandleMeshtasticMessage;
        mqttService.MessageSent -= HandleMessageSent;
        mapMqttService.MeshtasticMessageReceivedAsync -= HandleMapMqttMessageAsync;
        await mapMqttService.DisposeAsync();
        await mqttService.DisposeAsync();
        await Task.WhenAll(_runningTasks);
        _stopCancellationTokenSource.Dispose();
    }

    private void EnqueueAckMessage(AckMessage ackMessage)
    {
        if (_ackQueue == null || _ackQueue.IsAddingCompleted)
            return;

        _ackQueue.Add(ackMessage);
        _ackQueueSemaphore.Release();
    }

    public Task AckWorker(BlockingCollection<AckMessage> ackQueue)
    {
        return Task.Run(async () =>
        {
            try
            {
                while (ackQueue != null && !ackQueue.IsCompleted)
                {
                    try
                    {
                        await _ackQueueSemaphore.WaitAsync();
                        var batch = new List<AckMessage>();
                        while (ackQueue.TryTake(out var ackMessage))
                        {
                            batch.Add(ackMessage);
                        }
                        if (batch.Count > 0)
                        {
                            using var scope = services.CreateScope();
                            var botService = scope.ServiceProvider
                                .GetRequiredService<MeshtasticBotMsgStatusTracker>();
                            await botService.ProcessAckMessages(batch);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error in AckWorker");
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in AckWorker outer");
            }
        });
    }

    public async Task FillPrimaryChannels(IServiceScope scope)
    {
        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var primaryChannels = await registrationService.GetAllPrimaryChannelsCached();
        _primaryChannels = new Dictionary<int, PublicChannel>(primaryChannels);
    }

    public async Task FillGatewayIds(IServiceScope scope)
    {
        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var registeredGateways = await registrationService.GetGatewaysCached();
        var ids = new Dictionary<long, (int networkId, UplinkPrivacyMode privacyMode)>();
        foreach (var gw in registeredGateways)
        {
            ids.Add(gw.Key, (gw.Value.NetworkId, gw.Value.PrivacyMode));
        }
        _gatewayLookup = ids;
        _registeredGatewayIds = [.. registeredGateways.Keys];
        _newGatewayIds = [.. registeredGateways.Values
                    .Where(x => x.LastSeen == null)
                    .Select(x => x.DeviceId)];
    }


    private async Task HandleMeshtasticMessage(DataEventArgs<NetworkServiceEnvelope> msg)
    {
        try
        {
            if (msg.Data == null || msg.Data.Envelope.Packet == null)
            {
                logger.LogWarning("Received Meshtastic message with null data");
                return;
            }

            if (!MeshtasticService.TryParseDeviceId(msg.Data.Envelope.GatewayId, out var gatewayId))
            {
                logger.LogWarning("Received Meshtastic message with invalid gateway ID format: {GatewayId}", msg.Data.Envelope.GatewayId);
                return;
            }

            if (gatewayId == _options.MeshtasticNodeId)
            {
                //This is a message from our own virtual node, ignore early
                return;
            }

            if (!_gatewayLookup.TryGetValue(gatewayId, out var gwInfo))
            {
                logger.LogWarning("Received Meshtastic message from unregistered gateway ID {GatewayId}", gatewayId);
                return;
            }

            if (msg.Data.NetworkId == null || msg.Data.NetworkId != gwInfo.networkId)
            {
                logger.LogWarning("Received Meshtastic message with invalid network ID {NetworkId} from gateway ID {GatewayId}", msg.Data.NetworkId, gatewayId);
                return;
            }


            var env = msg.Data.Envelope;

            UpdateGatewayLastSeen(gatewayId);

            bool uplinkTried = false;
            if (mapMqttService.UplinkEnabled
                && !env.Packet.ViaMqtt)
            {
                var uplinkInfo = meshtasticService.GetUplinkPacketInfo(env);
                if (uplinkInfo != null)
                {
                    uplinkTried = true;
                    await PerhapsUplinkEnvelopeToMap(gwInfo.networkId, privacyMode: gwInfo.privacyMode, uplinkInfo.MqttStatus, env, uplinkInfo.OverrideChannelName);
                }
            }

            await ProcessPacket(env, gwInfo.networkId, gatewayId, gwInfo.privacyMode, isTMeshGateway: true, uplinkTried: uplinkTried);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling TMesh gateway MQTT message");
        }
    }

    private async Task ProcessPacket(
        ServiceEnvelope env,
        int networkId,
        long tmeshOrMapGatewayId,
        UplinkPrivacyMode privacyMode,
        bool isTMeshGateway,
        bool uplinkTried)
    {
        IServiceScope scope = null;

        try
        {
            if (meshtasticService.IsPreviouslySeenLinkTrace(env))
            {
                scope ??= services.CreateScope();
                await SaveLinkTrace(scope, networkId, tmeshOrMapGatewayId, env);
                return;
            }
            else if (meshtasticService.IsPreviouslySeenNodeInfo(env))
            {
                scope ??= services.CreateScope();
                await SaveNodeInfoFromEnvelope(scope, networkId, env, isTMeshGateway: isTMeshGateway);
                return;
            }
            else if (meshtasticService.IsPreviouslySeenTraceRoute(env))
            {
                scope ??= services.CreateScope();
                await SaveTraceRouteFromEnvelope(scope, networkId, env, isTMeshGateway: isTMeshGateway);
                return;
            }

            if (!meshtasticService.TryStoreNoDup(env.Packet.Id, out var added))
            {
                //handle race condition where the same packet is received from multiple gateways at the same time
                if (isTMeshGateway
                    && !uplinkTried
                    && mapMqttService.UplinkEnabled
                    && !env.Packet.ViaMqtt
                    && DateTime.UtcNow.Subtract(added) < TimeSpan.FromSeconds(1)
                    && !_stopCancellationTokenSource.IsCancellationRequested)
                {
                    ScheduleNeedToUplinkCheck(env, networkId, privacyMode);
                }

                meshtasticService.AddStat(new MeshStat
                {
                    NetworkId = networkId,
                    DupsIgnored = 1,
                });

                var status = botCache.GetMeshMessageStatus(env.Packet.Id);
                if (status != null)
                {
                    status.SeenByGateways++;
                }

                scope = await pongService.TryUpdatePingStats(env.Packet.Id, tmeshOrMapGatewayId, scope);
                return;
            }

            if (await TryBridge(env, tmeshOrMapGatewayId, isTMeshGateway, privacyMode))
            {
                return;
            }

            var packetFromTo = MeshtasticService.GetPacketAddresses(env);
            RegistrationService registrationService = null;
            var recipients = new List<IRecipient>(8);
            if (packetFromTo.IsPkiEncrypted && packetFromTo.To == _options.MeshtasticNodeId)
            {
                scope ??= services.CreateScope();
                registrationService ??= scope.ServiceProvider.GetRequiredService<RegistrationService>();
                var device = await registrationService.GetDeviceAsync(packetFromTo.From);
                if (device != null)
                {
                    recipients.Add(device);
                }
            }
            else if (!packetFromTo.IsPkiEncrypted)
            {
                scope ??= services.CreateScope();
                registrationService ??= scope.ServiceProvider.GetRequiredService<RegistrationService>();

                if (packetFromTo.PayloadType == MeshPacket.PayloadVariantOneofCase.Encrypted)
                {
                    recipients.AddRange(
                        await registrationService.GetPublicChannelKeysByHashCached(
                            networkId, packetFromTo.XorHash));
                    var channelRecipients =
                        await registrationService.GetChannelKeysByHashCached(networkId, packetFromTo.XorHash);
                    recipients.AddRange(channelRecipients);
                }
                else if (packetFromTo.PayloadType == MeshPacket.PayloadVariantOneofCase.Decoded)
                {
                    var channelRecipients = await registrationService.GetPublicChannelsByNetworkAsync(networkId);

                    var channel = channelRecipients.FirstOrDefault(c => c.Name == packetFromTo.MqttChannelName);
                    if (channel != null)
                    {
                        recipients.Add(channel);
                    }
                }
            }

            var (success, msg) = meshtasticService.TryDecryptMessage(env, recipients, networkId, isTMeshGateway);
            if (msg != null)
            {
                if (_options.DebugPacketsViaMqtt && isTMeshGateway)
                {
                    mqttService.PublishMessageToDebug(msg);
                }
            }
            if (!success)
            {
                if (!env.Packet.ViaMqtt)
                {
                    var okToMqttStatus = msg?.OkToMqtt ?? (MeshtasticService.IsPkiEncrypted(env.Packet) ? OkToMqttStatus.UnknownPkiEncrypted : OkToMqttStatus.Unknown);
                    if (isTMeshGateway)
                    {
                        await PerhapsUplinkEnvelopeToMap(networkId, privacyMode, okToMqttStatus, env, overrideChannelId: null);
                    }
                    else
                    {
                        await PerhapsMarkEnvelopeForUplinkToMap(networkId, okToMqttStatus, env, overrideChannelId: null);
                    }
                }
                return;
            }

            if (msg.MessageType == MeshMessageType.NodeInfo
                && msg is NodeInfoMessage nim)
            {
                if (nim.DeviceId == _options.MeshtasticNodeId)
                {
                    var publicKeyBase64 = Convert.ToBase64String(nim.PublicKey);
                    if (publicKeyBase64 != _options.MeshtasticPublicKeyBase64
                        || nim.NodeName != _options.MeshtasticNodeNameLong)
                    {
                        logger.LogError("Security warning: NodeInfo message from self - {nim}. Public key - {key}", JsonSerializer.Serialize(nim), Convert.ToBase64String(nim.PublicKey));
                    }
                    return;
                }
            }

            if (msg.MessageType == MeshMessageType.AckMessage)
            {
                EnqueueAckMessage((AckMessage)msg);
                return;
            }

            scope ??= services.CreateScope();

            var t1 = PerhapsSaveForAnalytics(scope, tmeshOrMapGatewayId, msg);

            var t2 = PerhapsUplinkMessageToMap(isTMeshGateway, privacyMode, env, msg);

            await Task.WhenAll(t1.AsTask(), t2.AsTask());


            if (msg.MessageType == MeshMessageType.TraceRoute
                && msg is TraceRouteMessage trm
                && trm.ToDeviceId != _options.MeshtasticNodeId)
            {
                return;
            }

            if (msg.MessageType == MeshMessageType.Unknown)
            {
                return;
            }

            var botService = scope.ServiceProvider.GetRequiredService<MeshtasticBotService>();
            await botService.ProcessInboundMeshtasticMessage(msg);
            if (botService.TrackedMessages != null)
            {
                ScheduleStatusResolve(botService.TrackedMessages);
            }
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private void ScheduleNeedToUplinkCheck(ServiceEnvelope env, int networkId, UplinkPrivacyMode privacyMode)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1000, _stopCancellationTokenSource.Token);
                var uplinkInfo = meshtasticService.GetUplinkPacketInfo(env);
                if (uplinkInfo != null)
                {
                    await PerhapsUplinkEnvelopeToMap(networkId, privacyMode, uplinkInfo.MqttStatus, env, uplinkInfo.OverrideChannelName);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        });

        lock (_runningTasks)
        {
            _runningTasks.Add(task);
        }
        _ = task.ContinueWith(
               completedTask =>
               {
                   lock (_runningTasks)
                   {
                       _runningTasks.Remove(completedTask);
                   }

                   // Observe unexpected exceptions.
                   if (completedTask.IsFaulted)
                   {
                       _ = completedTask.Exception;
                   }
               },
               CancellationToken.None,
               TaskContinuationOptions.ExecuteSynchronously,
               TaskScheduler.Default);
    }

    private async ValueTask<bool> TryBridge(ServiceEnvelope envelope, long gatewayId, bool isTMeshGateway, UplinkPrivacyMode privacyMode)
    {
        if (envelope.Packet == null || envelope.Packet.PayloadVariantCase != MeshPacket.PayloadVariantOneofCase.Encrypted)
        {
            return false;
        }

        var senderDeviceId = envelope.Packet.From;
        var receiverDeviceId = envelope.Packet.To;
        var senderIsGateway = _gatewayLookup.TryGetValue(senderDeviceId, out _);
        var receiverIsGateway = _gatewayLookup.TryGetValue(receiverDeviceId, out var gwInfo);

        var senderIsSpecialNode = !senderIsGateway
            && _options.BridgeAllowedExtraNodeIds != null
            && _options.BridgeAllowedExtraNodeIds.Contains(senderDeviceId);

        var receiverIsSpecialNode = !receiverIsGateway
            && _options.BridgeAllowedExtraNodeIds != null
            && _options.BridgeAllowedExtraNodeIds.Contains(receiverDeviceId);

        if (_options.BridgeDirectMessagesToGateways
               && senderDeviceId != receiverDeviceId
               && senderDeviceId != _options.MeshtasticNodeId
               && (receiverIsGateway || receiverIsSpecialNode)
               && (senderIsGateway || senderIsSpecialNode)
               && gatewayId != _options.MeshtasticNodeId)
        {
            int networkId;
            long? outGoingGatewayId = null;
            if (receiverIsGateway)
            {
                networkId = gwInfo.networkId;
                outGoingGatewayId = receiverDeviceId;
            }
            else
            {
                var ids = botCache.GetDeviceGateway(receiverDeviceId);
                if (ids == null || !_gatewayLookup.TryGetValue(ids.GatewayId, out gwInfo))
                {
                    using var scope = services.CreateScope();
                    var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
                    var device = await registrationService.GetDeviceAsync(receiverDeviceId);
                    if (device == null)
                    {
                        return false;
                    }
                    outGoingGatewayId = null;
                    networkId = device.NetworkId;
                }
                else
                {
                    outGoingGatewayId = ids.GatewayId;
                    networkId = gwInfo.networkId;
                }
            }

            var primaryChannel = _primaryChannels.GetValueOrDefault(networkId);
            if (primaryChannel == null)
            {
                return false;
            }

            var (traceRouteSuccess, msg) = MeshtasticService.TryDecryptPskTraceRoute(envelope, primaryChannel, networkId, isTMeshGateway);
            meshtasticService.AddStat(new MeshStat
            {
                NetworkId = networkId,
                BridgeDirectMessagesToGateways = 1,
            });

            if (!senderIsGateway)
            {
                botCache.StoreDeviceGateway(senderDeviceId, gatewayId, _options.OutgoingMessageHopLimit);
            }

            ServiceEnvelope outgoing;
            if (!traceRouteSuccess || msg == null || msg.MessageType != MeshMessageType.TraceRoute)
            {
                outgoing = envelope.Clone();
                outgoing.GatewayId = MeshtasticService.GetMeshtasticNodeHexId(_options.MeshtasticNodeId);
                meshtasticService.QueueMessage(
                    outgoing,
                    networkId,
                    MessagePriority.High,
                    relayThroughGatewayIds: outGoingGatewayId.HasValue ? [outGoingGatewayId.Value] : null,
                    noUplink: true);

                return true;
            }
            else
            {
                //No bridging for trace routes
                return false;
            }
        }
        return false;
    }




    private async ValueTask PerhapsUplinkMessageToMap(
        bool isTMeshGateway,
        UplinkPrivacyMode privacyMode,
        ServiceEnvelope data,
        MeshMessage msg)
    {
        if (!mapMqttService.UplinkEnabled)
        {
            return;
        }

        if (msg.ViaMqtt)
        {
            //No uplink for messages that were already received via MQTT, to avoid loops and duplicates in the map service
            return;
        }

        string overrideChannelId = null;
        if (data.ChannelId == MeshtasticService.UnknownChannelName
            && msg != null
            && msg.DecodedBy != null
            && msg.DecodedBy.IsPublicChannel)
        {
            overrideChannelId = ((PublicChannel)msg.DecodedBy).Name;
        }

        if (isTMeshGateway)
        {
            await PerhapsUplinkEnvelopeToMap(msg.NetworkId, privacyMode, msg.OkToMqtt, data, overrideChannelId);
        }
        else
        {
            await PerhapsMarkEnvelopeForUplinkToMap(msg.NetworkId, msg.OkToMqtt, data, overrideChannelId);
        }
    }

    private async ValueTask PerhapsUplinkEnvelopeToMap(
        int networkId,
        UplinkPrivacyMode privacyMode,
        OkToMqttStatus okToMqttStatus,
        ServiceEnvelope data,
        string overrideChannelId)
    {
        if (data.Packet.ViaMqtt)
        {
            throw new Exception("Trying to uplink a packet that was received via MQTT, this should not happen");
        }

        bool willUplink = mapMqttService.ShouldUplink(okToMqttStatus, networkId, privacyMode);
        if (!willUplink)
        {
            if (privacyMode != UplinkPrivacyMode.Default)
            {
                if (mapMqttService.ShouldUplink(okToMqttStatus, networkId, UplinkPrivacyMode.Default))
                {
                    meshtasticService.MarkUplinkPacket(data.Packet.Id, new PacketUplinkInfo
                    {
                        MqttStatus = okToMqttStatus,
                        OverrideChannelName = overrideChannelId
                    });
                }
            }
            return;
        }

        var dataToUplink = data;
        if (data.ChannelId == MeshtasticService.UnknownChannelName
            && overrideChannelId != null)
        {
            dataToUplink = data.Clone();
            dataToUplink.ChannelId = overrideChannelId;
        }
        meshtasticService.MarkUplinkPacket(dataToUplink.Packet.Id, new PacketUplinkInfo
        {
            MqttStatus = okToMqttStatus,
            OverrideChannelName = overrideChannelId
        });
        await mapMqttService.PublishMeshtasticMessage(networkId, privacyMode, okToMqttStatus, dataToUplink);
    }

    private async ValueTask PerhapsMarkEnvelopeForUplinkToMap(int networkId, OkToMqttStatus okToMqttStatus, ServiceEnvelope data, string overrideChannelId)
    {
        if (data.Packet.ViaMqtt)
        {
            throw new Exception("Trying to uplink a packet that was received via MQTT, this should not happen");
        }

        bool willUplink = mapMqttService.ShouldUplink(
            okToMqttStatus,
            networkId,
            //We always use default to check if packet should be uplinked for marking it
            UplinkPrivacyMode.Default);

        if (!willUplink)
        {
            return;
        }
        meshtasticService.MarkUplinkPacket(data.Packet.Id, new PacketUplinkInfo
        {
            MqttStatus = okToMqttStatus,
            OverrideChannelName = overrideChannelId
        });
    }



    private async ValueTask PerhapsSaveForAnalytics(
        IServiceScope scope,
        long gatewayId,
        MeshMessage msg)
    {
        try
        {
            if (msg.MessageType == MeshMessageType.DeviceMetrics
                && _gatewayLookup.ContainsKey(msg.DeviceId))
            {
                if (msg.OkToMqtt == OkToMqttStatus.True)
                {
                    await SaveLinkTrace(
                        scope: scope,
                        packetId: msg.Id,
                        networkId: msg.NetworkId,
                        gatewayId: gatewayId,
                        deviceId: msg.DeviceId,
                        hopStart: (uint)msg.HopStart,
                        hopLimit: (uint)msg.HopLimit,
                        cachePacketId: true);
                }
            }
            else if (msg.MessageType == MeshMessageType.NodeInfo)
            {
                await SaveNodeInfo(scope, (NodeInfoMessage)msg);
            }
            else if (msg.MessageType == MeshMessageType.TraceRoute)
            {
                await SaveTraceRoute(scope, (TraceRouteMessage)msg);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in PerhapsSaveForAnalytics");
        }
    }

    private async Task SaveNodeInfoFromEnvelope(
        IServiceScope scope,
        int networkId,
        ServiceEnvelope env,
        bool isTMeshGateway)
    {
        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var primaryChannel = await registrationService.GetNetworkPrimaryChannelCached(networkId);
        if (primaryChannel == null)
        {
            logger.LogWarning("Primary channel not found for network ID {NetworkId}, cannot save node info", networkId);
            return;
        }

        var (success, msg) = meshtasticService.TryDecryptMessage(env, [primaryChannel], networkId, isTMeshGateway);
        if (!success || msg is not NodeInfoMessage nodeInfoMsg)
            return;

        await SaveNodeInfo(scope, nodeInfoMsg);
    }

    private async Task SaveTraceRouteFromEnvelope(
        IServiceScope scope,
        int networkId,
        ServiceEnvelope env,
        bool isTMeshGateway)
    {
        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var primaryChannel = await registrationService.GetNetworkPrimaryChannelCached(networkId);
        if (primaryChannel == null)
        {
            logger.LogWarning("Primary channel not found for network ID {NetworkId}, cannot save node info", networkId);
            return;
        }

        var (success, msg) = meshtasticService.TryDecryptMessage(env, [primaryChannel], networkId, isTMeshGateway);
        if (!success || msg is not TraceRouteMessage traceRouteMsg)
            return;

        await SaveTraceRoute(scope, traceRouteMsg);
    }

    private async ValueTask SaveTraceRoute(IServiceScope scope, TraceRouteMessage msg)
    {
        var analyticsService = scope.ServiceProvider.GetService<AnalyticsService>();
        if (analyticsService == null)
        {
            return;
        }

        //if (msg.OkToMqtt != OkToMqttStatus.True)
        //{
        //    return;
        //}

        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var network = await registrationService.GetNetwork(msg.NetworkId);
        if (network == null || !network.SaveAnalytics)
        {
            return;
        }
        meshtasticService.MarkAsTraceRoute(msg.Id);
        await analyticsService.SaveTraceRoute(msg);

        return;
    }

    private async ValueTask SaveNodeInfo(IServiceScope scope, NodeInfoMessage msg)
    {
        var analyticsService = scope.ServiceProvider.GetService<AnalyticsService>();
        if (analyticsService == null)
        {
            return;
        }

        if (msg.DecodedBy == null || !msg.DecodedBy.IsPublicChannel || msg.OkToMqtt != OkToMqttStatus.True)
        {
            return;
        }

        var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
        var network = await registrationService.GetNetwork(msg.NetworkId);
        if (network == null || !network.SaveAnalytics)
        {
            return;
        }

        var primaryChannel = await registrationService.GetNetworkPrimaryChannelCached(msg.NetworkId);
        if (primaryChannel == null || primaryChannel.Id != msg.DecodedBy.RecipientPublicChannelId)
        {
            return;
        }

        if (!await analyticsService.NetworkHasActiveVotesCached(msg.NetworkId))
        {
            return;
        }

        meshtasticService.MarkAsNodeInfo(msg.Id);

        await analyticsService.SaveNodeInfo(msg.Packet,
            msg.NodeInfo,
            new Analytics.Models.PacketBody
            {
                Body = msg.RawPacketEnvelope.ToByteArray(),
            });

        return;
    }

    private async ValueTask SaveLinkTrace(
      IServiceScope scope,
      long packetId,
      int networkId,
      long gatewayId,
      long deviceId,
      uint hopStart,
      uint hopLimit,
      bool cachePacketId)
    {
        var analyticsService = scope.ServiceProvider.GetService<AnalyticsService>();
        if (analyticsService != null)
        {
            var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
            var network = await registrationService.GetNetwork(networkId);
            if (network == null || !network.SaveAnalytics)
            {
                return;
            }

            if (cachePacketId)
            {
                meshtasticService.MarkAsLinkTrace(packetId);
            }
            meshtasticService.AddStat(new MeshStat
            {
                NetworkId = networkId,
                LinkTraces = 1,
            });

            byte? step = null;
            if (deviceId == gatewayId)
            {
                step = 0;
            }
            else
            {
                var hopsUsed = MeshtasticService.TryGetUsedHops(hopStart, hopLimit);
                if (hopsUsed.HasValue)
                {
                    step = (byte)(1 + hopsUsed);
                }
            }

            var toDevice = await registrationService.GetDeviceAsync(gatewayId);

            if (toDevice == null
                || toDevice.Latitude == null
                || toDevice.Longitude == null
                || !toDevice.IsLocationPublic
                || !toDevice.OkToMqtt)
            {
                return;
            }

            var fromDevice = await registrationService.GetDeviceAsync(deviceId);
            if (fromDevice == null
                || fromDevice.Latitude == null
                || fromDevice.Longitude == null
                || !fromDevice.IsLocationPublic
                || !fromDevice.OkToMqtt)
            {
                return;
            }

            await analyticsService.RecordLinkTrace(
                packetId: packetId,
                fromGatewayId: deviceId,
                networkId: networkId,
                toGatewayId: gatewayId,
                step: step,
                toLatitude: toDevice.Latitude.Value,
                toLongitude: toDevice.Longitude.Value,
                fromLatitude: fromDevice.Latitude.Value,
                fromLongitude: fromDevice.Longitude.Value);
        }
    }

    private async Task SaveLinkTrace(IServiceScope scope, int networkId, long gatewayId, ServiceEnvelope env)
    {
        await SaveLinkTrace(
            scope: scope,
            packetId: env.Packet.Id,
            gatewayId: gatewayId,
            networkId: networkId,
            deviceId: env.Packet.From,
            hopStart: env.Packet.HopStart,
            hopLimit: env.Packet.HopLimit,
            cachePacketId: false);
    }



    private void UpdateGatewayLastSeen(long gatewayId)
    {
        var now = DateTime.UtcNow;
        _gatewayLastSeen.AddOrUpdate(gatewayId, now, (key, oldValue) => oldValue > now ? oldValue : now);
        if (_newGatewayIds.Remove(gatewayId))
        {
            //Send notification about new gateway seen for the first time
            Task.Run(async () =>
            {
                try
                {
                    var gwInfo = _gatewayLookup.GetValueOrDefault(gatewayId);

                    using var scope = services.CreateScope();
                    var registrationService = scope.ServiceProvider.GetRequiredService<RegistrationService>();
                    await registrationService.UpdateGatewayLastSeenAsync(gatewayId, now);
                    var channels = await registrationService.GetPublicChannelsByNetworkAsync(gwInfo.networkId);
                    foreach (var channel in channels.Where(x => x.IsPrimary || x.SendNodeInfoOnSecondary))
                    {
                        meshtasticService.SendVirtualNodeInfo(channel.Name, channel, int.MaxValue, gatewayId, [gatewayId]);
                    }
                    var botService = scope.ServiceProvider.GetRequiredService<TgBotService>();
                    await botService.NotifyNewGatewaySeen(gatewayId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error notifying about new gateway seen");
                }
            });
        }
    }

    private async Task HandleMapMqttMessageAsync(DataEventArgs<NetworkServiceEnvelope> args)
    {
        try
        {
            var env = args.Data.Envelope;
            if (env?.Packet == null
                || args.Data.NetworkId == null
                || String.IsNullOrEmpty(env.GatewayId)
                || !MeshtasticService.TryParseDeviceId(env.GatewayId, out var mapGatewayId))
                return;

            if (_gatewayLookup.TryGetValue(mapGatewayId, out _))
            {
                //We should not process telemetry messages from known gateways here, as they are already processed in HandleMeshtasticMessage.
                return;
            }

            await ProcessPacket(env, args.Data.NetworkId.Value, mapGatewayId, isTMeshGateway: false, privacyMode: UplinkPrivacyMode.Default, uplinkTried: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Map Mqtt processing error");
        }
    }

    private async Task HandleTelegramUpdate(DataEventArgs<string> msg)
    {
        try
        {
            using var scope = services.CreateScope();
            var botService = scope.ServiceProvider.GetRequiredService<TgBotService>();
            await botService.ProcessInboundTelegramUpdate(msg.Data);
            await HandleBotResult(scope, botService);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error handling MQTT message");
        }
    }

    private async Task HandleBotResult(IServiceScope scope, TgBotService botService)
    {
        ScheduleStatusResolve(botService.TrackedMessages);

        bool updateChannelsInMapService = false;
        if (botService.NetworkPublicChannelsChanged != null
            && botService.NetworkPublicChannelsChanged.Count != 0)
        {
            await FillPrimaryChannels(scope);
            updateChannelsInMapService = true;

        }
        if (botService.NetworkGatewayListChanged != null
            && botService.NetworkGatewayListChanged.Count != 0)
        {
            await FillGatewayIds(scope);
        }

        if (botService.NetworksUpdated
            || updateChannelsInMapService)
        {
            await mapMqttService.FillNetworks(scope);
        }
    }

    private void ScheduleStatusResolve(IEnumerable<MeshtasticMessageStatus> msgStatuses)
    {
        if (msgStatuses == null)
        {
            return;
        }

        foreach (var msgStatus in msgStatuses.Where(x => !x.IsPublicChannelOnly))
        {
            var delay = (msgStatus.EstimatedSendDate ?? DateTime.UtcNow)
                .AddMinutes(MeshtasticService.WaitForAckStatusMaxMinutes)
                .Subtract(DateTime.UtcNow);

            scheduler.Schedule(delay, async () =>
            {
                await FinalizeMeshMessageStatusExpectingAck(msgStatus);
            });
        }

        foreach (var msgStatus in msgStatuses.Where(x => x.IsPublicChannelOnly))
        {
            var delay = (msgStatus.EstimatedSendDate ?? DateTime.UtcNow)
                .Subtract(DateTime.UtcNow);

            var firstMeshMessageId = msgStatus.MeshMessages.FirstOrDefault().Key;

            for (int i = 0; i < 5; i++)
            {
                delay += TimeSpan.FromSeconds(2);
                scheduler.Schedule(delay, () =>
                    RefreshMessageStatusReport(msgStatus));
            }
            delay += TimeSpan.FromSeconds(4);
            scheduler.Schedule(delay, () => SetMeshMessageStatus(firstMeshMessageId, DeliveryStatus.SentToMqttNoAckExpected, DeliveryStatus.SentToMqtt));
        }
    }

    private async Task FinalizeMeshMessageStatusExpectingAck(MeshtasticMessageStatus status)
    {
        try
        {
            using var scope = services.CreateScope();
            var botService = scope.ServiceProvider.GetRequiredService<MeshtasticBotMsgStatusTracker>();
            await botService.MarkMessagesWithoutAckAsUnknown(status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Meshtastic message status");
        }
    }

    private async Task RefreshMessageStatusReport(MeshtasticMessageStatus status)
    {
        try
        {
            if (status != null)
            {
                using var scope = services.CreateScope();
                var botService = scope.ServiceProvider.GetRequiredService<MeshtasticBotMsgStatusTracker>();
                await botService.ReportStatus(status);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Meshtastic message status");
        }
    }

    private async Task SetMeshMessageStatus(long meshMsgId, DeliveryStatus newStatus, DeliveryStatus requiredStatus)
    {
        try
        {
            var status = botCache.GetMeshMessageStatus(meshMsgId);
            if (status != null && status.MeshMessages.TryGetValue(meshMsgId, out var msgStatus) && msgStatus.Status == requiredStatus)
            {
                using var scope = services.CreateScope();
                var botService = scope.ServiceProvider.GetRequiredService<MeshtasticBotMsgStatusTracker>();
                await botService.UpdateMeshMessageStatus(meshMsgId, newStatus, null, null);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Meshtastic message status");
        }
    }
}
