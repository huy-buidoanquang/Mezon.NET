using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Mezon.Net.Abstractions;

namespace Mezon.Net.Client.Tests.Helpers;

/// <summary>REST client double: answers each request with the bytes returned by <see cref="Responder"/> (null = 404).</summary>
internal sealed class FakeRestClient : IRestClient
{
    private int _callCount;

    public Func<string, string, byte[]?> Responder { get; set; } = (_, _) => null;
    public Func<string, string, CancellationToken, Task<HttpResponse>>? AsyncResponder { get; set; }
    public int ResponseDelayMs { get; set; }
    public int CallCount => Volatile.Read(ref _callCount);
    public Dictionary<string, string> Headers { get; } = new();
    public ConcurrentQueue<RecordedRestRequest> Requests { get; } = new();

    public void SetHeader(string key, string value) => Headers[key] = value;

    public void SetCancelToken(CancellationToken cancelToken)
    {
    }

    public Task<HttpResponse> SendAsync(string method, string endpoint, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
        => RespondAsync(method, endpoint, cancelToken, requestHeaders);

    public Task<HttpResponse> SendAsync(string method, string endpoint, string json, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
        => RespondAsync(method, endpoint, cancelToken, requestHeaders);

    public Task<HttpResponse> SendAsync(string method, string endpoint, IReadOnlyDictionary<string, object> multipartParams, CancellationToken cancelToken, bool headerOnly = false, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders = null)
        => RespondAsync(method, endpoint, cancelToken, requestHeaders);

    private async Task<HttpResponse> RespondAsync(string method, string endpoint, CancellationToken cancelToken, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? requestHeaders)
    {
        Interlocked.Increment(ref _callCount);
        var headerSnapshot = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (requestHeaders != null)
        {
            foreach (var pair in requestHeaders)
            {
                headerSnapshot[pair.Key] = pair.Value.ToArray();
            }
        }

        Requests.Enqueue(new RecordedRestRequest(method, endpoint, headerSnapshot));
        if (ResponseDelayMs > 0)
        {
            await Task.Delay(ResponseDelayMs, cancelToken);
        }

        if (AsyncResponder != null)
        {
            return await AsyncResponder(method, endpoint, cancelToken);
        }

        var body = Responder(method, endpoint);
        return body == null
            ? new HttpResponse(HttpStatusCode.NotFound, new Dictionary<string, string>(), new MemoryStream())
            : new HttpResponse(HttpStatusCode.OK, new Dictionary<string, string>(), new MemoryStream(body));
    }

    public void Dispose()
    {
    }
}

internal sealed class RecordedRestRequest
{
    public RecordedRestRequest(string method, string endpoint, IReadOnlyDictionary<string, string[]> headers)
    {
        Method = method;
        Endpoint = endpoint;
        Headers = headers;
    }

    public string Method { get; }
    public string Endpoint { get; }
    public IReadOnlyDictionary<string, string[]> Headers { get; }
}

internal static class TestJwt
{
    /// <summary>Unsigned JWT with the claims <see cref="Session"/> reads (exp, uid, usn).</summary>
    public static string Create(DateTimeOffset expiresAt, string userId = "1", string username = "bot")
    {
        var header = Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}");
        var payload = Encode($"{{\"exp\":{expiresAt.ToUnixTimeSeconds()},\"uid\":\"{userId}\",\"usn\":\"{username}\"}}");
        return $"{header}.{payload}.";
    }

    public static Mezon.Net.Internal.Api.Session CreateSession(
        TimeSpan lifetime,
        string sessionId,
        string tcpUrl = "127.0.0.1:9000",
        string wsUrl = "127.0.0.1:9000",
        string apiUrl = "")
        => new()
        {
            SessionId = sessionId,
            Token = Create(DateTimeOffset.UtcNow.Add(lifetime)),
            RefreshToken = Create(DateTimeOffset.UtcNow.AddDays(1)),
            TcpUrl = tcpUrl,
            WsUrl = wsUrl,
            ApiUrl = apiUrl,
        };

    private static string Encode(string json)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
