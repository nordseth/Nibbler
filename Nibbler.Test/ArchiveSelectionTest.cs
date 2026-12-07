using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Nibbler.Utils;

namespace Nibbler.Test;

[TestClass]
public class ArchiveSelectionTest
{
    private readonly string _work = $"archive-selection-{Guid.NewGuid():N}";
    private string Source => Path.Combine(_work, "source");
    private string Layer => Path.Combine(Source, "scratch", "layer00.tar.gz");

    [TestInitialize]
    public void SetUp()
    {
        Directory.CreateDirectory(Source);
        var config = """{"rootfs":{"diff_ids":[]},"history":[]}"""u8.ToArray();
        var digest = config.Digest();
        File.WriteAllBytes(Path.Combine(_work, FileHelper.DigestToFilename(digest)), config);
        File.WriteAllText(Path.Combine(_work, "manifest.json"),
            JsonSerializer.Serialize(new { config = new { digest, size = config.Length } }));
    }

    [TestCleanup]
    public void CleanUp() => Directory.Delete(_work, true);

    private Task<int> Build(params string[] options) => Program.Main([
        "--from-file", _work, "--to-file", Path.Combine(_work, "out"),
        "--add", $"{Source}:app", "--temp-folder", Path.GetDirectoryName(Layer), .. options
    ]);

    private Dictionary<string, (TarEntryType Type, long Size, string Target)> Members()
    {
        using var gzip = new GZipStream(File.OpenRead(Layer), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var members = new Dictionary<string, (TarEntryType, long, string)>();
        while (tar.GetNextEntry() is { } entry)
            members.Add(entry.Name, (entry.EntryType, entry.Length, entry.LinkName));
        return members;
    }

    [TestMethod]
    public async Task DefaultSelectionUsesEachSourceRoot()
    {
        var nested = Directory.CreateDirectory(Path.Combine(Source, "config")).FullName;
        File.WriteAllText(Path.Combine(Source, ".dockerignore"), "config/private.txt\nconfig/cache/\n*.log\n!keep.log\n");
        Directory.CreateDirectory(Path.Combine(nested, "cache"));
        File.WriteAllText(Path.Combine(nested, "cache", "omit"), "excluded");
        File.WriteAllText(Path.Combine(nested, "debug.log"), "excluded");
        File.WriteAllText(Path.Combine(nested, "keep.log"), "included");
        File.WriteAllText(Path.Combine(nested, "private.txt"), "excluded");
        File.WriteAllText(Path.Combine(Source, "private.txt"), "included");
        File.WriteAllText(Path.Combine(nested, ".dockerignore"), "not selected");
        File.WriteAllText(Path.Combine(nested, "public.txt"), "included");
        var other = Path.Combine(_work, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "keep"), "no ignore file here");

        Assert.AreEqual(0, await Build("--add", $"{other}:other"));
        CollectionAssert.AreEquivalent(new[] { "app/private.txt", "app/config/public.txt", "app/config/keep.log", "app/config/.dockerignore", "other/keep" }, Members().Keys.ToArray());
    }

    [TestMethod]
    public async Task ExplicitFileReplacesDefaultSelection()
    {
        Directory.CreateDirectory(Path.Combine(Source, "rules"));
        File.WriteAllText(Path.Combine(Source, ".dockerignore"), "keep\n");
        File.WriteAllText(Path.Combine(Source, "rules", "custom"), "omit\n");
        File.WriteAllText(Path.Combine(Source, "keep"), "");
        File.WriteAllText(Path.Combine(Source, "omit"), "");

        Assert.AreEqual(0, await Build("--ignore-file=./rules/custom"));
        CollectionAssert.AreEquivalent(new[] { "app/.dockerignore", "app/keep" }, Members().Keys.ToArray());
    }

    [TestMethod]
    public async Task BareOptionUsesConventionalFile()
    {
        File.WriteAllText(Path.Combine(Source, ".dockerignore"), "omit\n");
        File.WriteAllText(Path.Combine(Source, "omit"), "excluded");
        File.WriteAllText(Path.Combine(Source, "keep"), "included");

        Assert.AreEqual(0, await Build("--ignore-file"));
        CollectionAssert.AreEquivalent(new[] { "app/keep" }, Members().Keys.ToArray());
    }

    [TestMethod]
    [DataRow("--ignore-file")]
    [DataRow("--ignore-file=missing")]
    public async Task ExplicitMissingFileFails(string option)
    {
        Assert.AreEqual(1, await Build(option));
        Assert.IsFalse(File.Exists(Layer));
    }

    [TestMethod]
    public async Task LinksAreArchivedAsLinksWithoutTargetData()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_work, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "marker"), "outside the source");
        try
        {
            File.CreateSymbolicLink(Path.Combine(Source, "file-link"), "../outside/marker");
            Directory.CreateSymbolicLink(Path.Combine(Source, "dir-link"), "../outside");
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314)
        {
            Assert.Inconclusive("Creating symbolic links requires Developer Mode or the Windows symlink privilege.");
        }

        Assert.AreEqual(0, await Build());
        var members = Members();
        CollectionAssert.AreEquivalent(new[] { "app/file-link", "app/dir-link" }, members.Keys.ToArray());
        Assert.AreEqual((TarEntryType.SymbolicLink, 0L, "../outside/marker"), members["app/file-link"]);
        Assert.AreEqual((TarEntryType.SymbolicLink, 0L, "../outside"), members["app/dir-link"]);
    }
}
