using System.IO;
using Nibbler.Models;
using Nibbler.Utils;

namespace Nibbler;

internal static class LocalImageFiles
{
    internal static void ValidateManifest(ManifestV2 manifest)
    {
        FileHelper.ValidateFileDigest(manifest?.config?.digest);
        if (manifest.layers == null)
            throw new InvalidDataException("Expected local image layer descriptors.");
        foreach (var layer in manifest.layers)
            FileHelper.ValidateFileDigest(layer?.digest);
    }

    internal static string ManifestPath(string root) =>
        CheckPath(Path.Combine(root, FileImageDestination.ManifestFileName));

    internal static string BlobPath(string root, string digest) =>
        CheckPath(Path.Combine(root, FileHelper.DigestToFilename(digest)));

    internal static string CheckPath(string path)
    {
        path = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(path);
        if (parent != null)
            CheckPath(parent);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Local image paths must not contain links or reparse points.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return path;
    }
}
