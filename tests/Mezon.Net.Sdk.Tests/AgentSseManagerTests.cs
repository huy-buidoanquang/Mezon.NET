using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mezon.Net.Sdk.Agent;
using Xunit;

namespace Mezon.Net.Sdk.Tests;

public sealed class AgentSseManagerTests
{
    [Fact]
    public async Task Manager_dispatches_sse_event_name_when_payload_has_no_event_type()
    {
        using var http = new HttpClient(new SingleResponseHandler(
            "event: room_started\n" +
            "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var manager = new AgentSseManager(
            "http://agent.example",
            42,
            "token",
            http,
            maxReconnectAttempts: 1,
            reconnectDelayMs: 10);
        var received = new TaskCompletionSource<AgentSseSessionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.MessageReceived += evt =>
        {
            received.TrySetResult(evt);
            return Task.CompletedTask;
        };

        await manager.ConnectAsync();
        var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(2)));

        Assert.Same(received.Task, completed);
        var result = await received.Task;
        Assert.Equal("room_started", result.EventType);
        Assert.Equal("{\"room\":{\"room_id\":\"room-1\"}}", result.RawResponse);
    }

    [Fact]
    public async Task Manager_reconnects_with_last_event_id_after_half_open_silence_following_keepalives()
    {
        var seenHeaders = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        var attempt = 0;
        var reconnected = new TaskCompletionSource<AgentSseSessionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new DelegatingStubHandler(request =>
        {
            var header = request.Headers.TryGetValues("Last-Event-ID", out var values)
                ? string.Join(",", values)
                : null;
            seenHeaders.Enqueue(header);

            var current = Interlocked.Increment(ref attempt);
            if (current == 1)
            {
                var stream = new HangingAfterPrefixStream(Encoding.UTF8.GetBytes(
                    ": keep-alive\n\n" +
                    ": keep-alive\n\n" +
                    "id: evt-42\n" +
                    "event: room_started\n" +
                    "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
                    "id: evt-43\n" +
                    "event: room_ended\n" +
                    "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                }
            };
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        await using var manager = new AgentSseManager(
            "http://agent.example",
            42,
            "token",
            http,
            maxReconnectAttempts: 0,
            reconnectDelayMs: 10,
            idleTimeout: TimeSpan.FromMilliseconds(80),
            initialLastEventId: "evt-40");

        manager.MessageReceived += evt =>
        {
            if (evt.EventId == "evt-43")
            {
                reconnected.TrySetResult(evt);
            }

            return Task.CompletedTask;
        };

        await manager.ConnectAsync();
        var completed = await Task.WhenAny(reconnected.Task, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(reconnected.Task, completed);
        var second = await reconnected.Task;
        Assert.Equal("room_ended", second.EventType);
        Assert.Equal("evt-43", second.EventId);
        Assert.Equal("evt-43", manager.LastEventId);
        Assert.True(seenHeaders.TryDequeue(out var firstHeader));
        Assert.Equal("evt-40", firstHeader);
        Assert.True(seenHeaders.TryDequeue(out var secondHeader));
        Assert.Equal("evt-42", secondHeader);
    }

    [Theory]
    [InlineData("heartbeat", true)]
    [InlineData("HEARTBEAT", true)]
    [InlineData("ping", true)]
    [InlineData("keepalive", true)]
    [InlineData("keep-alive", true)]
    [InlineData("connected", false)]
    [InlineData("room_started", false)]
    [InlineData("", false)]
    public void Keepalive_event_type_classification_matches_expected_names(string eventType, bool expected)
    {
        Assert.Equal(expected, AgentSseManager.IsKeepAliveEvent(Encoding.UTF8.GetBytes(eventType)));
    }

    [Fact]
    public async Task Manager_reconnects_with_last_event_id_after_half_open_silence_following_heartbeat_events()
    {
        var seenHeaders = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        var attempt = 0;
        var reconnected = new TaskCompletionSource<AgentSseSessionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new DelegatingStubHandler(request =>
        {
            var header = request.Headers.TryGetValues("Last-Event-ID", out var values)
                ? string.Join(",", values)
                : null;
            seenHeaders.Enqueue(header);

            var current = Interlocked.Increment(ref attempt);
            if (current == 1)
            {
                var stream = new HangingAfterPrefixStream(Encoding.UTF8.GetBytes(
                    "event: connected\n" +
                    "data: {\"status\":\"ok\"}\n\n" +
                    "event: heartbeat\n" +
                    "data: ping\n\n" +
                    "event: heartbeat\n" +
                    "data: ping\n\n" +
                    "id: evt-52\n" +
                    "event: room_started\n" +
                    "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stream)
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                    }
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
                    "id: evt-53\n" +
                    "event: room_ended\n" +
                    "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                }
            };
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        await using var manager = new AgentSseManager(
            "http://agent.example",
            42,
            "token",
            http,
            maxReconnectAttempts: 0,
            reconnectDelayMs: 10,
            idleTimeout: TimeSpan.FromMilliseconds(80),
            initialLastEventId: "evt-50");

        manager.MessageReceived += evt =>
        {
            if (evt.EventId == "evt-53")
            {
                reconnected.TrySetResult(evt);
            }

            return Task.CompletedTask;
        };

        await manager.ConnectAsync();
        var completed = await Task.WhenAny(reconnected.Task, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(reconnected.Task, completed);
        var second = await reconnected.Task;
        Assert.Equal("room_ended", second.EventType);
        Assert.Equal("evt-53", second.EventId);
        Assert.Equal("evt-53", manager.LastEventId);
        Assert.True(seenHeaders.TryDequeue(out var firstHeader));
        Assert.Equal("evt-50", firstHeader);
        Assert.True(seenHeaders.TryDequeue(out var secondHeader));
        Assert.Equal("evt-52", secondHeader);
    }

    [Fact]
    public async Task Manager_does_not_timeout_without_keepalive_comments_or_heartbeat_events()
    {
        var attempts = 0;
        var secondEventReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var http = new HttpClient(new DelegatingStubHandler(_ =>
        {
            Interlocked.Increment(ref attempts);
            var stream = new HangingAfterPrefixStream(Encoding.UTF8.GetBytes(
                "event: connected\n" +
                "data: {\"status\":\"ok\"}\n\n" +
                "id: evt-1\n" +
                "event: room_started\n" +
                "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n" +
                "id: evt-2\n" +
                "event: room_ended\n" +
                "data: {\"room\":{\"room_id\":\"room-1\"}}\n\n"));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                }
            };
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        await using var manager = new AgentSseManager(
            "http://agent.example",
            42,
            "token",
            http,
            maxReconnectAttempts: 0,
            reconnectDelayMs: 10,
            idleTimeout: TimeSpan.FromMilliseconds(80));

        manager.MessageReceived += evt =>
        {
            if (evt.EventId == "evt-2")
            {
                secondEventReceived.TrySetResult(true);
            }

            return Task.CompletedTask;
        };

        await manager.ConnectAsync();
        Assert.Same(secondEventReceived.Task, await Task.WhenAny(secondEventReceived.Task, Task.Delay(TimeSpan.FromSeconds(2))));
        await Task.Delay(TimeSpan.FromMilliseconds(350));

        Assert.Equal(1, Volatile.Read(ref attempts));
    }

    private sealed class DelegatingStubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _factory;

        public DelegatingStubHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) => _factory = factory;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_factory(request));
    }

    private sealed class HangingAfterPrefixStream : System.IO.Stream
    {
        private readonly byte[] _prefix;
        private int _offset;

        public HangingAfterPrefixStream(byte[] prefix) => _prefix = prefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_offset < _prefix.Length)
            {
                var copy = Math.Min(count, _prefix.Length - _offset);
                Array.Copy(_prefix, _offset, buffer, offset, copy);
                _offset += copy;
                return copy;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class SingleResponseHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;

        public SingleResponseHandler(string payload)
        {
            _payload = Encoding.UTF8.GetBytes(payload);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                }
            });
        }
    }
}
