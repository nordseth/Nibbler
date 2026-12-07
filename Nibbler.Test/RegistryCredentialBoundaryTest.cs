using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Moq;

namespace Nibbler.Test;

[TestClass]
public class RegistryCredentialBoundaryTest
{
    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = respond(request);
            if (request.Method == HttpMethod.Put && response.IsSuccessStatusCode)
                await request.Content!.CopyToAsync(Stream.Null, token);
            return response;
        }
    }

    private sealed class ConfigFile : IDisposable
    {
        public readonly string FileName = Path.GetFullPath($"nibbler-config-{Guid.NewGuid():N}.json");
        public ConfigFile(string json) => File.WriteAllText(FileName, json);
        public void Dispose() => File.Delete(FileName);
    }

    private static HttpResponseMessage Challenge(string scheme, string realm)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue(scheme, $"realm=\"{realm}\""));
        return response;
    }

    [TestMethod]
    [DataRow(HttpStatusCode.TemporaryRedirect, "password")]
    [DataRow(HttpStatusCode.PermanentRedirect, "refresh_token")]
    public async Task TokenTransportDoesNotFollowOAuthPostRedirect(HttpStatusCode status, string grant)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var issuer = new TcpListener(IPAddress.Loopback, 0);
        using var destination = new TcpListener(IPAddress.Loopback, 0);
        issuer.Start();
        destination.Start();
        using var client = new HttpClientFactory(null).CreateTokenClient(useProxy: false);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = grant, [grant] = "fixture-only"
        });
        var body = await form.ReadAsStringAsync();
        var post = client.PostAsync($"http://{issuer.LocalEndpoint}/token", form, timeout.Token);

        using var connection = await issuer.AcceptTcpClientAsync(timeout.Token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.AreEqual("POST /token HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        var received = new char[body.Length];
        Assert.AreEqual(body.Length, await reader.ReadBlockAsync(received.AsMemory(), timeout.Token));
        Assert.AreEqual(body, new string(received));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)status} Redirect\r\nLocation: http://{destination.LocalEndpoint}/other\r\nContent-Length: 0\r\n\r\n"), timeout.Token);

        // The destination never accepts or answers. A completed POST with the original 3xx
        // and no queued connection proves the transport did not replay any part of the form.
        try
        {
            using var response = await post;
            Assert.AreEqual(status, response.StatusCode);
            Assert.IsFalse(response.IsSuccessStatusCode);
        }
        finally
        {
            Assert.IsFalse(destination.Pending(), "Token client connected to the redirect destination.");
        }
    }

    [TestMethod]
    [DataRow("Basic", "registry.example", "https://registry.example/token")]
    [DataRow("Bearer", "registry.example", "https://registry.example/token")]
    [DataRow("Bearer", "registry.hub.docker.com", "https://auth.docker.io/token")]
    [DataRow("Bearer", "registry-1.docker.io", "https://auth.docker.io/token")]
    [DataRow("Bearer", "registry.example", "https://issuer.example:8443/tenant/token")]
    public async Task CachedCredentialsStayAtRegistryDuringUpload(string scheme, string host, string issuer)
    {
        var basic = AuthenticationHandler.EncodeBasicCredentials("user", "fixture");
        using var tokens = new HttpClient(new Transport(request =>
        {
            Assert.AreEqual(new Uri(issuer), request.RequestUri);
            Assert.AreEqual($"Basic {basic}", request.Headers.Authorization?.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"token":"test-token"}""") };
        }));
        var auth = new AuthenticationHandler(host, null, true, NullLogger.Instance, tokens);
        auth.SetCredentials("user", "fixture");
        int registryRequests = 0, storageRequests = 0;
        var payload = "verified blob"u8.ToArray();
        var digest = payload.Digest();
        var storage = new Uri("https://storage.example/upload?signature=test");
        auth.InnerHandler = new Transport(request =>
        {
            if (request.RequestUri.Host == host)
            {
                if (++registryRequests == 1) return Challenge(scheme, issuer);
                Assert.AreEqual(scheme == "Basic" ? $"Basic {basic}" : "Bearer test-token",
                    request.Headers.Authorization?.ToString());
                return new(HttpStatusCode.Accepted) { Headers = { Location = storage } };
            }
            storageRequests++;
            Assert.AreEqual(HttpMethod.Put, request.Method);
            Assert.AreEqual(new Uri(storage + "&digest=" + digest), request.RequestUri);
            Assert.IsNull(request.Headers.Authorization);
            return new(HttpStatusCode.Created);
        });
        using var client = new HttpClient(auth) { BaseAddress = new Uri($"https://{host}") };
        var registry = new Registry(NullLogger.Instance, client);
        var url = await registry.StartUpload("image");
        using var stream = new MemoryStream(payload);
        await registry.UploadBlob(url, digest, stream, payload.Length);
        await registry.StartUpload("image");
        Assert.AreEqual(3, registryRequests);
        Assert.AreEqual(1, storageRequests);
    }

    [TestMethod]
    [DataRow("https://storage.example/v2/", null, "Basic", "registry")]
    [DataRow("https://registry.example:444/v2/", null, "Basic", "registry")]
    [DataRow("http://registry.example/v2/", null, "Basic", "registry")]
    [DataRow("https://registry.example/v2/", "https://storage.example/final", "Basic", "registry")]
    [DataRow("https://registry.example/v2/", null, "Bearer", "http://registry.example/token")]
    [DataRow("https://registry.example/v2/", "https://storage.example/final", "Bearer", "https://issuer.example/token")]
    [DataRow("https://registry.example/v2/", null, "Bearer", "https://user@issuer.example/token")]
    [DataRow("https://registry.example/v2/", null, "Bearer", "https://issuer.example/token#fragment")]
    [DataRow("https://registry.example/v2/", null, "Bearer", "/token")]
    public async Task UntrustedChallengeIsNotAnswered(string url, string effectiveUrl, string scheme, string realm)
    {
        using var file = new ConfigFile("{}");
        var config = new Mock<DockerConfigCredentials>(MockBehavior.Strict, file.FileName);
        using var tokens = new HttpClient(new Transport(_ => throw new AssertFailedException("Unexpected token request")));
        var auth = new AuthenticationHandler("registry.example", config.Object, false, NullLogger.Instance, tokens);
        var sends = 0;
        auth.InnerHandler = new Transport(request =>
        {
            sends++;
            Assert.IsNull(request.Headers.Authorization);
            var response = Challenge(scheme, realm);
            if (effectiveUrl != null)
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
            return response;
        });
        using var client = new HttpClient(auth);
        using var response = await client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(1, sends);
        config.VerifyNoOtherCalls();
    }

    private const string RegistryName = "registry.example:5001";
    private const string Endpoint = "https://issuer.example:8443/tenant/token";

    [TestMethod]
    [DataRow(RegistryName, Endpoint, Endpoint, true)]
    [DataRow("other-registry.example:5001", Endpoint, "https://other-issuer.example/token", true)]
    [DataRow("registry.example:5002", Endpoint, "https://other-issuer.example/token", true)]
    [DataRow(RegistryName, Endpoint, "https://registry.example:5001/token", false)]
    [DataRow(RegistryName, Endpoint, "https://issuer.example/tenant/token", false)]
    [DataRow(RegistryName, Endpoint, "https://issuer.example:8443/Tenant/token", false)]
    [DataRow(RegistryName, Endpoint, Endpoint + "/more", false)]
    [DataRow(RegistryName, Endpoint, Endpoint + "?tenant=other", false)]
    [DataRow(RegistryName, Endpoint, Endpoint + "#fragment", false)]
    [DataRow(RegistryName, Endpoint, "https://user@issuer.example:8443/tenant/token", false)]
    [DataRow(RegistryName, "http://issuer.example/token", "http://issuer.example/token", false)]
    [DataRow(RegistryName, Endpoint + "?key=value", Endpoint + "?key=value", false)]
    [DataRow(RegistryName, "not-an-endpoint", "https://registry.example:5001/token", false)]
    public async Task ConfiguredEndpointIsExclusiveToItsRegistry(string registry, string configured, string realm, bool allowed)
    {
        var settings = new
        {
            nibblerTokenEndpoints = new Dictionary<string, string> { [RegistryName] = configured },
            auths = new Dictionary<string, object> { [RegistryName] = new { auth = "fixture" } }
        };
        using var file = new ConfigFile(JsonSerializer.Serialize(settings));
        var config = new Mock<DockerConfigCredentials>(MockBehavior.Strict, file.FileName);
        if (allowed)
            config.Setup(c => c.GetCredentials(registry)).CallBase();

        int exchanges = 0;
        using var tokens = new HttpClient(new Transport(request =>
        {
            exchanges++;
            Assert.AreEqual(new Uri(realm), request.RequestUri);
            Assert.AreEqual(registry == RegistryName ? "Basic fixture" : null, request.Headers.Authorization?.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"token":"test-token"}""") };
        }));
        var auth = new AuthenticationHandler(registry, config.Object, false, NullLogger.Instance, tokens);
        auth.InnerHandler = new Transport(request => request.Headers.Authorization?.ToString() == "Bearer test-token"
            ? new(HttpStatusCode.OK) : Challenge("Bearer", realm));
        using var client = new HttpClient(auth);
        using var response = await client.GetAsync($"https://{registry}/v2/");
        Assert.AreEqual(allowed ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(allowed ? 1 : 0, exchanges);
        config.Verify(c => c.GetCredentials(registry), allowed ? Times.Once() : Times.Never());
        config.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("auth.docker.io", "/token")]
    [DataRow("registry-1.docker.io", "/different/token")]
    public async Task RefreshTokenIsNotReusedAtAnotherTrustedEndpoint(string firstHost, string firstPath)
    {
        const string host = "registry-1.docker.io";
        int exchanges = 0, requests = 0;
        using var tokens = new HttpClient(new Transport(request =>
        {
            exchanges++;
            Assert.AreEqual(exchanges == 1 ? firstHost : host, request.RequestUri.Host);
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.IsNull(request.Content);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"token":"test","refresh_token":"fixture"}""") };
        }));
        var auth = new AuthenticationHandler(host, null, false, NullLogger.Instance, tokens);
        auth.InnerHandler = new Transport(_ =>
        {
            requests++;
            if (requests == 1 || requests == 3)
            {
                string issuer = requests == 1 ? firstHost + firstPath : host + "/token";
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                response.Headers.WwwAuthenticate.Add(new("Bearer", $"realm=\"https://{issuer}\",scope=\"repository:image{requests}:pull\""));
                return response;
            }
            return new(HttpStatusCode.OK);
        });
        using var client = new HttpClient(auth) { BaseAddress = new Uri($"https://{host}") };
        using var first = await client.GetAsync("/v2/");
        using var second = await client.GetAsync("/v2/");
        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();
        Assert.AreEqual(2, exchanges);
    }

    [TestMethod]
    [DataRow("https://registry.example", "http://registry.example/upload")]
    [DataRow("http://localhost:5000", "http://storage.example/upload")]
    public async Task RefusesInsecureUploadLocation(string registryUrl, string location)
    {
        using var client = new HttpClient(new Transport(_ => throw new AssertFailedException("Unexpected upload")))
        {
            BaseAddress = new Uri(registryUrl)
        };
        var registry = new Registry(NullLogger.Instance, client);
        using var stream = new MemoryStream();
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => registry.UploadBlob(location, Array.Empty<byte>().Digest(), stream, 0));
    }

    [TestMethod]
    public async Task PlainHttpLocalUploadUsesRelativeLocationAnonymously()
    {
        var digest = Array.Empty<byte>().Digest();
        var auth = new AuthenticationHandler("localhost:5000", null, true, NullLogger.Instance, null);
        auth.SetCredentials("user", "fixture");
        auth.InnerHandler = new Transport(request =>
        {
            Assert.IsNull(request.Headers.Authorization);
            if (request.Method == HttpMethod.Post)
                return new(HttpStatusCode.Accepted) { Headers = { Location = new Uri("session", UriKind.Relative) } };
            Assert.AreEqual(new Uri($"http://localhost:5000/v2/image/blobs/uploads/session?digest={digest}"), request.RequestUri);
            return new(HttpStatusCode.Created);
        });
        using var client = new HttpClient(auth) { BaseAddress = new Uri("http://localhost:5000") };
        var registry = new Registry(NullLogger.Instance, client);
        using var stream = new MemoryStream();
        await registry.UploadBlob(await registry.StartUpload("image"), digest, stream, 0);
    }
}
