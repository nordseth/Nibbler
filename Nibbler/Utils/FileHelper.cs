using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nibbler.Utils
{
    public static class FileHelper
    {
        // https://github.com/docker/distribution/blob/master/docs/spec/api.md#digest-parameter
        public static string Digest(this Stream stream)
        {
            using (var hasher = SHA256.Create())
            {
                var hash = hasher.ComputeHash(stream);
                return ToDigestString(hash);
            }
        }

        public static string Digest(this byte[] bytes)
        {
            using (var hasher = SHA256.Create())
            {
                var hash = hasher.ComputeHash(bytes);
                return ToDigestString(hash);
            }
        }

        public static string ToDigestString(this byte[] hash)
        {
            return $"sha256:{BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant()}";
        }

        public static string AsOctalString(this int? mode)
        {
            if (mode.HasValue)
            {
                return Convert.ToString(mode.Value, 8);
            }
            else
            {
                return null;
            }
        }

        public static string DigestToFilename(string digest)
        {
            ValidateFileDigest(digest);
            return digest.Replace(':', '_');
        }

        internal static void ValidateFileDigest(string digest)
        {
            if (digest is { Length: >= 7 })
            {
                var hexLength = digest.AsSpan(0, 7) switch
                {
                    "sha256:" => 64,
                    "sha384:" => 96,
                    "sha512:" => 128,
                    _ => -1
                };
                var hex = digest.AsSpan(7);
                if (hex.Length == hexLength && !hex.ContainsAnyExcept("0123456789abcdef"))
                    return;
            }
            throw new InvalidDataException("Expected a canonical SHA digest for a local image descriptor.");
        }
    }
}
