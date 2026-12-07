using System.Net;
using System.Net.Http.Headers;
using Nibbler.Command;

namespace Nibbler.Test;

[TestClass, DoNotParallelize]
public class DiagnosticRedactionTest
{
    private const string Marker = "synthetic-private-marker";

    [TestMethod]
    [DataRow("Basic")]
    [DataRow("Bearer")]
    public async Task AuthenticationTracesHideSecretsWithoutChangingRequests(string scheme)
    {
        var logger = new Logger("HTTP", true, true);
        var basic = AuthenticationHandler.EncodeBasicCredentials("user", Marker);
        var challenge = $"realm=\"https://registry.example/token?state={Marker}\",service=\"{Marker}\",scope=\"repository:{Marker}:pull\"";
        using var tokens = new HttpClient(new LoggingHandler(new Handler(request =>
        {
            Assert.AreEqual(basic, request.Headers.Authorization.Parameter);
            StringAssert.Contains(request.RequestUri.Query, Marker);
            return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"token\":\"{Marker}\",\"refresh_token\":\"{Marker}\"}}") };
        }), logger));
        var auth = new AuthenticationHandler("registry.example", null, true, logger, tokens);
        auth.SetCredentials("user", Marker);
        auth.InnerHandler = new LoggingHandler(new Handler(request =>
        {
            if (request.RequestUri.UserInfo.Length != 0)
            {
                Assert.IsNull(request.Headers.Authorization);
                return new(HttpStatusCode.Forbidden);
            }
            Assert.AreEqual(Marker, request.Headers.GetValues("X-Custom-Key").Single());
            if (request.Headers.Authorization == null)
            {
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                response.Headers.WwwAuthenticate.Add(new(scheme, challenge));
                response.Headers.TryAddWithoutValidation("Set-Cookie", $"session={Marker}");
                response.Headers.Location = new Uri($"https://registry.example/retry?signature={Marker}");
                return response;
            }
            Assert.AreEqual(scheme, request.Headers.Authorization.Scheme);
            Assert.AreEqual(scheme == "Basic" ? basic : Marker, request.Headers.Authorization.Parameter);
            return new(HttpStatusCode.OK);
        }), logger);
        using var client = new HttpClient(auth);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://registry.example/v2/image?some-private-query={Marker}#{Marker}");
        request.Headers.Add("X-Custom-Key", Marker);
        request.Headers.Add("Cookie", $"session={Marker}");
        request.Headers.ProxyAuthorization = new AuthenticationHeaderValue("Basic", basic);
        var output = await Capture(async () =>
        {
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using var refused = await client.GetAsync($"https://{Marker}@registry.example/v2/userinfo");
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        });
        StringAssert.Contains(output, "GET https://registry.example/v2/image");
        StringAssert.Contains(output, "GET https://registry.example/v2/userinfo");
        StringAssert.Contains(output, "Response: 401");
        StringAssert.Contains(output, $"Using {scheme} authentication");
        Assert.DoesNotContain("some-private-query", output);
        Assert.DoesNotContain(basic, output);
        Assert.DoesNotContain(Marker, output);
    }

    [TestMethod]
    public async Task RegistryFailureReportsStatusNotBodyOrReason()
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.Forbidden)
        {
            ReasonPhrase = Marker,
            Content = new StringContent(Marker)
        })) { BaseAddress = new Uri("https://registry.example") };
        var registry = new Registry(new Logger("REG", true, true), client);
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => registry.GetManifest("image", "latest"));
        Assert.AreEqual(HttpStatusCode.Forbidden, error.StatusCode);
        StringAssert.Contains(error.Message, "403");
        Assert.DoesNotContain(Marker, error.ToString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TokenFailureOmitsServerControlledText(bool usePost)
    {
        var logger = new Logger("HTTP", true, true);
        using var tokens = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual(usePost ? HttpMethod.Post : HttpMethod.Get, request.Method);
            return new(HttpStatusCode.BadRequest) { ReasonPhrase = Marker, Content = new StringContent(Marker) };
        }));
        var auth = new AuthenticationHandler("registry.example", null, false, logger, tokens, forceOauth: usePost);
        auth.SetCredentials("user", Marker);
        auth.InnerHandler = new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.Add(new("Bearer", $"realm=\"https://registry.example/token?state={Marker}\""));
            return response;
        });
        using var client = new HttpClient(auth);
        var output = await Capture(async () =>
        {
            var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("https://registry.example/v2/"));
            StringAssert.Contains(error.Message, "400");
            Assert.DoesNotContain(Marker, error.ToString());
        });
        Assert.DoesNotContain(Marker, output);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MalformedManifestMediaTypeIsNotEchoedByBuildDiagnostics(bool verbose)
    {
        var logger = new Logger("BUILD", verbose, verbose);
        using var client = new HttpClient(new Handler(_ => throw new AssertFailedException("Unexpected HTTP request.")))
            { BaseAddress = new Uri("https://registry.example") };
        var pusher = new RegistryPusher("registry.example/image:latest", new Registry(logger, client), [], logger);
        var output = await Capture(async () =>
        {
            var error = await Assert.ThrowsExactlyAsync<FormatException>(() =>
                pusher.PushManifest($"invalid {Marker}", () => new MemoryStream()));
            Diagnostics.ReportError(error, logger);
            Diagnostics.ReportError(new InvalidOperationException(error.Message, error), logger);
            Diagnostics.ReportError(new AggregateException(new IOException(), error), logger);
        });
        Assert.DoesNotContain(Marker, output);
        StringAssert.Contains(output, "Error: Invalid data format.");
        StringAssert.Contains(output, "will retry");
    }

    [TestMethod]
    public async Task DigestHeaderMismatchDoesNotEchoRegistrySuppliedValue()
    {
        using var client = new HttpClient(new Handler(_ =>
        {
            var response = new HttpResponseMessage { Content = new ByteArrayContent("{}"u8.ToArray()) };
            response.Headers.Add("Docker-Content-Digest", Marker);
            return response;
        })) { BaseAddress = new Uri("https://registry.example") };
        var logger = new Logger("REG", true, true);
        var registry = new Registry(logger, client);
        var output = await Capture(async () =>
        {
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => registry.GetManifest("image", "latest"));
            Diagnostics.ReportError(error, logger);
        });
        StringAssert.Contains(output, "digest mismatch");
        Assert.DoesNotContain(Marker, output);
    }

    [TestMethod]
    public async Task ConfigChangesRetainValuesInImageOnly()
    {
        var folder = Directory.CreateDirectory($"redaction-test-{Guid.NewGuid():N}");
        try
        {
            var config = """{"history":[]}"""u8.ToArray();
            var digest = config.Digest();
            File.WriteAllText(Path.Combine(folder.FullName, "manifest.json"), $$$"""{"config":{"digest":"{{{digest}}}","size":{{{config.Length}}}}}""");
            File.WriteAllBytes(Path.Combine(folder.FullName, FileHelper.DigestToFilename(digest)), config);
            var run = new BuildRun(debug: true, trace: true);
            run.SetFileImageSource(folder.FullName);
            run.Labels.Add("description", Marker + "\nsecond line");
            run.Env.Add("TOKEN=" + Marker + "=suffix");
            run.Env.Add(Marker);
            var output = await Capture(run.ExecuteAsync);
            StringAssert.Contains(output, "--env");
            StringAssert.Contains(output, "--label");
            Assert.DoesNotContain(Marker, output);
            Assert.AreEqual(Marker + "\nsecond line", run.ImageConfig.config.Labels["description"]);
            Assert.Contains("TOKEN=" + Marker + "=suffix", run.ImageConfig.config.Env);
            StringAssert.Contains(run.ImageConfig.history.Single().created_by, "--env TOKEN=" + Marker);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [TestMethod]
    [DataRow("--labels")]
    [DataRow("--label")]
    public async Task InvalidLabelErrorsDoNotEchoInput(string option)
    {
        var output = await Capture(async () => Assert.AreEqual(1, await Program.Main(
            ["--debug", "--trace", "--from-file", ".", "--to-file", ".", option, Marker])));
        StringAssert.Contains(output, $"Invalid {option}");
        Assert.DoesNotContain(Marker, output);
    }

    private static async Task<string> Capture(Func<Task> action)
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Console.SetError(writer);
            await action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(respond(request));
    }
}
