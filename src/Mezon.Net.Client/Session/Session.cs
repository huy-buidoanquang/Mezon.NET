using System;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using Mezon.Net.Abstractions;
using Mezon.Net.Core;
using Newtonsoft.Json.Linq;
using MezonSession = Mezon.Net.Internal.Api.Session;

namespace Mezon.Net.Client
{
    public class Session : ISession
    {
        private const string ExpirationTimeClaim = "exp";
        private const string UserIDClaim = "uid";
        private const string UserNameClaim = "usn";

        public string SessionId { get; private set; }
        public string AuthToken { get; private set; }
        public string RefreshToken { get; private set; }
        public bool Created { get; }
        public long CreatedAt { get; }
        public long ExpiresAt { get; private set; }
        public long RefreshExpiresAt { get; private set; }
        public string? Username { get; private set; }
        public string? UserId { get; private set; }
        public bool IsRemember { get; private set; }
        public string? ApiUrl { get; private set; }
        public string? WsUrl { get; private set; }
        public string? TcpUrl { get; private set; }
        public string? IdToken { get; private set; }

        public Session(MezonSession mezonSession)
        {
            SessionId = mezonSession.SessionId;
            Created = mezonSession.Created;
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ApiUrl = mezonSession.ApiUrl;
            WsUrl = mezonSession.WsUrl;
            TcpUrl = mezonSession.TcpUrl;
            IdToken = mezonSession.IdToken;
            IsRemember = mezonSession.IsRemember;
            AuthToken = mezonSession.Token ?? string.Empty;
            RefreshToken = mezonSession.RefreshToken ?? string.Empty;
            InitializeSession();
        }

        private Session()
        {
            SessionId = string.Empty;
            AuthToken = string.Empty;
            RefreshToken = string.Empty;
            UserId = string.Empty;
            Username = string.Empty;
            ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        private Session(Session source, string? apiUrl, string? wsUrl, string? tcpUrl, string? sessionId)
        {
            SessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId! : source.SessionId;
            AuthToken = source.AuthToken;
            RefreshToken = source.RefreshToken;
            Created = source.Created;
            CreatedAt = source.CreatedAt;
            ExpiresAt = source.ExpiresAt;
            RefreshExpiresAt = source.RefreshExpiresAt;
            Username = source.Username;
            UserId = source.UserId;
            IsRemember = source.IsRemember;
            ApiUrl = !string.IsNullOrWhiteSpace(apiUrl) ? apiUrl : source.ApiUrl;
            WsUrl = !string.IsNullOrWhiteSpace(wsUrl) ? wsUrl : source.WsUrl;
            TcpUrl = !string.IsNullOrWhiteSpace(tcpUrl) ? tcpUrl : source.TcpUrl;
            IdToken = source.IdToken;
        }

        internal Session WithEndpoints(string? apiUrl, string? wsUrl, string? tcpUrl, string? sessionId)
            => new Session(this, apiUrl, wsUrl, tcpUrl, sessionId);

        public void InitializeSession()
        {
            Check.NotNullOrEmpty(AuthToken, nameof(AuthToken));
            Check.NotNullOrEmpty(RefreshToken, nameof(RefreshToken));

            var handler = new JwtSecurityTokenHandler();
            if (!string.IsNullOrEmpty(AuthToken))
            {
                var decodedAuthToken = handler.ReadJwtToken(AuthToken);
                ExpiresAt = long.Parse(decodedAuthToken.Claims.First(c => c.Type == ExpirationTimeClaim).Value);
                UserId = decodedAuthToken.Claims.First(c => c.Type == UserIDClaim).Value;
                Username = decodedAuthToken.Claims.First(c => c.Type == UserNameClaim).Value;
            }
            else
            {
                ExpiresAt = 0;
                UserId = string.Empty;
                Username = string.Empty;
            }

            if (!string.IsNullOrEmpty(RefreshToken))
            {
                var decodedRefreshToken = handler.ReadJwtToken(RefreshToken);
                RefreshExpiresAt = long.Parse(decodedRefreshToken.Claims.First(c => c.Type == ExpirationTimeClaim).Value);
            }
            else
            {
                RefreshExpiresAt = 0;
            }
        }

        public bool IsExpiredSoon(int seconds)
        {
            if (ExpiresAt == 0)
            {
                return false;
            }

            return DateTimeOffset.FromUnixTimeSeconds(ExpiresAt) < DateTimeOffset.UtcNow.AddSeconds(seconds);
        }

        public bool IsRefreshExpiredSoon(int seconds)
        {
            if (RefreshExpiresAt == 0)
            {
                return false;
            }

            return DateTimeOffset.FromUnixTimeSeconds(RefreshExpiresAt) < DateTimeOffset.UtcNow.AddSeconds(seconds);
        }

        public bool IsExpired()
        {
            if (ExpiresAt == 0)
            {
                return false;
            }

            return DateTimeOffset.FromUnixTimeSeconds(ExpiresAt) < DateTimeOffset.UtcNow;
        }

        public bool IsRefreshExpired()
        {
            if (RefreshExpiresAt == 0)
            {
                return false;
            }

            return DateTimeOffset.FromUnixTimeSeconds(RefreshExpiresAt) < DateTimeOffset.UtcNow;
        }

        public static Session Restore(MezonSession authenticationResponse)
        {
            return new Session(authenticationResponse);
        }

        public static Session NullSession()
        {
            return new Session();
        }

        internal static bool IsRestrictedSessionToken(string? authToken)
        {
            if (string.IsNullOrWhiteSpace(authToken))
            {
                return false;
            }

            try
            {
                var handler = new JwtSecurityTokenHandler();
                if (!handler.CanReadToken(authToken))
                {
                    return false;
                }

                var jwt = handler.ReadJwtToken(authToken);
                var payload = JObject.Parse(jwt.Payload.SerializeToJson());
                if (payload["vrs"] is not JObject vars)
                {
                    return false;
                }

                var hasAppName = vars.TryGetValue("appname", StringComparison.Ordinal, out var appNameToken);
                var appName = appNameToken?.Type == JTokenType.Null ? string.Empty : appNameToken?.ToString();
                var hasShadow = vars.ContainsKey("shadow");
                return (hasAppName && hasShadow) || string.Equals(appName, "external", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class EndpointOverriddenSession : ISession
    {
        private readonly ISession _inner;

        public EndpointOverriddenSession(ISession inner, string? apiUrl, string? wsUrl, string? tcpUrl, string? sessionId)
        {
            _inner = inner;
            ApiUrl = !string.IsNullOrWhiteSpace(apiUrl) ? apiUrl : inner.ApiUrl;
            WsUrl = !string.IsNullOrWhiteSpace(wsUrl) ? wsUrl : inner.WsUrl;
            TcpUrl = !string.IsNullOrWhiteSpace(tcpUrl) ? tcpUrl : inner.TcpUrl;
            SessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId! : inner.SessionId;
        }

        public string SessionId { get; }
        public string AuthToken => _inner.AuthToken;
        public string RefreshToken => _inner.RefreshToken;
        public bool Created => _inner.Created;
        public long CreatedAt => _inner.CreatedAt;
        public long ExpiresAt => _inner.ExpiresAt;
        public long RefreshExpiresAt => _inner.RefreshExpiresAt;
        public string? Username => _inner.Username;
        public string? UserId => _inner.UserId;
        public bool IsRemember => _inner.IsRemember;
        public string? ApiUrl { get; }
        public string? WsUrl { get; }
        public string? TcpUrl { get; }
        public string? IdToken => _inner.IdToken;

        public bool IsExpiredSoon(int seconds) => _inner.IsExpiredSoon(seconds);
        public bool IsRefreshExpiredSoon(int seconds) => _inner.IsRefreshExpiredSoon(seconds);
        public bool IsExpired() => _inner.IsExpired();
        public bool IsRefreshExpired() => _inner.IsRefreshExpired();
    }
}
