using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nibbler.Utils
{
    public class AuthenticationHandler : DelegatingHandler
    {
        private const string defaultClientID = "registry-client";

        private readonly string _registry;
        private readonly Uri _registryOrigin;
        private static readonly Uri DockerHubIssuer = new("https://auth.docker.io/token");
        private readonly DockerConfigCredentials _dockerConfigCredentials;
        private readonly bool _push;
        private readonly bool _forceOAuth;
        private readonly string _clientId;
        private readonly ILogger _logger;
        private readonly HttpClient _tokenClient;

        private AuthenticationHeaderValue _authorization;
        private sealed record RefreshToken(Uri Issuer, string Token);
        private RefreshToken _refreshToken;
        private string _scope;
        private string _username;
        private string _password;

        // The injected token client must verify TLS and have automatic redirects disabled.
        public AuthenticationHandler(
            string registry,
            DockerConfigCredentials dockerConfigCredentials,
            bool push,
            ILogger logger,
            HttpClient tokenClient,
            bool forceOauth = false,
            string clientId = null)
        {
            _registry = registry;
            if (!string.IsNullOrEmpty(registry))
                _registryOrigin = new Uri($"https://{registry}");
            _dockerConfigCredentials = dockerConfigCredentials;
            _push = push;
            _logger = logger;
            _tokenClient = tokenClient;
            _forceOAuth = forceOauth;
            _clientId = clientId;
        }

        public void SetCredentials(string username, string password)
        {
            _username = username;
            _password = password;
        }

        internal bool HasCredentials()
        {
            return _username != null && _password != null;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!SameHttpsOrigin(_registryOrigin, request.RequestUri))
            {
                request.Headers.Authorization = null;
                return await base.SendAsync(request, cancellationToken);
            }

            if (_authorization != null)
            {
                request.Headers.Authorization = _authorization;
            }

            var response = await base.SendAsync(request, cancellationToken);
            if ((response.StatusCode != System.Net.HttpStatusCode.Unauthorized
                    && response.StatusCode != System.Net.HttpStatusCode.Forbidden)
                || !response.Headers.WwwAuthenticate.Any()
                || !SameHttpsOrigin(_registryOrigin, response.RequestMessage?.RequestUri ?? request.RequestUri)
                || !SameHttpsOrigin(_registryOrigin, request.RequestUri))
            {
                return response;
            }

            var wwwAuth = response.Headers.WwwAuthenticate.First();
            _logger.LogDebug("Unauthorized, trying to authenticate");
            bool authenticated;
            try
            {
                authenticated = await TrySetAuthorization(wwwAuth);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or JsonException or NotSupportedException)
            {
                throw new InvalidOperationException("Invalid authentication challenge, credentials, or token response.");
            }
            if (authenticated)
            {
                // try again, but with authorization set
                response.Dispose();
                request.Headers.Authorization = _authorization;
                return await base.SendAsync(request, cancellationToken);
            }
            else
            {
                return response;
            }
        }

        private static bool SameHttpsOrigin(Uri origin, Uri destination) =>
            origin != null && destination?.IsAbsoluteUri == true &&
            origin.Scheme == Uri.UriSchemeHttps && destination.Scheme == Uri.UriSchemeHttps &&
            destination.UserInfo.Length == 0 && origin.Port == destination.Port &&
            string.Equals(origin.IdnHost, destination.IdnHost, StringComparison.OrdinalIgnoreCase);

        private static bool SameEndpoint(Uri endpoint, Uri realm) =>
            SameHttpsOrigin(endpoint, realm) && endpoint.UserInfo.Length == 0 &&
            endpoint.Fragment.Length == 0 && realm.Fragment.Length == 0 &&
            string.Equals(endpoint.PathAndQuery, realm.PathAndQuery, StringComparison.Ordinal);

        private bool IsTrustedIssuer(Uri realm)
        {
            if (_dockerConfigCredentials?.TryGetTokenEndpoint(_registryOrigin.Authority, out var configured) == true)
            {
                return Uri.TryCreate(configured, UriKind.Absolute, out var endpoint) &&
                    endpoint.IsWellFormedOriginalString() && endpoint.Query.Length == 0 && SameEndpoint(endpoint, realm);
            }

            return SameHttpsOrigin(_registryOrigin, realm) ||
                (_registryOrigin.IsDefaultPort &&
                 _registryOrigin.IdnHost is "registry.hub.docker.com" or "registry-1.docker.io" &&
                 SameEndpoint(DockerHubIssuer, realm));
        }

        private async Task<bool> TrySetAuthorization(AuthenticationHeaderValue wwwAuth)
        {
            if (_authorization == null && wwwAuth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                return TrySetBasicAuth();
            }

            if (wwwAuth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                return await TrySetOAuth(wwwAuth.Parameter);
            }

            return false;
        }

        private async Task<bool> TrySetOAuth(string parameter)
        {
            var authParams = AuthParamParser.Parse(parameter ?? "");
            if (!authParams.TryGetValue("realm", out var realm) ||
                !Uri.TryCreate(realm, UriKind.Absolute, out var issuer) || !IsTrustedIssuer(issuer))
            {
                _logger.LogWarning("Registry requested an untrusted token issuer; refusing authentication.");
                return false;
            }
            authParams.TryGetValue("scope", out var scope);

            // don't update unless we are asked for higher access
            if (_authorization != null && scope == _scope)
            {
                return false;
            }

            if (scope != null)
            {
                scope = TryUpdateScope(scope);
                _scope = scope;
            }

            Dictionary<string, string> tokenCredentials;
            if (HasCredentials())
            {
                tokenCredentials = new()
                {
                    [DockerConfigCredentials.UsernameKey] = _username,
                    [DockerConfigCredentials.PasswordKey] = _password,
                };
                _logger.LogDebug($"Using provided credentials");
            }
            else
            {
                tokenCredentials = _dockerConfigCredentials?.GetCredentials(_registry);
                _logger.LogDebug("Using dockerConfig credentials");
            }

            authParams.TryGetValue("service", out string service);
            var cached = _refreshToken;
            var refreshToken = cached != null && SameEndpoint(cached.Issuer, issuer) ? cached.Token : null;
            TokenResponse tokenResponse;
            if (refreshToken != null || tokenCredentials?.ContainsKey(DockerConfigCredentials.IdentityTokenKey) == true || _forceOAuth)
            {
                tokenResponse = await FetchOAuthToken(issuer, tokenCredentials, service, scope, refreshToken);
            }
            else
            {
                tokenResponse = await FetchBasicAuthToken(issuer, tokenCredentials, service, scope);
            }

            _authorization = new AuthenticationHeaderValue("Bearer", tokenResponse.token ?? tokenResponse.access_token);
            _logger.LogDebug("Using Bearer authentication");
            if (tokenResponse.refresh_token != null)
            {
                _refreshToken = new(issuer, tokenResponse.refresh_token);
                _logger.LogDebug($"Set refresh token");
            }
            return true;
        }

        private string TryUpdateScope(string scope)
        {
            if (_push)
            {
                var resourceScope = ResourceScope.TryParse(scope);
                if (resourceScope != null && resourceScope.IsPullOnly())
                {
                    resourceScope.SetPullPush();
                    scope = resourceScope.ToString();
                    _logger.LogDebug("Adding push permission to requested scope");
                }
            }

            return scope;
        }

        // https://github.com/docker/cli/blob/master/vendor/github.com/docker/distribution/registry/client/auth/session.go#L323
        private async Task<TokenResponse> FetchOAuthToken(Uri realm, Dictionary<string, string> authConfig, string service, string scopes, string refreshToken)
        {
            var form = new Dictionary<string, string>
            {
                ["scope"] = scopes,
                ["service"] = service,
                ["client_id"] = _clientId ?? defaultClientID,
            };

            if (refreshToken != null)
            {
                form["grant_type"] = "refresh_token";
                form["refresh_token"] = refreshToken;
            }
            else if (authConfig?.TryGetValue(DockerConfigCredentials.IdentityTokenKey, out var idToken) == true)
            {
                form["grant_type"] = "refresh_token";
                form["refresh_token"] = idToken;
            }
            else if (authConfig?.TryGetValue(DockerConfigCredentials.UsernameKey, out var username) == true
                && authConfig?.TryGetValue(DockerConfigCredentials.PasswordKey, out var password) == true)
            {
                form["grant_type"] = "password";
                form["username"] = username;
                form["password"] = password;
                form["access_type"] = "offline";
            }
            else
            {
                throw new InvalidOperationException("no supported grant type");
            }

            using var response = await _tokenClient.PostAsync(realm, new FormUrlEncodedContent(form));
            Diagnostics.CheckResponse(response);
            var content = await response.Content.ReadAsStringAsync();
            var tokenResponse = JsonSerializer.Deserialize(content, JsonContext.Default.TokenResponse);
            return tokenResponse;
        }

        private async Task<TokenResponse> FetchBasicAuthToken(Uri realmUri, Dictionary<string, string> authConfig, string service, string scopes)
        {
            var queryString = new QueryString(realmUri.Query);

            if (service != null)
            {
                queryString = queryString.Add("service", service);
            }

            if (scopes != null)
            {
                queryString = queryString.Add("scope", scopes);
            }

            // todo: request offline_token (with client_id) here to get refresh tokens via the Basic token endpoint

            var request = new HttpRequestMessage(HttpMethod.Get, $"{realmUri.GetLeftPart(UriPartial.Path)}{queryString}");
            if (authConfig != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", EncodeBasicCredentials(authConfig));
            }

            using var response = await _tokenClient.SendAsync(request);
            Diagnostics.CheckResponse(response);
            var content = await response.Content.ReadAsStringAsync();
            var tokenResponse = JsonSerializer.Deserialize(content, JsonContext.Default.TokenResponse);
            return tokenResponse;
        }

        private bool TrySetBasicAuth()
        {
            string credentials;
            if (HasCredentials())
            {
                credentials = EncodeBasicCredentials(_username, _password);
            }
            else
            {
                var authConfig = _dockerConfigCredentials?.GetCredentials(_registry);
                credentials = EncodeBasicCredentials(authConfig);
            }

            if (credentials != null)
            {
                _authorization = new AuthenticationHeaderValue("Basic", credentials);
                _logger.LogDebug("Using Basic authentication");
                return true;
            }

            return false;
        }

        public static string EncodeBasicCredentials(string username, string password)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        }

        public static string EncodeBasicCredentials(Dictionary<string, string> authConfig)
        {
            if (authConfig?.TryGetValue(DockerConfigCredentials.AuthKey, out var auth) == true)
            {
                return auth;
            }

            if (authConfig?.TryGetValue(DockerConfigCredentials.UsernameKey, out var username) == true
                && authConfig?.TryGetValue(DockerConfigCredentials.PasswordKey, out var password) == true)
            {
                return EncodeBasicCredentials(username, password);
            }

            return null;
        }

        public class TokenResponse
        {
            public string token { get; set; }
            public string refresh_token { get; set; }
            public string access_token { get; set; }
            public int expires_in { get; set; }
            public string scope { get; set; }
        }
    }
}
