using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text;
using TBot.Database.Models;
using TBot.Helpers;
using TBot.Models;
using TBot.Models.MeshMessages;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace TBot.Bot
{
    public class MeshtasticBotMsgStatusTracker(TelegramBotClient botClient,
        BotCache botCache,
        MeshtasticService meshtasticService,
        RegistrationService regService,
        IOptions<TBotOptions> options,
        ILogger<MeshtasticBotMsgStatusTracker> logger)
    {
        private readonly TBotOptions _options = options.Value;
        public List<MeshtasticMessageStatus> TrackedMessages { get; private set; }

        public Task SendAndTrackMeshtasticMessage(
           IRecipient recipient,
           long chatId,
           int tgMessageId,
           string text)
        {
            return SendAndTrackMeshtasticMessages(
                [recipient],
                chatId,
                tgMessageId,
                null,
                text);
        }

        public async Task<MeshtasticMessageStatus> SendAndTrackMeshtasticMessages(
           IEnumerable<IRecipient> recipients,
           long chatId,
           int tgMessageId,
           int? replyToTelegramMsgId,
           string text,
           VirtualGatewayDevice impersonateDevice = null,
           List<long> forceRelayGatewayIds = null)
        {
            var networkId = recipients.First().NetworkId;
            var status = new MeshtasticMessageStatus
            {
                TgMessageUids = [new TgMessageUid { ChatId = chatId, MessageId = tgMessageId, IsFromUser = true }],
                MeshMessages = [],
                SeenByGateways = 0,
                IsPublicChannelOnly = recipients.All(x => x.IsPublicChannel),
                EstimatedSendDate = EstimateSendDelay(recipients.First().NetworkId, recipients.Count())
            };

            var messages = new List<(IRecipient recipient, long messageId, DeviceAndGatewayId)>();
            foreach (var recipient in recipients)
            {
                var newMeshMessageId = MeshtasticService.GetNextMeshtasticMessageId();
                var recStatus = new DeliveryStatusWithRecipientId
                {
                    RecipientId = recipient.RecipientId,
                    Type = recipient.RecipientType,
                    Status = DeliveryStatus.Queued
                };
                DeviceAndGatewayId deviceAndGatewayId = null;
                if (recipient.IsSingleDeviceChannel == true)
                {
                    deviceAndGatewayId = botCache.GetSingleDeviceChannelGateway((int)recipient.RecipientPrivateChannelId.Value);
                }
                else if (recStatus.Type == RecipientType.Device)
                {
                    deviceAndGatewayId = botCache.GetDeviceGateway(recStatus.RecipientId.Value);
                }
                status.MeshMessages.Add(newMeshMessageId, recStatus);
                botCache.StoreMeshMessageStatus(networkId, newMeshMessageId, status);
                messages.Add((recipient, newMeshMessageId, deviceAndGatewayId));
            }

            StoreTelegramMessageStatus(
                networkId,
                chatId,
                tgMessageId,
                status,
                trackForStatusResolve: status.IsPublicChannelOnly || recipients.Any(x => x.RecipientDeviceId.HasValue));

            await ReportStatus(status);

            var replyToStatus = replyToTelegramMsgId.HasValue
                ? botCache.GetTelegramMessageStatus(chatId, replyToTelegramMsgId.Value)
                : null;

            foreach (var (recipient, newMeshMessageId, deviceAndGatewayId) in messages)
            {
                long? replyToMeshMessageId = null;

                var replyMsg = replyToStatus?.MeshMessages
                    .FirstOrDefault(kv =>
                        kv.Value.RecipientId != null &&
                        kv.Value.RecipientId == recipient.RecipientId &&
                        kv.Value.Type == recipient.RecipientType);

                if (replyMsg != null && replyMsg.Value.Key != default)
                {
                    replyToMeshMessageId = replyMsg.Value.Key;
                }

                if (recipient.RecipientDeviceId != null)
                {
                    meshtasticService.SendDirectTextMessage(
                            newMeshMessageId,
                            recipient.RecipientDeviceId.Value,
                            recipient.NetworkId,
                            recipient.RecipientKey,
                            text,
                            replyToMeshMessageId,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue);
                }
                else if (recipient.RecipientPrivateChannelId != null)
                {
                    meshtasticService.SendPrivateChannelTextMessage(
                            newMeshMessageId,
                            text,
                            replyToMeshMessageId,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue,
                            recipient);
                }
                else if (recipient.RecipientPublicChannelId != null)
                {
                    meshtasticService.SendPublicTextMessage(
                            newMeshMessageId,
                            text,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue,
                            recipient: recipient,
                            publicChannelName: (recipient as PublicChannel)?.Name ?? MeshtasticService.UnknownChannelName,
                            replyToMessageId: replyToMeshMessageId,
                            impersonateDevice: impersonateDevice);
                }
                else
                {
                    throw new InvalidOperationException("Recipient must have either DeviceId or PrivateChannelId or PublicChannelId");
                }
            }

            return status;
        }

        public async Task UpdateMeshMessageStatus(
          long meshMessageId,
          DeliveryStatus newStatus,
          string replyText = null,
          DeliveryStatus? maxCurrentStatus = null)
        {
            var status = botCache.GetMeshMessageStatus(meshMessageId);
            if (status == null)
            {
                return;
            }
            lock (status)
            {
                if (status.MeshMessages.TryGetValue(meshMessageId, out var msgStatus))
                {
                    if (maxCurrentStatus.HasValue
                        && msgStatus.Status > maxCurrentStatus.Value)
                    {
                        return;
                    }

                    if (msgStatus.Type == RecipientType.PrivateChannel
                        && newStatus == DeliveryStatus.SentToMqtt)
                    {
                        msgStatus.Status = DeliveryStatus.SentToMqttNoAckExpected;
                    }
                    else
                    {
                        msgStatus.Status = newStatus;
                    }
                }
            }
            await ReportStatus(status);
            if (replyText != null)
            {
                foreach (var tgMsg in status.TgMessageUids)
                {
                    await botClient.TrySendMessage(
                        regService,
                        logger,
                        tgMsg.ChatId,
                        replyText,
                        replyParameters: new ReplyParameters
                        {
                            AllowSendingWithoutReply = true,
                            ChatId = tgMsg.ChatId,
                            MessageId = tgMsg.MessageId,
                        });
                }
            }
        }

        public async Task MarkMessagesWithoutAckAsUnknown(MeshtasticMessageStatus status)
        {
            if (status != null)
            {
                bool madeChanged = false;
                lock (status)
                {
                    foreach (var msg in status.MeshMessages.Values)
                    {
                        if (msg.Status == DeliveryStatus.SentToMqtt)
                        {
                            msg.Status = DeliveryStatus.Unknown;
                            madeChanged = true;
                        }
                    }
                }
                if (madeChanged)
                {
                    await ReportStatus(status);
                }
            }
        }

        public async Task ReportStatusSingleTgMsg(TgMessageUid tgMsg, MeshtasticMessageStatus status)
        {
            if (status.MeshMessages.All(x => x.Value.Status == DeliveryStatus.Delivered)
                || status.MeshMessages.All(x => x.Value.Status == DeliveryStatus.Unknown)
                || status.MeshMessages.All(x => x.Value.Status == DeliveryStatus.SentToMqttNoAckExpected)
                || status.MeshMessages.All(x => x.Value.Status == DeliveryStatus.Failed))
            {
                var deliveryStatus = status.MeshMessages.First().Value;
                string reactionEmoji = ConvertDeliveryStatusToString(deliveryStatus.Status);

                try
                {
                    await botClient.SetMessageReaction(
                              tgMsg.ChatId,
                              tgMsg.MessageId,
                              [reactionEmoji]);
                }
                catch (ApiRequestException e) when (e.IsChatGoneError())
                {
                    await regService.RemoveAllForTgChat(tgMsg.ChatId);
                    return;
                }
                catch (ApiRequestException e) when (e.IsMessageCantBeReactedError())
                {
                    // If the message was deleted or can't be reacted for some reason, we can ignore this
                }

                int? deletedReplyId = status.BotReplyId;
                if (deletedReplyId != null)
                {
                    try
                    {
                        await botClient.DeleteMessage(
                            tgMsg.ChatId,
                            deletedReplyId.Value);
                    }
                    catch (ApiRequestException e) when (e.IsChatGoneError())
                    {
                        await regService.RemoveAllForTgChat(tgMsg.ChatId);
                        return;
                    }
                    catch (ApiRequestException e) when (e.IsMessageCantBeEditedOrDeletedError())
                    {
                        // If the message was already deleted or chat is gone, we can ignore it
                    }

                    if (deletedReplyId == status.BotReplyId)
                    {
                        status.BotReplyId = null;
                        status.ReplyText = null;
                    }
                }
            }
            else
            {
                var sb = new StringBuilder("Status: ");
                var statusesOrdered = status.MeshMessages.OrderBy(x => x.Value.RecipientId).ThenBy(x => x.Key).ToList();
                foreach (var (messageId, deliveryStatus) in statusesOrdered)
                {
                    sb.Append(ConvertDeliveryStatusToString(deliveryStatus.Status));
                }
                if (status.IsPublicChannelOnly)
                {
                    sb.Append($". Gateways: {status.SeenByGateways}");
                }
                if (statusesOrdered.Any(x => x.Value.Status == DeliveryStatus.Queued)
                    && status.EstimatedSendDate.HasValue)
                {
                    var waitTimeSeconds = Math.Ceiling((status.EstimatedSendDate.Value - DateTime.UtcNow).TotalSeconds);
                    if (waitTimeSeconds >= 2)
                    {
                        sb.Append($". Queue wait: {waitTimeSeconds} seconds");
                    }
                }

                var text = sb.ToString();

                if (status.BotReplyId != null)
                {
                    if (status.ReplyText == text)
                    {
                        return;
                    }

                    try
                    {
                        var editReplyId = status.BotReplyId.Value;

                        var msg = await botClient.EditMessageText(
                            tgMsg.ChatId,
                            editReplyId,
                            text);

                        if (status.BotReplyId == editReplyId)
                        {
                            status.ReplyText = text;
                            status.BotReplyId = msg.MessageId;
                        }
                    }
                    catch (ApiRequestException e) when (e.IsChatGoneError())
                    {
                        await regService.RemoveAllForTgChat(tgMsg.ChatId);
                        return;
                    }
                    catch (ApiRequestException e) when (e.IsMessageCantBeEditedOrDeletedError())
                    {
                        // If the message was already deleted or chat is gone, we can ignore it
                        return;
                    }
                }
                else
                {
                    var replyMsg = await botClient.TrySendMessage(
                           regService,
                           logger,
                           tgMsg.ChatId,
                           text,
                           replyParameters: new ReplyParameters
                           {
                               AllowSendingWithoutReply = false,
                               ChatId = tgMsg.ChatId,
                               MessageId = tgMsg.MessageId,
                           });

                    if (replyMsg == null)
                    {
                        return;
                    }

                    if (status.BotReplyId == null)
                    {
                        status.ReplyText = text;
                        status.BotReplyId = replyMsg.MessageId;
                    }
                }
            }
        }


        public async Task ReportStatus(MeshtasticMessageStatus status)
        {
            foreach (var tgMsg in status.TgMessageUids.Where(x => x.IsFromUser))
            {
                await ReportStatusSingleTgMsg(tgMsg, status);
            }
        }

        public async Task ProcessAckMessages(List<AckMessage> batch)
        {
            foreach (var item in batch)
            {
                botCache.StoreDeviceGateway(item);

                var status = item.Success ? DeliveryStatus.Delivered : DeliveryStatus.Failed;
                var replyText = GetRoutingErrorReply(item.Error);

                if (item.Error == Routing.Types.Error.PkiUnknownPubkey
                    && item.DeviceId != MeshtasticService.BroadcastDeviceId)
                {
                    var primaryChannel = item.DecodedBy.IsPublicChannel ? item.DecodedBy : null;
                    primaryChannel ??= await regService.GetNetworkPrimaryChannelCached(item.NetworkId);
                    if (primaryChannel != null)
                    {
                        meshtasticService.SendVirtualNodeInfo(
                            (primaryChannel as PublicChannel)?.Name ?? MeshtasticService.UnknownChannelName,
                            primaryChannel,
                            item.GetSuggestedReplyHopLimit(),
                            item.DeviceId,
                            GetReplyGatewayIds(item));
                    }
                }

                await UpdateMeshMessageStatus(item.AckedMessageId,
                    status,
                    replyText);
            }
        }

        public List<long> GetReplyGatewayIds(MeshMessage msg)
        {
            if (msg.TMeshGatewayId.HasValue)
            {
                return new List<long> { msg.TMeshGatewayId.Value };
            }

            if (msg.DecodedBy == null)
            {
                return null;
            }
            else if (msg.DecodedBy.RecipientDeviceId.HasValue)
            {
                return botCache.GetDeviceGateway(msg.DecodedBy.RecipientDeviceId.Value)?.GatewayIdAsList;
            }
            else if (msg.DecodedBy.IsSingleDeviceChannel == true)
            {
                return botCache.GetSingleDeviceChannelGateway(msg.DecodedBy.RecipientPrivateChannelId.Value)?.GatewayIdAsList;
            }
            return null;
        }

        private string GetRoutingErrorReply(Routing.Types.Error error)
        {
            return error switch
            {
                Routing.Types.Error.None => null,
                Routing.Types.Error.PkiUnknownPubkey => $"Device received the message but was not able to decrypt it because it has no key of the {_options.MeshtasticNodeNameLong}. {_options.MeshtasticNodeNameLong} has sent its key to the node. Please try again.",
                _ => $"Message was delivered to the device but device replied with error - {error} (code: {(int)error})"
            };
        }

        public async Task ProcessMessageSent(long meshtasticMessageId)
        {
            await UpdateMeshMessageStatus(
                meshtasticMessageId,
                DeliveryStatus.SentToMqtt,
                maxCurrentStatus: DeliveryStatus.Queued);
        }
        public void StoreTelegramMessageStatus(
            int networkId,
            long chatId,
            int messageId,
            MeshtasticMessageStatus status,
            bool trackForStatusResolve = false)
        {
            botCache.StoreTelegramMessageStatus(networkId, chatId, messageId, status);
            if (trackForStatusResolve)
            {
                TrackedMessages ??= [];
                TrackedMessages.Add(status);
            }
        }
        private static string ConvertDeliveryStatusToString(DeliveryStatus status)
        {
            return status switch
            {
                DeliveryStatus.Created => ReactionEmoji.WritingHand,
                DeliveryStatus.Queued => ReactionEmoji.Eyes,
                DeliveryStatus.SentToMqtt => ReactionEmoji.Dove,
                DeliveryStatus.SentToMqttNoAckExpected => ReactionEmoji.Dove,
                DeliveryStatus.Unknown => ReactionEmoji.ManShrugging,
                DeliveryStatus.Delivered => ReactionEmoji.OkHand,
                DeliveryStatus.Failed => ReactionEmoji.ThumbsDown,
                _ => ReactionEmoji.ExplodingHead,
            };
        }


        public void SendMeshtasticMessageReactions(
           IEnumerable<IRecipient> recipients,
           long chatId,
           int replyToTelegramMsgId,
           string emojis,
           VirtualGatewayDevice impersonateDevice = null,
           List<long> forceRelayGatewayIds = null)
        {
            var telMsgStatus = botCache.GetTelegramMessageStatus(chatId, replyToTelegramMsgId);
            if (telMsgStatus == null || telMsgStatus.MeshMessages == null)
            {
                return;
            }

            foreach (var recipient in recipients)
            {
                var replyMsg = telMsgStatus.MeshMessages
                   .FirstOrDefault(kv =>
                       kv.Value.RecipientId != null &&
                       kv.Value.RecipientId == recipient.RecipientId &&
                       kv.Value.Type == recipient.RecipientType);

                long? replyToMeshMessageId = replyMsg.Key != default ?
                    replyMsg.Key : null;

                if (replyToMeshMessageId == null)
                {
                    continue;
                }

                var newMeshMessageId = MeshtasticService.GetNextMeshtasticMessageId();

                DeviceAndGatewayId deviceAndGatewayId = null;
                if (recipient.IsSingleDeviceChannel == true)
                {
                    deviceAndGatewayId = botCache.GetSingleDeviceChannelGateway((int)recipient.RecipientPrivateChannelId.Value);
                }
                else if (recipient.RecipientDeviceId != null)
                {
                    deviceAndGatewayId = botCache.GetDeviceGateway(recipient.RecipientDeviceId.Value);
                }

                if (recipient.RecipientDeviceId != null)
                {
                    meshtasticService.SendDirectTextMessage(
                            newMeshMessageId,
                            recipient.RecipientDeviceId.Value,
                            recipient.NetworkId,
                            recipient.RecipientKey,
                            emojis,
                            replyToMeshMessageId,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue,
                            isEmoji: true);
                }
                else if (recipient.RecipientPrivateChannelId != null)
                {
                    meshtasticService.SendPrivateChannelTextMessage(
                            newMeshMessageId,
                            emojis,
                            replyToMeshMessageId,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue,
                            recipient,
                            isEmoji: true);
                }
                else if (recipient.RecipientPublicChannelId != null)
                {
                    meshtasticService.SendPublicTextMessage(
                            newMeshMessageId,
                            emojis,
                            relayGatewayIds: forceRelayGatewayIds ?? deviceAndGatewayId?.GatewayIdAsList,
                            hopLimit: deviceAndGatewayId?.ReplyHopLimit ?? int.MaxValue,
                            recipient: recipient,
                            publicChannelName: (recipient as PublicChannel)?.Name ?? MeshtasticService.UnknownChannelName,
                            replyToMessageId: replyToMeshMessageId,
                            isEmoji: true,
                            impersonateDevice: impersonateDevice);
                }
                else
                {
                    throw new InvalidOperationException("Recipient must have either DeviceId or PrivateChannelId or PublicChannelId");
                }
            }
        }

        private DateTime EstimateSendDelay(int networkId, int messageCount)
        {
            var delay = meshtasticService.EstimateDelay(networkId, MessagePriority.Normal);
            return DateTime.UtcNow
                .Add(delay)
                .Add(meshtasticService.SingleMessageQueueDelay * (messageCount - 1));
        }



    }
}
