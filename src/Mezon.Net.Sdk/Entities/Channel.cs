using System.Collections.Generic;
using System.Threading.Tasks;
using Mezon.Net.Client.Messaging;
using Mezon.Net.Core;
using Mezon.Net.Core.Entities;
using Mezon.Net.Models;
using Mezon.Net.Sdk.Caching;
using Mezon.Net.Client;

namespace Mezon.Net.Sdk.Entities
{
    public sealed class Channel : IChannel
    {
        private global::Mezon.Net.Internal.Api.ChannelDescription _desc;
        private readonly MezonClient _client;

        internal Channel(MezonClient client, global::Mezon.Net.Internal.Api.ChannelDescription desc, Clan clan)
        {
            _client = client;
            _desc = desc;
            Clan = clan;
            var messageCapacity = _client.Options.EffectiveMessageCacheCapacity;
            Messages = new EntityCache<Message>(messageCapacity > 0 ? messageCapacity : 1);
        }

        public long Id => _desc.ChannelId;
        public long ClanId => System.Math.Max(0, _desc.ClanId);
        public long ParentId => _desc.ParentId;
        public long CategoryId => _desc.CategoryId;
        public string? CategoryName => string.IsNullOrEmpty(_desc.CategoryName) ? null : _desc.CategoryName;
        public long CreatorId => _desc.CreatorId;
        public long AppId => _desc.AppId;
        public int Type => _desc.Type;
        public bool IsPrivate => _desc.ChannelPrivate != 0;
        public string? Name => _desc.ChannelLabel;
        /// <summary>LiveKit / meet room name for voice channels (used by STN playMedia).</summary>
        public string MeetingCode => _desc.MeetingCode;
        public Clan Clan { get; }
        public EntityCache<Message> Messages { get; }

        internal global::Mezon.Net.Internal.Api.ChannelDescription Proto => _desc;

        internal void UpdateFrom(global::Mezon.Net.Internal.Api.ChannelDescription desc) => _desc = desc;

        public bool IsPublic => !IsPrivate;

        /// <summary>
        /// Explicit channel presence join. Not required for public clan channels after <c>JoinClanChat</c>
        /// (server maps public sends onto the clan stream). Useful for DM/group/private/thread edge cases.
        /// </summary>
        public Task JoinAsync() => _client.Engine.JoinChannelChatRtAsync(new ChannelJoinParams(ClanId, Id, Type, IsPublic));

        public Task LeaveAsync() => _client.Engine.LeaveChannelChatRtAsync(new ChannelLeaveParams(ClanId, Id, Type, IsPublic));

        public Task<ChannelMessageAckResponse> SendAsync(
            MessageContent content,
            long? topicId = null,
            int code = 0,
            bool mentionEveryone = false,
            bool anonymousMessage = false,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
        {
            var mode = ChannelModeConverter.ToStreamMode(Type);
            var parameters = new SendChannelMessageParams(
                ClanId,
                Id,
                content.ToJson(),
                topicId,
                IsPublic,
                mode,
                code,
                mentionEveryone,
                anonymousMessage,
                mentions,
                attachments,
                references);
            return _client.SendQueue.EnqueueAsync(Id, () =>
                MessageSendHelper.SendAsync(_client.Engine, parameters, options));
        }

        public Task<ChannelMessageAckResponse> SendAsync(
            string content,
            long? topicId = null,
            int code = 0,
            bool mentionEveryone = false,
            bool anonymousMessage = false,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
            => SendAsync(MessageContent.Parse(content), topicId, code, mentionEveryone, anonymousMessage, mentions, attachments, references, options);

        public Task<ChannelMessageAckResponse> SendTextAsync(
            string text,
            long? topicId = null,
            int code = 0,
            bool mentionEveryone = false,
            bool anonymousMessage = false,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
            => SendAsync(MessageContent.CreateText(text), topicId, code, mentionEveryone, anonymousMessage, mentions, attachments, references, options);

        public Task<ChannelMessageAckResponse> SendEphemeralAsync(
            MessageContent content,
            long receiverId,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null,
            long? messageId = null)
        {
            if (messageId.HasValue && messageId.Value <= 0)
            {
                throw new System.ArgumentOutOfRangeException(nameof(messageId));
            }

            var mode = ChannelModeConverter.ToStreamMode(Type);
            var parameters = new SendChannelMessageParams(
                ClanId,
                Id,
                content.ToJson(),
                isPublic: IsPublic,
                mode: mode,
                code: EphemeralMessageCodes.Send,
                mentions: mentions,
                attachments: attachments,
                references: references,
                id: messageId);
            var body = new SendEphemeralMessageParams(new[] { receiverId }, parameters);
            return _client.SendQueue.EnqueueAsync(Id, async () =>
            {
                return await MessageSendHelper.SendEphemeralAsync(_client.Engine, body, options).ConfigureAwait(false);
            });
        }

        public Task<ChannelMessageAckResponse> UpdateEphemeralAsync(
            MessageContent content,
            long receiverId,
            long messageId,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
        {
            ValidateEphemeralTarget(receiverId, messageId);
            var mode = ChannelModeConverter.ToStreamMode(Type);
            var parameters = new SendChannelMessageParams(
                ClanId,
                Id,
                content.ToJson(),
                isPublic: IsPublic,
                mode: mode,
                code: EphemeralMessageCodes.Update,
                mentions: mentions,
                attachments: attachments,
                references: references,
                id: messageId);
            var body = new SendEphemeralMessageParams(new[] { receiverId }, parameters);
            return _client.SendQueue.EnqueueAsync(Id, () =>
                MessageSendHelper.SendEphemeralAsync(_client.Engine, body, options));
        }

        public Task<ChannelMessageAckResponse> UpdateEphemeralTextAsync(
            string text,
            long receiverId,
            long messageId,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null)
            => UpdateEphemeralAsync(MessageContent.CreateText(text), receiverId, messageId, mentions, attachments, references, options);

        public Task<ChannelMessageAckResponse> DeleteEphemeralAsync(
            long receiverId,
            long messageId,
            RequestOptions? options = null)
        {
            ValidateEphemeralTarget(receiverId, messageId);
            var mode = ChannelModeConverter.ToStreamMode(Type);
            var parameters = new SendChannelMessageParams(
                ClanId,
                Id,
                "{\"t\":\"deleteEphemeral\"}",
                isPublic: IsPublic,
                mode: mode,
                code: EphemeralMessageCodes.Delete,
                id: messageId);
            var body = new SendEphemeralMessageParams(new[] { receiverId }, parameters);
            return _client.SendQueue.EnqueueAsync(Id, () =>
                _client.Engine.SendEphemeralMessageRtAsync(body, options));
        }

        private static void ValidateEphemeralTarget(long receiverId, long messageId)
        {
            if (receiverId <= 0)
            {
                throw new System.ArgumentOutOfRangeException(nameof(receiverId));
            }

            if (messageId <= 0)
            {
                throw new System.ArgumentOutOfRangeException(nameof(messageId));
            }
        }

        public Task<ChannelMessageAckResponse> SendEphemeralAsync(
            string content,
            long receiverId,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null,
            long? messageId = null)
            => SendEphemeralAsync(MessageContent.Parse(content), receiverId, mentions, attachments, references, options, messageId);

        public Task<ChannelMessageAckResponse> SendEphemeralTextAsync(
            string text,
            long receiverId,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            IEnumerable<MessageRefParams>? references = null,
            RequestOptions? options = null,
            long? messageId = null)
            => SendEphemeralAsync(MessageContent.CreateText(text), receiverId, mentions, attachments, references, options, messageId);

        /// <summary>Update an existing message in this channel by id (e.g. after a successful send ack).</summary>
        public Task UpdateMessageAsync(
            long messageId,
            MessageContent content,
            IEnumerable<MessageMentionParams>? mentions = null,
            IEnumerable<MessageAttachmentParams>? attachments = null,
            RequestOptions? options = null,
            bool hideEdited = true,
            uint? createTimeSeconds = null,
            long? topicId = null)
        {
            var mode = ChannelModeConverter.ToStreamMode(Type);
            var update = new UpdateMessageParams(
                ClanId,
                Id,
                messageId,
                content.ToJson(),
                mode,
                IsPublic,
                topicId: topicId,
                hideEdited: hideEdited,
                mentions: mentions,
                attachments: attachments,
                isUpdateMsgTopic: topicId is > 0,
                createTimeSeconds: createTimeSeconds);
            return _client.SendQueue.EnqueueAsync(Id, () =>
                MessageSendHelper.UpdateAsync(_client.Engine, update, options));
        }
    }
}
