using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TBot.Models.ChatSession
{
    public class DeviceOrChannelId
    {
        public long? DeviceId { get; set; }
        public int? ChannelId { get; set; }
        public int? PublicChannelId { get; set; }

        public long? ImpersonateGatewayId { get; set; }
        public long? ForceGatewayId { get; set; }
        public long? ForceAllGatewaysFromChatId { get; set; }
        public DateTime LastRefreshed { get; set; }
    }
}
