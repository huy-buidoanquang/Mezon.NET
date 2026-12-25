using System.Collections.Generic;
using System.Threading.Tasks;
using Mezon.Net.Client;
using Mezon.Net.Client.Messaging;
using Mezon.Net.Core;
using Mezon.Net.Core.Entities;
using Mezon.Net.Models;

namespace Mezon.Net.Sdk.Entities
{
    public sealed class User : IUser
    {
        private readonly MezonClient _client;
        private long _dmChannelId;

        internal User(MezonClient client, long id, string? username = null, string? displayName = null, string? clanNick = null, long dmChannelId = 0)
        {
            _client = client;
            Id = id;
            Username = username;
            DisplayName = displayName;
            ClanNick = clanNick;
            _dmChannelId = dmChannelId;
        }

        public long Id { get; }
        public string? Username { get; internal set; }
        public string? DisplayName { get; internal set; }
        public string? ClanNick { get; internal set; }
        public long? DmChannelId => _dmChannelId == 0 ? (long?)null : _dmChannelId;

        internal void SetDmChannelId(long channelId) => _dmChannelId = channelId;

        public async Task<ChannelMessageAckResponse> SendDMAsync(
            MessageContent content,
            int code = 0,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
        {
            if (_dmChannelId == 0)
            {
                var dm = await _client.DmChannels.CreateDmChannelAsync(_client.Engine, Id, options).ConfigureAwait(false);
                if (dm == null)
                {
                    throw new MezonEntityNotFoundException(nameof(User), Id, $"Unable to create DM channel for user {Id}.");
                }

                _dmChannelId = dm.ChannelId;
            }

            var mode = (int)ChannelStreamMode.Dm;
            var parameters = new SendChannelMessageParams(
                0,
                _dmChannelId,
                content.ToJson(),
                isPublic: false,
                mode: mode,
                code: code,
                mentions: mentions,
                attachments: attachments,
                references: references);
            return await _client.SendQueue.EnqueueAsync(_dmChannelId, () =>
                MessageSendHelper.SendAsync(_client.Engine, parameters, options)).ConfigureAwait(false);
        }

        public Task<ChannelMessageAckResponse> SendDMAsync(
            string content,
            int code = 0,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
            => SendDMAsync(MessageContent.Parse(content), code, mentions, attachments, references, options);

        public Task<ChannelMessageAckResponse> SendDMTextAsync(
            string text,
            int code = 0,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
            => SendDMAsync(MessageContent.CreateText(text), code, mentions, attachments, references, options);
    }
}
