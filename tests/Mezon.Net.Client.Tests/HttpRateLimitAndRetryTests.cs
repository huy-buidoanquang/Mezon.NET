using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Google.Protobuf;
using Mezon.Net.Abstractions;
using Mezon.Net.Client.Tests.Helpers;
using Mezon.Net.Core;
using Mezon.Net.Core.Abstractions;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;
using Mezon.Net.Queue;

namespace Mezon.Net.Client.Tests;

public sealed class HttpRateLimitAndRetryTests
{
    private sealed class FakeClock
    {
        private long _nowMs = 1_000_000;
        public List<int> RecordedDelays { get; } = new();
        public Action<int>? OnDelay { get; set; }
        public long NowMs => Volatile.Read(ref _nowMs);

        public void Advance(long ms) => Interlocked.Add(ref _nowMs, ms);

        public void Attach(RequestQueue queue)
        {
            queue.RetryJitterMs = 0;
            queue.TickFrequencyForTests = 1000.0;
            queue.TimestampProviderForTests = () => NowMs;
            queue.DelayAsyncForTests = (delayMs, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                lock (RecordedDelays)
                {
                    RecordedDelays.Add(delayMs);
                }

                OnDelay?.Invoke(delayMs);
                Advance(delayMs);
                return Task.CompletedTask;
            };
        }
    }

    private sealed class NonSeekableStream : MemoryStream
    {
        public NonSeekableStream(byte[] data) : base(data)
        {
        }

        public override bool CanSeek => false;
    }

    private sealed class ImmediateApiTransporter : IMezonNetworkTransporter
    {
        public ConcurrentQueue<string> SentApis { get; } = new();
        public Func<MezonMessageType, int, int, ReadOnlyMemory<byte>, ValueTask>? MessageReceived { get; set; }
        public Func<Task>? Opened { get; set; }
        public Func<Exception?, Task>? Closed { get; set; }
        public Func<Exception, Task>? ErrorOccurred { get; set; }

        public void SetHeader(IDictionary<string, string> headers)
        {
        }

        public void SetCancelToken(CancellationToken cancellationToken)
        {
        }

        public async Task ConnectAsync(string host, int? port = 443, string? token = null, bool? useSsl = false, bool? createStatus = false)
        {
            if (Opened != null)
            {
                await Opened();
            }
        }

        public Task DisconnectAsync(int closeCode = 1000, string? reason = null) => Task.CompletedTask;

        public ValueTask SendAsync(MezonMessageType type, int cid, ReadOnlyMemory<byte> data)
        {
            if (type == MezonMessageType.Api && MessageReceived != null)
            {
                SentApis.Enqueue($"{cid}");
                return MessageReceived(type, cid, 0, ReadOnlyMemory<byte>.Empty);
            }

            return default;
        }

        public void Dispose()
        {
        }
    }

    private static string CreateJwtWithVars(string? varsJson)
    {
        static string Encode(string json)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var header = Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}");
        var payloadJson = varsJson == null
            ? $"{{\"exp\":{exp},\"uid\":\"1\",\"usn\":\"u\"}}"
            : $"{{\"exp\":{exp},\"uid\":\"1\",\"usn\":\"u\",\"vrs\":{varsJson}}}";
        return $"{header}.{Encode(payloadJson)}.";
    }

    [Fact]
    public void ParseRetryAfterMs_and_ComputeRateLimitDelayMs_handle_seconds_dates_and_backoff()
    {
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        Assert.Null(RequestQueue.ParseRetryAfterMs(null, now));
        Assert.Null(RequestQueue.ParseRetryAfterMs(new Dictionary<string, string>(), now));
        Assert.Null(RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = "" }, now));
        Assert.Null(RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = "bad" }, now));
        Assert.Null(RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = "-3" }, now));
        Assert.Equal(2000, RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = "2" }, now));
        Assert.Equal(1250, RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["retry-after"] = "1.25" }, now));
        Assert.Equal(3000, RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = now.AddSeconds(3).ToString("R") }, now));
        Assert.Equal(0, RequestQueue.ParseRetryAfterMs(new Dictionary<string, string> { ["Retry-After"] = now.AddSeconds(-5).ToString("R") }, now));

        Assert.Equal(1100, RequestQueue.ComputeRateLimitDelayMs(0, 1100, 0, 150, _ => 150));
        Assert.Equal(1100, RequestQueue.ComputeRateLimitDelayMs(0, 1100, 1000, 150, _ => 150));
        Assert.Equal(4000, RequestQueue.ComputeRateLimitDelayMs(0, 1100, 4000, 150, _ => 150));
        Assert.Equal(1800, RequestQueue.ComputeRateLimitDelayMs(0, 1800, 1000, 150, _ => 150));
        Assert.Equal(1100, RequestQueue.ComputeRateLimitDelayMs(0, 0, null, 150, _ => 0));
        Assert.Equal(1250, RequestQueue.ComputeRateLimitDelayMs(0, 1100, null, 150, _ => 150));
        Assert.Equal(2200, RequestQueue.ComputeRateLimitDelayMs(1, 1100, null, 150, _ => 0));
        Assert.Equal(4400, RequestQueue.ComputeRateLimitDelayMs(2, 1100, null, 150, _ => 0));
    }

    [Fact]
    public void IsRestrictedSessionToken_matches_bot_and_external_claims()
    {
        Assert.False(Session.IsRestrictedSessionToken(null));
        Assert.False(Session.IsRestrictedSessionToken("not-a-jwt"));
        Assert.False(Session.IsRestrictedSessionToken(CreateJwtWithVars(null)));
        Assert.False(Session.IsRestrictedSessionToken(CreateJwtWithVars("{\"appname\":\"mybot\"}")));
        Assert.False(Session.IsRestrictedSessionToken(CreateJwtWithVars("{\"shadow\":\"1\"}")));
        Assert.True(Session.IsRestrictedSessionToken(CreateJwtWithVars("{\"appname\":\"mybot\",\"shadow\":\"1\"}")));
        Assert.True(Session.IsRestrictedSessionToken(CreateJwtWithVars("{\"appname\":\"external\"}")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waits_at_most_three_gaps_for_a_quiet_socket(bool firstTryIsRefused)
    {
        using var queue = new RequestQueue();
        var clock = new FakeClock();
        clock.Attach(queue);
        queue.DelayAsyncForTests = async (delayMs, _) =>
        {
            await Task.Yield();
            clock.RecordedDelays.Add(delayMs);
            clock.Advance(delayMs - 100);
            queue.RecordBackendSocketApiActivity();
            clock.Advance(100);
        };
        queue.SetRestrictedHttpSession(true);
        queue.RecordBackendSocketApiActivity();
        var rest = new FakeRestClient();
        rest.AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(
            firstTryIsRefused && rest.CallCount == 1 ? (HttpStatusCode)429 : HttpStatusCode.OK,
            new Dictionary<string, string>(),
            new MemoryStream()));

        using var stream = await queue.SendAsync(new ApiRequest(rest, "POST", "/mezon.api.Mezon/SendChannelMessage", new RequestOptions())).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(firstTryIsRefused ? 2 : 1, rest.CallCount);
        Assert.InRange(clock.RecordedDelays.Sum(), 3300, firstTryIsRefused ? 9900 : 4400);
    }

    [Fact]
    public async Task Sends_a_protobuf_body_with_its_content_type()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var client = new DefaultRestClient($"http://127.0.0.1:{port}");
        var sending = client.SendAsync("POST", "/mezon.api.Mezon/SendChannelMessage", new byte[] { 1, 2, 0xff });

        var request = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using var body = new MemoryStream();
        await request.Request.InputStream.CopyToAsync(body);
        request.Response.Close();

        Assert.Equal(HttpStatusCode.OK, (await sending).StatusCode);
        Assert.Equal("/mezon.api.Mezon/SendChannelMessage", request.Request.Url!.AbsolutePath);
        Assert.Equal("application/proto", request.Request.ContentType);
        Assert.Equal(new byte[] { 1, 2, 0xff }, body.ToArray());
    }

    [Fact]
    public async Task Retries_429_with_RetryAfter_and_backoff_and_invokes_callback()
    {
        using var queue = new RequestQueue();
        var clock = new FakeClock();
        clock.Attach(queue);
        queue.SetRestrictedHttpSession(true);

        var callbacks = new List<IRateLimitInfo>();
        var rest = new FakeRestClient();
        var attempt = 0;
        rest.AsyncResponder = (_, _, _) =>
        {
            attempt++;
            if (attempt == 1)
            {
                return Task.FromResult(new HttpResponse(
                    (HttpStatusCode)429,
                    new Dictionary<string, string> { ["retry-after"] = "2" },
                    new MemoryStream()));
            }

            if (attempt == 2)
            {
                return Task.FromResult(new HttpResponse(
                    (HttpStatusCode)429,
                    new Dictionary<string, string>(),
                    new MemoryStream()));
            }

            return Task.FromResult(new HttpResponse(
                HttpStatusCode.OK,
                new Dictionary<string, string>(),
                new MemoryStream(Encoding.UTF8.GetBytes("ok"))));
        };

        var options = new RequestOptions
        {
            RatelimitCallback = info =>
            {
                callbacks.Add(info);
                return Task.CompletedTask;
            },
        };
        var request = new ApiRequest(rest, "POST", "/mezon.api.Mezon/SendSystemMessage", options);
        using var stream = await queue.SendAsync(request);
        using var reader = new StreamReader(stream);

        Assert.Equal("ok", await reader.ReadToEndAsync());
        Assert.Equal(3, rest.CallCount);
        Assert.Equal(new[] { 2000, 2200 }, clock.RecordedDelays);
        Assert.All(callbacks, c => Assert.Equal(RateLimitBuckets.HttpRetryAfter, c.Bucket));
    }

    [Fact]
    public async Task Exhausts_429_after_3_retries_respects_zero_retries_and_skips_non_429()
    {
        using var queue = new RequestQueue();
        var clock = new FakeClock();
        clock.Attach(queue);

        var rest429 = new FakeRestClient
        {
            AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(
                (HttpStatusCode)429,
                new Dictionary<string, string>(),
                new MemoryStream())),
        };
        var ex = await Assert.ThrowsAsync<HttpException>(() =>
            queue.SendAsync(new ApiRequest(rest429, "POST", "/mezon.api.Mezon/X", new RequestOptions())));
        Assert.Equal((HttpStatusCode)429, ex.HttpCode);
        Assert.Equal(4, rest429.CallCount);
        Assert.Equal(new[] { 1100, 2200, 4400 }, clock.RecordedDelays);

        var restNoRetry = new FakeRestClient
        {
            AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(
                (HttpStatusCode)429,
                new Dictionary<string, string>(),
                new MemoryStream())),
        };
        await Assert.ThrowsAsync<HttpException>(() =>
            queue.SendAsync(new ApiRequest(restNoRetry, "POST", "/mezon.api.Mezon/X", new RequestOptions { MaxRateLimitRetries = 0 })));
        Assert.Equal(1, restNoRetry.CallCount);

        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError })
        {
            var restErr = new FakeRestClient
            {
                AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(
                    status,
                    new Dictionary<string, string>(),
                    new MemoryStream())),
            };
            var err = await Assert.ThrowsAsync<HttpException>(() =>
                queue.SendAsync(new ApiRequest(restErr, "POST", "/mezon.api.Mezon/X", new RequestOptions())));
            Assert.Equal(status, err.HttpCode);
            Assert.Equal(1, restErr.CallCount);
        }
    }

    [Fact]
    public async Task Does_not_retry_non_seekable_multipart_request_and_honors_cancellation()
    {
        using var queue = new RequestQueue();
        var clock = new FakeClock();
        clock.Attach(queue);

        var rest = new FakeRestClient
        {
            AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(
                (HttpStatusCode)429,
                new Dictionary<string, string>(),
                new MemoryStream())),
        };

        var multipart = new MultipartApiRequest(
            rest,
            "POST",
            "/mezon.api.Mezon/UploadAttachmentFile",
            new Dictionary<string, object> { ["file"] = new NonSeekableStream(new byte[] { 1, 2, 3 }) },
            new RequestOptions());
        await Assert.ThrowsAsync<HttpException>(() => queue.SendAsync(multipart));
        Assert.Equal(1, rest.CallCount);

        using var seekableStream = new MemoryStream(new byte[] { 1, 2, 3 });
        var restSeekable = new FakeRestClient();
        var calls = 0;
        restSeekable.AsyncResponder = (_, _, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponse(
                calls == 1 ? (HttpStatusCode)429 : HttpStatusCode.OK,
                new Dictionary<string, string>(),
                new MemoryStream()));
        };
        var multipartSeekable = new MultipartApiRequest(
            restSeekable,
            "POST",
            "/mezon.api.Mezon/UploadAttachmentFile",
            new Dictionary<string, object> { ["file"] = seekableStream },
            new RequestOptions());
        using var _ = await queue.SendAsync(multipartSeekable);
        Assert.Equal(2, restSeekable.CallCount);

        using var cts = new CancellationTokenSource();
        queue.DelayAsyncForTests = (_, ct) =>
        {
            cts.Cancel();
            return Task.FromCanceled(ct);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.SendAsync(new ApiRequest(rest, "POST", "/mezon.api.Mezon/X", new RequestOptions { CancelToken = cts.Token })));
    }

    [Fact]
    public async Task Paces_restricted_HTTP_after_completion_and_cold_path_socket_without_slowing_hot_path_or_unrestricted()
    {
        var transporter = new ImmediateApiTransporter();
        var rest = new FakeRestClient();
        var sendTimes = new List<long>();
        var clock = new FakeClock();
        var callIndex = 0;
        rest.AsyncResponder = (_, _, _) =>
        {
            sendTimes.Add(clock.NowMs);
            callIndex++;
            if (callIndex == 1)
            {
                clock.Advance(400);
            }

            return Task.FromResult(new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream()));
        };

        var callbacks = new List<string>();
        var options = new MezonSocketClientOptions
        {
            RestClientProvider = _ => rest,
            NetworkTransportProvider = _ => transporter,
            DefaultRatelimitCallback = info =>
            {
                callbacks.Add(info.Bucket);
                return Task.CompletedTask;
            },
        };

        using var socketClient = await SocketTestDoubles.CreateLoggedInSocketClientAsync(options, transporter);
        await socketClient.ConnectAsync();
        socketClient.RequestQueue.SetRestrictedHttpSession(true);
        clock.Attach(socketClient.RequestQueue);

        using (await socketClient.SendAsync("POST", "/mezon.api.Mezon/One"))
        {
        }

        using (await socketClient.SendAsync("POST", "/mezon.api.Mezon/Two"))
        {
        }

        Assert.Equal(1500, sendTimes[1] - sendTimes[0]);
        Assert.Contains(RateLimitBuckets.HttpRestrictedPerSecond, callbacks);

        clock.Advance(2000);
        await socketClient.SendApiAsync("SendChannelMessage", new ChannelMessageSend(), ChannelMessageAck.Parser);
        await socketClient.SendApiAsync("GenerateMeetToken", new GenerateMeetTokenRequest(), GenerateMeetTokenResponse.Parser);
        await socketClient.SendApiAsync("GetStreamPlayback", new GetStreamPlaybackRequest(), GetStreamPlaybackResponse.Parser);
        await socketClient.SendApiAsync("GenerateCDNSignature", new GenerateCDNSignatureRequest(), GenerateCDNSignatureResponse.Parser);

        var beforeAfterHot = clock.NowMs;
        using (await socketClient.SendAsync("POST", "/mezon.api.Mezon/AfterHot"))
        {
        }

        Assert.Equal(beforeAfterHot, sendTimes[2]);

        clock.Advance(2000);
        var beforeColdPair = clock.NowMs;
        await socketClient.SendApiAsync("CreateChannelDesc", new CreateChannelDescRequest(), Mezon.Net.Internal.Api.ChannelDescription.Parser);
        await socketClient.ListChannelVoiceUsersAsync(1, 2, 0);
        Assert.Equal(beforeColdPair, clock.NowMs);

        using (await socketClient.SendAsync("POST", "/mezon.api.Mezon/AfterCold"))
        {
        }

        Assert.Equal(beforeColdPair + 1100, sendTimes[3]);

        socketClient.RequestQueue.SetRestrictedHttpSession(false);
        var beforeUnrestricted = clock.NowMs;
        using (await socketClient.SendAsync("POST", "/mezon.api.Mezon/Unrestricted"))
        {
        }

        Assert.Equal(beforeUnrestricted, sendTimes[4]);
    }

    [Fact]
    public async Task Serializes_concurrent_restricted_HTTP_across_429_and_isolates_instances()
    {
        using var queueA = new RequestQueue();
        using var queueB = new RequestQueue();
        var clockA = new FakeClock();
        var clockB = new FakeClock();
        clockA.Attach(queueA);
        clockB.Attach(queueB);
        queueA.SetRestrictedHttpSession(true);
        queueB.SetRestrictedHttpSession(true);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<(string Endpoint, long At)>();
        var firstAttempt = 0;

        var restA = new FakeRestClient
        {
            AsyncResponder = async (_, endpoint, _) =>
            {
                lock (order)
                {
                    order.Add((endpoint, clockA.NowMs));
                }

                if (endpoint.EndsWith("/First", StringComparison.Ordinal))
                {
                    firstAttempt++;
                    if (firstAttempt == 1)
                    {
                        firstEntered.TrySetResult(true);
                        await gate.Task;
                        return new HttpResponse((HttpStatusCode)429, new Dictionary<string, string>(), new MemoryStream());
                    }
                }

                return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream());
            },
        };

        var restB = new FakeRestClient
        {
            AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream())),
        };

        var t1 = queueA.SendAsync(new ApiRequest(restA, "POST", "/mezon.api.Mezon/First", new RequestOptions()));
        await firstEntered.Task;
        var t2 = queueA.SendAsync(new ApiRequest(restA, "POST", "/mezon.api.Mezon/Second", new RequestOptions()));

        var bStart = clockB.NowMs;
        using (await queueB.SendAsync(new ApiRequest(restB, "POST", "/mezon.api.Mezon/Other", new RequestOptions())))
        {
        }

        Assert.Equal(bStart, clockB.NowMs);

        gate.TrySetResult(true);
        using var s1 = await t1;
        using var s2 = await t2;

        Assert.Equal(
            new[]
            {
                ("/mezon.api.Mezon/First", 1_000_000L),
                ("/mezon.api.Mezon/First", 1_001_100L),
                ("/mezon.api.Mezon/Second", 1_002_200L),
            },
            order);
    }

    [Fact]
    public async Task GetHealthyEndpointAsync_does_not_retry_429_and_bot_login_sets_restricted_session()
    {
        var rest = new FakeRestClient
        {
            AsyncResponder = (_, endpoint, _) =>
            {
                if (endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponse((HttpStatusCode)429, new Dictionary<string, string>(), new MemoryStream()));
                }

                var session = TestJwt.CreateSession(TimeSpan.FromHours(1), "sid", apiUrl: "https://api.example.test");
                return Task.FromResult(new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(session.ToByteArray())));
            },
        };

        var options = new MezonSocketClientOptions
        {
            RestClientProvider = _ => rest,
            NetworkTransportProvider = _ => new FakeNetworkTransporter(),
        };

        using var apiClient = new MezonApiClient(_ => rest, options);
        await Assert.ThrowsAsync<HttpException>(() => apiClient.GetHealthyEndpointAsync("cred", 3));
        Assert.Equal(1, rest.CallCount);

        using var client = new MezonClient(options);
        Assert.True(await client.LoginAsBotInternalAsync(123, "secret", autoRefreshSession: false));
        var socketApi = Assert.IsAssignableFrom<MezonApiClient>(client.ApiClient);
        Assert.True(socketApi.RequestQueue.IsRestrictedHttpSession);

        await client.LogoutAsync();
        Assert.False(socketApi.RequestQueue.IsRestrictedHttpSession);

        var userJwt = CreateJwtWithVars(null);
        var userSession = Session.Restore(new Mezon.Net.Internal.Api.Session
        {
            Token = userJwt,
            RefreshToken = userJwt,
            SessionId = "u",
            ApiUrl = "https://api.example.test",
            TcpUrl = "127.0.0.1:9000",
        });
        Assert.True(await client.LoginAsync(userSession));
        Assert.False(socketApi.RequestQueue.IsRestrictedHttpSession);

        var externalJwt = CreateJwtWithVars("{\"appname\":\"external\"}");
        var externalSession = Session.Restore(new Mezon.Net.Internal.Api.Session
        {
            Token = externalJwt,
            RefreshToken = externalJwt,
            SessionId = "e",
            ApiUrl = "https://api.example.test",
            TcpUrl = "127.0.0.1:9000",
        });
        Assert.True(await client.LoginAsync(externalSession));
        Assert.True(socketApi.RequestQueue.IsRestrictedHttpSession);
    }

    [Fact]
    public async Task Extends_wait_when_cold_path_socket_fires_during_429_backoff()
    {
        using var queue = new RequestQueue();
        var clock = new FakeClock();
        clock.Attach(queue);
        queue.SetRestrictedHttpSession(true);

        var delayCall = 0;
        clock.OnDelay = _ =>
        {
            delayCall++;
            if (delayCall == 1)
            {
                clock.Advance(1500);
                queue.RecordBackendSocketApiActivity();
                clock.Advance(-1500);
            }
        };

        var attempt = 0;
        var rest = new FakeRestClient
        {
            AsyncResponder = (_, _, _) =>
            {
                attempt++;
                return Task.FromResult(new HttpResponse(
                    attempt == 1 ? (HttpStatusCode)429 : HttpStatusCode.OK,
                    attempt == 1 ? new Dictionary<string, string> { ["Retry-After"] = "2" } : new Dictionary<string, string>(),
                    new MemoryStream()));
            },
        };

        using var _ = await queue.SendAsync(new ApiRequest(rest, "POST", "/mezon.api.Mezon/X", new RequestOptions()));
        Assert.Equal(new[] { 2000, 600 }, clock.RecordedDelays);
    }
}
