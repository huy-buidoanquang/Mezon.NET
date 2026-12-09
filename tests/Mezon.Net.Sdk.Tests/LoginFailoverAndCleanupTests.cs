using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Mezon.Net.Abstractions;
using Mezon.Net.Core;
using Mezon.Net.Core.Abstractions;
using Mezon.Net.Internal.Api;
using Mezon.Net.Internal.Realtime;
using Xunit;
using static Mezon.Net.Core.Abstractions.IMezonNetworkTransporter;

namespace Mezon.Net.Sdk.Tests
{
    public sealed class LoginFailoverAndCleanupTests
    {
        private const string AppAuthenticateEndpoint = "/v2/apps/authenticate/token";

        [Fact]
        public async Task LoginAsync_fails_over_from_dead_sock3_to_healthy_sock_on_initial_login()
        {
            var rest = new StubRestClient((method, endpoint, _) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return Task.FromResult(Ok(CreateSession(string.Empty, "sock3.mezon.ai:443").ToByteArray()));
                }

                if (method == "GET" && endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Task.FromResult(Ok(Encoding.UTF8.GetBytes(
                        "{\"api_url\":\"https://api.mezon.ai\",\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"AAASN-gateway-sid\"}")));
                }

                return Task.FromResult(NotFound());
            });

            var transport = new StubTransporter
            {
                ConnectHandler = async (host, ct) =>
                {
                    if (host == "sock3.mezon.ai")
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                },
            };

            var options = CreateOptions(rest, transport, connectionTimeoutMs: 250);
            await using var client = new MezonClient(options);
            var readyCount = 0;
            client.Ready += () =>
            {
                Interlocked.Increment(ref readyCount);
                return Task.CompletedTask;
            };

            var loggedIn = await client.LoginAsync();

            Assert.True(loggedIn);
            Assert.Equal(ConnectionState.Connected, client.ConnectionState);
            Assert.Equal(1, Volatile.Read(ref readyCount));
            Assert.Equal(new[] { "sock3.mezon.ai", "sock.mezon.ai" }, transport.ConnectHosts.ToArray());
            Assert.Equal(new string?[] { client.AuthToken, client.AuthToken }, transport.ConnectTokens.ToArray());
            Assert.Equal(string.Empty, await client.GetSessionIdAsync());
        }

        [Fact]
        public async Task LoginAsync_timeout_cleans_up_background_loop_and_second_LoginAsync_succeeds()
        {
            var rest = new StubRestClient((_, endpoint, _) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return Task.FromResult(Ok(CreateSession("sid-1", "sock3.mezon.ai:443").ToByteArray()));
                }

                return Task.FromResult(new HttpResponse(HttpStatusCode.ServiceUnavailable, new Dictionary<string, string>(), new MemoryStream()));
            });

            var failConnect = true;
            var transport = new StubTransporter
            {
                ConnectHandler = async (_, ct) =>
                {
                    if (Volatile.Read(ref failConnect))
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                },
            };

            var options = CreateOptions(rest, transport, connectionTimeoutMs: 200);
            await using var client = new MezonClient(options);
            var reconnectStopped = false;
            var readyCount = 0;
            client.ReconnectStopped += _ =>
            {
                reconnectStopped = true;
                return Task.CompletedTask;
            };
            client.Ready += () =>
            {
                Interlocked.Increment(ref readyCount);
                return Task.CompletedTask;
            };

            await Assert.ThrowsAsync<TimeoutException>(() => client.LoginAsync());

            Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
            Assert.False(reconnectStopped);
            Assert.Equal(0, Volatile.Read(ref readyCount));

            var attemptsAfterFailure = transport.ConnectHosts.Count;
            await Task.Delay(150);
            Assert.Equal(attemptsAfterFailure, transport.ConnectHosts.Count);

            Volatile.Write(ref failConnect, false);
            var loggedIn = await client.LoginAsync();

            Assert.True(loggedIn);
            Assert.Equal(ConnectionState.Connected, client.ConnectionState);
            Assert.Equal(1, Volatile.Read(ref readyCount));
            Assert.False(reconnectStopped);
        }

        [Fact]
        public async Task LoginAsync_cancellation_during_connect_cleans_up_and_allows_retry()
        {
            var rest = new StubRestClient((_, endpoint, _) => endpoint == AppAuthenticateEndpoint
                ? Task.FromResult(Ok(CreateSession("sid-1", "127.0.0.1:9000").ToByteArray()))
                : Task.FromResult(NotFound()));

            var enteredConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockConnect = true;
            var transport = new StubTransporter
            {
                ConnectHandler = async (_, ct) =>
                {
                    if (Volatile.Read(ref blockConnect))
                    {
                        enteredConnect.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                },
            };

            var options = CreateOptions(rest, transport, connectionTimeoutMs: 10_000);
            await using var client = new MezonClient(options);
            var reconnectStopped = false;
            client.ReconnectStopped += _ =>
            {
                reconnectStopped = true;
                return Task.CompletedTask;
            };

            using var cts = new CancellationTokenSource();
            var loginTask = client.LoginAsync(cts.Token);
            await enteredConnect.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loginTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
            Assert.False(reconnectStopped);

            Volatile.Write(ref blockConnect, false);
            Assert.True(await client.LoginAsync());
            Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        }

        [Fact]
        public async Task LoginAsync_cancellation_during_post_connect_init_cleans_up_without_firing_Ready()
        {
            var rest = new StubRestClient((_, endpoint, _) => endpoint == AppAuthenticateEndpoint
                ? Task.FromResult(Ok(CreateSession("sid-1", "127.0.0.1:9000").ToByteArray()))
                : Task.FromResult(NotFound()));

            var listClansEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockListClans = true;
            var transport = new StubTransporter
            {
                ApiDelayHandler = async (apiName, ct) =>
                {
                    if (apiName == "ListClanDescs" && Volatile.Read(ref blockListClans))
                    {
                        listClansEntered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                },
            };

            var options = CreateOptions(rest, transport, connectionTimeoutMs: 5_000);
            await using var client = new MezonClient(options);
            var readyCount = 0;
            client.Ready += () =>
            {
                Interlocked.Increment(ref readyCount);
                return Task.CompletedTask;
            };

            using var cts = new CancellationTokenSource();
            var loginTask = client.LoginAsync(cts.Token);
            await listClansEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();

            var cancelledEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loginTask.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(cts.Token, cancelledEx.CancellationToken);
            Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
            Assert.Equal(0, Volatile.Read(ref readyCount));

            Volatile.Write(ref blockListClans, false);
            Assert.True(await client.LoginAsync());
            Assert.Equal(ConnectionState.Connected, client.ConnectionState);
            Assert.Equal(1, Volatile.Read(ref readyCount));
        }

        [Fact]
        public async Task LoginAsync_SocketException_cleans_up_and_second_LoginAsync_succeeds()
        {
            var rest = new StubRestClient((_, endpoint, _) => endpoint == AppAuthenticateEndpoint
                ? Task.FromResult(Ok(CreateSession("sid-1", "sock3.mezon.ai:443").ToByteArray()))
                : Task.FromResult(NotFound()));

            var failConnect = true;
            var transport = new StubTransporter
            {
                ConnectHandler = (_, _) => Volatile.Read(ref failConnect)
                    ? Task.FromException(new SocketException((int)SocketError.ConnectionRefused))
                    : Task.CompletedTask,
            };

            var options = CreateOptions(rest, transport, connectionTimeoutMs: 2_000);
            await using var client = new MezonClient(options);

            await Assert.ThrowsAsync<SocketException>(() => client.LoginAsync());
            Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);

            Volatile.Write(ref failConnect, false);
            Assert.True(await client.LoginAsync());
            Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        }

        private static MezonClientOptions CreateOptions(StubRestClient rest, StubTransporter transport, int connectionTimeoutMs)
            => new(42, "secret")
            {
                RestClientProvider = _ => rest,
                NetworkTransportProvider = _ => transport,
                ConnectionTimeoutInMilliseconds = connectionTimeoutMs,
                HeartbeatIntervalInMilliseconds = 60_000,
                SocketTimeoutInMilliseconds = 1_000,
                ApiTimeoutInMilliseconds = 1_000,
            };

        private static HttpResponse Ok(byte[] body)
            => new(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));

        private static HttpResponse NotFound()
            => new(HttpStatusCode.NotFound, new Dictionary<string, string>(), new MemoryStream());

        private static Internal.Api.Session CreateSession(string sessionId, string socketUrl)
            => new()
            {
                SessionId = sessionId,
                Token = CreateJwt(DateTimeOffset.UtcNow.AddHours(1)),
                RefreshToken = CreateJwt(DateTimeOffset.UtcNow.AddDays(1)),
                TcpUrl = socketUrl,
                WsUrl = socketUrl,
                ApiUrl = "https://api.mezon.ai",
            };

        private static string CreateJwt(DateTimeOffset expiresAt)
        {
            var header = Base64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}");
            var payload = Base64Url($"{{\"exp\":{expiresAt.ToUnixTimeSeconds()},\"uid\":\"42\",\"usn\":\"bot\"}}");
            return $"{header}.{payload}.";
        }

        private static string Base64Url(string json)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private sealed class StubRestClient : IRestClient
        {
            private readonly Func<string, string, CancellationToken, Task<HttpResponse>> _responder;

            public StubRestClient(Func<string, string, CancellationToken, Task<HttpResponse>> responder)
                => _responder = responder;

            public void SetHeader(string key, string value)
            {
            }

            public void SetCancelToken(CancellationToken cancelToken)
            {
            }

            public Task<HttpResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => _responder(method, endpoint, cancelToken);

            public Task<HttpResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => _responder(method, endpoint, cancelToken);

            public Task<HttpResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
                => _responder(method, endpoint, cancelToken);

            public void Dispose()
            {
            }
        }

        private sealed class StubTransporter : IMezonNetworkTransporter
        {
            private CancellationToken _cancelToken;
            private bool _connected;

            public Func<string, CancellationToken, Task>? ConnectHandler { get; set; }
            public Func<string, CancellationToken, Task>? ApiDelayHandler { get; set; }
            public ConcurrentQueue<string> ConnectHosts { get; } = new();
            public ConcurrentQueue<string?> ConnectTokens { get; } = new();

            public Func<MezonMessageType, int, int, ReadOnlyMemory<byte>, ValueTask>? MessageReceived { get; set; }
            public Func<Task>? Opened { get; set; }
            public Func<Exception?, Task>? Closed { get; set; }
            public Func<Exception, Task>? ErrorOccurred { get; set; }

            public void SetHeader(IDictionary<string, string> headers)
            {
            }

            public void SetCancelToken(CancellationToken cancellationToken) => _cancelToken = cancellationToken;

            public async Task ConnectAsync(string host, int? port = 443, string? token = null, bool? useSsl = false, bool? createStatus = false)
            {
                ConnectHosts.Enqueue(host);
                ConnectTokens.Enqueue(token);
                if (ConnectHandler != null)
                {
                    await ConnectHandler(host, _cancelToken);
                }

                _connected = true;
                if (Opened != null)
                {
                    await Opened();
                }
            }

            public Task DisconnectAsync(int closeCode = 1000, string? reason = null)
            {
                _connected = false;
                return Task.CompletedTask;
            }

            public async ValueTask SendAsync(MezonMessageType type, int cid, ReadOnlyMemory<byte> data)
            {
                if (!_connected || MessageReceived == null)
                {
                    return;
                }

                if (type == MezonMessageType.Heartbeat)
                {
                    await MessageReceived(MezonMessageType.Heartbeat, cid, 0, ReadOnlyMemory<byte>.Empty);
                    return;
                }

                if (type == MezonMessageType.Api)
                {
                    var envelope = Envelope.Parser.ParseFrom(data.Span);
                    var apiName = envelope.ApiRequestEvent?.ApiName ?? string.Empty;
                    if (ApiDelayHandler != null)
                    {
                        var delayTask = ApiDelayHandler(apiName, _cancelToken);
                        if (!delayTask.IsCompleted)
                        {
                            _ = ReplyAfterDelayAsync(delayTask, cid, apiName);
                            return;
                        }
                    }

                    await ReplyApiAsync(cid, apiName);
                }
            }

            private async Task ReplyAfterDelayAsync(Task delayTask, int cid, string apiName)
            {
                try
                {
                    await delayTask;
                    await ReplyApiAsync(cid, apiName);
                }
                catch
                {
                }
            }

            private ValueTask ReplyApiAsync(int cid, string apiName)
            {
                if (!_connected || MessageReceived == null)
                {
                    return default;
                }

                var payload = apiName switch
                {
                    "ListClanDescs" => new ClanDescList().ToByteArray(),
                    "ListChannelDescs" => new ChannelDescList().ToByteArray(),
                    _ => Array.Empty<byte>(),
                };

                return MessageReceived(MezonMessageType.Api, cid, 0, payload);
            }

            public void Dispose()
            {
            }
        }
    }
}
