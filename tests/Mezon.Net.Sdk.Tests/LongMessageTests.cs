using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Mezon.Net.Abstractions;
using Mezon.Net.Client;
using Mezon.Net.Core;
using Mezon.Net.Core.Abstractions;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;
using Mezon.Net.Models;
using Xunit;
using static Mezon.Net.Core.Abstractions.IMezonNetworkTransporter;

namespace Mezon.Net.Sdk.Tests
{
    public sealed class LongMessageTests
    {
        private const long ClanId = 10;
        private const long ChannelId = 20;
        private const long PersonId = 30;

        private static string Vietnamese(int length)
            => string.Concat(Enumerable.Repeat("Tiếng Việt có dấu ở nhiều chữ, đặt lịch họp ngày mười hai. ", (length / 50) + 1)).Substring(0, length);

        private static string Embed(int length) => $"{{\"t\":\"hi\",\"embed\":[{{\"description\":\"{Vietnamese(length)}\"}}]}}";

        [Fact]
        public async Task A_message_that_fits_is_one_frame_up_to_the_last_byte()
        {
            await using var bot = await Bot.StartAsync();

            var ack = await bot.Channel.SendTextAsync("hello");
            Assert.Equal(1000, ack.MessageId);
            Assert.Equal(1000, Assert.Single(ack.Parts).MessageId);

            var length = 4000;
            while ((await bot.Channel.SendTextAsync(new string('a', length))).Parts.Count == 1)
            {
                length++;
            }

            Assert.All(bot.Sent, sent => Assert.Equal("socket", sent.Via));
            Assert.Equal(4096, bot.Sent.Single(sent => sent.Text.Length == length - 1).FrameLength);
        }

        [Fact]
        public async Task Vietnamese_letters_take_no_escape_sequences()
        {
            await using var bot = await Bot.StartAsync();

            var ack = await bot.Channel.SendTextAsync(Vietnamese(2500));

            Assert.Single(ack.Parts);
            Assert.DoesNotContain("\\u", Assert.Single(bot.Sent).Content);
        }

        [Fact]
        public async Task A_long_text_is_sent_in_parts_one_after_the_other()
        {
            await using var bot = await Bot.StartAsync();
            bot.AnswerDelayMs = 5;
            var text = Vietnamese(6000).Trim();

            var ack = await bot.Channel.SendTextAsync(text, attachments: new[] { new MessageAttachmentParams(url: "https://example.com/a.png") });

            Assert.Equal(text, string.Join(" ", bot.Sent.Select(sent => sent.Text)));
            Assert.Equal(new[] { 1000L, 1001L, 1002L }, ack.Parts.Select(part => part.MessageId));
            Assert.Equal(1000, ack.MessageId);
            Assert.Equal(new[] { 0, 0, 1 }, bot.Sent.Select(sent => sent.Send!.Attachments.Count));
            Assert.Equal(new[] { "sent", "answered", "sent", "answered", "sent", "answered" }, bot.Log);
        }

        [Fact]
        public async Task What_cannot_be_split_goes_over_http_in_one_piece()
        {
            await using var bot = await Bot.StartAsync();
            var question = bot.Receive(Vietnamese(2900));

            var reply = await question.ReplyTextAsync("ok");
            var embed = await bot.Channel.SendAsync(Embed(5000));

            Assert.Equal(new[] { "http", "http" }, bot.Sent.Select(sent => sent.Via));
            Assert.Equal("/mezon.api.Mezon/SendChannelMessage", bot.Sent[0].Endpoint);
            Assert.Equal(1000, reply.MessageId);
            Assert.Equal(1001, embed.MessageId);
            Assert.Equal("ok", bot.Sent[0].Text);
            Assert.Equal(Vietnamese(2900), (string?)JsonNode.Parse(bot.Sent[0].Send!.References[0].Content)!["t"]);
            Assert.Equal(Embed(5000), bot.Sent[1].Content);
        }

        [Fact]
        public async Task Only_the_part_with_the_long_quote_goes_over_http()
        {
            await using var bot = await Bot.StartAsync();

            await bot.Receive(Vietnamese(2000)).ReplyTextAsync(Vietnamese(5000));

            Assert.Equal(new[] { "http", "socket", "socket" }, bot.Sent.Select(sent => sent.Via));
            Assert.Equal(new[] { 1, 0, 0 }, bot.Sent.Select(sent => sent.Send!.References.Count));
        }

        [Fact]
        public async Task An_edit_goes_over_http_only_when_it_does_not_fit()
        {
            await using var bot = await Bot.StartAsync();

            await bot.Channel.UpdateMessageAsync(5, MessageContent.CreateText("short"));
            await bot.Channel.UpdateMessageAsync(5, MessageContent.CreateText(Vietnamese(3200)));
            await bot.Client.UpdateChannelMessageAsync(new ChannelMessageUpdateParams(ClanId, ChannelId, 5, Embed(5000)));

            Assert.Equal(new[] { "socket", "http", "http" }, bot.Sent.Select(sent => sent.Via));
            Assert.Equal("/mezon.api.Mezon/UpdateChannelMessage", bot.Sent[1].Endpoint);
            Assert.Equal(Vietnamese(3200), bot.Sent[1].Text);
            Assert.Equal(5, bot.Sent[1].Update!.MessageId);
        }

        [Fact]
        public async Task A_failing_part_stops_the_rest_and_hands_over_the_parts_that_were_sent()
        {
            await using var bot = await Bot.StartAsync();
            bot.RefuseAt = 1;

            var failure = await Assert.ThrowsAsync<MessagePartException>(() => bot.Channel.SendTextAsync(Vietnamese(6000)));

            Assert.StartsWith("Message part 2 of 3 was not sent: ", failure.Message);
            Assert.Equal(1000, Assert.Single(failure.SentParts).MessageId);
            Assert.IsType<MezonApiException>(failure.InnerException);
            Assert.Equal(2, bot.Sent.Count);
        }

        [Fact]
        public async Task The_first_failure_is_passed_on_as_it_is()
        {
            await using var bot = await Bot.StartAsync();
            bot.RefuseAt = 0;

            await Assert.ThrowsAsync<MezonApiException>(() => bot.Channel.SendTextAsync(Vietnamese(6000)));

            Assert.Single(bot.Sent);
        }

        [Fact]
        public async Task Later_messages_wait_for_all_parts_in_channels_and_direct_messages()
        {
            await using var bot = await Bot.StartAsync();
            bot.AnswerDelayMs = 5;
            var person = new Entities.User(bot.Client, PersonId, dmChannelId: 21);

            await Task.WhenAll(
                bot.Channel.SendTextAsync(Vietnamese(4000)),
                bot.Channel.SendTextAsync("after"),
                person.SendDMTextAsync(Vietnamese(4000)),
                person.SendDMTextAsync("after"));

            foreach (var channelId in new[] { ChannelId, 21 })
            {
                var texts = bot.Sent.Where(sent => sent.Send!.ChannelId == channelId).Select(sent => sent.Text).ToArray();
                Assert.Equal(3, texts.Length);
                Assert.Equal("after", texts[2]);
            }
        }

        [Fact]
        public async Task Every_connect_joins_the_direct_messages_after_listing_them()
        {
            await using var bot = await Bot.StartAsync();
            Assert.Equal(new[] { "ListChannelDescs", "join clan 0" }, bot.Login.Take(2));

            bot.Login.Clear();
            await bot.Closed!(new InvalidOperationException("connection lost"));
            for (var i = 0; i < 500 && bot.Login.Count < 2; i++)
            {
                await Task.Delay(20);
            }

            Assert.Equal(new[] { "ListChannelDescs", "join clan 0" }, bot.Login.Take(2));
        }

        [Fact]
        public async Task A_direct_message_joins_its_channel_when_the_server_asks_and_goes_out_once()
        {
            await using var bot = await Bot.StartAsync();
            bot.ChannelsToJoin.TryAdd(21, 0);
            var person = new Entities.User(bot.Client, PersonId, dmChannelId: 21);

            var ack = await person.SendDMTextAsync(Vietnamese(4000));
            await person.SendDMTextAsync("after");

            Assert.Equal(2, ack.Parts.Count);
            Assert.Equal(3, bot.Sent.Count);
            var join = Assert.Single(bot.Joins);
            Assert.Equal((21L, 0L, (int)ChannelType.Dm, false), (join.ChannelId, join.ClanId, join.ChannelType, join.IsPublic));
        }

        [Fact]
        public async Task A_refusal_after_joining_is_passed_on()
        {
            await using var bot = await Bot.StartAsync();
            bot.ChannelsToJoin.TryAdd(21, 0);
            bot.JoinHelps = false;

            var failure = await Assert.ThrowsAsync<MezonApiException>(() => new Entities.User(bot.Client, PersonId, dmChannelId: 21).SendDMTextAsync("hi"));

            Assert.Contains("Must join channel", failure.Message);
            Assert.Single(bot.Joins);
            Assert.Empty(bot.Sent);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-116596575531342743)]
        public async Task A_direct_message_channel_has_no_clan_whatever_the_server_calls_it(long clanId)
        {
            await using var bot = await Bot.StartAsync();
            bot.Detail = new Internal.Api.ChannelDescription { ClanId = clanId, ChannelId = 21, Type = (int)ChannelType.Dm, ChannelPrivate = 1 };

            var channel = await bot.Client.GetChannelAsync(21);
            await channel.SendTextAsync("hi");

            Assert.Equal(0, channel.ClanId);
            Assert.Equal(0, channel.Clan.Id);
            Assert.Equal(0, Assert.Single(bot.Sent).Send!.ClanId);
        }

        [Fact]
        public async Task An_ephemeral_message_is_split_and_its_quote_is_shortened()
        {
            await using var bot = await Bot.StartAsync();
            var quote = new[] { new MessageRefParams(messageRefId: 7, content: MessageContent.CreateText(Vietnamese(3800)).ToJson()) };

            var small = await bot.Channel.SendEphemeralTextAsync("ok", PersonId, references: quote);
            var text = Vietnamese(6000).Trim();
            var large = await bot.Channel.SendEphemeralTextAsync(text, PersonId, references: quote);

            Assert.All(bot.Sent, sent => Assert.Equal("socket", sent.Via));
            Assert.Single(small.Parts);
            Assert.Equal(Vietnamese(100) + "…", (string?)JsonNode.Parse(bot.Sent[0].Send!.References[0].Content)!["t"]);
            Assert.Equal(text, string.Join(" ", bot.Sent.Skip(1).Select(sent => sent.Text)));
            Assert.Equal(bot.Sent.Count - 1, large.Parts.Count);
        }

        [Fact]
        public async Task An_ephemeral_message_that_cannot_fit_is_refused_before_anything_is_sent()
        {
            await using var bot = await Bot.StartAsync();
            var longText = MessageContent.CreateText(Vietnamese(4000));

            await Assert.ThrowsAsync<NetworkTransportPayloadTooLargeException>(() => bot.Channel.UpdateEphemeralAsync(longText, PersonId, 88));
            await Assert.ThrowsAsync<NetworkTransportPayloadTooLargeException>(() => bot.Channel.SendEphemeralAsync(Embed(4000), PersonId));

            Assert.Empty(bot.Sent);
        }

        [Fact]
        public async Task A_text_above_the_limit_is_refused_before_anything_is_sent()
        {
            await using var bot = await Bot.StartAsync();
            var text = new string('a', 12289);

            await Assert.ThrowsAsync<NetworkTransportPayloadTooLargeException>(() => bot.Channel.SendTextAsync(text));
            await Assert.ThrowsAsync<NetworkTransportPayloadTooLargeException>(() => bot.Channel.UpdateMessageAsync(5, MessageContent.CreateText(text)));
            await Assert.ThrowsAsync<NetworkTransportPayloadTooLargeException>(() => bot.Channel.SendEphemeralTextAsync(text, PersonId));

            Assert.Empty(bot.Sent);
        }

        [Fact]
        public async Task Whatever_a_bot_sends_no_frame_is_above_the_limit()
        {
            await using var bot = await Bot.StartAsync();
            var random = new Random(11);
            string MakeText(int length) => random.Next(2) == 0 ? Vietnamese(length) : string.Concat(Enumerable.Repeat("a 👍 ", length / 5));

            for (var round = 0; round < 120; round++)
            {
                var text = MakeText(random.Next(9000));
                var content = new JsonObject { ["t"] = text };
                if (random.Next(4) == 0)
                {
                    content["embed"] = new JsonArray(new JsonObject { ["description"] = MakeText(random.Next(3500)) });
                }

                var mentions = Enumerable.Range(0, random.Next(3) * random.Next(30))
                    .Select(_ => random.Next(Math.Max(1, text.Length - 6)))
                    .Select(start => new MessageMentionParams(userId: PersonId, username: "anh", s: start, e: start + 5))
                    .ToArray();
                if (random.Next(2) == 0)
                {
                    await bot.Channel.SendAsync(content.ToJsonString(), mentions: mentions);
                }
                else
                {
                    await bot.Receive(MakeText(random.Next(4000))).ReplyAsync(content.ToJsonString(), mentions: mentions);
                }
            }

            var frames = bot.Sent.Where(sent => sent.Via == "socket").Select(sent => sent.FrameLength).ToArray();
            Assert.True(frames.Length > 100);
            Assert.True(frames.Max() <= 4096);
        }

        private sealed class Sent
        {
            public string Via = "";
            public string Endpoint = "";
            public int FrameLength;
            public ChannelMessageSend? Send;
            public ChannelMessageUpdate? Update;
            public string Content => Send?.Content ?? Update!.Content;
            public string Text => (string?)JsonNode.Parse(Content)!["t"] ?? "";
        }

        private sealed class Bot : IRestClient, IMezonNetworkTransporter, IAsyncDisposable
        {
            private readonly ConcurrentQueue<Sent> _sent = new();
            private readonly ConcurrentQueue<string> _log = new();
            private long _nextId = 999;

            public MezonClient Client { get; private set; } = null!;
            public Entities.Channel Channel { get; private set; } = null!;
            public int AnswerDelayMs { get; set; }
            public int RefuseAt { get; set; } = -1;
            public ConcurrentDictionary<long, byte> ChannelsToJoin { get; } = new();
            public ConcurrentQueue<ChannelJoin> Joins { get; } = new();
            public ConcurrentQueue<string> Login { get; } = new();
            public bool JoinHelps { get; set; } = true;
            public Internal.Api.ChannelDescription Detail { get; set; } = new();
            public IReadOnlyList<Sent> Sent => _sent.ToArray();
            public IReadOnlyList<string> Log => _log.ToArray();

            public Func<MezonMessageType, int, int, ReadOnlyMemory<byte>, ValueTask>? MessageReceived { get; set; }
            public Func<Task>? Opened { get; set; }
            public Func<Exception?, Task>? Closed { get; set; }
            public Func<Exception, Task>? ErrorOccurred { get; set; }

            public static async Task<Bot> StartAsync()
            {
                var bot = new Bot();
                bot.Client = new MezonClient(new MezonClientOptions(42, "secret")
                {
                    RestClientProvider = _ => bot,
                    NetworkTransportProvider = _ => bot,
                    HeartbeatIntervalInMilliseconds = 60_000,
                    SocketTimeoutInMilliseconds = 1_000,
                    RestrictedHttpMinIntervalMs = 0,
                    MaxTransportRequestsPerSecond = 100_000,
                    MaxTransportRequestsPerMinute = 1_000_000,
                });
                Assert.True(await bot.Client.LoginAsync());
                var clan = new Entities.Clan(bot.Client, new ClanDesc { ClanId = ClanId });
                bot.Channel = new Entities.Channel(bot.Client, new Internal.Api.ChannelDescription { ClanId = ClanId, ChannelId = ChannelId, Type = 1 }, clan);
                return bot;
            }

            public Entities.Message Receive(string text) => new(Client, Channel, new ChannelMessageAck { MessageId = 77 }, MessageContent.CreateText(text));

            private async Task<ChannelMessageAck?> RecordAsync(Sent sent)
            {
                var refused = _sent.Count == RefuseAt;
                _sent.Enqueue(sent);
                _log.Enqueue("sent");
                if (AnswerDelayMs > 0)
                {
                    await Task.Delay(AnswerDelayMs);
                }

                _log.Enqueue("answered");
                return refused ? null : new ChannelMessageAck { ChannelId = ChannelId, MessageId = Interlocked.Increment(ref _nextId) };
            }

            public ValueTask SendAsync(MezonMessageType type, int cid, ReadOnlyMemory<byte> data)
            {
                if (type == MezonMessageType.Heartbeat)
                {
                    return MessageReceived!(type, cid, 0, ReadOnlyMemory<byte>.Empty);
                }

                var envelope = Envelope.Parser.ParseFrom(data.Span);
                var padded = (data.Length + 3) / 4 * 4;
                var sent = new Sent { Via = "socket", FrameLength = padded + (padded / 4 < 127 ? 1 : 4) };
                if (type == MezonMessageType.Api)
                {
                    Login.Enqueue(envelope.ApiRequestEvent.ApiName);
                    if (envelope.ApiRequestEvent.ApiName == "ListChannelDetail")
                    {
                        return MessageReceived!(type, cid, 0, Detail.ToByteArray());
                    }

                    if (envelope.ApiRequestEvent.ApiName != "UpdateChannelMessage")
                    {
                        return MessageReceived!(type, cid, 0, ReadOnlyMemory<byte>.Empty);
                    }

                    sent.Update = ChannelMessageUpdate.Parser.ParseFrom(envelope.ApiRequestEvent.Body);
                    _ = AnswerAsync(sent, _ => MessageReceived!(type, cid, 0, ReadOnlyMemory<byte>.Empty));
                    return default;
                }

                if (envelope.ClanJoin is { } clanJoin)
                {
                    Login.Enqueue(data.Span[^1] == 0 ? "a frame the server cuts short" : $"join clan {clanJoin.ClanId}");
                    return MessageReceived!(type, cid, 0, new Envelope { Cid = cid, ClanJoin = clanJoin }.ToByteArray());
                }

                if (envelope.ChannelJoin is { } join)
                {
                    Joins.Enqueue(join);
                    if (JoinHelps)
                    {
                        ChannelsToJoin.TryRemove(join.ChannelId, out _);
                    }

                    return MessageReceived!(type, cid, 0, new Envelope { Cid = cid, Channel = new Internal.Realtime.Channel { Id = join.ChannelId } }.ToByteArray());
                }

                sent.Send = envelope.ChannelMessageSend ?? envelope.EphemeralMessageSend?.Message;
                if (sent.Send != null && ChannelsToJoin.ContainsKey(sent.Send.ChannelId))
                {
                    return MessageReceived!(type, cid, 0, new Envelope { Cid = cid, Error = new Error { Code = 403, Message = "Must join channel before sending messages" } }.ToByteArray());
                }

                if (sent.Send != null)
                {
                    _ = AnswerAsync(sent, ack => MessageReceived!(type, cid, 0, (ack != null
                        ? new Envelope { Cid = cid, ChannelMessageAck = ack }
                        : new Envelope { Cid = cid, Error = new Error { Code = 403, Message = "no permission" } }).ToByteArray()));
                }

                return default;
            }

            private async Task AnswerAsync(Sent sent, Func<ChannelMessageAck?, ValueTask> answer) => await answer(await RecordAsync(sent));

            public async Task<HttpResponse> SendAsync(string method, string endpoint, byte[] protobuf, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
            {
                var update = endpoint.EndsWith("/UpdateChannelMessage", StringComparison.Ordinal);
                var ack = await RecordAsync(new Sent
                {
                    Via = "http",
                    Endpoint = endpoint,
                    Send = update ? null : ChannelMessageSend.Parser.ParseFrom(protobuf),
                    Update = update ? ChannelMessageUpdate.Parser.ParseFrom(protobuf) : null,
                });
                return Ok(update ? Array.Empty<byte>() : ack!.ToByteArray());
            }

            public Task<HttpResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => Task.FromResult(Ok(new Internal.Api.Session
                {
                    Token = Jwt(DateTimeOffset.UtcNow.AddHours(1)),
                    RefreshToken = Jwt(DateTimeOffset.UtcNow.AddDays(1)),
                    TcpUrl = "127.0.0.1:9000",
                    WsUrl = "127.0.0.1:9000",
                    ApiUrl = "https://api.example.test",
                }.ToByteArray()));

            public Task<HttpResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => throw new InvalidOperationException(endpoint);

            public Task<HttpResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => throw new InvalidOperationException(endpoint);

            private static HttpResponse Ok(byte[] body) => new(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));

            private static string Jwt(DateTimeOffset expiresAt)
            {
                static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return $"{Encode("{\"alg\":\"none\"}")}.{Encode($"{{\"exp\":{expiresAt.ToUnixTimeSeconds()},\"uid\":\"42\",\"usn\":\"bot\"}}")}.";
            }

            public Task ConnectAsync(string host, int? port = 443, string? token = null, bool? useSsl = false, bool? createStatus = false) => Opened?.Invoke() ?? Task.CompletedTask;

            public Task DisconnectAsync(int closeCode = 1000, string? reason = null) => Task.CompletedTask;

            public void SetHeader(IDictionary<string, string> headers)
            {
            }

            public void SetHeader(string key, string value)
            {
            }

            public void SetCancelToken(CancellationToken cancelToken)
            {
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => Client.DisposeAsync();
        }
    }
}
