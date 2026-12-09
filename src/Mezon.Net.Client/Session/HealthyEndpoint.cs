using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mezon.Net.Client
{
    internal sealed class HealthyEndpointPayload
    {
        public HealthyEndpointPayload(string? apiUrl, string? wsUrl, string? tcpUrl, string? sessionId, string? userId)
        {
            ApiUrl = apiUrl;
            WsUrl = wsUrl;
            TcpUrl = tcpUrl;
            SessionId = sessionId;
            UserId = userId;
        }

        public string? ApiUrl { get; }
        public string? WsUrl { get; }
        public string? TcpUrl { get; }
        public string? SessionId { get; }
        public string? UserId { get; }

        public bool HasAnyEndpointData =>
            !string.IsNullOrWhiteSpace(ApiUrl)
            || !string.IsNullOrWhiteSpace(WsUrl)
            || !string.IsNullOrWhiteSpace(TcpUrl)
            || !string.IsNullOrWhiteSpace(SessionId);

        public static async Task<HealthyEndpointPayload?> ParseAsync(Stream stream, CancellationToken cancellationToken)
        {
            if (stream == null)
            {
                return null;
            }

            if (stream.CanSeek && stream.Length == 0)
            {
                return null;
            }

            using var document = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new HealthyEndpointPayload(
                apiUrl: ReadString(root, "api_url", "apiUrl"),
                wsUrl: ReadString(root, "ws_url", "wsUrl"),
                tcpUrl: ReadString(root, "tcp_url", "tcpUrl"),
                sessionId: ReadString(root, "session_id", "sessionId"),
                userId: ReadString(root, "user_id", "userId"));
        }

        private static string? ReadString(JsonElement root, string snakeName, string camelName)
        {
            if (TryReadNonEmptyString(root, snakeName, out var value))
            {
                return value;
            }

            if (TryReadNonEmptyString(root, camelName, out value))
            {
                return value;
            }

            return null;
        }

        private static bool TryReadNonEmptyString(JsonElement root, string propertyName, out string? value)
        {
            if (root.TryGetProperty(propertyName, out var element) && element.ValueKind == JsonValueKind.String)
            {
                var raw = element.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    value = raw!.Trim();
                    return true;
                }
            }

            value = null;
            return false;
        }
    }

    internal readonly struct HealthyEndpointResolution
    {
        public HealthyEndpointResolution(bool endpointChanged, bool renewed, bool calledGateway)
        {
            EndpointChanged = endpointChanged;
            Renewed = renewed;
            CalledGateway = calledGateway;
        }

        public bool EndpointChanged { get; }
        public bool Renewed { get; }
        public bool CalledGateway { get; }
    }

    internal static class HealthyEndpointResolver
    {
        internal static int ResolveEndpointId(string? hostOrEndpoint)
        {
            var host = ExtractHost(hostOrEndpoint);
            if (string.IsNullOrEmpty(host))
            {
                return 0;
            }

            if (string.Equals(host, "sock.mezon.ai", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (string.Equals(host, "sock2.mezon.ai", StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }

            if (string.Equals(host, "sock3.mezon.ai", StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            return 0;
        }

        internal static string ExtractHost(string? hostOrEndpoint)
        {
            if (string.IsNullOrWhiteSpace(hostOrEndpoint))
            {
                return string.Empty;
            }

            var value = hostOrEndpoint!.Trim();
            if (value.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                {
                    return uri.Host.TrimEnd('.');
                }
            }
            else if (Uri.TryCreate($"tcp://{value}", UriKind.Absolute, out var syntheticUri) && !string.IsNullOrWhiteSpace(syntheticUri.Host))
            {
                return syntheticUri.Host.TrimEnd('.');
            }

            var slashIndex = value.IndexOf('/');
            if (slashIndex >= 0)
            {
                value = value.Substring(0, slashIndex);
            }

            var colonIndex = value.IndexOf(':');
            if (colonIndex >= 0)
            {
                value = value.Substring(0, colonIndex);
            }

            return value.Trim().TrimEnd('.');
        }

        internal static string BuildEndpointPath(int currentEndpointId, int? reasonCode = null, string? geoIp = null)
        {
            var sb = new StringBuilder(64);
            sb.Append("/v2/healthy/endpoint?current_endpoint_id=");
            sb.Append(currentEndpointId.ToString(CultureInfo.InvariantCulture));
            if (reasonCode.HasValue)
            {
                sb.Append("&reason_code=");
                sb.Append(reasonCode.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(geoIp))
            {
                sb.Append("&geo_ip=");
                sb.Append(Uri.EscapeDataString(geoIp!.Trim()));
            }

            return sb.ToString();
        }
    }
}
