using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Nibbler.Utils
{
    public class LoggingHandler : DelegatingHandler
    {
        private readonly ILogger _logger;

        public LoggingHandler(HttpMessageHandler innerHandler, ILogger logger)
            : base(innerHandler)
        {
            _logger = logger;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _logger.LogTrace($"Request: {request.Method} {Diagnostics.Endpoint(request.RequestUri)}");
            foreach (var h in request.Headers.NonValidated)
            {
                _logger.LogTrace($"  {h.Key}=[redacted]");
            }

            var stopwatch = Stopwatch.StartNew();

            var response = await base.SendAsync(request, cancellationToken);

            _logger.LogTrace($"Response: {(int)response.StatusCode} in {stopwatch.ElapsedMilliseconds} ms");
            foreach (var h in response.Headers.NonValidated)
            {
                _logger.LogTrace($"  {h.Key}=[redacted]");
            }

            return response;
        }
    }
}
