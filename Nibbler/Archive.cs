using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ICSharpCode.SharpZipLib.Tar;
using Nibbler.Utils;

namespace Nibbler
{
    public class Archive
    {
        private readonly string _outfile;
        private readonly bool _reproducable;
        private readonly string _ignoreFile;
        private readonly IEnumerable<string> _ignorePaths;
        private readonly ILogger _logger;
        private readonly bool _isLinux;

        public Archive(string outfile, bool reproducable, IEnumerable<string> ignorePaths, string ignoreFile, ILogger logger)
        {
            _outfile = outfile;
            _reproducable = reproducable;
            _ignoreFile = ignoreFile;
            _ignorePaths = ignorePaths?.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToArray() ?? Array.Empty<string>();
            _logger = logger;

            _isLinux = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux);
        }

        public IDictionary<string, (string, TarEntry)> Entries { get; } = new Dictionary<string, (string, TarEntry)>();

        internal bool IgnoreFileOptional { get; init; }

        public void CreateEntries(string source, string dest, int? owner, int? group, int? mode)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            RequireNonLinkPath(root);
            var ignoreFile = _ignoreFile == null ? null : Path.GetFullPath(_ignoreFile, root);
            var ignore = CreateIgnore(ignoreFile);
            CreateEntries(root, root, dest, ignoreFile, ignore, ModifyEntry);

            void ModifyEntry(TarEntry entry)
            {
                if (owner.HasValue)
                {
                    entry.UserId = owner.Value;
                    entry.UserName = String.Empty;
                }

                if (group.HasValue)
                {
                    entry.GroupId = group.Value;
                    entry.GroupName = String.Empty;
                }

                if (mode.HasValue)
                {
                    // 100xxx
                    int maskedMode = 32768 + (mode.Value & 0b_0001_1111_1111);
                    entry.TarHeader.Mode = maskedMode;
                }

                if (_reproducable)
                {
                    entry.ModTime = new DateTime(2000, 1, 1);
                }
            }
        }

        private static void RequireNonLinkPath(string path)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent != null)
                RequireNonLinkPath(parent);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Cannot use a linked source or ignore file: {path}");
        }

        private Ignore.Ignore CreateIgnore(string ignoreFilePath)
        {
            var ignore = new Ignore.Ignore();
            if (ignoreFilePath != null)
            {
                try
                {
                    RequireNonLinkPath(ignoreFilePath);
                }
                catch (FileNotFoundException) when (IgnoreFileOptional)
                {
                    return ignore;
                }
                _logger?.LogDebug($"Using ignore file \"{ignoreFilePath}\".");
                ignore.Add(File.ReadAllLines(ignoreFilePath));
            }

            return ignore;
        }

        private void CreateEntries(string root, string source, string dest, string ignoreFile, Ignore.Ignore ignore, Action<TarEntry> modifyEntry)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(source))
            {
                if (ShouldIgnore(root, path, ignoreFile, ignore))
                {
                    _logger?.LogDebug($"Ignoring \"{path}\" in layer.");
                }
                else
                {
                    var attr = File.GetAttributes(path);
                    if (attr.HasFlag(FileAttributes.ReparsePoint))
                    {
                        CreateLinkEntry(path, dest, attr, modifyEntry);
                    }
                    else if (attr.HasFlag(FileAttributes.Directory))
                    {
                        CreateEntries(root, path, Path.Combine(dest, Path.GetFileName(path)), ignoreFile, ignore, modifyEntry);
                    }
                    else
                    {
                        CreateFileEntry(path, dest, modifyEntry);
                    }
                }
            }
        }

        private bool ShouldIgnore(string root, string path, string ignoreFile, Ignore.Ignore ignore)
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return comparer.Equals(ignoreFile, path) || _ignorePaths.Contains(path, comparer) || ignore.IsIgnored(relative);
        }

        private void CreateFileEntry(string path, string dest, Action<TarEntry> modifyEntry)
        {
            var fileInfo = new FileInfo(path);

            var tarName = Path.Combine(dest, fileInfo.Name);
            tarName = tarName.Replace('\\', '/');
            var entry = TarEntry.CreateTarEntry(tarName);
            entry.Size = fileInfo.Length;

            if (_isLinux)
            {
                FillLinuxFileInfo(entry, path);
            }
            else
            {
                entry.ModTime = fileInfo.LastWriteTime;
                entry.TarHeader.Mode = Convert.ToInt32("100755", 8);
            }

            modifyEntry(entry);

            Entries[tarName] = (path, entry);
        }

        private void CreateLinkEntry(string path, string dest, FileAttributes attributes, Action<TarEntry> modifyEntry)
        {
            var tarName = Path.Combine(dest, Path.GetFileName(path)).Replace('\\', '/');
            var entry = TarEntry.CreateTarEntry(tarName);
            FileSystemInfo link = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(path) : new FileInfo(path);
            var target = link.LinkTarget ?? throw new IOException($"Unsupported reparse point: {path}");
            // SharpZipLib truncates the linkname field rather than writing a long-link header.
            if (System.Text.Encoding.UTF8.GetByteCount(target) > TarHeader.NAMELEN)
                throw new IOException($"Link target does not fit in the tar header: {path}");
            entry.TarHeader.LinkName = target.Replace(Path.DirectorySeparatorChar, '/');
            if (_isLinux)
            {
                FillLinuxFileInfo(entry, path);
            }
            else
            {
                entry.ModTime = link.LastWriteTime;
            }
            entry.TarHeader.TypeFlag = TarHeader.LF_SYMLINK;
            entry.Size = 0;

            modifyEntry(entry);

            Entries[tarName] = (path, entry);
        }

        // ref: https://github.com/mono/mono/tree/master/mcs/class/Mono.Posix/Mono.Unix
        private static void FillLinuxFileInfo(TarEntry entry, string path)
        {
            var info = LinuxFileUtils.LinuxFileInfo.LStat(path);
            entry.ModTime = info.LastModTime;
            // 100xxx
            int maskedMode = 32768 + (info.Mode & 0b_0001_1111_1111);
            entry.TarHeader.Mode = maskedMode;
            entry.UserId = info.OwnerId;
            entry.UserName = null;
            entry.GroupId = info.GroupId;
            entry.GroupName = null;
        }

        public void CreateFolderEntry(string dest, int? ownerId, int? groupId, int? mode)
        {
            var tarName = dest.Replace('\\', '/');
            if (!tarName.EndsWith("/"))
            {
                tarName = tarName + "/";
            }

            var entry = TarEntry.CreateTarEntry(tarName);

            if (ownerId.HasValue)
            {
                entry.UserId = ownerId.Value;
            }

            if (groupId.HasValue)
            {
                entry.GroupId = groupId.Value;
            }

            if (mode.HasValue)
            {
                // 040xxx
                int maskedMode = 16384 + (mode.Value & 0b_0001_1111_1111);
                entry.TarHeader.Mode = maskedMode;
            }
            else
            {
                entry.TarHeader.Mode = Convert.ToInt32("040755", 8);
            }

            if (_reproducable)
            {
                entry.ModTime = new DateTime(2000, 1, 1);
            }

            Entries[tarName] = (null, entry);
        }

        public (string gzipDigest, string tarDigest) WriteFileAndCalcDigests()
        {
            var gzipDigest = SHA256.Create();
            var tarDigest = SHA256.Create();

            using (var outStream = File.Create(_outfile))
            using (var gzipDigestStream = GetHashStream(outStream, gzipDigest))
            using (var gzipStream = GetGZipStream(gzipDigestStream))
            using (var tarDigestStream = GetHashStream(gzipStream, tarDigest))
            using (var tarStream = new TarOutputStream(tarDigestStream, null))
            {
                foreach (var i in Entries)
                {
                    tarStream.PutNextEntry(i.Value.Item2);

                    // directories have null in source file, also exclude links
                    if (i.Value.Item1 != null && i.Value.Item2.TarHeader.TypeFlag != TarHeader.LF_SYMLINK)
                    {
                        using (var fileStream = File.OpenRead(i.Value.Item1))
                        {
                            fileStream.CopyTo(tarStream);
                        }
                    }

                    tarStream.CloseEntry();
                }
            }

            gzipDigest.TransformFinalBlock(new byte[0], 0, 0);
            tarDigest.TransformFinalBlock(new byte[0], 0, 0);

            return (gzipDigest.Hash.ToDigestString(), tarDigest.Hash.ToDigestString());
        }

        public long GetSize()
        {
            var info = new FileInfo(_outfile);
            return info.Length;
        }

        public static string PrintEntry(TarEntry e)
        {
            string desc = null;
            if (e.IsDirectory)
            {
                desc = " - D";
            }
            else if (e.TarHeader.TypeFlag == TarHeader.LF_SYMLINK)
            {
                desc = $" - L -> {e.TarHeader.LinkName}";
            }

            return $"{e.ModTime} {Convert.ToString(e.TarHeader.Mode, 8)} {e.UserId}/{e.UserName} {e.GroupId}/{e.GroupName} {e.Size} bytes - {e.Name} {e.File}{desc}";
        }

        private static Stream GetHashStream(Stream outStream, HashAlgorithm hasher)
        {
            return new HashOutputStream(outStream, hasher);
        }

        private Stream GetGZipStream(Stream outStream)
        {
            return new System.IO.Compression.GZipStream(outStream, System.IO.Compression.CompressionLevel.Optimal);
        }
    }
}
