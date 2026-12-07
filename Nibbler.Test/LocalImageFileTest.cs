using Nibbler.Models;
using System.Text;

namespace Nibbler.Test;

[TestClass]
public class LocalImageFileTest
{
    private readonly string _fixture = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_fixture, "image");
    private FileImageSource Source => new(Root, NullLogger.Instance);
    private FileImageDestination Destination => new(Root, [], NullLogger.Instance);

    [TestInitialize]
    public void SetUp() => Directory.CreateDirectory(_fixture);

    [TestCleanup]
    public void CleanUp() => Directory.Delete(_fixture, true);

    [TestMethod]
    public async Task ValidExportRoundTrips()
    {
        var config = "{}"u8.ToArray();
        var layer = "layer data"u8.ToArray();
        var manifest = new ManifestV2
        {
            config = new() { digest = config.Digest(), size = config.Length },
            layers = [new() { digest = layer.Digest(), size = layer.Length }]
        };
        var destination = new FileImageDestination(Root, [new() { Digest = layer.Digest(), Size = layer.Length }], NullLogger.Instance);
        await destination.PushConfig(manifest.config, () => new MemoryStream(config));
        await destination.PushLayers(_ => new MemoryStream(layer));
        await destination.PushManifest(manifest.mediaType, () => new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToJson())));

        var image = await Source.LoadImage();
        CollectionAssert.AreEqual(config, image.ConfigBytes);
        using var blob = await Source.GetBlob(image.Manifest.layers.Single().digest);
        Assert.AreEqual(layer.Digest(), blob.Digest());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InvalidManifestRejectedBeforeConfigRead(bool invalidConfig)
    {
        var valid = Array.Empty<byte>().Digest();
        var manifest = new ManifestV2
        {
            config = new() { digest = invalidConfig ? "sha256:00" : valid },
            layers = [new() { digest = invalidConfig ? valid : "not/a/digest" }]
        };
        Directory.CreateDirectory(Root);
        await File.WriteAllTextAsync(Path.Combine(Root, "manifest.json"), manifest.ToJson());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Source.LoadImage());
    }

    [TestMethod]
    public async Task InvalidDescriptorRejectedBeforeOutputOrStreamCallbacks()
    {
        var invalid = new ManifestV2Layer { digest = "sample:metadata" };
        var valid = new ManifestV2Layer { digest = Array.Empty<byte>().Digest() };
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Destination.PushConfig(invalid, () => throw new AssertFailedException()));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Destination.CopyLayers(null, [valid, invalid]));
        var destination = new FileImageDestination(Root, [new() { Digest = invalid.digest }], NullLogger.Instance);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => destination.PushLayers(_ => throw new AssertFailedException()));
        Assert.IsFalse(Directory.Exists(Root));
    }

    [TestMethod]
    public async Task LinkedDirectoryRejectedBeforeExport()
    {
        var target = Directory.CreateDirectory(Path.Combine(_fixture, "ordinary")).FullName;
        if (OperatingSystem.IsWindows())
        {
            // Directory junctions exercise reparse checks without requiring symlink privileges.
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /c mklink /j image ordinary")
            {
                WorkingDirectory = _fixture,
                UseShellExecute = false
            };
            using var process = System.Diagnostics.Process.Start(start);
            await process.WaitForExitAsync();
            Assert.AreEqual(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(Root, target);
        }
        var destination = new FileImageDestination(Path.Combine(Root, "export"), [], NullLogger.Instance);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            destination.PushConfig(new() { digest = Array.Empty<byte>().Digest() }, () => throw new AssertFailedException()));
        Assert.IsEmpty(Directory.GetFileSystemEntries(target));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LinkedImageEntryRejected(bool manifest)
    {
        Directory.CreateDirectory(Root);
        var digest = Array.Empty<byte>().Digest();
        var target = Path.Combine(Root, "fixture.json");
        await File.WriteAllTextAsync(target, "{}");
        var filename = manifest ? "manifest.json" : FileHelper.DigestToFilename(digest);
        try
        {
            File.CreateSymbolicLink(Path.Combine(Root, filename), target);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314)
        {
            Assert.Inconclusive("Creating symbolic links requires Windows developer mode or the symlink privilege.");
        }
        if (manifest)
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Source.LoadImage());
        else
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Source.GetBlob(digest));
    }
}
