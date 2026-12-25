using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Mezon.Net.Abstractions;
using Mezon.Net.Client;
using Mezon.Net.Core;
using Mezon.Net.Utils;
using Newtonsoft.Json;

namespace Mezon.Net.Queue
{
    /// <summary>
    ///     Lean request pipeline. Socket traffic is throttled by <see cref="TransportRateLimiter"/>;
    ///     the REST path only carries rare auth-bootstrap calls and is sent directly.
    /// </summary>
    internal sealed class RequestQueue : IDisposable, IAsyncDisposable
    {
        internal const string MezonApiPrefix = "/mezon.api.Mezon/";
        internal const int DefaultRetryJitterMs = 150;
        private const int MaxSocketGapWaits = 3;

        private static readonly HashSet<string> AlwaysHotPathApis = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SendChannelMessage",
            "GenerateMeetToken",
            "GetStreamPlayback",
            "GenerateCDNSignature",
        };

        private static readonly object JitterRandomLock = new object();
        private static readonly Random JitterRandom = new Random();

        private readonly SemaphoreSlim _semaphoreLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _httpGate = new SemaphoreSlim(1, 1);
        private CancellationTokenSource _clearToken = new CancellationTokenSource();
        private CancellationToken _parentToken = CancellationToken.None;
        private CancellationTokenSource? _requestCancelTokenSource;
        private CancellationToken _requestCancelToken = CancellationToken.None;
        private readonly TransportRateLimiter _transportLimiter = new TransportRateLimiter();
        private Func<IRateLimitInfo, Task>? _defaultRatelimitCallback;
        private Func<long, long, string, Task>? _sendBypassMessageAsync;
        private long _lastHttpCompletedTicks;
        private long _lastSocketBackendTicks;
        private int _restrictedHttpMinIntervalMs = MezonApiClientOptions.DefaultRestrictedHttpMinIntervalMs;
        private int _maxRateLimitRetries = MezonApiClientOptions.DefaultMaxRateLimitRetries;
        private int _isRestrictedHttpSession;

        internal int RetryJitterMs { get; set; } = DefaultRetryJitterMs;
        internal Func<long>? TimestampProviderForTests { get; set; }
        internal double? TickFrequencyForTests { get; set; }
        internal Func<DateTimeOffset>? UtcNowProviderForTests { get; set; }
        internal Func<int, CancellationToken, Task>? DelayAsyncForTests { get; set; }
        internal bool IsRestrictedHttpSession => Volatile.Read(ref _isRestrictedHttpSession) != 0;

        /// <summary>
        ///     Updates transport rate-limit capacities without replacing the limiter instance.
        /// </summary>
        internal void ConfigureTransportLimits(
            int maxRequestsPerSecond,
            int maxRequestsPerMinute,
            int maxConnectRequestsPerSecond)
        {
            _transportLimiter.Configure(
                maxRequestsPerSecond,
                maxRequestsPerMinute,
                maxConnectRequestsPerSecond);
        }

        /// <summary>
        ///     Sets the client-wide default rate-limit callback applied when a request has none.
        /// </summary>
        internal void SetDefaultRatelimitCallback(Func<IRateLimitInfo, Task>? callback)
        {
            _defaultRatelimitCallback = callback;
        }

        /// <summary>
        ///     Sets the bypass send used by <see cref="IRateLimitInfo.SendBypassMessageAsync"/> in rate-limit callbacks.
        /// </summary>
        internal void SetRateLimitBypassMessage(Func<long, long, string, Task>? sendBypassMessageAsync)
        {
            _sendBypassMessageAsync = sendBypassMessageAsync;
        }

        internal ValueTask EnterTransportAsync(RequestOptions options)
        {
            options.ApplyDefaultRatelimitCallback(_defaultRatelimitCallback);
            return _transportLimiter.EnterAsync(options.CancelToken, options.RatelimitCallback, _sendBypassMessageAsync);
        }

        internal void BeginConnectPhase() => _transportLimiter.BeginConnectPhase();

        internal void EndConnectPhase() => _transportLimiter.EndConnectPhase();

        internal void ResetTransportLimits() => _transportLimiter.Reset();

        public async Task SetCancelTokenAsync(CancellationToken cancelToken)
        {
            await _semaphoreLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _parentToken = cancelToken;
                _requestCancelTokenSource?.Dispose();
                _requestCancelTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancelToken, _clearToken.Token);
                _requestCancelToken = _requestCancelTokenSource.Token;
            }
            finally
            {
                _semaphoreLock.Release();
            }
        }

        public async Task ClearAsync()
        {
            await _semaphoreLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _clearToken?.Cancel();
                _clearToken?.Dispose();
                _clearToken = new CancellationTokenSource();
                _requestCancelTokenSource?.Dispose();
                _requestCancelTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_clearToken.Token, _parentToken);
                _requestCancelToken = _requestCancelTokenSource.Token;
            }
            finally
            {
                _semaphoreLock.Release();
            }
        }

        internal void ConfigureHttpRateLimit(int restrictedHttpMinIntervalMs, int maxRateLimitRetries)
        {
            Volatile.Write(ref _restrictedHttpMinIntervalMs, Math.Max(0, restrictedHttpMinIntervalMs));
            Volatile.Write(ref _maxRateLimitRetries, Math.Max(0, maxRateLimitRetries));
        }

        internal void SetRestrictedHttpSession(bool isRestricted)
            => Volatile.Write(ref _isRestrictedHttpSession, isRestricted ? 1 : 0);

        internal static bool IsAlwaysHotPathApi(string apiName)
            => AlwaysHotPathApis.Contains(apiName);

        internal static bool IsMezonApiEndpoint(string? endpoint)
            => !string.IsNullOrEmpty(endpoint) && endpoint!.IndexOf(MezonApiPrefix, StringComparison.OrdinalIgnoreCase) >= 0;

        internal void RecordBackendSocketApiActivity()
            => UpdateMaxTicks(ref _lastSocketBackendTicks, GetTimestampTicks());

        internal static int? ParseRetryAfterMs(IReadOnlyDictionary<string, string>? headers, DateTimeOffset nowUtc)
        {
            if (headers == null || headers.Count == 0)
            {
                return null;
            }

            if (!headers.TryGetValue("Retry-After", out var raw))
            {
                foreach (var pair in headers)
                {
                    if (string.Equals(pair.Key, "Retry-After", StringComparison.OrdinalIgnoreCase))
                    {
                        raw = pair.Value;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var trimmed = raw.Trim();
            if (double.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                && !double.IsNaN(seconds)
                && !double.IsInfinity(seconds)
                && seconds >= 0)
            {
                var ms = Math.Ceiling(seconds * 1000.0);
                return ms >= int.MaxValue ? int.MaxValue : (int)ms;
            }

            if (DateTimeOffset.TryParse(
                    trimmed,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var retryAt))
            {
                var deltaMs = Math.Ceiling((retryAt - nowUtc).TotalMilliseconds);
                if (deltaMs <= 0)
                {
                    return 0;
                }

                return deltaMs >= int.MaxValue ? int.MaxValue : (int)deltaMs;
            }

            return null;
        }

        internal static int ComputeRateLimitDelayMs(
            int attempt,
            int baseFloorMs,
            int? retryAfterMs,
            int jitterMs,
            Func<int, int>? nextRandom = null)
        {
            var floorMs = Math.Max(MezonApiClientOptions.DefaultRestrictedHttpMinIntervalMs, baseFloorMs);
            if (retryAfterMs.HasValue)
            {
                return Math.Max(floorMs, retryAfterMs.Value);
            }

            var clampedAttempt = Math.Max(0, Math.Min(attempt, 30));
            var backoff = (double)floorMs * Math.Pow(2, clampedAttempt);
            var jitter = 0;
            if (jitterMs > 0)
            {
                var bound = jitterMs == int.MaxValue ? int.MaxValue : jitterMs + 1;
                jitter = nextRandom != null ? nextRandom(bound) : NextJitter(bound);
            }

            var total = backoff + jitter;
            return total >= int.MaxValue ? int.MaxValue : (int)total;
        }

        private static int NextJitter(int maxExclusive)
        {
            lock (JitterRandomLock)
            {
                return JitterRandom.Next(maxExclusive);
            }
        }

        private long GetTimestampTicks()
        {
            var raw = TimestampProviderForTests != null ? TimestampProviderForTests() : Stopwatch.GetTimestamp();
            return raw == 0 ? 1L : raw;
        }

        private double ElapsedMilliseconds(long fromTicks, long toTicks)
        {
            var frequency = TickFrequencyForTests ?? Stopwatch.Frequency;
            return (double)(toTicks - fromTicks) * 1000.0 / frequency;
        }

        private static void UpdateMaxTicks(ref long target, long value)
        {
            while (true)
            {
                var current = Volatile.Read(ref target);
                if (current != 0 && value - current <= 0)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref target, value, current) == current)
                {
                    return;
                }
            }
        }

        private static long MaxTicks(long first, long second)
        {
            if (first == 0)
            {
                return second;
            }

            if (second == 0)
            {
                return first;
            }

            return first - second >= 0 ? first : second;
        }

        private static bool CanRetryRequest(ApiRequest request)
        {
            if (request is not MultipartApiRequest multipart || multipart.MultipartParams == null)
            {
                return true;
            }

            foreach (var value in multipart.MultipartParams.Values)
            {
                if (value is Stream stream && !stream.CanSeek)
                {
                    return false;
                }

                if (value is MultipartFile file && file.Stream != null && !file.Stream.CanSeek)
                {
                    return false;
                }
            }

            return true;
        }

        private Task DelayAsync(int delayMs, CancellationToken cancellationToken)
        {
            if (delayMs <= 0)
            {
                return Task.CompletedTask;
            }

            return DelayAsyncForTests != null
                ? DelayAsyncForTests(delayMs, cancellationToken)
                : Task.Delay(delayMs, cancellationToken);
        }

        private async Task NotifyRateLimitAsync(
            Func<IRateLimitInfo, Task>? callback,
            string bucket,
            int delayMs)
        {
            if (callback == null)
            {
                return;
            }

            var info = new RateLimitInfo
            {
                IsGlobal = true,
                Limit = 1,
                Remaining = 0,
                ResetAfter = TimeSpan.FromMilliseconds(delayMs),
                Bucket = bucket,
                SendBypassMessageAsync = _sendBypassMessageAsync,
            };

            try
            {
                await callback(info).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task WaitForRestrictedSlotAsync(
            int minIntervalMs,
            Func<IRateLimitInfo, Task>? callback,
            CancellationToken cancellationToken,
            bool socketOnly)
        {
            var startedTicks = GetTimestampTicks();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var keepWaiting = ElapsedMilliseconds(startedTicks, GetTimestampTicks()) < (double)MaxSocketGapWaits * minIntervalMs;
                var socketTicks = keepWaiting ? Volatile.Read(ref _lastSocketBackendTicks) : 0;
                var anchor = socketOnly
                    ? socketTicks
                    : MaxTicks(Volatile.Read(ref _lastHttpCompletedTicks), socketTicks);
                if (anchor == 0)
                {
                    return;
                }

                var elapsed = ElapsedMilliseconds(anchor, GetTimestampTicks());
                var remaining = minIntervalMs - elapsed;
                if (remaining <= 0)
                {
                    return;
                }

                var waitMs = remaining >= int.MaxValue ? int.MaxValue : (int)Math.Ceiling(remaining);
                if (waitMs <= 0)
                {
                    return;
                }

                await NotifyRateLimitAsync(callback, RateLimitBuckets.HttpRestrictedPerSecond, waitMs).ConfigureAwait(false);
                await DelayAsync(waitMs, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<Stream> SendAsync(ApiRequest request)
        {
            CancellationTokenSource? createdTokenSource = null;
            var originalRequestToken = request.Options.CancelToken;
            var queueCancelToken = _requestCancelToken;
            CancellationToken callerToken;

            if (originalRequestToken.CanBeCanceled && queueCancelToken.CanBeCanceled)
            {
                createdTokenSource = CancellationTokenSource.CreateLinkedTokenSource(queueCancelToken, originalRequestToken);
                callerToken = createdTokenSource.Token;
            }
            else if (originalRequestToken.CanBeCanceled)
            {
                callerToken = originalRequestToken;
            }
            else
            {
                callerToken = queueCancelToken;
            }

            request.Options.ApplyDefaultRatelimitCallback(_defaultRatelimitCallback);
            var isMezonApiEndpoint = IsMezonApiEndpoint(request.Endpoint);
            var minIntervalMs = Volatile.Read(ref _restrictedHttpMinIntervalMs);
            var paceRestricted = isMezonApiEndpoint
                && Volatile.Read(ref _isRestrictedHttpSession) != 0
                && !request.Options.BypassRateLimiter
                && minIntervalMs > 0;
            var configuredRetries = request.Options.MaxRateLimitRetries ?? Volatile.Read(ref _maxRateLimitRetries);
            var maxRetries = CanRetryRequest(request) ? Math.Max(0, configuredRetries) : 0;
            var gateAcquired = false;

            try
            {
                if (paceRestricted)
                {
                    await _httpGate.WaitAsync(callerToken).ConfigureAwait(false);
                    gateAcquired = true;
                    await WaitForRestrictedSlotAsync(minIntervalMs, request.Options.RatelimitCallback, callerToken, socketOnly: false).ConfigureAwait(false);
                }

                for (var attempt = 0; ; attempt++)
                {
                    callerToken.ThrowIfCancellationRequested();
                    CancellationTokenSource? timeoutCts = null;
                    CancellationTokenSource? attemptLinkedCts = null;
                    var apiTimeoutMs = request.Options.ApiSendTimeout;
                    if (apiTimeoutMs.HasValue && apiTimeoutMs.Value > 0)
                    {
                        timeoutCts = new CancellationTokenSource(apiTimeoutMs.Value);
                        if (callerToken.CanBeCanceled)
                        {
                            attemptLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token);
                            request.Options.CancelToken = attemptLinkedCts.Token;
                        }
                        else
                        {
                            request.Options.CancelToken = timeoutCts.Token;
                        }
                    }
                    else
                    {
                        request.Options.CancelToken = callerToken;
                    }

                    HttpResponse response;
                    try
                    {
                        response = await request.SendAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        attemptLinkedCts?.Dispose();
                        timeoutCts?.Dispose();
                        if (isMezonApiEndpoint)
                        {
                            UpdateMaxTicks(ref _lastHttpCompletedTicks, GetTimestampTicks());
                        }
                    }

                    if (response.StatusCode == (HttpStatusCode)429
                        && attempt < maxRetries
                        && !callerToken.IsCancellationRequested)
                    {
                        var nowUtc = UtcNowProviderForTests != null ? UtcNowProviderForTests() : DateTimeOffset.UtcNow;
                        var retryAfterMs = ParseRetryAfterMs(response.Headers, nowUtc);
                        response.Stream?.Dispose();
                        var delayMs = ComputeRateLimitDelayMs(attempt, minIntervalMs, retryAfterMs, RetryJitterMs);
                        await NotifyRateLimitAsync(request.Options.RatelimitCallback, RateLimitBuckets.HttpRetryAfter, delayMs).ConfigureAwait(false);
                        await DelayAsync(delayMs, callerToken).ConfigureAwait(false);
                        if (paceRestricted)
                        {
                            await WaitForRestrictedSlotAsync(minIntervalMs, request.Options.RatelimitCallback, callerToken, socketOnly: true).ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (response.StatusCode < (HttpStatusCode)200 || response.StatusCode >= (HttpStatusCode)300)
                    {
                        throw BuildHttpException(request, response);
                    }

                    return response.Stream!;
                }
            }
            finally
            {
                request.Options.CancelToken = originalRequestToken;
                if (gateAcquired)
                {
                    _httpGate.Release();
                }

                createdTokenSource?.Dispose();
            }
        }

        private static HttpException BuildHttpException(ApiRequest request, HttpResponse response)
        {
            string? reason = null;

            if (response.Stream != null)
            {
                try
                {
                    if (response.Stream.CanSeek && response.Stream.Length == 0)
                    {
                        return new HttpException(response.StatusCode, request, reason);
                    }

                    using var reader = new StreamReader(response.Stream);
                    var json = reader.ReadToEnd();
                    if (!string.IsNullOrEmpty(json))
                    {
                        var error = JsonConvert.DeserializeObject<MezonErrorResponse>(json, Json.JsonSerializerSettings);
                        reason = error?.Message ?? json;
                    }
                }
                catch
                {
                    // Best-effort error body parsing.
                }
            }

            return new HttpException(response.StatusCode, request, reason);
        }

        public void Dispose()
        {
            _semaphoreLock.Dispose();
            _httpGate.Dispose();
            _clearToken?.Dispose();
            _requestCancelTokenSource?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
