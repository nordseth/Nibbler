using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Nibbler.Command;
using Nibbler.Models;

namespace Nibbler.Test;

[TestClass]
public class DescriptorIntegrityTest
{
    [TestMethod]
    [DataRow("")]
    [DataRow(":release")]
    public void DigestSelectsImageInsteadOfTag(string tag)
    {
        var digest = "manifest"u8.ToArray().Digest();
        var reference = $"localhost:5000/team/image{tag}@{digest}";
        Assert.AreEqual("localhost:5000", ImageHelper.GetRegistryName(reference));
        Assert.AreEqual("team/image", ImageHelper.GetImageName(reference));
        Assert.AreEqual(digest, ImageHelper.GetImageReference(reference));
        Assert.ThrowsExactly<InvalidDataException>(() => ImageHelper.GetImageReference(reference + "0"));
    }

    [TestMethod]
    [DataRow("valid", 3)]
    [DataRow("index", 1)]
    [DataRow("child digest", 2)]
    [DataRow("child size", 2)]
    [DataRow("config digest", 3)]
    [DataRow("config size", 3)]
    public async Task VerifiesRegistryMetadataBeforeFollowingDescriptors(string fault, int expectedRequests)
    {
        byte[] config = "{}"u8.ToArray();
        var manifest = new ManifestV2 { config = Descriptor(config) };
        if (fault == "config size") manifest.config.size++;
        if (fault == "config digest") manifest.config.digest = "xx"u8.ToArray().Digest();
        byte[] child = Encoding.UTF8.GetBytes(manifest.ToJson());
        var childDigest = fault == "child digest" ? config.Digest() : child.Digest();
        var childSize = child.Length + (fault == "child size" ? 1 : 0);
        byte[] index = Encoding.UTF8.GetBytes($$"""{"manifests":[{"digest":"{{childDigest}}","size":{{childSize}},"mediaType":"{{ManifestV2.MimeType}}"}]}""");
        var pin = fault == "index" ? child.Digest() : index.Digest();

        int requests = 0;
        using var client = Client(request =>
        {
            var (path, body, mediaType) = ++requests switch
            {
                1 => ($"manifests/{pin}", index, IndexV1.MimeType),
                2 => ($"manifests/{childDigest}", child, ManifestV2.MimeType),
                _ => ($"blobs/{manifest.config.digest}", config, ImageV1.MimeType)
            };
            Assert.AreEqual("/v2/test/" + path, request.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(response);
        });
        var source = new RegistryImageSource("test", pin, new Registry(NullLogger.Instance, client), NullLogger.Instance);
        if (fault == "valid")
            Assert.AreEqual(childDigest, (await source.LoadImage()).ManifestDigest);
        else
            await Assert.ThrowsExactlyAsync<InvalidDataException>(source.LoadImage);
        Assert.AreEqual(expectedRequests, requests);
    }

    [TestMethod]
    [DataRow("valid")]
    [DataRow("config digest")]
    [DataRow("layer digest")]
    [DataRow("layer truncated")]
    [DataRow("layer trailing")]
    public async Task FileExportPublishesOnlyAfterVerifiedCopy(string fault)
    {
        var root = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            byte[] config = "{}"u8.ToArray(), layer = "fixture"u8.ToArray();
            var manifest = new ManifestV2 { config = Descriptor(config), layers = [Descriptor(layer)] };
            var output = Path.Combine(root.FullName, "out");
            string layerFile = FileHelper.DigestToFilename(layer.Digest());
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "manifest.json"), manifest.ToJson());
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, FileHelper.DigestToFilename(config.Digest())),
                fault == "config digest" ? "[]"u8.ToArray() : config);
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, layerFile), fault switch
            {
                "layer digest" => "Fixture"u8.ToArray(),
                "layer truncated" => layer[..^1],
                "layer trailing" => [..layer, 0],
                _ => layer
            });
            var run = new BuildRun();
            run.SetFileImageSource(root.FullName);
            run.AddFileImageDest(output);
            if (fault == "valid")
            {
                await run.ExecuteAsync();
                Assert.IsTrue(File.Exists(Path.Combine(output, "manifest.json")));
                Assert.AreSequenceEqual(layer, await File.ReadAllBytesAsync(Path.Combine(output, layerFile)));
            }
            else
            {
                await Assert.ThrowsExactlyAsync<InvalidDataException>(run.ExecuteAsync);
                Assert.IsFalse(File.Exists(Path.Combine(output, "manifest.json")));
                Assert.IsFalse(File.Exists(Path.Combine(output, layerFile)));
            }
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    [DataRow("valid")]
    [DataRow("wrong bytes")]
    [DataRow("unread")]
    public async Task RegistryUploadRequiresVerifiedNonSeekableBody(string fault)
    {
        byte[] expected = new byte[150_000];
        expected[^1] = 1;
        using var client = Client(async request =>
        {
            if (fault != "unread")
                await request.Content!.CopyToAsync(Stream.Null);
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        var registry = new Registry(NullLogger.Instance, client);
        using var stream = new NonSeekableStream(fault == "wrong bytes" ? new byte[expected.Length] : expected);
        Task Upload() => registry.UploadBlob("/upload", expected.Digest(), stream, expected.Length);
        if (fault == "valid")
            await Upload();
        else
            await Assert.ThrowsExactlyAsync<InvalidDataException>(Upload);
    }

    [TestMethod]
    public async Task MismatchedDestinationPinDoesNotSendManifest()
    {
        int requests = 0;
        using var client = Client(request =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        });
        var registry = new Registry(NullLogger.Instance, client);
        using var stream = new MemoryStream("{}"u8.ToArray());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            registry.UploadManifest("test", "[]"u8.ToArray().Digest(), ManifestV2.MimeType, stream));
        Assert.AreEqual(0, requests);
    }

    [TestMethod]
    [DataRow("matches")]
    [DataRow("unknown length")]
    [DataRow("wrong size")]
    [DataRow("wrong digest")]
    public async Task ChecksExistingRegistryBlobsBeforeReuse(string state)
    {
        var manifest = new ManifestV2 { config = Descriptor([1]), layers = [Descriptor([2])] };
        using var client = Client(request =>
        {
            Assert.AreEqual(HttpMethod.Head, request.Method);
            var response = new HttpResponseMessage();
            if (state != "unknown length")
                response.Content.Headers.ContentLength = state == "wrong size" ? 2 : 1;
            if (state == "wrong digest")
                response.Headers.Add("Docker-Content-Digest", Array.Empty<byte>().Digest());
            return Task.FromResult(response);
        });
        var pusher = new RegistryPusher("localhost:5000/test:latest", new Registry(NullLogger.Instance, client), [], NullLogger.Instance);
        if (state.StartsWith("wrong"))
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => pusher.CheckConfigExists(manifest));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => pusher.FindMissingLayers(manifest));
        }
        else
        {
            Assert.AreEqual(state == "matches", await pusher.CheckConfigExists(manifest));
            Assert.AreEqual(state == "matches" ? 0 : 1, (await pusher.FindMissingLayers(manifest)).Count());
        }
    }

    private static ManifestV2Layer Descriptor(byte[] bytes) => new() { digest = bytes.Digest(), size = bytes.Length };

    private static HttpClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("http://fixture.invalid") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }
}
