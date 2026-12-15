using System;
using System.Threading;
using System.Threading.Tasks;
using Mezon.Net.Abstractions;
using Mezon.Net.Core;
using Mezon.Net.Core.Abstractions;
using Mezon.Net.Logging;

namespace Mezon.Net.Client
{
    public abstract partial class BaseMezonClient : IMezonClient
    {
        internal readonly AsyncEvent<Func<LogMessage, Task>> _logEvent = new AsyncEvent<Func<LogMessage, Task>>();
        public event Func<LogMessage, Task> Log { add { _logEvent.Add(value); } remove { _logEvent.Remove(value); } }

        public event Func<Task> LoggedIn { add { _loggedInEvent.Add(value); } remove { _loggedInEvent.Remove(value); } }
        private readonly AsyncEvent<Func<Task>> _loggedInEvent = new AsyncEvent<Func<Task>>();

        public event Func<Task> LoggedOut { add { _loggedOutEvent.Add(value); } remove { _loggedOutEvent.Remove(value); } }
        private readonly AsyncEvent<Func<Task>> _loggedOutEvent = new AsyncEvent<Func<Task>>();

        internal readonly AsyncEvent<Func<string, string, double, Task>> _apiSentRequestEvent = new AsyncEvent<Func<string, string, double, Task>>();
        /// <summary>
        ///     Fired when a REST request is sent to the API. First parameter is the HTTP method,
        ///     second is the endpoint, and third is the time taken to complete the request.
        /// </summary>
        public event Func<string, string, double, Task> ApiSentRequestEvent { add { _apiSentRequestEvent.Add(value); } remove { _apiSentRequestEvent.Remove(value); } }

        private readonly Logger _logger;
        protected readonly SemaphoreSlim StateLock;
        private bool _isFirstLogin, _isDisposed;

        private readonly SessionManager<MezonApiClientOptions> _sessionManager;

        protected ISessionManager<MezonApiClientOptions> SessionManager => _sessionManager;

        internal SessionManager<MezonApiClientOptions> Sessions => _sessionManager;

        protected readonly MezonApiClientOptions Options;

        internal IMezonApiClient ApiClient { get; }

        internal LogManager LogManager { get; }
        /// <summary>
        ///     Gets the login state of the client.
        /// </summary>
        public LoginState LoginState { get; private set; }

        public TokenType TokenType => ApiClient.TokenType;

        public virtual ConnectionState ConnectionState => ConnectionState.Disconnected;

        internal BaseMezonClient(MezonApiClientOptions options, IMezonApiClient apiClient)
        {
            Options = options;
            ApiClient = apiClient;

            LogManager = new LogManager(Options.LogLevel);
            LogManager.Message += async msg => await _logEvent.InvokeAsync(msg).ConfigureAwait(false);
            _logger = LogManager.CreateLogger("MezonClient");

            StateLock = new SemaphoreSlim(1, 1);
            _isFirstLogin = Options.DisplayInitialLog;
            _sessionManager = new SessionManager<MezonApiClientOptions>(options, LogManager);

            if (apiClient is MezonSocketClient socketClient)
            {
                socketClient.ConfigureSessionAccessor(() => _sessionManager.CurrentSession());
                _sessionManager.AttachSocket(socketClient, () => socketClient.ConnectionState == ConnectionState.Connected);
            }

            if (apiClient is MezonApiClient restApiClient)
            {
                _sessionManager.SessionRefreshed += session =>
                {
                    if (!string.IsNullOrWhiteSpace(session.ApiUrl))
                    {
                        restApiClient.ConfigureApiBasePath(session.ApiUrl!);
                    }

                    restApiClient.UpdateAuthToken(session.AuthToken);
                    if (Session.IsRestrictedSessionToken(session.AuthToken))
                    {
                        restApiClient.RequestQueue.SetRestrictedHttpSession(true);
                    }
                    return Task.CompletedTask;
                };
            }

            ApiClient.ApiSentRequestEvent += async (method, endpoint, millis) => await _logger.DebugAsync($"{method} {endpoint}: {millis} ms").ConfigureAwait(false);
            ApiClient.ApiSentRequestEvent += (method, endpoint, millis) => _apiSentRequestEvent.InvokeAsync(method, endpoint, millis);
        }

        public virtual async Task<bool> LoginAsync(ISession session)
        {
            await StateLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await _sessionManager.LoginAsync(session).ConfigureAwait(false);
                if (_sessionManager.CurrentSession().IsExpired())
                {
                    return false;
                }

                var authToken = _sessionManager.CurrentSession().AuthToken;
                await LoginInternalAsync(TokenType, authToken, Session.IsRestrictedSessionToken(authToken)).ConfigureAwait(false);
                return true;
            }
            catch (MezonException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                StateLock.Release();
            }
        }

        public virtual Task<bool> LoginAsync()
        {
            var session = _sessionManager.CurrentSession();
            return string.IsNullOrEmpty(session.AuthToken)
                ? Task.FromResult(false)
                : LoginAsync(session);
        }

        internal virtual async Task LoginInternalAsync(TokenType tokenType, string token, bool isRestrictedSession = false)
        {
            if (_isFirstLogin)
            {
                _isFirstLogin = false;
                await LogManager.WriteInitialLog().ConfigureAwait(false);
            }

            if (LoginState != LoginState.LoggedOut)
            {
                // The session manager already holds the new session; only reset the API client state.
                await LogoutInternalAsync(clearSession: false).ConfigureAwait(false);
            }

            LoginState = LoginState.LoggingIn;

            try
            {
                ApiClient.ConfigureApiBasePath(_sessionManager.CurrentSession().ApiUrl ?? string.Empty);
                await ApiClient.LoginAsync(tokenType, token).ConfigureAwait(false);
                if (ApiClient is MezonApiClient restApiClient)
                {
                    restApiClient.RequestQueue.SetRestrictedHttpSession(isRestrictedSession);
                }
                LoginState = LoginState.LoggedIn;
            }
            catch
            {
                await LogoutInternalAsync().ConfigureAwait(false);
                throw;
            }

            await _loggedInEvent.InvokeAsync().ConfigureAwait(false);
        }

        public async Task LogoutAsync()
        {
            await StateLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await LogoutInternalAsync().ConfigureAwait(false);
            }
            finally
            {
                StateLock.Release();
            }
        }

        internal virtual Task LogoutInternalAsync() => LogoutInternalAsync(clearSession: true);

        private async Task LogoutInternalAsync(bool clearSession)
        {
            if (LoginState == LoginState.LoggedOut)
            {
                return;
            }

            LoginState = LoginState.LoggingOut;

            if (clearSession)
            {
                await _sessionManager.LogoutAsync().ConfigureAwait(false);
            }

            await ApiClient.LogoutAsync().ConfigureAwait(false);
            LoginState = LoginState.LoggedOut;

            await _loggedOutEvent.InvokeAsync().ConfigureAwait(false);
        }

        /// <inheritdoc />
        Task IMezonClient.ConnectAsync()
            => Task.CompletedTask;
        /// <inheritdoc />
        Task IMezonClient.DisconnectAsync()
            => Task.CompletedTask;

        internal virtual void Dispose(bool disposing)
        {
            if (!_isDisposed)
            {
                (ApiClient as IDisposable)?.Dispose();
                StateLock?.Dispose();
                _isDisposed = true;
            }
        }

        /// <inheritdoc />
        public void Dispose() => Dispose(true);

        internal virtual async ValueTask DisposeAsync(bool disposing)
        {
            if (!_isDisposed)
            {
                if (_sessionManager is IAsyncDisposable asyncSessionManager)
                {
                    await asyncSessionManager.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    _sessionManager.Dispose();
                }

                // The API client owns the socket transport, request queue and HTTP client.
                if (ApiClient is IAsyncDisposable asyncApiClient)
                {
                    await asyncApiClient.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    (ApiClient as IDisposable)?.Dispose();
                }

                StateLock?.Dispose();
                _isDisposed = true;
            }
        }

        public ValueTask DisposeAsync() => DisposeAsync(true);
    }
}
