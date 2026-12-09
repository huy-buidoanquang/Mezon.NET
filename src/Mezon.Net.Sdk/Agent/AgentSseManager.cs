using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mezon.Net.Sdk.Agent
{
    public sealed class AgentSseSessionEvent
    {
        public string EventType { get; set; } = string.Empty;
        public string RawResponse { get; set; } = string.Empty;
        public string? EventId { get; set; }
    }

    /// <summary>
    ///     Long-lived Agent SSE client. Authentication matches mezon-sdk: <c>appid</c> and <c>token</c> query fields
    ///     on <c>api/sse/metadata</c>. Reconnects send <c>Last-Event-ID</c> when events carry an <c>id:</c> field and
    ///     close streams that go silent after keepalives (half-open detection).
    /// </summary>
    public sealed class AgentSseManager : IDisposable, IAsyncDisposable
    {
        public const int DefaultReconnectDelayMs = 3000;
        public const int MaxReconnectDelayMs = 30000;
        public const int DefaultIdleTimeoutSeconds = 45;

        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly Uri _endpoint;
        private readonly int _maxReconnectAttempts;
        private readonly int _reconnectDelayMs;
        private readonly TimeSpan _idleTimeout;
        private readonly Random _jitter = new Random();
        private readonly object _gate = new object();
        private string? _lastEventId;
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private int _disposed;

        public event Func<AgentSseSessionEvent, Task>? MessageReceived;

        public string? LastEventId
        {
            get => Volatile.Read(ref _lastEventId);
            set => Volatile.Write(ref _lastEventId, NormalizeEventId(value));
        }

        public AgentSseManager(
            string baseUrl,
            long appId,
            string token,
            HttpClient? httpClient = null,
            int maxReconnectAttempts = 0,
            int reconnectDelayMs = DefaultReconnectDelayMs)
            : this(
                baseUrl,
                appId,
                token,
                httpClient,
                maxReconnectAttempts,
                reconnectDelayMs,
                TimeSpan.FromSeconds(DefaultIdleTimeoutSeconds),
                initialLastEventId: null)
        {
        }

        public AgentSseManager(
            string baseUrl,
            long appId,
            string token,
            HttpClient? httpClient,
            int maxReconnectAttempts,
            int reconnectDelayMs,
            TimeSpan idleTimeout,
            string? initialLastEventId = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("Agent event URL is required.", nameof(baseUrl));
            }

            if (appId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(appId));
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new ArgumentException("Agent token is required.", nameof(token));
            }

            if (reconnectDelayMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(reconnectDelayMs));
            }

            if (idleTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(idleTimeout));
            }

            _endpoint = BuildEndpoint(baseUrl, appId, token);
            _maxReconnectAttempts = maxReconnectAttempts;
            _reconnectDelayMs = reconnectDelayMs;
            _idleTimeout = idleTimeout;
            _lastEventId = NormalizeEventId(initialLastEventId);
            if (httpClient is null)
            {
#if NET6_0_OR_GREATER
                var handler = new SocketsHttpHandler
                {
                    ResponseDrainTimeout = TimeSpan.Zero,
                    MaxResponseDrainSize = 0,
                };
                _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
#else
                _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
#endif
                _ownsHttp = true;
            }
            else
            {
                _http = httpClient;
            }
        }

        public static Uri BuildEndpoint(string baseUrl, long appId, string token)
        {
            var url = baseUrl.TrimEnd('/');
            var separator = url.IndexOf('?') >= 0 ? "&" : "?";
            var built = url + "/api/sse/metadata" + separator
                + "appid=" + Uri.EscapeDataString(appId.ToString())
                + "&token=" + Uri.EscapeDataString(token);
            return new Uri(built);
        }

        public static int CalculateReconnectDelayMs(int attempt, int baseDelayMs, int jitterMs)
        {
            if (attempt < 0)
            {
                attempt = 0;
            }

            if (jitterMs < 0)
            {
                jitterMs = 0;
            }

            var shift = Math.Min(attempt, 16);
            long scaled = (long)baseDelayMs << shift;
            if (scaled > MaxReconnectDelayMs || scaled <= 0)
            {
                scaled = MaxReconnectDelayMs;
            }

            return (int)scaled + jitterMs;
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    throw new ObjectDisposedException(nameof(AgentSseManager));
                }

                if (_loop is { IsCompleted: false })
                {
                    return Task.CompletedTask;
                }

                _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _loop = Task.Run(() => RunAsync(_cts.Token));
                return Task.CompletedTask;
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            var attempt = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var opened = false;
                try
                {
                    opened = await ReadOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    opened = false;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (opened)
                {
                    attempt = 0;
                }

                if (_maxReconnectAttempts > 0 && attempt >= _maxReconnectAttempts)
                {
                    break;
                }

                int jitter;
                lock (_jitter)
                {
                    jitter = _jitter.Next(0, 1000);
                }

                var delay = CalculateReconnectDelayMs(attempt, _reconnectDelayMs, jitter);
                attempt++;
                try
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        private async Task<bool> ReadOnceAsync(CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _endpoint);
            request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            var lastEventId = Volatile.Read(ref _lastEventId);
            if (!string.IsNullOrEmpty(lastEventId))
            {
                request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
            }

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(4096);
            using var decoder = new AgentSseDecoder();
            var keepAlives = 0;
            long lastKeepAlive = 0;
            long lastKeepAliveGap = 0;
            var hadOtherEvent = false;

            void RecordKeepAlive()
            {
                var now = Stopwatch.GetTimestamp();
                if (keepAlives == 1 || (keepAlives > 1 && !hadOtherEvent))
                {
                    lastKeepAliveGap = now - lastKeepAlive;
                }

                lastKeepAlive = now;
                hadOtherEvent = false;
                keepAlives++;
            }

            void OnEvent(ReadOnlyMemory<byte> sseEventType, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> sseEventId)
            {
                if (IsKeepAliveEvent(sseEventType.Span))
                {
                    RecordKeepAlive();
                }
                else
                {
                    hadOtherEvent = true;
                }

                Dispatch(sseEventType, payload, sseEventId);
            }

            Action onComment = RecordKeepAlive;
            Action<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> onEvent = OnEvent;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    int read;
                    if (keepAlives < 2)
                    {
                        read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var gapTicks = (long)(lastKeepAliveGap * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
                        var idle = TimeSpan.FromTicks(Math.Max(_idleTimeout.Ticks, 3 * gapTicks));
                        using var silence = new CancellationTokenSource(idle);
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);
                        try
                        {
                            read = await stream.ReadAsync(buffer, 0, buffer.Length, linked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                        {
                            return true;
                        }
                    }

                    if (read == 0)
                    {
                        return true;
                    }

                    decoder.Push(buffer.AsSpan(0, read), onEvent, onComment);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            return true;
        }

        private void Dispatch(ReadOnlyMemory<byte> sseEventType, ReadOnlyMemory<byte> payload, ReadOnlyMemory<byte> sseEventId)
        {
            string? eventId = null;
            if (sseEventId.Length > 0)
            {
                eventId = NormalizeEventId(Encoding.UTF8.GetString(sseEventId.Span));
                if (eventId is not null)
                {
                    Volatile.Write(ref _lastEventId, eventId);
                }
            }

            var handler = MessageReceived;
            if (handler is null || payload.Length == 0)
            {
                return;
            }

            var bytes = payload.Span;
            Span<char> typeBuffer = stackalloc char[64];
            var eventType = sseEventType.Length > 0
                ? Encoding.UTF8.GetString(sseEventType.Span)
                : AgentSseDecoder.TryReadEventType(bytes, typeBuffer, out var written)
                    ? new string(typeBuffer.Slice(0, written))
                    : string.Empty;
            var raw = Encoding.UTF8.GetString(bytes);
            var evt = new AgentSseSessionEvent
            {
                EventType = eventType,
                RawResponse = raw,
                EventId = eventId,
            };

            var pending = handler(evt);
            if (pending.IsFaulted || !pending.IsCompleted)
            {
                _ = ObserveAsync(pending);
            }
        }

        internal static bool IsKeepAliveEvent(ReadOnlySpan<byte> sseEventType)
        {
            return EqualsAsciiIgnoreCase(sseEventType, "heartbeat"u8)
                || EqualsAsciiIgnoreCase(sseEventType, "ping"u8)
                || EqualsAsciiIgnoreCase(sseEventType, "keepalive"u8)
                || EqualsAsciiIgnoreCase(sseEventType, "keep-alive"u8);
        }

        private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> lowerAscii)
        {
            if (value.Length != lowerAscii.Length)
            {
                return false;
            }

            for (var i = 0; i < value.Length; i++)
            {
                var b = value[i];
                if (b >= (byte)'A' && b <= (byte)'Z')
                {
                    b = (byte)(b + 32);
                }

                if (b != lowerAscii[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string? NormalizeEventId(string? value)
        {
            if (string.IsNullOrEmpty(value) || value!.Length > 256)
            {
                return null;
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsControl(value[i]))
                {
                    return null;
                }
            }

            return value;
        }

        private static async Task ObserveAsync(Task pending)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A subscriber failure must not tear down the stream.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Task? loop;
            CancellationTokenSource? cts;
            lock (_gate)
            {
                cts = _cts;
                loop = _loop;
                cts?.Cancel();
                _cts = null;
            }

            if (loop is { IsCompleted: false })
            {
                try
                {
                    loop.GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // The reconnect loop is best-effort during synchronous disposal.
                }
            }

            cts?.Dispose();
            if (_ownsHttp)
            {
                _http.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Task? loop;
            CancellationTokenSource? cts;
            lock (_gate)
            {
                cts = _cts;
                loop = _loop;
                cts?.Cancel();
                _cts = null;
            }

            if (loop is not null)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The reconnect loop is best-effort during shutdown.
                }
            }

            cts?.Dispose();
            if (_ownsHttp)
            {
                _http.Dispose();
            }
        }
    }
}
