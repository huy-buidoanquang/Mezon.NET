#nullable enable
using System;

namespace Mezon.Net.Models
{
    public readonly struct UserClanRemovedResponse
    {
        private readonly global::Mezon.Net.Internal.Realtime.UserClanRemoved? _proto;

        internal UserClanRemovedResponse(global::Mezon.Net.Internal.Realtime.UserClanRemoved proto) => _proto = proto;

        internal global::Mezon.Net.Internal.Realtime.UserClanRemoved? Proto => _proto;

        public long ClanId => _proto?.ClanId ?? 0;

        public ProtoListView<long> UserIds => _proto is null
            ? new ProtoListView<long>(Array.Empty<long>())
            : ProtoListView<long>.FromRepeated(_proto.UserIds);
    }

    public readonly struct UserClanRemovedEventData
    {
        private readonly UserClanRemovedResponse _data;

        internal UserClanRemovedEventData(UserClanRemovedResponse data) => _data = data;

        internal UserClanRemovedResponse Data => _data;

        public long ClanId => _data.ClanId;

        public ProtoListView<long> UserIds => _data.UserIds;

        public static implicit operator UserClanRemovedResponse(UserClanRemovedEventData e) => e._data;

        public static implicit operator UserClanRemovedEventData(UserClanRemovedResponse d) => new UserClanRemovedEventData(d);
    }
}
