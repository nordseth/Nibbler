using System;
using System.Net.Http;
using System.Net.Security;

namespace Nibbler.Utils
{
    public class HttpClientFactory
    {
        private readonly ILogger _logger;

        public HttpClientFactory(ILogger logger)
        {
            _logger = logger;
        }

        public HttpClient Create()
        {
            return Create(null);
        }

        public HttpClient Create(Uri baseUri)
        {
            return Create(baseUri, false);
        }

        public HttpClient Create(Uri baseUri, bool skipTlsVerify, params DelegatingHandler[] additionalHandlers)
            => CreateClient(baseUri, skipTlsVerify, true, additionalHandlers);

        // A 307/308 can replay an OAuth form even if Authorization is stripped.
        internal HttpClient CreateTokenClient(bool useProxy = true) => CreateClient(null, false, false, null, useProxy);

        internal HttpClient CreateRegistryClient(Uri registry, bool skipTlsVerify, string dockerConfig,
            bool push, ILogger logger, string username, string password)
        {
            if (registry.Scheme != Uri.UriSchemeHttps || skipTlsVerify)
                return Create(registry, skipTlsVerify);

            var auth = new AuthenticationHandler(registry.Authority, new DockerConfigCredentials(dockerConfig),
                push, logger, CreateTokenClient());
            if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password))
                auth.SetCredentials(username, password);

            return Create(registry, false, auth);
        }

        private HttpClient CreateClient(Uri baseUri, bool skipTlsVerify, bool allowRedirects, DelegatingHandler[] additionalHandlers, bool useProxy = true)
        {
            var primaryHandler = new HttpClientHandler { AllowAutoRedirect = allowRedirects, UseProxy = useProxy };
            primaryHandler.UseCookies = false;
            if (skipTlsVerify)
            {
                primaryHandler.ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
                    errors == SslPolicyErrors.None ||
                    (baseUri != null && request.RequestUri.GetLeftPart(UriPartial.Authority) == baseUri.GetLeftPart(UriPartial.Authority));
            }

            HttpMessageHandler handler = primaryHandler;

            if (_logger != null)
            {
                handler = new LoggingHandler(handler, _logger);
            }

            if (additionalHandlers != null)
            {
                foreach (var handerToAdd in additionalHandlers)
                {
                    if (handerToAdd != null)
                    {
                        handerToAdd.InnerHandler = handler;
                        handler = handerToAdd;
                    }
                }
            }

            var client = new HttpClient(handler);
            if (baseUri != null)
            {
                client.BaseAddress = baseUri;
            }

            return client;
        }
    }
}
