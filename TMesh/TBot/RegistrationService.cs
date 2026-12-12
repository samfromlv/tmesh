using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.RegularExpressions;
using TBot.Bot;
using TBot.Database;
using TBot.Database.Models;
using TBot.Helpers;
using TBot.Models;
using TBot.Models.ChatSession;
using TBot.Models.ScheduledMessages;
using TBot.Models.Uplink;

namespace TBot
{
    public class RegistrationService(
        TBotDbContext db,
        IMemoryCache memoryCache,
        IOptions<TBotOptions> options,
        BotCache botCache,
        ILogger<RegistrationService> logger)
    {
        private const string VirtualNodesMigrationId = "20260929194834_VirtualNodes";
        public const int MaxCodeVerificationTries = 5;
        private const string DeviceCachePrefix = "DeviceCache#";
        private const string VirtualGatewayDeviceCachePrefix = "VirtualGatewayDeviceCache#";
        private static readonly TimeSpan DeviceCacheDuration = TimeSpan.FromHours(1);
        private readonly TBotOptions _options = options.Value;

        public async Task EnsureMigratedAsync()
        {
            try
            {
                var pendingMigrations = await db.Database.GetPendingMigrationsAsync();
                await db.Database.MigrateAsync();
                if (pendingMigrations.Contains(VirtualNodesMigrationId, StringComparer.Ordinal))
                {
                    await BackfillGatewayVirtualNodesAsync();
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed applying migrations");
                throw;
            }
        }

        private async Task BackfillGatewayVirtualNodesAsync()
        {
            var rowsToBackfill = await db.GatewayRegistrations
                .Where(g => g.VirtualNodeId == 0 || g.VirtualNodePublicKey == null || g.VirtualNodePrivateKey == null)
                .ToListAsync();

            if (rowsToBackfill.Count == 0)
            {
                return;
            }

            foreach (var entity in rowsToBackfill)
            {
                var (publicKey, privateKey) = MeshtasticService.GenerateKeyPair();
                entity.VirtualNodePublicKey = publicKey;
                entity.VirtualNodePrivateKey = privateKey;
                entity.VirtualNodeId = HashHelper.GetCRC32(publicKey);
                entity.UpdatedUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync();
            logger.LogInformation("Backfilled virtual node keys for {Count} gateway registrations.", rowsToBackfill.Count);
        }

        public async Task DeleteAllDataInDB(string password)
        {
            if (password != "delete all data from the database")
            {
                throw new Exception("Invalid password");
            }

            db.DeviceRegistrations.RemoveRange(db.DeviceRegistrations);
            db.ChannelRegistrations.RemoveRange(db.ChannelRegistrations);
            db.Devices.RemoveRange(db.Devices);
            db.Channels.RemoveRange(db.Channels);
            await db.SaveChangesAsync();
        }

        public async Task<bool> HasDeviceRegistrationAsync(long chatId, long deviceId)
        {
            return await db.DeviceRegistrations.AnyAsync(r => r.ChatId == chatId && r.DeviceId == deviceId);
        }

        public async Task<bool> HasChannelRegistrationAsync(long chatId, int channelId)
        {
            return await db.ChannelRegistrations.AnyAsync(r => r.ChatId == chatId && r.ChannelId == channelId);
        }



        public void StoreDevicePendingCodeAsync(
            long telegramUserId,
            long chatId,
            long deviceId,
            int networkId,
            string code,
            DateTimeOffset expiresUtc)
        {
            memoryCache.Set(GetPendingCodeCacheKey(telegramUserId, chatId), new PendingCode
            {
                Code = code,
                NetworkId = networkId,
                Tries = 0,
                DeviceId = deviceId,
                ExpiresUtc = expiresUtc.UtcDateTime
            }, expiresUtc);
        }

        public void StoreChannelPendingCodeAsync(
            long telegramUserId,
            long chatId,
            string channelName,
            byte[] channelKey,
            int networkId,
            bool? isSingleDevice,
            string code,
            DateTimeOffset expiresUtc)
        {
            memoryCache.Set(GetPendingCodeCacheKey(telegramUserId, chatId), new PendingCode
            {
                Code = code,
                NetworkId = networkId,
                Tries = 0,
                ChannelName = channelName,
                ChannelKey = channelKey,
                IsSingleDevice = isSingleDevice,
                ExpiresUtc = expiresUtc.UtcDateTime
            }, expiresUtc);
        }

        public int GetDeviceCodesSentRecently(long deviceId)
        {
            return memoryCache.Get<int?>($"DeviceCodesSent#{deviceId}")
                ?? 0;
        }

        public int GetChannelCodesSentRecently(string channelName, string channelKey)
        {
            return memoryCache.Get<int?>($"ChannelCodesSent#{channelName}#{channelKey}")
                ?? 0;
        }

        public int GetUserCodesSentRecently(long telegramUserId)
        {
            return memoryCache.Get<int?>($"UserCodesSent#{telegramUserId}")
                ?? 0;
        }

        public int IncrementDeviceCodesSentRecently(long deviceId)
        {
            var codesSent = GetDeviceCodesSentRecently(deviceId) + 1;
            memoryCache.Set($"DeviceCodesSent#{deviceId}", codesSent, DateTimeOffset.UtcNow.AddHours(1));
            return codesSent;
        }

        public int IncrementChannelCodesSentRecently(string channelName, string channelKey)
        {
            var codesSent = GetChannelCodesSentRecently(channelName, channelKey) + 1;
            memoryCache.Set($"ChannelCodesSent#{channelName}#{channelKey}", codesSent, DateTimeOffset.UtcNow.AddHours(1));
            return codesSent;
        }

        public int IncrementUserCodesSentRecently(long telegramUserId)
        {
            var codesSent = GetUserCodesSentRecently(telegramUserId) + 1;
            memoryCache.Set($"UserCodesSent#{telegramUserId}", codesSent, DateTimeOffset.UtcNow.AddHours(1));
            return codesSent;
        }

        public void SetChatState(
            long telegramUserId,
            long chatId,
            ChatState state)
        {
            SetChatStateWithData(telegramUserId, chatId, new ChatStateWithData
            {
                State = state,
            });
        }

        public void SetChatStateWithData(
          long telegramUserId,
          long chatId,
          ChatStateWithData state)
        {
            var key = $"ChatState#{telegramUserId}#{chatId}";
            if (state.State == ChatState.Default)
            {
                memoryCache.Remove(key);
            }
            else
            {
                memoryCache.Set(key, state, DateTime.UtcNow.AddMinutes(10));
            }
        }



        public bool TryAdminLogin(long telegramUserId, string password)
        {
            var key = $"AdminPasswordTries#{telegramUserId}";
            if (!memoryCache.TryGetValue(key, out int tries))
            {
                tries = 0;
            }
            if (tries > MaxCodeVerificationTries)
            {
                return false;
            }

            tries++;
            if (password == _options.AdminPassword)
            {
                memoryCache.Remove(key);
                return true;
            }
            else
            {
                memoryCache.Set(key, tries, DateTimeOffset.UtcNow.AddHours(1));
                return false;
            }
        }

        public const int CodeLength = 6;

        public static string GenerateRandomCode()
        {
            return Random.Shared.Next(0, (int)Math.Pow(10, CodeLength))
                .ToString($"D{CodeLength}");
        }

        public ChatStateWithData GetChatState(long telegramUserId, long chatId)
        {
            var key = $"ChatState#{telegramUserId}#{chatId}";
            return memoryCache.Get<ChatStateWithData>(key);
        }

        private async Task<List<DeviceKey>> GetDeviceKeysByChatId(long chatId)
        {
            return await (from r in db.DeviceRegistrations
                          join d in db.Devices on r.DeviceId equals d.DeviceId
                          where r.ChatId == chatId
                          select new DeviceKey
                          {
                              DeviceId = r.DeviceId,
                              NetworkId = d.NetworkId,
                              PublicKey = d.PublicKey,
                          }).ToListAsync();
        }

        private async Task<List<ChannelKey>> GetChannelKeysByChatId(long chatId)
        {
            return await (from r in db.ChannelRegistrations
                          join c in db.Channels on r.ChannelId equals c.Id
                          where r.ChatId == chatId
                          select new ChannelKey
                          {
                              Id = c.Id,
                              NetworkId = c.NetworkId,
                              ChannelXor = c.XorHash,
                              PreSharedKey = c.Key,
                              IsSingleDevice = c.IsSingleDevice,
                          }).ToListAsync();
        }

        private async Task<List<ChannelKey>> GetChannelKeysByHash(int networkId, byte hash)
        {
            return await (from c in db.Channels
                          where c.NetworkId == networkId && c.XorHash == hash
                          select new ChannelKey
                          {
                              Id = c.Id,
                              NetworkId = c.NetworkId,
                              ChannelXor = c.XorHash,
                              PreSharedKey = c.Key,
                              IsSingleDevice = c.IsSingleDevice
                          }).ToListAsync();
        }

        public async Task<PublicChannel> GetNetworkPrimaryChannelCached(int networkId)
        {
            var allPrimary = await GetAllPrimaryChannelsCached();
            if (allPrimary.TryGetValue(networkId, out var primary))
            {
                return primary;
            }
            return null;
        }

        public async Task<Dictionary<int, PublicChannel>> GetAllPrimaryChannelsCached()
        {
            if (memoryCache.TryGetValue<Dictionary<int, PublicChannel>>($"PrimaryPublicChannels", out var cached))
            {
                return cached;
            }

            var res = (await db.PublicChannels
                 .AsNoTracking()
                 .Where(c => c.IsPrimary)
                 .ToListAsync())
                 .DistinctBy(c => c.NetworkId)
                 .ToDictionary(c => c.NetworkId);

            memoryCache.Set($"PrimaryPublicChannels", res, DateTimeOffset.UtcNow.AddHours(12));
            return res;
        }



        /// <summary>
        /// Returns channels on which virtual node info should be sent:
        /// primary channels plus secondary channels with SendNodeInfoOnSecondary=true.
        /// </summary>
        public async Task<List<PublicChannel>> GetAllNodeInfoChannelsCached()
        {
            if (memoryCache.TryGetValue<List<PublicChannel>>($"NodeInfoPublicChannels", out var cached))
            {
                return cached;
            }

            var res = await db.PublicChannels
                .AsNoTracking()
                .Where(c => c.IsPrimary || c.SendNodeInfoOnSecondary)
                .ToListAsync();

            memoryCache.Set($"NodeInfoPublicChannels", res, DateTimeOffset.UtcNow.AddHours(12));
            return res;
        }

        public Task<List<DeviceKey>> GetDeviceKeysByChatIdCached(long chatId)
        {
            return memoryCache.GetOrCreateAsync($"DeviceKeysByChatId#{chatId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await GetDeviceKeysByChatId(chatId);
            });
        }

        public Task<List<ChannelKey>> GetChannelKeysByChatIdCached(long chatId)
        {
            return memoryCache.GetOrCreateAsync($"ChannelKeysByChatId#{chatId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await GetChannelKeysByChatId(chatId);
            });
        }

        public Task<List<ChannelKey>> GetChannelKeysByHashCached(int networkId, byte hash)
        {
            return memoryCache.GetOrCreateAsync($"GetChannelKeysByHash#{networkId}#{hash}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(3);
                return await GetChannelKeysByHash(networkId, hash);
            });
        }

        public Task<ILookup<byte, PublicChannel>> GetPublicChannelKeysLookupByHashCached(int networkId)
        {
            return memoryCache.GetOrCreateAsync($"GetPublicChannelKeysLookupByHash#{networkId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);
                var keys = await (from c in db.PublicChannels
                                  where c.NetworkId == networkId
                                  select c).ToListAsync();
                return keys.ToLookup(k => k.XorHash);
            });
        }

        public async Task<IEnumerable<PublicChannel>> GetPublicChannelKeysByHashCached(int networkId, byte hash)
        {
            var lookup = await GetPublicChannelKeysLookupByHashCached(networkId);
            return lookup[hash];
        }

        public void InvalidateDeviceKeysByChatIdCache(long chatId)
        {
            memoryCache.Remove($"DeviceKeysByChatId#{chatId}");
        }

        public void InvalidateChannelKeysByChatIdCache(long chatId)
        {
            memoryCache.Remove($"ChannelKeysByChatId#{chatId}");
        }
        public void InvalidateChannelKeysByHashCache(int networkId, byte hash)
        {
            memoryCache.Remove($"GetChannelKeysByHash#{networkId}#{hash}");
        }

        public async Task<List<DeviceName>> GetDeviceNamesByChatId(long chatId)
        {
            return await (from r in db.DeviceRegistrations
                          join d in db.Devices on r.DeviceId equals d.DeviceId
                          where r.ChatId == chatId
                          select new DeviceName
                          {
                              DeviceId = r.DeviceId,
                              NetworkId = d.NetworkId,
                              NodeName = d.NodeName,
                              LastNodeInfo = d.UpdatedUtc,
                              LastPositionUpdate = d.LocationUpdatedUtc,
                          }).ToListAsync();
        }

        public async Task<List<DeviceName>> GetDeviceApprovalsByChatId(long chatId)
        {
            return await (from r in db.TgChatApprovedDevices
                          join d in db.Devices on r.DeviceId equals d.DeviceId
                          where r.TgChatId == chatId
                          select new DeviceName
                          {
                              DeviceId = r.DeviceId,
                              NetworkId = d.NetworkId,
                              NodeName = d.NodeName
                          }).ToListAsync();
        }

        public async Task<List<ChannelName>> GetChannelNamesByChatId(long chatId)
        {
            return await (from r in db.ChannelRegistrations
                          join c in db.Channels on r.ChannelId equals c.Id
                          where r.ChatId == chatId
                          select new ChannelName
                          {
                              Id = c.Id,
                              Name = c.Name,
                              NetworkId = c.NetworkId,
                              IsSingleDevice = c.IsSingleDevice
                          }).ToListAsync();
        }

        public async Task<List<ChannelName>> GetChannelApprovalsByChatId(long chatId)
        {
            return await (from r in db.TgChatApprovedChannels
                          join c in db.Channels on r.ChannelId equals c.Id
                          where r.TgChatId == chatId
                          select new ChannelName
                          {
                              Id = c.Id,
                              Name = c.Name,
                              NetworkId = c.NetworkId,
                              IsSingleDevice = c.IsSingleDevice
                          }).ToListAsync();
        }

        public async Task<List<DevicePosition>> GetDevicePositionByChatId(long chatId)
        {
            return await (from r in db.DeviceRegistrations
                          join d in db.Devices on r.DeviceId equals d.DeviceId
                          where r.ChatId == chatId
                          select new DevicePosition
                          {
                              DeviceId = r.DeviceId,
                              NodeName = d.NodeName,
                              LastPositionUpdate = d.LocationUpdatedUtc,
                              Latitude = d.Latitude,
                              Longitude = d.Longitude,
                              AccuracyMeters = d.AccuracyMeters
                          }).ToListAsync();
        }



        private async Task<List<long>> GetChatsByDeviceId(long deviceId)
        {
            return await db.DeviceRegistrations
                .Where(r => r.DeviceId == deviceId)
                .Select(r => r.ChatId)
                .ToListAsync();
        }

        private async Task<List<long>> GetChatsByChannelId(long channelId)
        {
            return await db.ChannelRegistrations
                .Where(r => r.ChannelId == channelId)
                .Select(r => r.ChatId)
                .ToListAsync();
        }

        public Task<List<long>> GetChatsByDeviceIdCached(long deviceId)
        {
            return memoryCache.GetOrCreateAsync($"ChatsByDeviceId#{deviceId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await GetChatsByDeviceId(deviceId);
            });
        }

        public Task<List<long>> GetChatsByChannelIdCached(long channelId)
        {
            return memoryCache.GetOrCreateAsync($"ChatsByChannelId#{channelId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return await GetChatsByChannelId(channelId);
            });
        }

        public void InvalidateChatsByDeviceIdCache(long deviceId)
        {
            memoryCache.Remove($"ChatsByDeviceId#{deviceId}");
        }

        public void InvalidateChatsByChannelIdCache(long channelId)
        {
            memoryCache.Remove($"ChatsByChannelId#{channelId}");
        }

        public static bool IsValidCodeFormat(string code)
        {
            if (code.Length != 6) return false;
            return code.All(c => char.IsDigit(c));
        }

        private static string Base32Sanitize(string input)
        {
            return Regex.Replace(input.ToLowerInvariant(), "[^a-z2-7]", "");
        }

        private (string generalCode, string requestSpecificCode) GetAdminOtpCodesForRequest(PendingCode code)
        {
            if (string.IsNullOrEmpty(_options.AdminOtpKey)) return default;

            var secret = new StringBuilder(_options.AdminOtpKey);
            var generalCode = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(secret.ToString())).ComputeTotp();
            if (code.DeviceId.HasValue)
            {
                var deviceIdSanitized = Base32Sanitize(MeshtasticService.GetMeshtasticNodeHexId(code.DeviceId.Value));
                if (String.IsNullOrEmpty(deviceIdSanitized))
                {
                    return (generalCode, null);
                }
                secret.Append(deviceIdSanitized);
            }
            else if (!string.IsNullOrEmpty(code.ChannelName))
            {
                var channelNameSanitized = Base32Sanitize(code.ChannelName);
                if (String.IsNullOrEmpty(channelNameSanitized))
                {
                    return (generalCode, null);
                }
                secret.Append(channelNameSanitized);
            }
            var totp = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(secret.ToString()));
            return (generalCode, totp.ComputeTotp());
        }

        public async Task<bool> TryCreateRegistrationWithCode(
            long telegramUserId,
            long chatId,
            string code)
        {
            string key = GetPendingCodeCacheKey(telegramUserId, chatId);
            var storedCode = memoryCache.Get<PendingCode>(key);
            if (storedCode == null) return false;
            if (storedCode.ExpiresUtc < DateTime.UtcNow) return false;

            storedCode.Tries++;
            if (storedCode.Tries >= MaxCodeVerificationTries)
            {
                memoryCache.Remove(key);
                return false;
            }

            if (!string.Equals(storedCode.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                var adminOtpCodes = GetAdminOtpCodesForRequest(storedCode);
                if (!string.Equals(adminOtpCodes.generalCode, code, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(adminOtpCodes.requestSpecificCode, code, StringComparison.OrdinalIgnoreCase))
                {
                    memoryCache.Set(key, storedCode, storedCode.ExpiresUtc);
                    return false;
                }
            }

            if (storedCode.DeviceId != null)
            {
                var reg = await db.DeviceRegistrations.FirstOrDefaultAsync(x =>
                    x.ChatId == chatId
                    && x.DeviceId == storedCode.DeviceId);
                var now = DateTime.UtcNow;
                if (reg == null)
                {
                    reg = new DeviceRegistration
                    {
                        TelegramUserId = telegramUserId,
                        ChatId = chatId,
                        DeviceId = storedCode.DeviceId.Value,
                        CreatedUtc = now
                    };
                    db.DeviceRegistrations.Add(reg);

                    var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == storedCode.DeviceId);
                    if (device != null)
                    {
                        device.HasRegistrations = true;
                    }
                }
                else
                {
                    reg.TelegramUserId = telegramUserId;
                    reg.CreatedUtc = now;
                }
                await db.SaveChangesAsync();
                memoryCache.Remove(key);
                InvalidateDeviceKeysByChatIdCache(chatId);
                InvalidateChatsByDeviceIdCache(storedCode.DeviceId.Value);
                return true;
            }
            else if (storedCode.ChannelName != null && storedCode.ChannelKey != null)
            {
                var channel = await db.Channels.FirstOrDefaultAsync(c =>
                    c.NetworkId == storedCode.NetworkId
                    && c.Name == storedCode.ChannelName
                    && c.Key == storedCode.ChannelKey);

                var now = DateTime.UtcNow;

                if (channel == null)
                {
                    channel = new Channel
                    {
                        Name = storedCode.ChannelName,
                        Key = storedCode.ChannelKey,
                        NetworkId = storedCode.NetworkId,
                        XorHash = MeshtasticService.GenerateChannelHash(storedCode.ChannelName, storedCode.ChannelKey),
                        IsSingleDevice = storedCode.IsSingleDevice ?? false,
                        CreatedUtc = now
                    };
                    db.Channels.Add(channel);
                    await db.SaveChangesAsync();
                    InvalidateChannelKeysByHashCache(storedCode.NetworkId, channel.XorHash);
                }

                var reg = await db.ChannelRegistrations.FirstOrDefaultAsync(x =>
                    x.ChatId == chatId
                    && x.ChannelId == channel.Id);

                if (reg == null)
                {
                    reg = new ChannelRegistration
                    {
                        TelegramUserId = telegramUserId,
                        ChatId = chatId,
                        ChannelId = channel.Id,
                        CreatedUtc = now,
                    };
                    db.ChannelRegistrations.Add(reg);
                }
                else
                {
                    reg.TelegramUserId = telegramUserId;
                    reg.CreatedUtc = now;
                }
                await db.SaveChangesAsync();
                memoryCache.Remove(key);
                InvalidateChannelKeysByChatIdCache(chatId);
                InvalidateChatsByChannelIdCache(channel.Id);
                return true;
            }
            else
            {
                return false;
            }
        }

        private static string GetPendingCodeCacheKey(long telegramUserId, long chatId)
        {
            return $"PendingCode#{telegramUserId}#{chatId}";
        }

        // Device public key storage and lookup
        private static string GetDeviceCacheKey(long deviceId) => DeviceCachePrefix + deviceId;
        private static string GetGatewayVirtualDeviceCacheKey(long gatewayId) => VirtualGatewayDeviceCachePrefix + gatewayId;


        public async Task<Device> GetDeviceAsync(long deviceId)
        {
            if (memoryCache.TryGetValue<Device>(GetDeviceCacheKey(deviceId), out var cached))
            {
                return cached;
            }
            var entity = await db.Devices.AsNoTracking()
               .FirstOrDefaultAsync(p => p.DeviceId == deviceId);

            if (entity?.PublicKey != null)
            {
                memoryCache.Set(GetDeviceCacheKey(deviceId), entity, DeviceCacheDuration);
                return entity;
            }
            return null;
        }

        public async Task<GatewayRegistration> GetGatewayRegistration(long gatewayId)
        {
            return await db.GatewayRegistrations.AsNoTracking()
                .FirstOrDefaultAsync(g => g.DeviceId == gatewayId);
        }

        public async Task<List<long>> GetGatewayIdsRegisteredInChat(long chatId)
        {
            var devRegs = await GetDeviceKeysByChatIdCached(chatId);
            var allGateways = await GetGatewaysCached();

            return devRegs
                .Where(d => allGateways.ContainsKey(d.DeviceId))
                .Select(d => d.DeviceId)
                .ToList();
        }

        public Task<Dictionary<long, GatewayInfo>> GetGatewaysCached()
        {
            return memoryCache.GetOrCreateAsync($"GatewayNodeIds", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24);
                var gatewayIds = await db.GatewayRegistrations.AsNoTracking()
                    .Select(g => new GatewayInfo
                    {
                        DeviceId = g.DeviceId,
                        LastSeen = g.LastSeenUtc,
                        NetworkId = g.NetworkId,
                        PrivacyMode = g.PrivacyMode
                    }).ToListAsync();
                return gatewayIds.ToDictionary(g => g.DeviceId);
            });
        }

        public async Task RegisterGatewayAsync(long deviceId, int networkId, UplinkPrivacyMode privacyMode)
        {
            var now = DateTime.UtcNow;
            var entity = await db.GatewayRegistrations.FirstOrDefaultAsync(g => g.DeviceId == deviceId);
            if (entity == null)
            {
                entity = new GatewayRegistration
                {
                    DeviceId = deviceId,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    NetworkId = networkId,
                    PrivacyMode = privacyMode
                };

                var (publicKey, privateKey) = MeshtasticService.GenerateKeyPair();

                entity.VirtualNodePublicKey = publicKey;
                entity.VirtualNodePrivateKey = privateKey;
                entity.VirtualNodeId = HashHelper.GetCRC32(publicKey);

                db.GatewayRegistrations.Add(entity);
            }
            else
            {
                entity.UpdatedUtc = now;
                entity.PrivacyMode = privacyMode;
            }
            await db.SaveChangesAsync();
            memoryCache.Remove("GatewayNodeIds");
        }

        public async Task<bool> UnregisterGatewayAsync(long deviceId)
        {
            var entity = await db.GatewayRegistrations.FirstOrDefaultAsync(g => g.DeviceId == deviceId);
            if (entity == null)
            {
                return false;
            }
            db.GatewayRegistrations.Remove(entity);
            await db.SaveChangesAsync();
            memoryCache.Remove("GatewayNodeIds");
            memoryCache.Remove(GetGatewayVirtualDeviceCacheKey(deviceId));
            return true;
        }

        public async Task UpdateGatewayLastSeenAsync(long deviceId, DateTime lastSeen)
        {
            var entity = await db.GatewayRegistrations.FirstOrDefaultAsync(g => g.DeviceId == deviceId);
            if (entity == null)
            {
                return;
            }

            entity.LastSeenUtc = lastSeen;
            await db.SaveChangesAsync();
        }

        /// <summary>
        /// Returns gateways whose LastSeenUtc (or CreatedUtc as fallback) is older than
        /// <paramref name="olderThan"/>, removes them from the DB and invalidates cache.
        /// Returns the list of removed device IDs together with their node names for notifications.
        /// </summary>
        public async Task<List<(long DeviceId, string NodeName)>> UnregisterInactiveGatewaysAsync(DateTime olderThan)
        {
            var inactive = await db.GatewayRegistrations
                .Where(g => (g.LastSeenUtc != null ? g.LastSeenUtc : g.CreatedUtc) < olderThan)
                .ToListAsync();

            if (inactive.Count == 0)
            {
                return [];
            }

            var result = new List<(long DeviceId, string NodeName)>(inactive.Count);
            foreach (var gw in inactive)
            {
                var device = await db.Devices.AsNoTracking()
                    .FirstOrDefaultAsync(d => d.DeviceId == gw.DeviceId);
                result.Add((gw.DeviceId, device?.NodeName ?? MeshtasticService.GetMeshtasticNodeHexId(gw.DeviceId)));
            }

            db.GatewayRegistrations.RemoveRange(inactive);
            await db.SaveChangesAsync();
            memoryCache.Remove("GatewayNodeIds");
            foreach (var gw in inactive)
            {
                memoryCache.Remove(GetGatewayVirtualDeviceCacheKey(gw.DeviceId));
            }

            return result;
        }

        public async Task<List<long>> GetInactiveGateways(DateTime from, DateTime to)
        {
            return await db.GatewayRegistrations
                .Where(g => (g.LastSeenUtc != null ? g.LastSeenUtc : g.CreatedUtc) >= from && (g.LastSeenUtc != null ? g.LastSeenUtc : g.CreatedUtc) <= to)
                .Select(g => g.DeviceId)
                .ToListAsync();
        }

        public async Task<Channel> GetChannelAsync(int channelId)
        {
            return await memoryCache.GetOrCreateAsync($"Channel#{channelId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
                return await db.Channels.AsNoTracking().FirstOrDefaultAsync(p => p.Id == channelId);
            });
        }

        public void InvalidateChannelCache(int channelId)
        {
            memoryCache.Remove($"Channel#{channelId}");
        }

        public async Task<Channel> FindChannelAsync(int networkId, string channelName, byte[] key)
        {
            return await db.Channels.AsNoTracking()
                .FirstOrDefaultAsync(p => p.NetworkId == networkId && p.Name == channelName && p.Key == key);
        }

        public async Task SetDeviceNoDmPongsAsync(long deviceId, bool noDmPongs)
        {
            var entity = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (entity == null)
            {
                return;
            }
            entity.NoDmPongs = noDmPongs;
            await db.SaveChangesAsync();
            memoryCache.Remove(GetDeviceCacheKey(deviceId));
        }

        public async Task SaveAssumeChanged(Device device)
        {
            var entry = db.Devices.Attach(device);
            entry.State = EntityState.Modified;
            await db.SaveChangesAsync();
            memoryCache.Set(GetDeviceCacheKey(device.DeviceId), device, DeviceCacheDuration);
        }


        public async Task<(SaveResult res, Device device)> SaveDeviceAsync(
            long deviceId,
            int networkId,
            string nodeName,
            int? hardwareModel,
            long? macAddress,
            byte[] publicKey,
            long meshPacketId,
            int? nodeInfoFromPublicChannelId,
            bool noMessages,
            DeviceRole? role,
            bool okToMqtt)
        {
            if (publicKey == null || publicKey.Length == 0 || publicKey.Length != MeshtasticService.PkiKeyLength)
            {
                throw new ArgumentException($"Public key must be {MeshtasticService.PkiKeyLength} bytes", nameof(publicKey));
            }

            var entity = await db.Devices.FirstOrDefaultAsync(p => p.DeviceId == deviceId);
            var now = DateTime.UtcNow;
            SaveResult res;
            if (entity == null)
            {
                entity = new Device
                {
                    DeviceId = deviceId,
                    NetworkId = networkId,
                    NodeName = nodeName,
                    PublicKey = publicKey,
                    HardwareModel = hardwareModel,
                    MacAddress = macAddress,
                    IsUnmessagable = noMessages,
                    Role = role,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    NodeInfoOnPublicChannelId = nodeInfoFromPublicChannelId,
                    LastUpdatePacketId = meshPacketId,
                    OkToMqtt = okToMqtt
                };
                db.Devices.Add(entity);
                res = SaveResult.Inserted;
            }
            else if (_options.SkipNodeUpdateIfHardwareNotMatch
                && ((entity.HardwareModel != null
                    && entity.HardwareModel != hardwareModel)
                || (entity.MacAddress != null
                    && entity.MacAddress != macAddress)))
            {
                return (SaveResult.SecurityErrorHardwareNotMatching, entity);
            }
            else if (!entity.HasRegistrations)
            {
                entity.NetworkId = networkId;
                entity.PublicKey = publicKey;
                entity.IsUnmessagable = noMessages;
                entity.NodeName = nodeName;
                entity.HardwareModel = hardwareModel;
                entity.MacAddress = macAddress;
                if (nodeInfoFromPublicChannelId != null)
                {
                    entity.NodeInfoOnPublicChannelId = nodeInfoFromPublicChannelId;
                }
                entity.UpdatedUtc = now;
                entity.Role = role;
                entity.LastUpdatePacketId = meshPacketId;
                entity.OkToMqtt = okToMqtt;
                res = SaveResult.Updated;
            }
            else if (entity.HasRegistrations
                    && entity.PublicKey != null
                    && entity.PublicKey.AsSpan().SequenceEqual(publicKey))
            {
                entity.NetworkId = networkId;
                entity.IsUnmessagable = noMessages;
                entity.NodeName = nodeName;
                entity.OkToMqtt = okToMqtt;
                entity.Role = role;
                if (nodeInfoFromPublicChannelId != null)
                {
                    entity.NodeInfoOnPublicChannelId = nodeInfoFromPublicChannelId;
                }
                entity.HardwareModel = hardwareModel;
                entity.MacAddress = macAddress;
                entity.UpdatedUtc = now;
                entity.LastUpdatePacketId = meshPacketId;
                res = SaveResult.Updated;
            }
            else
            {
                return (SaveResult.SecurityErrorKeyPinned, entity);
            }

            await db.SaveChangesAsync();
            memoryCache.Set(GetDeviceCacheKey(deviceId), entity, DeviceCacheDuration);
            return (res, entity);
        }

        public async Task<bool> HasDeviceAsync(long deviceId)
        {
            if (memoryCache.TryGetValue<Device>(GetDeviceCacheKey(deviceId), out var cachedDevice))
            {
                return true;
            }
            return await db.Devices.AnyAsync(p => p.DeviceId == deviceId);
        }

        public async Task<bool> DeleteDeviceAsync(long deviceId)
        {
            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device == null)
            {
                return false;
            }
            var regs = await db.DeviceRegistrations
                .Where(r => r.DeviceId == deviceId)
                .ToListAsync();
            db.DeviceRegistrations.RemoveRange(regs);

            var approvals = await db.TgChatApprovedDevices.Where(r => r.DeviceId == deviceId).ToListAsync();
            db.TgChatApprovedDevices.RemoveRange(approvals);

            db.Devices.Remove(device);
            await db.SaveChangesAsync();
            InvalidateDeviceCache(deviceId);
            InvalidateChatsByDeviceIdCache(deviceId);
            await botCache.EndChatSessionByDeviceId(deviceId, db, null);
            botCache.RemovePendingDeviceChatRequest_TgToMesh(deviceId);
            foreach (var reg in regs)
            {
                InvalidateDeviceKeysByChatIdCache(reg.ChatId);
            }
            return true;
        }

        private void InvalidateDeviceCache(long deviceId)
        {
            memoryCache.Remove(GetDeviceCacheKey(deviceId));
        }

        public async Task RemoveAllForTgChat(long chatId)
        {
            var deviceRegs = await GetDeviceKeysByChatIdCached(chatId);
            foreach (var reg in deviceRegs)
            {
                await RemoveDeviceFromChatAsync(chatId, reg.DeviceId);
            }
            var channelRegs = await GetChannelKeysByChatIdCached(chatId);
            foreach (var reg in channelRegs)
            {
                await RemoveChannelFromChat(chatId, (int)reg.Id);
            }

            var approvals = await db.TgChatApprovedDevices.Where(r => r.TgChatId == chatId).ToListAsync();
            db.TgChatApprovedDevices.RemoveRange(approvals);
            var channelApprovals = await db.TgChatApprovedChannels.Where(r => r.TgChatId == chatId).ToListAsync();
            db.TgChatApprovedChannels.RemoveRange(channelApprovals);
            var tgChat = await db.TgChats.FirstOrDefaultAsync(c => c.ChatId == chatId);
            if (tgChat != null)
            {
                db.TgChats.Remove(tgChat);
            }
            await db.SaveChangesAsync();
            await botCache.StopChatSession(chatId, db);
            memoryCache.Remove($"TgChatById#{chatId}");
            if (tgChat != null)
            {
                memoryCache.Remove($"TgChatByName#{tgChat.ChatKey}");
            }
        }


        // Remove all registrations for a device in a chat (any user can remove)
        public async Task<bool> RemoveDeviceFromChatAsync(long chatId, long deviceId)
        {
            var regs = await db.DeviceRegistrations
                .Where(r => r.DeviceId == deviceId)
                .ToListAsync();

            var approvals = await db.TgChatApprovedDevices
                .Where(r => r.DeviceId == deviceId)
                .ToListAsync();

            var toRemove = regs.Where(r => r.ChatId == chatId).ToList();
            var chatApprovals = approvals.Where(x => x.TgChatId == chatId).ToList();
            if (toRemove.Count == 0
                && chatApprovals.Count == 0)
            {
                return false;
            }
            db.DeviceRegistrations.RemoveRange(toRemove);
            db.TgChatApprovedDevices.RemoveRange(chatApprovals);

            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device != null)
            {
                device.HasRegistrations = regs.Count > toRemove.Count;
            }
            await db.SaveChangesAsync();
            InvalidateDeviceCache(deviceId);
            InvalidateDeviceKeysByChatIdCache(chatId);
            InvalidateChatsByDeviceIdCache(deviceId);
            await botCache.EndChatSessionByDeviceId(deviceId, db, chatId);
            return true;
        }

        public async Task<bool> RemoveDeviceFromAllChatsViaOneChatAsync(long chatId, long deviceId)
        {
            var regs = await db.DeviceRegistrations
                .Where(r => r.DeviceId == deviceId)
                .ToListAsync();

            var approvals = await db.TgChatApprovedDevices
                .Where(r => r.DeviceId == deviceId)
                .ToListAsync();

            if (!regs.Any(r => r.ChatId == chatId)
                && !approvals.Any(a => a.TgChatId == chatId))
            {
                return false;
            }

            db.DeviceRegistrations.RemoveRange(regs);

            db.TgChatApprovedDevices.RemoveRange(approvals);

            var device = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == deviceId);
            if (device != null)
            {
                device.HasRegistrations = false;
            }
            await db.SaveChangesAsync();
            InvalidateDeviceCache(deviceId);
            InvalidateDeviceKeysByChatIdCache(chatId);
            InvalidateChatsByDeviceIdCache(deviceId);
            await botCache.EndChatSessionByDeviceId(deviceId, db, null);
            botCache.RemovePendingDeviceChatRequest_TgToMesh(deviceId);
            return true;
        }

        public async Task<(bool removedFromCurrentChat, bool removedFromOtherChats)> RemoveChannelFromAllChatsViaOneChatAsync(long chatId,
            long telegramUserId, int channelId)
        {
            var allRegs = await db.ChannelRegistrations
                .Where(r => r.ChannelId == channelId)
                .ToListAsync();

            var userOrChatRegs = allRegs.Where(r => r.TelegramUserId == telegramUserId || r.ChatId == chatId).ToList();
            if (!userOrChatRegs.Any(r => r.ChatId == chatId))
            {
                return default;
            }

            db.ChannelRegistrations.RemoveRange(userOrChatRegs);

            var approvals = await db.TgChatApprovedChannels.Where(r => r.ChannelId == chatId).ToListAsync();
            var approvalToRemove = approvals.Where(x => x.TgChatId == chatId).ToList();
            db.TgChatApprovedChannels.RemoveRange(approvalToRemove);

            bool removeChannel = allRegs.Count == userOrChatRegs.Count;
            Channel channel = null;
            if (removeChannel)
            {
                channel = await db.Channels.FirstOrDefaultAsync(c => c.Id == channelId);
                db.Channels.Remove(channel);
            }
            await db.SaveChangesAsync();
            InvalidateChannelKeysByChatIdCache(chatId);
            InvalidateChatsByChannelIdCache(channelId);
            if (removeChannel)
            {
                InvalidateChannelCache(channelId);
                InvalidateChannelKeysByHashCache(channel.NetworkId, channel.XorHash);
            }
            foreach (var reg in userOrChatRegs)
            {
                await botCache.EndChatSessionByChannelId(channelId, reg.ChatId, db);
            }
            return (true, userOrChatRegs.Count > 1);
        }

        public async Task<bool> RemoveChannelFromChat(long chatId, int channelId)
        {
            var allRegs = await db.ChannelRegistrations
                .Where(r => r.ChannelId == channelId)
                .ToListAsync();

            var allApprovals = await db.TgChatApprovedChannels
                .Where(x => x.ChannelId == channelId)
                .ToListAsync();

            var chatRegs = allRegs.Where(r => r.ChatId == chatId).ToList();
            var chatApprovals = allApprovals.Where(x => x.TgChatId == chatId).ToList();

            if (!chatRegs.Any(r => r.ChatId == chatId)
                && !chatApprovals.Any(x => x.TgChatId == chatId))
            {
                return false;
            }

            db.ChannelRegistrations.RemoveRange(chatRegs);
            db.TgChatApprovedChannels.RemoveRange(chatApprovals);

            bool removeChannel = allRegs.Count == chatRegs.Count
                && allApprovals.Count == chatApprovals.Count;
            Channel channel = null;
            if (removeChannel)
            {
                channel = await db.Channels.FirstOrDefaultAsync(c => c.Id == channelId);
                db.Channels.Remove(channel);
            }
            await db.SaveChangesAsync();
            InvalidateChannelKeysByChatIdCache(chatId);
            InvalidateChatsByChannelIdCache(channelId);
            if (removeChannel)
            {
                InvalidateChannelCache(channelId);
                InvalidateChannelKeysByHashCache(channel.NetworkId, channel.XorHash);
            }
            await botCache.EndChatSessionByChannelId(channelId, chatId, db);
            return true;
        }

        public async Task<int> GetDeviceRegistrationsCountByNetwork(int networkId)
        {
            return await db.DeviceRegistrations
                .Join(db.Devices,
                    reg => reg.DeviceId,
                    dev => dev.DeviceId,
                    (reg, dev) => new { reg, dev })
                .Where(x => x.dev.NetworkId == networkId)
                .CountAsync();
        }

        public async Task<int> GetChannelRegistrationsCountByNetwork(int networkId)
        {
            return await db.ChannelRegistrations
                .Join(db.Channels,
                    reg => reg.ChannelId,
                    ch => ch.Id,
                    (reg, ch) => new { reg, ch })
                .Where(x => x.ch.NetworkId == networkId)
                .CountAsync();
        }

        public async Task<int> GetDevicesCountByNetwork(int networkId)
        {
            return await db.Devices.CountAsync(d => d.NetworkId == networkId);
        }

        public async Task<int> GetTelegramChatsCount()
        {
            return await db.TgChats.CountAsync();
        }

        public async Task<int> GetApprovedChannelsCount()
        {
            return await db.TgChatApprovedChannels.CountAsync();
        }

        public async Task<int> GetApprovedDevicesCount()
        {
            return await db.TgChatApprovedDevices.CountAsync();
        }

        public async Task<int> GetActiveChatSessionsCount()
        {
            return await db.ChatSessions.CountAsync();
        }


        public async Task<int> GetActiveDevicesCountByNetwork(int networkId, DateTime fromUtc)
        {
            return await db.Devices.CountAsync(d => d.NetworkId == networkId && d.UpdatedUtc >= fromUtc);
        }

        public async Task<int> GetActiveDevicesOnPublicChannelCountByNetwork(
           int networkId,
           DateTime fromUtc,
           int publicChannelId)
        {
            return await db.Devices.CountAsync(d => d.NetworkId == networkId
                && d.UpdatedUtc >= fromUtc && d.NodeInfoOnPublicChannelId == publicChannelId);
        }


        public async Task<int> GetActiveDevicesNotOnPublicChannelCountByNetwork(
            int networkId,
            DateTime fromUtc,
            int publicChannelId)
        {
            return await db.Devices.CountAsync(d => d.NetworkId == networkId
                && d.UpdatedUtc >= fromUtc && d.NodeInfoOnPublicChannelId != null && d.NodeInfoOnPublicChannelId != publicChannelId);
        }

        public async Task<Dictionary<int, int>> GetActiveDeviceCountByPublicChannel(
            int networkId,
            DateTime fromUtc)
        {
            return await (from d in db.Devices
                          where d.NetworkId == networkId
                             && d.UpdatedUtc >= fromUtc
                          group d.NodeInfoOnPublicChannelId by d.NodeInfoOnPublicChannelId ?? -1 into g
                          select new
                          {
                              PublicChannelId = g.Key,
                              DeviceCount = g.Count()
                          }).ToDictionaryAsync(x => x.PublicChannelId, x => x.DeviceCount);
        }

        public async Task<(int totalCount, string[] sampleNames)> GetDeviceCountForMassDirectMessage(
            int networkId,
            DateTime? activeAfterUtc,
            string nameRegexPattern,
            int sampleSize)
        {
            var devicesQuery = db.Devices.Where(d => d.NetworkId == networkId);

            if (activeAfterUtc.HasValue)
            {
                devicesQuery = devicesQuery.Where(d => d.UpdatedUtc >= activeAfterUtc.Value);
            }

            if (string.IsNullOrEmpty(nameRegexPattern))
            {
                int count = await devicesQuery.CountAsync();
                var sampleNames = await devicesQuery.Select(d => d.NodeName).Take(sampleSize).ToArrayAsync();
                return (count, sampleNames);
            }
            else
            {
                var names = await devicesQuery.Select(d => d.NodeName).ToListAsync();
                var regex = new Regex(nameRegexPattern, RegexOptions.IgnoreCase);
                int count = names.Count(n => regex.IsMatch(n));
                var sampleNames = names.Where(n => regex.IsMatch(n)).Take(sampleSize).ToArray();
                return (count, sampleNames);
            }
        }

        public async Task<List<DeviceKey>> GetDeviceKeysForMassDirectMessage(
            int networkId,
            DateTime? activeAfterUtc,
            string nameRegexPattern,
            int? maxRecords)
        {
            var devicesQuery = db.Devices.Where(d => d.NetworkId == networkId);

            if (activeAfterUtc.HasValue)
            {
                devicesQuery = devicesQuery.Where(d => d.UpdatedUtc >= activeAfterUtc.Value);
            }

            if (string.IsNullOrEmpty(nameRegexPattern))
            {
                if (maxRecords.HasValue)
                {
                    devicesQuery = devicesQuery.Take(maxRecords.Value);
                }

                return await devicesQuery.Select(d => new DeviceKey
                {
                    DeviceId = d.DeviceId,
                    NetworkId = d.NetworkId,
                    PublicKey = d.PublicKey
                }).ToListAsync();
            }

            var all = await devicesQuery.Select(d => new
            {
                d.NodeName,
                d.DeviceId,
                d.NetworkId,
                d.PublicKey
            }).ToListAsync();

            var regex = new Regex(nameRegexPattern, RegexOptions.IgnoreCase);

            var filtered = all.Where(n => regex.IsMatch(n.NodeName))
                .Select(n => new DeviceKey
                {
                    DeviceId = n.DeviceId,
                    NetworkId = n.NetworkId,
                    PublicKey = n.PublicKey
                });

            if (maxRecords.HasValue)
            {
                filtered = filtered.Take(maxRecords.Value);
            }

            return [.. filtered];
        }

        public async Task<List<DeviceNameForVote>> GetActiveDevicesNamesForVote(int networkId, DateTime fromUtc)
        {
            return await db.Devices.Where(d => d.NetworkId == networkId
                && d.UpdatedUtc >= fromUtc
                && d.OkToMqtt)
                .Select(x => new DeviceNameForVote
                {
                    DeviceId = x.DeviceId,
                    UpdatedUtc = x.UpdatedUtc,
                    NodeCreatedUtc = x.CreatedUtc,
                    LastNodeInfoPacketId = x.LastUpdatePacketId,
                    IsLocationPublic = x.IsLocationPublic,
                    Latitude = x.Latitude,
                    Longitude = x.Longitude,
                    NetworkId = x.NetworkId,
                    NodeName = x.NodeName
                }).ToListAsync();
        }

        public async Task<Network> AddNetwork(Network network)
        {
            db.Networks.Add(network);
            await db.SaveChangesAsync();
            memoryCache.Remove($"Networks");
            memoryCache.Remove($"NetworksLookup");
            return network;
        }

        public async ValueTask<List<Network>> GetNetworksCached()
        {
            if (memoryCache.TryGetValue<List<Network>>($"Networks", out var cached))
            {
                return cached;
            }

            var networks = await db.Networks
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Name)
                .ToListAsync();

            memoryCache.Set($"Networks", networks, TimeSpan.FromHours(12));
            return networks;
        }

        public async Task<bool> TryRemoveNetwork(int networkId)
        {
            var hasDevices = await db.Devices.AnyAsync(r => r.NetworkId == networkId);
            if (hasDevices)
            {
                return false;
            }

            var hasChannels = await db.Channels.AnyAsync(r => r.NetworkId == networkId);
            if (hasChannels)
            {
                return false;
            }

            var hasGatewayRegs = await db.GatewayRegistrations.AnyAsync(r => r.NetworkId == networkId);
            if (hasGatewayRegs)
            {
                return false;
            }


            var network = await db.Networks.FirstOrDefaultAsync(n => n.Id == networkId);
            if (network == null)
            {
                return true;
            }

            var publicChannels = await db.PublicChannels.Where(c => c.NetworkId == networkId).ToListAsync();
            db.PublicChannels.RemoveRange(publicChannels);
            db.Networks.Remove(network);
            await db.SaveChangesAsync();
            memoryCache.Remove($"Networks");
            memoryCache.Remove($"NetworksLookup");
            return true;
        }

        public async Task<Dictionary<int, Network>> GetNetworksLookupCached()
        {
            if (memoryCache.TryGetValue<Dictionary<int, Network>>($"NetworksLookup", out var cached))
            {
                return cached;
            }

            var networks = await db.Networks
                .ToDictionaryAsync(n => n.Id);

            memoryCache.Set($"NetworksLookup", networks, TimeSpan.FromHours(12));
            return networks;
        }

        public async Task<Network> GetNetwork(int networkId)
        {
            var networks = await GetNetworksLookupCached();
            return networks.GetValueOrDefault(networkId);
        }

        public void InvalidatePublicChannelsCache(int networkId, int? id)
        {
            memoryCache.Remove($"GetPublicChannelKeysLookupByHash#{networkId}");
            memoryCache.Remove($"PublicChannelsByNetwork#{networkId}");
            memoryCache.Remove("PrimaryPublicChannels");
            memoryCache.Remove("NodeInfoPublicChannels");
            if (id.HasValue)
            {
                InvalidatePublicChannelCache(id.Value);
            }
        }

        public void InvalidatePublicChannelCache(int publicChannelId)
        {
            memoryCache.Remove($"PublicChannelById#{publicChannelId}");
        }

        public async Task<PublicChannel> AddPublicChannelAsync(int networkId, string name, byte[] key, bool isPrimary, bool sendNodeInfoOnSecondary = false)
        {
            var xorHash = MeshtasticService.GenerateChannelHash(name, key);
            var now = DateTime.UtcNow;
            var entity = new PublicChannel
            {
                NetworkId = networkId,
                Name = name,
                Key = key,
                XorHash = xorHash,
                IsPrimary = isPrimary,
                SendNodeInfoOnSecondary = sendNodeInfoOnSecondary,
                CreatedUtc = now
            };
            db.PublicChannels.Add(entity);
            await db.SaveChangesAsync();
            InvalidatePublicChannelsCache(networkId, null);
            return entity;
        }

        public async Task<(bool success, PublicChannel updated)> TryUpdatePublicChannelAsync(
            int id,
            bool isPrimary,
            bool sendNodeInfoOnSecondary,
            string pongText)
        {
            var entity = await db.PublicChannels.FirstOrDefaultAsync(c => c.Id == id);
            if (entity == null)
            {
                return default;
            }

            if (entity.IsPrimary && !isPrimary)
            {
                return default;
            }

            if (!entity.IsPrimary && isPrimary)
            {
                var currentPrimary = await db.PublicChannels
                    .FirstOrDefaultAsync(c => c.NetworkId == entity.NetworkId && c.IsPrimary);
                if (currentPrimary != null)
                {
                    currentPrimary.IsPrimary = false;
                }
            }

            entity.IsPrimary = isPrimary;
            entity.SendNodeInfoOnSecondary = sendNodeInfoOnSecondary && !isPrimary;
            if (pongText != null)
            {
                entity.SpecialPongText = pongText == "" ? null : pongText;
            }
            await db.SaveChangesAsync();
            InvalidatePublicChannelsCache(entity.NetworkId, id);
            return (true, entity);
        }

        public async Task<(bool found, int networkId)> RemovePublicChannelAsync(int id)
        {
            var entity = await db.PublicChannels.FirstOrDefaultAsync(c => c.Id == id);
            if (entity == null) return (false, 0);
            var networkId = entity.NetworkId;
            db.PublicChannels.Remove(entity);
            await db.SaveChangesAsync();
            InvalidatePublicChannelsCache(networkId, id);
            return (true, networkId);
        }

        public async Task<List<PublicChannel>> GetPublicChannelsByNetworkAsync(int networkId)
        {
            return await memoryCache.GetOrCreateAsync($"PublicChannelsByNetwork#{networkId}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
                return await db.PublicChannels
                    .Where(c => c.NetworkId == networkId)
                    .OrderBy(c => c.IsPrimary ? 0 : 1)
                    .ThenBy(c => c.Name)
                    .AsNoTracking()
                    .ToListAsync();
            });
        }



        public async Task<List<PublicChannel>> GetAllPublicChannelsAsync()
        {
            return await db.PublicChannels
                .OrderBy(c => c.IsPrimary ? 0 : 1)
                .ThenBy(c => c.Name)
                .AsNoTracking()
                .ToListAsync();
        }


        public async Task<PublicChannel> GetPublicChannelByIdCachedAsync(int id)
        {
            if (memoryCache.TryGetValue<PublicChannel>($"PublicChannelById#{id}", out var cached))
            {
                return cached;
            }
            var entity = await db.PublicChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
            if (entity != null)
            {
                memoryCache.Set($"PublicChannelById#{id}", entity, TimeSpan.FromMinutes(10));
            }
            return entity;
        }

        public string DeriveMqttPasswordForDevice(long deviceId)
        {
            var username = MeshtasticService.GetMeshtasticNodeHexId(deviceId);
            var secret = _options.DefaultMqttPasswordDeriveSecret;
            if (_options.MqttUserPasswordDeriveSecrets != null
                && _options.MqttUserPasswordDeriveSecrets.TryGetValue(username, out var sec))
            {
                secret = sec;
            }

            return MqttPasswordDerive.DerivePassword(username, secret);
        }

        public async Task<bool> IsPublicChannel(int networkId, string channelName, byte[] key)
        {
            var networkChannels = await GetPublicChannelsByNetworkAsync(networkId);
            return networkChannels.Any(c => c.Name == channelName && c.Key.SequenceEqual(key));
        }

        // ── TgChat / Chat feature ───────────────────────────────────────────────

        public async Task<TgChat> GetTgChatByChatIdAsync(long chatId)
        {
            if (memoryCache.TryGetValue<TgChat>($"TgChatById#{chatId}", out var cached))
            {
                return cached;
            }
            var entity = await db.TgChats.FirstOrDefaultAsync(c => c.ChatId == chatId);
            if (entity != null)
            {
                memoryCache.Set($"TgChatById#{chatId}", entity, TimeSpan.FromMinutes(10));
            }
            return entity;
        }

        public async Task<TgChat> GetTgChatByNameAsync(string chatName)
        {
            var normalizedKey = chatName?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(normalizedKey)) return null;

            if (memoryCache.TryGetValue<TgChat>($"TgChatByName#{normalizedKey}", out var cached))
            {
                return cached;
            }

            var entity = await db.TgChats
                .FirstOrDefaultAsync(c => c.ChatKey == normalizedKey);

            if (entity != null)
            {
                memoryCache.Set($"TgChatByName#{normalizedKey}", entity, TimeSpan.FromMinutes(10));
            }
            return entity;
        }

        public async Task<IRecipient> GetRecipientForChatSession(DeviceOrChannelId deviceOrChannelId)
        {
            if (deviceOrChannelId.DeviceId != null)
            {
                return await GetDeviceAsync(deviceOrChannelId.DeviceId.Value);
            }
            else if (deviceOrChannelId.ChannelId != null)
            {
                return await GetChannelAsync(deviceOrChannelId.ChannelId.Value);
            }
            else if (deviceOrChannelId.PublicChannelId != null)
            {
                return await GetPublicChannelByIdCachedAsync(deviceOrChannelId.PublicChannelId.Value);
            }
            else
            {
                throw new InvalidOperationException("Invalid DeviceOrChannelId with no DeviceId and no ChannelId");
            }
        }

        public async Task<VirtualGatewayDevice> GetGatewayVirtualDevice(long gatewayId)
        {
            if (memoryCache.TryGetValue<VirtualGatewayDevice>(GetGatewayVirtualDeviceCacheKey(gatewayId), out var cached))
            {
                return cached;
            }

            var registration = await db.GatewayRegistrations.AsNoTracking()
                .FirstOrDefaultAsync(g => g.DeviceId == gatewayId);

            if (registration == null)
            {
                return null;
            }

            var device = await GetDeviceAsync(gatewayId);

            var virtualDevice = new VirtualGatewayDevice
            {
                Id = registration.VirtualNodeId,
                Name = String.Concat(device?.NodeName ?? $"Gateway-{gatewayId}"),
                ShortName = String.Concat("T", (registration.VirtualNodeId % 1000).ToString("D3")),
                GatewayId = gatewayId,
                PrivateKey = registration.VirtualNodePrivateKey,
                PublicKey = registration.VirtualNodePublicKey
            };

            memoryCache.Set(GetGatewayVirtualDeviceCacheKey(gatewayId), virtualDevice, TimeSpan.FromMinutes(10));

            return virtualDevice;
        }

        public async Task<IRecipient> GetRecipientForChatRequest(DeviceOrChannelRequestCode request)
        {
            if (request.DeviceId != null)
            {
                return await GetDeviceAsync(request.DeviceId.Value);
            }
            else if (request.ChannelId != null)
            {
                return await GetChannelAsync(request.ChannelId.Value);
            }
            else
            {
                throw new InvalidOperationException("Invalid DeviceOrChannelRequestCode with no DeviceId and no ChannelId");
            }
        }

        public async ValueTask<string> GetRecipientName(IRecipient recipient)
        {
            if (recipient == null) return "Unknown";

            if (recipient.RecipientDeviceId.HasValue && recipient is DeviceName dn)
            {
                return $"{dn.NodeName} ({MeshtasticService.GetMeshtasticNodeHexId(dn.DeviceId)})";
            }
            else if (recipient.RecipientDeviceId.HasValue)
            {
                var device = recipient as Device ?? await GetDeviceAsync(recipient.RecipientDeviceId.Value);
                return device != null ? $"{device.NodeName} ({MeshtasticService.GetMeshtasticNodeHexId(device.DeviceId)})" : MeshtasticService.GetMeshtasticNodeHexId(recipient.RecipientDeviceId.Value);
            }
            else if (recipient.RecipientPrivateChannelId.HasValue && recipient is ChannelName cn)
            {
                return $"{cn.Name} (ID: {cn.Id})";
            }
            else if (recipient.RecipientPrivateChannelId.HasValue)
            {
                var channel = recipient as Channel ?? await GetChannelAsync(recipient.RecipientPrivateChannelId.Value);
                return channel != null ? $"{channel.Name} (ID: {channel.Id})" : $"Channel ID {recipient.RecipientPrivateChannelId.Value}";
            }
            else if (recipient.RecipientPublicChannelId.HasValue)
            {
                var publicChannel = await GetPublicChannelByIdCachedAsync(recipient.RecipientPublicChannelId.Value);
                return publicChannel != null ? $"Public channel {publicChannel.Name} (ID: {publicChannel.Id})" : $"Public Channel ID {recipient.RecipientPublicChannelId.Value}";
            }
            else
            {
                return "Unknown";
            }
        }

        public async Task<TgChat> RegisterTgChatAsync(long chatId, string chatName, bool isPrivate)
        {
            var normalizedName = NormalizeChatName(chatName, isPrivate);
            var normalizedKey = NormalizeChatKey(chatName, isPrivate);

            var byKeyEntity = await db.TgChats.FirstOrDefaultAsync(c => c.ChatKey == normalizedKey);
            if (byKeyEntity != null && byKeyEntity.ChatId != chatId)
            {
                throw new Exception($"Chat key {normalizedKey} is already taken by another chat");
            }

            var byChatEntity = await db.TgChats.FirstOrDefaultAsync(c => c.ChatId == chatId);
            var now = DateTime.UtcNow;
            string oldKey = null;
            if (byChatEntity == null)
            {
                byChatEntity = new TgChat
                {
                    ChatId = chatId,
                    ChatName = normalizedName,
                    ChatKey = normalizedKey,
                    IsPrivate = isPrivate,
                    IsActive = true,
                    CreatedUtc = now
                };
                db.TgChats.Add(byChatEntity);
            }
            else
            {
                oldKey = byChatEntity.ChatKey;
                byChatEntity.ChatName = normalizedName;
                byChatEntity.ChatKey = normalizedKey;
                byChatEntity.IsPrivate = isPrivate;
                byChatEntity.IsActive = true;
            }
            await db.SaveChangesAsync();
            if (oldKey != null && oldKey != normalizedKey)
            {
                memoryCache.Remove($"TgChatByName#{oldKey}");
            }
            memoryCache.Set($"TgChatByName#{normalizedKey}", byChatEntity, TimeSpan.FromMinutes(10));
            memoryCache.Set($"TgChatById#{chatId}", byChatEntity, TimeSpan.FromMinutes(10));
            return byChatEntity;
        }

        public async Task<bool> DisableTgChatAsync(long chatId)
        {
            var entity = await db.TgChats.FirstOrDefaultAsync(c => c.ChatId == chatId);
            if (entity == null) return false;
            entity.IsActive = false;
            await db.SaveChangesAsync();
            if (entity.ChatKey != null)
                memoryCache.Remove($"TgChatByName#{entity.ChatKey}");
            memoryCache.Remove($"TgChatById#{chatId}");
            return true;
        }

        public Task<bool> IsApprovedForChatAsync(long tgChatId, IRecipient recipient)
        {
            if (recipient == null) return Task.FromResult(false);

            if (recipient.RecipientDeviceId.HasValue)
                return IsDeviceApprovedForChatAsync(tgChatId, recipient.RecipientDeviceId.Value);

            if (recipient.RecipientPrivateChannelId.HasValue)
                return IsChannelApprovedForChatAsync(tgChatId, recipient.RecipientPrivateChannelId.Value);

            return Task.FromResult(false);
        }

        public async Task<bool> IsDeviceApprovedForChatAsync(long tgChatId, long deviceId)
        {
            return await db.TgChatApprovedDevices.AnyAsync(a => a.TgChatId == tgChatId && a.DeviceId == deviceId)
                || await db.DeviceRegistrations.AnyAsync(r => r.ChatId == tgChatId && r.DeviceId == deviceId);
        }

        public async Task<bool> IsChannelApprovedForChatAsync(long tgChatId, int channelId)
        {
            return await db.TgChatApprovedChannels.AnyAsync(a => a.TgChatId == tgChatId && a.ChannelId == channelId)
                || await db.ChannelRegistrations.AnyAsync(r => r.ChatId == tgChatId && r.ChannelId == channelId);
        }

        public async Task ApproveDeviceForChatAsync(long tgChatId, long deviceId)
        {
            var exists = await db.TgChatApprovedDevices
                .AnyAsync(a => a.TgChatId == tgChatId && a.DeviceId == deviceId)
                || await db.DeviceRegistrations
                .AnyAsync(r => r.ChatId == tgChatId && r.DeviceId == deviceId);

            if (!exists)
            {
                db.TgChatApprovedDevices.Add(new TgChatApprovedDevice
                {
                    TgChatId = tgChatId,
                    DeviceId = deviceId,
                    CreatedUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
        }

        public async Task ApproveChannelForChatAsync(long tgChatId, int channelId)
        {
            var exists = await db.TgChatApprovedChannels
                .AnyAsync(a => a.TgChatId == tgChatId && a.ChannelId == channelId)
                || await db.ChannelRegistrations
                .AnyAsync(r => r.ChatId == tgChatId && r.ChannelId == channelId);
            if (!exists)
            {
                db.TgChatApprovedChannels.Add(new TgChatApprovedChannel
                {
                    TgChatId = tgChatId,
                    ChannelId = channelId,
                    CreatedUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
        }

        public async Task<List<Device>> GetAllDevicesAsync()
        {
            return await db.Devices.ToListAsync();
        }

        public static string NormalizeChatName(string chatName, bool isPrivate)
        {
            var trimmed = chatName?.Trim();
            if (string.IsNullOrEmpty(trimmed)) return null;
            return isPrivate ? $"@{trimmed.TrimStart('@')}" : trimmed;
        }

        public static string NormalizeChatKey(string chatName, bool isPrivate)
        {
            return NormalizeChatName(chatName, isPrivate)?.ToLowerInvariant();
        }

        // ── end TgChat ──────────────────────────────────────────────────────────

        internal async Task UpdateNetworkAsync(int networkId, string newName, string newShortName, bool? newAnalytics, string newUrl, bool? newDisablePongs, string newCommunityUrl, string newWelcomeUrl, bool? newDisableWelcomeMessage)
        {
            var entity = await db.Networks.FirstOrDefaultAsync(n => n.Id == networkId);
            if (entity != null)
            {
                if (newName != null)
                {
                    entity.Name = newName;
                }
                if (newShortName != null)
                {
                    entity.ShortName = newShortName;
                }
                if (newAnalytics.HasValue)
                {
                    entity.SaveAnalytics = newAnalytics.Value;
                }
                if (newUrl != null)
                {
                    entity.Url = newUrl == "-" ? null : newUrl;
                }
                if (newDisablePongs.HasValue)
                {
                    entity.DisablePongs = newDisablePongs.Value;
                }
                if (newCommunityUrl != null)
                {
                    entity.CommunityUrl = newCommunityUrl == "-" ? null : newCommunityUrl;
                }
                if (newWelcomeUrl != null)
                {
                    entity.WelcomeUrl = newWelcomeUrl == "-" ? null : newWelcomeUrl;
                }
                if (newDisableWelcomeMessage.HasValue)
                {
                    entity.DisableWelcomeMessage = newDisableWelcomeMessage.Value;
                }
                await db.SaveChangesAsync();
                memoryCache.Remove($"Networks");
                memoryCache.Remove($"NetworksLookup");
            }
        }

        // ── Scheduled Messages ──────────────────────────────────────────────────

        public async Task<List<ScheduledMessage>> ApplyScheduledMessageStatusUpdatesAsync(DateTime now)
        {
            var changed = await db.ScheduledMessages
                .Where(m => (m.EnableAt != null && m.EnableAt <= now && !m.Enabled)
                         || (m.DisableAt != null && m.DisableAt <= now && m.Enabled))
                .ToListAsync();

            foreach (var msg in changed)
            {
                if (msg.EnableAt.HasValue && msg.EnableAt <= now && !msg.Enabled)
                {
                    msg.Enabled = true;
                    msg.EnableAt = null;
                }
                if (msg.DisableAt.HasValue && msg.DisableAt <= now && msg.Enabled)
                {
                    msg.Enabled = false;
                    msg.DisableAt = null;
                }
            }

            if (changed.Count > 0)
                await db.SaveChangesAsync();

            return changed;
        }

        public async Task<ScheduledMessage> GetScheduledMessageByIdAsync(int id)
            => await db.ScheduledMessages.FindAsync(id);

        public async Task<bool> ChangeScheduledMessageChannelAsync(int messageId, int publicChannelId)
        {
            var msg = await db.ScheduledMessages.FindAsync(messageId);
            if (msg == null) return false;
            msg.PublicChannelId = publicChannelId;
            await db.SaveChangesAsync();
            return true;
        }

        /// <summary>
        /// Updates one or more fields of a scheduled message. Pass null to skip updating that field.
        /// </summary>
        public async Task<bool> UpdateScheduledMessageAsync(int messageId, string text, int? intervalMinutes, int? publicChannelId)
        {
            var msg = await db.ScheduledMessages.FindAsync(messageId);
            if (msg == null) return false;
            if (text != null) msg.Text = text;
            if (intervalMinutes.HasValue) msg.IntervalMinutes = intervalMinutes.Value;
            if (publicChannelId.HasValue) msg.PublicChannelId = publicChannelId.Value;
            await db.SaveChangesAsync();
            return true;
        }

        public async Task<bool> UpdateScheduledMessageVariantAsync(int variantId, string text)
        {
            var variant = await db.ScheduledMessageVariants.FindAsync(variantId);
            if (variant == null) return false;
            variant.Text = text;
            await db.SaveChangesAsync();
            return true;
        }

        public async Task<ScheduledMessage> AddScheduledMessageAsync(int publicChannelId, int intervalMinutes, string text, DateTime? enableAtUtc = null, DateTime? disableAtUtc = null)
        {
            var msg = new ScheduledMessage
            {
                PublicChannelId = publicChannelId,
                IntervalMinutes = intervalMinutes,
                Text = text,
                Enabled = enableAtUtc == null,   // disabled if EnableAt is set, will be activated by scheduler
                LastSentUtc = null,
                EnableAt = enableAtUtc,
                DisableAt = disableAtUtc
            };
            db.ScheduledMessages.Add(msg);
            await db.SaveChangesAsync();
            return msg;
        }

        public async Task<bool> DeleteScheduledMessageAsync(int messageId)
        {
            var msg = await db.ScheduledMessages.FindAsync(messageId);
            if (msg == null) return false;
            db.ScheduledMessages.Remove(msg);
            await db.SaveChangesAsync();
            return true;
        }

        public async Task<bool?> ToggleScheduledMessageAsync(int messageId)
        {
            var msg = await db.ScheduledMessages.FindAsync(messageId);
            if (msg == null) return null;
            msg.Enabled = !msg.Enabled;
            await db.SaveChangesAsync();
            return msg.Enabled;
        }

        public async Task<List<ScheduledMessaageForList>> ListScheduledMessagesAsync()
        {
            var res = await (from m in db.ScheduledMessages
                             join c in db.PublicChannels on m.PublicChannelId equals c.Id into lj1
                             from c in lj1.DefaultIfEmpty()
                             select new ScheduledMessaageForList
                             {
                                 Id = m.Id,
                                 Enabled = m.Enabled,
                                 Text = m.Text,
                                 IntervalMinutes = m.IntervalMinutes,
                                 LastSentUtc = m.LastSentUtc,
                                 EnableAt = m.EnableAt,
                                 DisableAt = m.DisableAt,
                                 LastSentVariantIndex = m.LastSentVariantIndex,
                                 PublicChannelId = m.PublicChannelId,
                                 Channel = c
                             }).ToListAsync();

            var networks = await GetNetworksLookupCached();
            foreach (var msg in res.Where(x => x.Channel != null))
            {
                msg.Network = networks.GetValueOrDefault(msg.Channel.NetworkId);
            }

            var allVariants = await db.ScheduledMessageVariants
                .OrderBy(v => v.Id)
                .ToListAsync();
            var variantsByMsg = allVariants.GroupBy(v => v.ScheduledMessageId)
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (var msg in res)
            {
                if (variantsByMsg.TryGetValue(msg.Id, out var variants))
                    msg.Variants = variants;
            }

            return res;
        }

        public async Task<List<(ScheduledMessage Message, PublicChannel Channel, List<ScheduledMessageVariant> Variants)>> GetDueScheduledMessagesAsync(DateTime now)
        {
            var due = await (from m in db.ScheduledMessages
                             join c in db.PublicChannels on m.PublicChannelId equals c.Id
                             where
                                m.Enabled
                                && (m.LastSentUtc == null
                                    || now >= m.LastSentUtc.Value.AddMinutes(m.IntervalMinutes))
                             select new
                             {
                                 Message = m,
                                 Channel = c
                             }).ToListAsync();

            if (due.Count == 0)
                return [];

            var msgIds = due.Select(d => d.Message.Id).ToList();
            var variants = await db.ScheduledMessageVariants
                .Where(v => msgIds.Contains(v.ScheduledMessageId))
                .OrderBy(v => v.Id)
                .ToListAsync();
            var variantsByMsg = variants.GroupBy(v => v.ScheduledMessageId)
                .ToDictionary(g => g.Key, g => g.ToList());

            return [.. due.Select(d => (d.Message, d.Channel, variantsByMsg.GetValueOrDefault(d.Message.Id) ?? []))];
        }

        public async Task UpdateScheduledMessageLastSentAsync(List<ScheduledMessage> messages, DateTime sentUtc)
        {
            foreach (var msg in messages)
            {
                msg.LastSentUtc = sentUtc;
            }
            await db.SaveChangesAsync();
        }

        /// <summary>
        /// Determines the text to send for a scheduled message and advances LastSentVariantIndex.
        /// Index 0 = default text from ScheduledMessage.Text; 1..N = variants ordered by Id.
        /// After the last variant, wraps back to 0.
        /// Call this before sending; persist changes via SaveChanges (handled inside).
        /// </summary>
        public async Task<string> AdvanceScheduledMessageVariantAsync(ScheduledMessage msg, List<ScheduledMessageVariant> variants)
        {
            if (variants.Count == 0)
                return msg.Text;

            // total slots: 0 (default) + variants.Count
            var totalSlots = variants.Count + 1;
            var nextIndex = (msg.LastSentVariantIndex + 1) % totalSlots;
            msg.LastSentVariantIndex = nextIndex;
            await db.SaveChangesAsync();

            return nextIndex == 0 ? msg.Text : variants[nextIndex - 1].Text;
        }

        public async Task<ScheduledMessageVariant> AddScheduledMessageVariantAsync(int scheduledMessageId, string text)
        {
            var variant = new ScheduledMessageVariant
            {
                ScheduledMessageId = scheduledMessageId,
                Text = text
            };
            db.ScheduledMessageVariants.Add(variant);
            await db.SaveChangesAsync();
            return variant;
        }

        public async Task<bool> DeleteScheduledMessageVariantAsync(int variantId)
        {
            var variant = await db.ScheduledMessageVariants.FindAsync(variantId);
            if (variant == null) return false;
            db.ScheduledMessageVariants.Remove(variant);
            await db.SaveChangesAsync();
            return true;
        }

        // ── end Scheduled Messages ──────────────────────────────────────────────
    }
}
