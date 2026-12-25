#nullable enable
using System.Collections.Generic;

namespace Mezon.Net.Models
{
    public readonly struct ChannelMessageAckResponse
    {
        private readonly global::Mezon.Net.Internal.Realtime.ChannelMessageAck? _proto;
        private readonly IReadOnlyList<ChannelMessageAckResponse>? _parts;

        internal ChannelMessageAckResponse(
            global::Mezon.Net.Internal.Realtime.ChannelMessageAck proto,
            IReadOnlyList<ChannelMessageAckResponse>? parts = null)
        {
            _proto = proto;
            _parts = parts;
        }

        internal global::Mezon.Net.Internal.Realtime.ChannelMessageAck Proto => _proto!;

        /// <summary>
        /// Every message of a long text that was sent in parts, in order. Holds only this message when it was sent whole.
        /// </summary>
        public IReadOnlyList<ChannelMessageAckResponse> Parts => _parts ?? new[] { this };

        public long ChannelId => _proto?.ChannelId ?? default;
        public long MessageId => _proto?.MessageId ?? default;
        public int Code => _proto?.Code ?? default;
        public string Username => _proto?.Username ?? "";
        public uint CreateTimeSeconds => _proto?.CreateTimeSeconds ?? default;
        public uint UpdateTimeSeconds => _proto?.UpdateTimeSeconds ?? default;
        public bool Persistent => _proto?.Persistent ?? default;
        public string ClanLogo => _proto?.ClanLogo ?? "";
        public string CategoryName => _proto?.CategoryName ?? "";
    }
}
