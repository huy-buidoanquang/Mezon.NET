using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Mezon.Net.Client.Models.Internal;
using Mezon.Net.Core;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;
using Mezon.Net.Models;
using Mezon.Net.Transport.Internal;

namespace Mezon.Net.Client.Messaging
{
    internal static class MessageSendHelper
    {
        private const string MustJoinChannel = "Must join channel before sending messages";

        internal static void Fill(ChannelMessageSend body, in SendChannelMessageParams message)
        {
            body.ClanId = message.ClanId;
            body.ChannelId = message.ChannelId;
            body.Content = message.Content;
            body.IsPublic = message.IsPublic;
            body.Mode = message.Mode;
            body.Code = message.Code;
            body.MentionEveryone = message.MentionEveryone;
            body.AnonymousMessage = message.AnonymousMessage;
            if (message.TopicId.HasValue)
            {
                body.TopicId = message.TopicId.Value;
            }

            if (message.Avatar is not null)
            {
                body.Avatar = message.Avatar;
            }

            if (message.Id.HasValue)
            {
                body.Id = message.Id.Value;
            }

            if (message.Mentions is not null)
            {
                foreach (var item in message.Mentions)
                {
                    body.Mentions.Add(MessageMentionParamsMapper.ToProto(item));
                }
            }

            if (message.Attachments is not null)
            {
                foreach (var item in message.Attachments)
                {
                    body.Attachments.Add(MessageAttachmentParamsMapper.ToProto(item));
                }
            }

            if (message.References is not null)
            {
                foreach (var item in message.References)
                {
                    body.References.Add(MessageRefParamsMapper.ToProto(item));
                }
            }
        }

        public static ChannelMessageSend ToChannelMessageSend(in SendChannelMessageParams message)
        {
            var body = new ChannelMessageSend();
            Fill(body, in message);
            return body;
        }

        public static SendChannelMessageParams ToSendParams(in ReplyMessageParams message)
        {
            var mode = ChannelModeConverter.ToStreamMode(message.ChannelType);
            var reference = new MessageRefParams(
                messageRefId: message.ReplyToMessageId,
                messageSenderId: message.ReplyToSenderId,
                content: message.ReplyToContent,
                refType: 0,
                messageSenderUsername: message.ReplyToSenderUsername,
                messageSenderAvatar: message.ReplyToSenderAvatar);

            return new SendChannelMessageParams(
                message.ClanId,
                message.ChannelId,
                message.Content,
                message.TopicId,
                message.IsPublic,
                mode,
                message.Code,
                message.MentionEveryone,
                message.AnonymousMessage,
                mentions: message.Mentions,
                attachments: message.Attachments,
                references: new[] { reference });
        }

        public static ChannelMessageSend ToChannelMessageSend(in ReplyMessageParams message)
            => ToChannelMessageSend(ToSendParams(message));

        public static ChannelMessageUpdate ToChannelMessageUpdate(in UpdateMessageParams message)
            => ChannelMessageUpdateParamsMapper.ToProto(new ChannelMessageUpdateParams(
                message.ClanId,
                message.ChannelId,
                message.MessageId,
                message.Content,
                message.Mentions,
                message.Attachments,
                message.Mode,
                message.IsPublic,
                message.HideEdited,
                message.TopicId,
                message.IsUpdateMsgTopic,
                message.CreateTimeSeconds));

        public static ChannelMessageRemove ToChannelMessageRemove(in DeleteMessageParams message)
        {
            var body = new ChannelMessageRemove
            {
                ClanId = message.ClanId,
                ChannelId = message.ChannelId,
                MessageId = message.MessageId,
                Mode = message.Mode,
                IsPublic = message.IsPublic,
                HasAttachment = message.HasAttachment,
            };
            if (message.TopicId.HasValue)
            {
                body.TopicId = message.TopicId.Value;
            }

            return body;
        }

        public static MessageReaction ToMessageReaction(in ReactMessageParams message)
        {
            var body = new MessageReaction
            {
                ClanId = message.ClanId,
                ChannelId = message.ChannelId,
                MessageId = message.MessageId,
                EmojiId = message.EmojiId,
                Emoji = message.Emoji,
                Mode = message.Mode,
                IsPublic = message.IsPublic,
                SenderId = message.SenderId,
                Action = message.Action,
            };
            if (message.TopicId.HasValue)
            {
                body.TopicId = message.TopicId.Value;
            }

            return body;
        }

        public static Envelope ToEphemeralEnvelope(in SendEphemeralMessageParams message)
        {
            var body = ToChannelMessageSend(message.Message);
            if (message.Id.HasValue)
            {
                body.Id = message.Id.Value;
            }

            var envelope = new Envelope
            {
                EphemeralMessageSend = new EphemeralMessageSend
                {
                    Message = body,
                },
            };
            foreach (var receiverId in message.ReceiverIds)
            {
                envelope.EphemeralMessageSend.ReceiverIds.Add(receiverId);
            }

            return envelope;
        }

        public static ChannelMessageAckResponse ToChannelMessageAckResponse(Envelope? response)
        {
            if (response is null)
            {
                return default;
            }

            if (response.ChannelMessageAck is not null)
            {
                return new ChannelMessageAckResponse(response.ChannelMessageAck);
            }

            if (response.ChannelMessage is { } msg)
            {
                return new ChannelMessageAckResponse(new ChannelMessageAck
                {
                    ChannelId = msg.ChannelId,
                    MessageId = msg.MessageId,
                    Code = msg.Code,
                    Username = msg.Username,
                    CreateTimeSeconds = msg.CreateTimeSeconds,
                    UpdateTimeSeconds = msg.UpdateTimeSeconds,
                    ClanLogo = msg.ClanLogo,
                    CategoryName = msg.CategoryName,
                });
            }

            return default;
        }

        public static Envelope ToQuickMenuEnvelope(in QuickMenuDataEventParams message)
        {
            var body = ToChannelMessageSend(message.Message);
            if (message.MessageId.HasValue)
            {
                body.Id = message.MessageId.Value;
            }

            var quickMenu = new QuickMenuDataEvent
            {
                MenuName = message.MenuName,
                Message = body,
            };
            if (message.MessageSenderId.HasValue)
            {
                quickMenu.MessageSenderId = message.MessageSenderId.Value;
            }

            return new Envelope { QuickMenuEvent = quickMenu };
        }

        internal static Task<ChannelMessageAckResponse> SendAsync(MezonClient client, in SendChannelMessageParams message, RequestOptions? options = null)
            => SendAsync(client, ToChannelMessageSend(message), options);

        internal static Task<ChannelMessageAckResponse> SendReplyAsync(MezonClient client, in ReplyMessageParams message, RequestOptions? options = null)
            => SendAsync(client, ToChannelMessageSend(message), options);

        private static Task<ChannelMessageAckResponse> SendAsync(MezonClient client, ChannelMessageSend message, RequestOptions? options)
        {
            var envelope = new Envelope { ChannelMessageSend = message };
            return FitsInFrame(envelope)
                ? SendEnvelopeAsync(client, envelope, options)
                : SendPartsAsync(MessageSplitter.Split(message), async part =>
                {
                    var partEnvelope = new Envelope { ChannelMessageSend = part };
                    return FitsInFrame(partEnvelope)
                        ? await SendEnvelopeAsync(client, partEnvelope, options).ConfigureAwait(false)
                        : new ChannelMessageAckResponse(await PostAsync(client, "SendChannelMessage", part, ChannelMessageAck.Parser, options).ConfigureAwait(false));
                });
        }

        internal static Task<ChannelMessageAckResponse> SendEphemeralAsync(MezonClient client, in SendEphemeralMessageParams message, RequestOptions? options = null)
        {
            var envelope = ToEphemeralEnvelope(message);
            if (FitsInFrame(envelope))
            {
                return SendEnvelopeAsync(client, envelope, options);
            }

            var body = envelope.EphemeralMessageSend.Message;
            foreach (var reference in body.References)
            {
                reference.Content = MessageSplitter.ShortenQuote(reference.Content);
            }

            var frameLength = FrameLength(envelope);
            if (frameLength <= MezonTransportFrameCodec.MaxAbridgedSendFrameLen)
            {
                return SendEnvelopeAsync(client, envelope, options);
            }

            var withoutText = envelope.Clone();
            withoutText.EphemeralMessageSend.Message.Content = MessageSplitter.RemoveText(body.Content);
            var room = MezonTransportFrameCodec.MaxAbridgedSendFrameLen - FrameLength(withoutText);
            if (body.Id != 0 || room < MessageSplitter.MinPartBytes)
            {
                throw new NetworkTransportPayloadTooLargeException(frameLength, MezonTransportFrameCodec.MaxAbridgedSendFrameLen);
            }

            var parts = MessageSplitter.Split(body, Math.Min(MessageSplitter.MaxPartBytes, room))
                .Select(part =>
                {
                    var partEnvelope = envelope.Clone();
                    partEnvelope.EphemeralMessageSend.Message = part;
                    return partEnvelope;
                })
                .ToArray();
            var longest = parts.Max(FrameLength);
            if (longest > MezonTransportFrameCodec.MaxAbridgedSendFrameLen)
            {
                throw new NetworkTransportPayloadTooLargeException(longest, MezonTransportFrameCodec.MaxAbridgedSendFrameLen);
            }

            return SendPartsAsync(parts, part => SendEnvelopeAsync(client, part, options));
        }

        private static int FrameLength(Envelope envelope)
        {
            envelope.Cid = ushort.MaxValue;
            return MezonTransportFrameCodec.GetAbridgedFrameLength(envelope.CalculateSize());
        }

        private static bool FitsInFrame(Envelope envelope) => FrameLength(envelope) <= MezonTransportFrameCodec.MaxAbridgedSendFrameLen;

        private static async Task<ChannelMessageAckResponse> SendEnvelopeAsync(MezonClient client, Envelope envelope, RequestOptions? options)
        {
            try
            {
                return ToChannelMessageAckResponse(await client.ApiClient.SendRtAwaitAckAsync(envelope, options).ConfigureAwait(false));
            }
            catch (MezonApiException ex) when (envelope.ChannelMessageSend is not null && ex.Detail?.Contains(MustJoinChannel) == true)
            {
                var message = envelope.ChannelMessageSend;
                var join = new ChannelJoin { ClanId = message.ClanId, ChannelId = message.ChannelId, ChannelType = ToChannelType(message.Mode), IsPublic = message.IsPublic };
                await client.ApiClient.SendRtAwaitAckAsync(new Envelope { ChannelJoin = join }, options).ConfigureAwait(false);
                return ToChannelMessageAckResponse(await client.ApiClient.SendRtAwaitAckAsync(envelope, options).ConfigureAwait(false));
            }
        }

        private static int ToChannelType(int streamMode) => (ChannelStreamMode)streamMode switch
        {
            ChannelStreamMode.Dm => (int)ChannelType.Dm,
            ChannelStreamMode.Group => (int)ChannelType.Group,
            ChannelStreamMode.Thread => (int)ChannelType.Thread,
            _ => (int)ChannelType.Channel,
        };

        private static async Task<TResponse> PostAsync<TResponse>(MezonClient client, string apiName, IMessage body, MessageParser<TResponse> responseParser, RequestOptions? options) where TResponse : IMessage<TResponse>
        {
            await client.GetOrRefreshAuthTokenAsync().ConfigureAwait(false);
            return await client.ApiClient.PostApiAsync(apiName, body, responseParser, options).ConfigureAwait(false);
        }

        private static async Task<ChannelMessageAckResponse> SendPartsAsync<TPart>(IReadOnlyList<TPart> parts, Func<TPart, Task<ChannelMessageAckResponse>> send)
        {
            var sent = new List<ChannelMessageAckResponse>(parts.Count);
            foreach (var part in parts)
            {
                try
                {
                    sent.Add(await send(part).ConfigureAwait(false));
                }
                catch (Exception ex) when (sent.Count > 0 && ex is not OperationCanceledException)
                {
                    throw new MessagePartException(parts.Count, sent, ex);
                }
            }

            return sent.Count > 1 ? new ChannelMessageAckResponse(sent[0].Proto, sent) : sent[0];
        }

        /// <summary>
        /// Updates a message via socket API <c>UpdateChannelMessage</c> (same path as mezon-sdk bots).
        /// The realtime envelope <c>channel_message_update</c> may ack without UI clients receiving <c>ChatUpdate</c>.
        /// </summary>
        internal static Task UpdateAsync(MezonClient client, in UpdateMessageParams message, RequestOptions? options = null)
            => UpdateAsync(client, ToChannelMessageUpdate(message), options);

        internal static Task UpdateAsync(MezonClient client, in ChannelMessageUpdateParams message, RequestOptions? options = null)
            => UpdateAsync(client, ChannelMessageUpdateParamsMapper.ToProto(message), options);

        private static Task UpdateAsync(MezonClient client, ChannelMessageUpdate message, RequestOptions? options)
        {
            if (FitsInFrame(MezonSocketClient.CreateApiEnvelope("UpdateChannelMessage", message)))
            {
                return client.ApiClient.UpdateChannelMessageAsync(message, options);
            }

            MessageSplitter.CheckTextLength(message.Content);
            return PostAsync(client, "UpdateChannelMessage", message, Empty.Parser, options);
        }

        internal static Task DeleteAsync(MezonClient client, in DeleteMessageParams message, RequestOptions? options = null)
            => client.RemoveChatMessageRtAsync(message, options);

        internal static Task ReactAsync(MezonClient client, in ReactMessageParams message, RequestOptions? options = null)
            => client.SendMessageReactionRtAsync(message, options);
    }
}
