using System.Net;
using System.Net.Http.Headers;
using Nibbler.Models;

namespace Nibbler.Test;

[TestClass]
public class RegistryBodyLifecycleTest
{
    [TestMethod]
    [DataRow("manifest")]
    [DataRow("config")]
    [DataRow("sized config")]
    [DataRow("layer")]
    [DataRow("error body")]
    public async Task BodyStallAfterHeadersHonorsDeadline(string operation)
    {
        var body = new StalledBody();
        using var client = Client(new Handler(_ => Task.FromResult(new HttpResponseMessage(
            operation == "error body" ? HttpStatusCode.BadGateway : HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        })));
        client.Timeout = TimeSpan.FromMilliseconds(250);
        var registry = new Registry(NullLogger.Instance, client);
        var digest = "x"u8.ToArray().Digest();

        async Task Consume()
        {
            switch (operation)
            {
                case "config":
                    using (await registry.GetImageConfig("src", digest)) { }
                    break;
                case "sized config":
                    await registry.GetImageConfig("src", digest, 1);
                    break;
                case "layer":
                    using (var stream = await registry.DownloadBlob("src", digest))
                        await DescriptorVerifier.CopyAsync(stream, Stream.Null, digest, 1);
                    break;
                default:
                    using (await registry.GetManifest("src", "tag")) { }
                    break;
            }
        }
        if (operation == "error body")
        {
            var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Consume().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(HttpStatusCode.BadGateway, error.StatusCode);
            Assert.IsFalse(body.ReadStarted);
        }
        else
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => Consume().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(body.ReadStarted);
        }
        Assert.IsTrue(body.Disposed);
    }

    [TestMethod]
    public async Task LayerReadAlsoObservesCallerCancellation()
    {
        var body = new StalledBody();
        using var client = Client(new Handler(_ => Task.FromResult(new HttpResponseMessage { Content = new StreamContent(body) })));
        var registry = new Registry(NullLogger.Instance, client);
        using (var stream = await registry.DownloadBlob("src", Array.Empty<byte>().Digest()))
        using (var caller = new CancellationTokenSource())
        {
            var read = stream.ReadAsync(new byte[1].AsMemory(), caller.Token).AsTask();
            caller.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.IsTrue(body.Disposed);
    }

    [TestMethod]
    [DataRow("valid", 2)]
    [DataRow("corrupt retry", 2)]
    [DataRow("repeated replay", 4)]
    public async Task ReplayReopensSourceWithoutBypassingVerificationOrRetryLimit(string scenario, int expectedOpens)
    {
        byte[] layer = "test layer"u8.ToArray();
        int opens = 0, uploads = 0, accepted = 0;
        using var sourceClient = Client(new Handler(_ =>
        {
            ++opens;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new ByteArrayContent(opens > 1 && scenario == "corrupt retry" ? new byte[layer.Length] : layer)
            });
        }));
        using var tokenClient = new HttpClient();
        var auth = new AuthenticationHandler("fixture.invalid", null, true, NullLogger.Instance, tokenClient)
        {
            InnerHandler = new Handler(async request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    uploads++;
                    return new HttpResponseMessage(HttpStatusCode.Accepted) { Headers = { Location = new Uri("/upload", UriKind.Relative) } };
                }

                await request.Content!.CopyToAsync(Stream.Null);
                if (request.Headers.Authorization == null)
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Headers = { WwwAuthenticate = { new AuthenticationHeaderValue("Basic") } }
                    };
                if (scenario == "repeated replay")
                    await request.Content.CopyToAsync(Stream.Null);
                accepted++;
                return new HttpResponseMessage(HttpStatusCode.Created);
            })
        };
        auth.SetCredentials("fixture", "fixture");
        using var destClient = Client(auth);
        var source = new RegistryImageSource("src", "tag", new Registry(NullLogger.Instance, sourceClient), NullLogger.Instance);
        var pusher = new RegistryPusher("fixture.invalid/dst", new Registry(NullLogger.Instance, destClient), [], NullLogger.Instance);
        Task Copy() => pusher.CopyLayers(source, [new ManifestV2Layer { digest = layer.Digest(), size = layer.Length }]);
        if (scenario == "valid")
            await Copy();
        else if (scenario == "corrupt retry")
            await Assert.ThrowsExactlyAsync<InvalidDataException>(Copy);
        else
            Assert.IsInstanceOfType<IOException>((await Assert.ThrowsAsync<HttpRequestException>(Copy)).GetBaseException());
        Assert.AreEqual(expectedOpens, opens);
        Assert.AreEqual(expectedOpens, uploads);
        Assert.AreEqual(scenario == "valid" ? 1 : 0, accepted);
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler) { BaseAddress = new Uri("https://fixture.invalid") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    private sealed class StalledBody : Stream
    {
        internal bool ReadStarted { get; private set; }
        internal bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            ReadStarted = true;
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
