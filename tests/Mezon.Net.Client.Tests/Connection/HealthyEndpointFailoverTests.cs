using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using Google.Protobuf;
using Mezon.Net.Abstractions;
using Mezon.Net.Client.Tests.Helpers;
using Mezon.Net.Core;
using Mezon.Net.Logging;

namespace Mezon.Net.Client.Tests.Connection;

public sealed class HealthyEndpointFailoverTests
{
    private const string AppAuthenticateEndpoint = "/v2/apps/authenticate/token";

    [Theory]
    [InlineData("sock.mezon.ai", 1)]
    [InlineData("sock.mezon.ai:443", 1)]
    [InlineData("SOCK.MEZON.AI.", 1)]
    [InlineData("wss://sock.mezon.ai:443/ws", 1)]
    [InlineData("sock2.mezon.ai", 2)]
    [InlineData("sock2.mezon.ai:4433", 2)]
    [InlineData("https://SOCK2.MEZON.AI:443/", 2)]
    [InlineData("sock3.mezon.ai", 3)]
    [InlineData("sock3.mezon.ai:443", 3)]
    [InlineData("sock3.mezon.ai:badport/ws", 3)]
    [InlineData("  wss://sock3.mezon.ai:443/ws  ", 3)]
    [InlineData("dev-mezon-sock.nccsoft.vn:4433", 0)]
    [InlineData("127.0.0.1:9000", 0)]
    [InlineData("custom.example.com:443", 0)]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData(null, 0)]
    public void ResolveEndpointId_maps_known_and_unknown_hosts(string? hostOrEndpoint, int expectedId)
    {
        Assert.Equal(expectedId, HealthyEndpointResolver.ResolveEndpointId(hostOrEndpoint));
    }

    [Fact]
    public void BuildEndpointPath_includes_current_endpoint_id_and_optional_parameters()
    {
        Assert.Equal(
            "/v2/healthy/endpoint?current_endpoint_id=3",
            HealthyEndpointResolver.BuildEndpointPath(3));

        Assert.Equal(
            "/v2/healthy/endpoint?current_endpoint_id=0",
            HealthyEndpointResolver.BuildEndpointPath(0));

        Assert.Equal(
            "/v2/healthy/endpoint?current_endpoint_id=3&reason_code=2",
            HealthyEndpointResolver.BuildEndpointPath(3, reasonCode: 2));

        Assert.Equal(
            "/v2/healthy/endpoint?current_endpoint_id=2&reason_code=5&geo_ip=US%20CA",
            HealthyEndpointResolver.BuildEndpointPath(2, reasonCode: 5, geoIp: " US CA "));
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_sends_query_and_bearer_header_and_updates_session_preserving_tokens()
    {
        var rest = new FakeRestClient
        {
            Responder = (method, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        "sid-initial",
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443",
                        apiUrl: "https://api.mezon.ai").ToByteArray();
                }

                if (method == "GET" && endpoint == "/v2/healthy/endpoint?current_endpoint_id=3&reason_code=1&geo_ip=VN")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"user_id\":\"1\",\"api_url\":\"https://api2.mezon.ai\",\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"sid-healthy\"}");
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");
        var before = sessions.CurrentSession();
        ISession? refreshedSession = null;
        sessions.SessionRefreshed += s =>
        {
            refreshedSession = s;
            return Task.CompletedTask;
        };

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai", reasonCode: 1, geoIp: "VN");

        Assert.True(resolution.CalledGateway);
        Assert.True(resolution.EndpointChanged);
        Assert.False(resolution.Renewed);

        var healthyRequest = Assert.Single(rest.Requests, r => r.Endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal));
        Assert.Equal("GET", healthyRequest.Method);
        Assert.Equal("/v2/healthy/endpoint?current_endpoint_id=3&reason_code=1&geo_ip=VN", healthyRequest.Endpoint);
        Assert.Equal("Bearer sid-initial", Assert.Single(healthyRequest.Headers["Authorization"]));
        Assert.Equal("application/json", Assert.Single(healthyRequest.Headers["Accept"]));

        var after = sessions.CurrentSession();
        Assert.Same(after, refreshedSession);
        Assert.Equal("https://api2.mezon.ai", after.ApiUrl);
        Assert.Equal("sock.mezon.ai:443", after.WsUrl);
        Assert.Equal("sock.mezon.ai:443", after.TcpUrl);
        Assert.Equal("sid-initial", after.SessionId);
        Assert.Equal(before.AuthToken, after.AuthToken);
        Assert.Equal(before.RefreshToken, after.RefreshToken);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        Assert.Equal(before.RefreshExpiresAt, after.RefreshExpiresAt);
        Assert.Equal(before.Username, after.Username);
        Assert.Equal(before.UserId, after.UserId);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_falls_back_to_auth_token_and_preserves_non_returned_fields()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        sessionId: string.Empty,
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443",
                        apiUrl: "https://api.mezon.ai").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"wsUrl\":\"sock2.mezon.ai:443\",\"tcpUrl\":\"sock2.mezon.ai:443\"}");
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");
        var before = sessions.CurrentSession();

        var resolution = await sessions.TryResolveHealthyEndpointAsync(failedHostOrEndpoint: null);

        Assert.True(resolution.EndpointChanged);
        var healthyRequest = Assert.Single(rest.Requests, r => r.Endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal));
        Assert.Equal($"Bearer {before.AuthToken}", Assert.Single(healthyRequest.Headers["Authorization"]));

        var after = sessions.CurrentSession();
        Assert.Equal("https://api.mezon.ai", after.ApiUrl);
        Assert.Equal("sock2.mezon.ai:443", after.WsUrl);
        Assert.Equal("sock2.mezon.ai:443", after.TcpUrl);
        Assert.Equal(string.Empty, after.SessionId);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_wraps_custom_ISession_and_updates_endpoints()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) => endpoint == "/v2/healthy/endpoint?current_endpoint_id=3"
                ? Encoding.UTF8.GetBytes("{\"api_url\":\"https://api-alt.mezon.ai\",\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"sid-rotated\"}")
                : null,
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(new TestSession("sid-custom", "sock3.mezon.ai:443"));

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.EndpointChanged);
        var updated = sessions.CurrentSession();
        Assert.Equal("https://api-alt.mezon.ai", updated.ApiUrl);
        Assert.Equal("sock.mezon.ai:443", updated.TcpUrl);
        Assert.Equal("sock.mezon.ai:443", updated.WsUrl);
        Assert.Equal("sid-rotated", updated.SessionId);
        Assert.Equal("sid-custom", updated.AuthToken);
        Assert.False(updated.IsExpired());
        Assert.False(updated.IsExpiredSoon(30));
        Assert.False(updated.IsRefreshExpired());
        Assert.False(updated.IsRefreshExpiredSoon(30));
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_enforces_cooldown_between_calls()
    {
        var healthyCalls = 0;
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                }

                if (endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal))
                {
                    var call = Interlocked.Increment(ref healthyCalls);
                    var target = call == 1 ? "sock.mezon.ai:443" : "sock2.mezon.ai:443";
                    return Encoding.UTF8.GetBytes($"{{\"ws_url\":\"{target}\",\"tcp_url\":\"{target}\"}}");
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error))
        {
            HealthyEndpointMinIntervalMs = 200,
        };
        await sessions.LoginAsync(42, "secret");

        var first = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");
        var second = await sessions.TryResolveHealthyEndpointAsync("sock.mezon.ai");

        Assert.True(first.CalledGateway);
        Assert.True(first.EndpointChanged);
        Assert.False(second.CalledGateway);
        Assert.False(second.EndpointChanged);
        Assert.Equal(1, Volatile.Read(ref healthyCalls));

        await Task.Delay(250);
        var third = await sessions.TryResolveHealthyEndpointAsync("sock.mezon.ai");

        Assert.True(third.CalledGateway);
        Assert.True(third.EndpointChanged);
        Assert.Equal(2, Volatile.Read(ref healthyCalls));
        Assert.Equal("sock2.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task TryResolveHealthyEndpoint_401_and_403_fall_back_to_EnsureFreshAsync(HttpStatusCode rejectedStatus)
    {
        var authCalls = 0;
        var rest = new FakeRestClient
        {
            AsyncResponder = (_, endpoint, _) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    var n = Interlocked.Increment(ref authCalls);
                    var host = n == 1 ? "sock3.mezon.ai:443" : "sock.mezon.ai:443";
                    var body = TestJwt.CreateSession(TimeSpan.FromHours(1), $"sid-{n}", host, host).ToByteArray();
                    return Task.FromResult(new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body)));
                }

                if (endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponse(rejectedStatus, new Dictionary<string, string>(), new MemoryStream()));
                }

                return Task.FromResult(new HttpResponse(HttpStatusCode.NotFound, new Dictionary<string, string>(), new MemoryStream()));
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.True(resolution.Renewed);
        Assert.True(resolution.EndpointChanged);
        Assert.Equal(2, Volatile.Read(ref authCalls));
        Assert.Equal("sid-2", sessions.CurrentSession().SessionId);
        Assert.Equal("sock.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_401_with_failing_fallback_refresh_does_not_throw()
    {
        var authCalls = 0;
        var rest = new FakeRestClient
        {
            AsyncResponder = (_, endpoint, _) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    if (Interlocked.Increment(ref authCalls) == 1)
                    {
                        var body = TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                        return Task.FromResult(new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body)));
                    }

                    return Task.FromResult(new HttpResponse(HttpStatusCode.BadGateway, new Dictionary<string, string>(), new MemoryStream()));
                }

                if (endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponse(HttpStatusCode.Unauthorized, new Dictionary<string, string>(), new MemoryStream()));
                }

                return Task.FromResult(new HttpResponse(HttpStatusCode.NotFound, new Dictionary<string, string>(), new MemoryStream()));
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.False(resolution.Renewed);
        Assert.False(resolution.EndpointChanged);
        Assert.Equal("sid-1", sessions.CurrentSession().SessionId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{not-json")]
    [InlineData("{\"user_id\":\"1\"}")]
    public async Task TryResolveHealthyEndpoint_handles_invalid_or_empty_payloads_safely(string body)
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                }

                if (endpoint.StartsWith("/v2/healthy/endpoint", StringComparison.Ordinal))
                {
                    return Encoding.UTF8.GetBytes(body);
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.False(resolution.EndpointChanged);
        Assert.Equal("sock3.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_skips_gateway_when_session_has_no_credential()
    {
        var rest = new FakeRestClient();
        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.False(resolution.CalledGateway);
        Assert.Equal(0, rest.CallCount);
    }

    [Fact]
    public async Task Initial_ConnectAsync_fails_over_from_timed_out_sock3_to_healthy_sock()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        sessionId: string.Empty,
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443",
                        apiUrl: "https://api.mezon.ai").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"api_url\":\"https://api.mezon.ai\",\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"AAASN-gateway-session-id\"}");
                }

                return null;
            },
        };

        var transport = new FakeNetworkTransporter
        {
            ConnectWithEndpointHandler = async (host, _, _, ct) =>
            {
                if (host == "sock3.mezon.ai")
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
            },
        };

        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000, connectionTimeoutMs: 250);
        options.RestClientProvider = _ => rest;
        await using var client = new MezonClient(options);
        client.SetReconnectDelayForTests(50);

        Assert.True(await client.LoginAsBotInternalAsync(42, "secret", autoRefreshSession: true));
        var botJwt = client.CurrentSession.AuthToken;
        await client.ConnectAsync();

        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        Assert.Equal(new[] { "sock3.mezon.ai", "sock.mezon.ai" }, transport.ConnectHosts.ToArray());
        Assert.Equal(new string?[] { botJwt, botJwt }, transport.ConnectTokens.ToArray());
        Assert.Equal(string.Empty, client.CurrentSession.SessionId);
        Assert.Equal("sock.mezon.ai:443", client.CurrentSession.TcpUrl);
        Assert.Contains(rest.Requests, r => r.Endpoint == "/v2/healthy/endpoint?current_endpoint_id=3");
    }

    [Fact]
    public async Task Initial_ConnectAsync_fails_over_from_SocketException_on_sock3_to_healthy_sock()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        "sid-1",
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\"}");
                }

                return null;
            },
        };

        var transport = new FakeNetworkTransporter
        {
            ConnectWithEndpointHandler = (host, _, _, _) =>
                host == "sock3.mezon.ai"
                    ? Task.FromException(new SocketException((int)SocketError.TimedOut))
                    : Task.CompletedTask,
        };

        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000, connectionTimeoutMs: 2_000);
        options.RestClientProvider = _ => rest;
        await using var client = new MezonClient(options);

        Assert.True(await client.LoginAsBotInternalAsync(42, "secret", autoRefreshSession: true));
        await client.ConnectAsync();

        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        Assert.Equal(new[] { "sock3.mezon.ai", "sock.mezon.ai" }, transport.ConnectHosts.ToArray());
    }

    [Fact]
    public async Task Mid_session_reconnect_fails_over_from_sock3_to_healthy_sock()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        "sid-1",
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"sid-healthy\"}");
                }

                return null;
            },
        };

        var transport = new FakeNetworkTransporter();
        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000);
        options.RestClientProvider = _ => rest;
        await using var client = new MezonClient(options);
        client.SetReconnectDelayForTests(30);

        Assert.True(await client.LoginAsBotInternalAsync(42, "secret", autoRefreshSession: true));
        await client.ConnectAsync();

        transport.TriggerClosed(new SocketException((int)SocketError.ConnectionReset));

        var deadline = Environment.TickCount64 + 5000;
        while ((transport.ConnectHosts.Count < 2 || client.ConnectionState != ConnectionState.Connected) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        Assert.Equal(new[] { "sock3.mezon.ai", "sock.mezon.ai" }, transport.ConnectHosts.Take(2).ToArray());
        Assert.Equal(new string?[] { "sid-1", "sid-1" }, transport.ConnectTokens.Take(2).ToArray());
    }

    [Fact]
    public async Task Mid_session_heartbeat_timeout_triggers_healthy_endpoint_failover()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        "sid-1",
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\"}");
                }

                return null;
            },
        };

        var transport = new FakeNetworkTransporter();
        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 120);
        options.RestClientProvider = _ => rest;
        await using var client = new MezonClient(options);
        client.SetReconnectDelayForTests(40);

        Assert.True(await client.LoginAsBotInternalAsync(42, "secret", autoRefreshSession: true));
        await client.ConnectAsync();
        transport.AutoRespondToHeartbeat = false;

        var deadline = Environment.TickCount64 + 5000;
        while (transport.ConnectHosts.Count < 2 && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        transport.AutoRespondToHeartbeat = true;
        Assert.Equal(new[] { "sock3.mezon.ai", "sock.mezon.ai" }, transport.ConnectHosts.Take(2).ToArray());
    }

    [Fact]
    public async Task Failed_ConnectAsync_on_timeout_stops_background_loop_and_allows_clean_retry()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) => endpoint == AppAuthenticateEndpoint
                ? TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray()
                : null,
        };

        var failFirstAttempt = true;
        var transport = new FakeNetworkTransporter
        {
            ConnectWithEndpointHandler = async (_, _, _, ct) =>
            {
                if (Volatile.Read(ref failFirstAttempt))
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
            },
        };

        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000, connectionTimeoutMs: 200);
        options.RestClientProvider = _ => rest;
        await using var client = new MezonClient(options);
        client.SetReconnectDelayForTests(20);
        var reconnectStopped = false;
        client.ReconnectStopped += _ =>
        {
            reconnectStopped = true;
            return Task.CompletedTask;
        };

        Assert.True(await client.LoginAsBotInternalAsync(42, "secret", autoRefreshSession: true));
        await Assert.ThrowsAsync<TimeoutException>(() => client.ConnectAsync());

        Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
        Assert.False(reconnectStopped);

        var attemptsAfterFailure = transport.ConnectHosts.Count;
        await Task.Delay(150);
        Assert.Equal(attemptsAfterFailure, transport.ConnectHosts.Count);

        Volatile.Write(ref failFirstAttempt, false);
        await client.ConnectAsync();

        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        Assert.False(reconnectStopped);
    }

    [Fact]
    public async Task Cancelled_ConnectAsync_stops_background_loop_and_allows_clean_retry()
    {
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockConnect = true;
        var transport = new FakeNetworkTransporter
        {
            ConnectWithEndpointHandler = async (_, _, _, ct) =>
            {
                if (Volatile.Read(ref blockConnect))
                {
                    connectEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
            },
        };

        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000, connectionTimeoutMs: 10_000);
        var socketClient = await SocketTestDoubles.CreateLoggedInSocketClientAsync(options, transport);
        await using var client = new MezonClient(options, socketClient);
        client.SetReconnectDelayForTests(20);
        var reconnectStopped = false;
        client.ReconnectStopped += _ =>
        {
            reconnectStopped = true;
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var connectTask = client.ConnectAsync(cts.Token);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        var cancelledEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(cts.Token, cancelledEx.CancellationToken);
        Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
        Assert.False(reconnectStopped);

        Volatile.Write(ref blockConnect, false);
        await client.ConnectAsync();
        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
    }

    [Fact]
    public async Task ConnectAsync_while_already_connected_throws_without_disconnecting_active_session()
    {
        var transport = new FakeNetworkTransporter();
        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000);
        var socketClient = await SocketTestDoubles.CreateLoggedInSocketClientAsync(options, transport);
        await using var client = new MezonClient(options, socketClient);

        await client.ConnectAsync();
        Assert.Equal(ConnectionState.Connected, client.ConnectionState);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync());
        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
    }

    [Fact]
    public void IsEndpointFailoverCandidate_classifies_transport_and_non_transport_exceptions()
    {
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new TimeoutException()));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new SocketException((int)SocketError.TimedOut)));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new WebSocketException(WebSocketError.Faulted)));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new HttpRequestException("connect error")));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new IOException("eof")));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new AuthenticationException("tls")));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new NetworkTransportException("handshake")));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new MezonConnectionException("connect")));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new SocketClosedException(1006)));
        Assert.True(MezonClient.IsEndpointFailoverCandidate(new AggregateException(new SocketException((int)SocketError.ConnectionRefused))));

        Assert.False(MezonClient.IsEndpointFailoverCandidate(null));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new InvalidOperationException("bad state")));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new NetworkTransportUnauthorizationException()));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new MezonAuthenticationException("bad auth")));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new SocketClosedException(4006)));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new SocketClosedException(4014)));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new WebSocketException(WebSocketError.ConnectionClosedPrematurely, new SocketClosedException(4006))));
        Assert.False(MezonClient.IsEndpointFailoverCandidate(new AggregateException(
            new SocketException((int)SocketError.TimedOut),
            new NetworkTransportUnauthorizationException())));
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_returns_unchanged_when_gateway_returns_same_endpoint()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        "sid-1",
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443",
                        apiUrl: "https://api.mezon.ai").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"api_url\":\"https://api.mezon.ai\",\"ws_url\":\"sock3.mezon.ai:443\",\"tcp_url\":\"sock3.mezon.ai:443\",\"session_id\":\"sid-1\"}");
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");
        var refreshedRaised = false;
        sessions.SessionRefreshed += _ =>
        {
            refreshedRaised = true;
            return Task.CompletedTask;
        };

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.False(resolution.EndpointChanged);
        Assert.False(refreshedRaised);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_returns_default_when_disposed()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) => endpoint == AppAuthenticateEndpoint
                ? TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray()
                : null,
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");
        await sessions.DisposeAsync();

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.False(resolution.CalledGateway);
        Assert.False(resolution.EndpointChanged);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_propagates_caller_cancellation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rest = new FakeRestClient
        {
            AsyncResponder = async (_, endpoint, ct) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    var body = TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                    return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));
                }

                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");

        using var cts = new CancellationTokenSource();
        var task = sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai", cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_does_not_overwrite_newer_session_applied_concurrently()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rest = new FakeRestClient
        {
            AsyncResponder = async (_, endpoint, ct) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    var body = TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-1", "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                    return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));
                }

                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                var json = Encoding.UTF8.GetBytes("{\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\"}");
                return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(json));
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");

        var resolveTask = sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var pushed = new Session(TestJwt.CreateSession(TimeSpan.FromHours(1), "sid-pushed", "sock2.mezon.ai:443", "sock2.mezon.ai:443"));
        await sessions.ApplyPushedSessionAsync(pushed);
        release.TrySetResult();

        var resolution = await resolveTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(resolution.CalledGateway);
        Assert.Same(pushed, sessions.CurrentSession());
        Assert.Equal("sock2.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }

    [Fact]
    public async Task ConnectAsync_with_cancelable_token_completes_and_already_cancelled_token_throws()
    {
        var transport = new FakeNetworkTransporter();
        var options = SocketTestDoubles.CreateOptions(transport, heartbeatMs: 60_000);
        var socketClient = await SocketTestDoubles.CreateLoggedInSocketClientAsync(options, transport);
        await using var client = new MezonClient(options, socketClient);

        using var activeCts = new CancellationTokenSource();
        await client.ConnectAsync(activeCts.Token);
        Assert.Equal(ConnectionState.Connected, client.ConnectionState);
        await client.DisconnectAsync();

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(cancelledCts.Token));
        Assert.Equal(ConnectionState.Disconnected, client.ConnectionState);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_bot_session_ignores_gateway_session_id_even_when_endpoint_unchanged()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    return TestJwt.CreateSession(
                        TimeSpan.FromHours(1),
                        sessionId: string.Empty,
                        tcpUrl: "sock3.mezon.ai:443",
                        wsUrl: "sock3.mezon.ai:443",
                        apiUrl: "https://api.mezon.ai").ToByteArray();
                }

                if (endpoint == "/v2/healthy/endpoint?current_endpoint_id=3")
                {
                    return Encoding.UTF8.GetBytes(
                        "{\"api_url\":\"https://api.mezon.ai\",\"ws_url\":\"sock3.mezon.ai:443\",\"tcp_url\":\"sock3.mezon.ai:443\",\"session_id\":\"AAASN-should-not-replace-bot-jwt\"}");
                }

                return null;
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        await sessions.LoginAsync(42, "secret");
        var refreshedRaised = false;
        sessions.SessionRefreshed += _ =>
        {
            refreshedRaised = true;
            return Task.CompletedTask;
        };

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.False(resolution.EndpointChanged);
        Assert.False(refreshedRaised);
        Assert.Equal(string.Empty, sessions.CurrentSession().SessionId);
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_user_session_with_session_id_adopts_rotated_session_id()
    {
        var rest = new FakeRestClient
        {
            Responder = (_, endpoint) => endpoint == "/v2/healthy/endpoint?current_endpoint_id=3"
                ? Encoding.UTF8.GetBytes(
                    "{\"api_url\":\"https://api.mezon.ai\",\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\",\"session_id\":\"AAASN-rotated-user-sid\"}")
                : null,
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error));
        var userSession = new Session(TestJwt.CreateSession(
            TimeSpan.FromHours(1),
            sessionId: "AAASN-initial-user-sid",
            tcpUrl: "sock3.mezon.ai:443",
            wsUrl: "sock3.mezon.ai:443",
            apiUrl: "https://api.mezon.ai"));
        await sessions.LoginAsync(userSession);

        var resolution = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");

        Assert.True(resolution.CalledGateway);
        Assert.True(resolution.EndpointChanged);
        Assert.Equal("AAASN-rotated-user-sid", sessions.CurrentSession().SessionId);
        Assert.Equal("sock.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }

    [Fact]
    public void IsWithinCooldown_does_not_overflow_on_long_uptime_linux_timestamps()
    {
        const long linuxFrequency = 1_000_000_000L;
        const long over106DaysTicks = 10_000_000_000_000_000L;

        Assert.False(SessionManager<MezonApiClientOptions>.IsWithinCooldown(over106DaysTicks, linuxFrequency, 15_000));
        Assert.True(SessionManager<MezonApiClientOptions>.IsWithinCooldown(10_000_000_000L, linuxFrequency, 15_000));
        Assert.False(SessionManager<MezonApiClientOptions>.IsWithinCooldown(15_000_000_000L, linuxFrequency, 15_000));
        Assert.False(SessionManager<MezonApiClientOptions>.IsWithinCooldown(-1, linuxFrequency, 15_000));
        Assert.False(SessionManager<MezonApiClientOptions>.IsWithinCooldown(1_000, linuxFrequency, 0));
    }

    [Fact]
    public async Task TryResolveHealthyEndpoint_caller_cancellation_does_not_burn_cooldown()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var rest = new FakeRestClient
        {
            AsyncResponder = async (_, endpoint, ct) =>
            {
                if (endpoint == AppAuthenticateEndpoint)
                {
                    var body = TestJwt.CreateSession(TimeSpan.FromHours(1), string.Empty, "sock3.mezon.ai:443", "sock3.mezon.ai:443").ToByteArray();
                    return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));
                }

                if (Interlocked.Increment(ref callCount) == 1)
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                var json = Encoding.UTF8.GetBytes("{\"ws_url\":\"sock.mezon.ai:443\",\"tcp_url\":\"sock.mezon.ai:443\"}");
                return new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(json));
            },
        };

        var sessions = new SessionManager<MezonApiClientOptions>(
            new MezonSocketClientOptions { RestClientProvider = _ => rest },
            new LogManager(LogLevel.Error))
        {
            HealthyEndpointMinIntervalMs = 60_000,
        };
        await sessions.LoginAsync(42, "secret");

        using var cts = new CancellationTokenSource();
        var first = sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai", cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(2)));

        var second = await sessions.TryResolveHealthyEndpointAsync("sock3.mezon.ai");
        Assert.True(second.CalledGateway);
        Assert.True(second.EndpointChanged);
        Assert.Equal("sock.mezon.ai:443", sessions.CurrentSession().TcpUrl);
    }
}
