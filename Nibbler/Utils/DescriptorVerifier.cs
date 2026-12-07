using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Nibbler.Utils;

internal static class DescriptorVerifier
{
    internal static void Validate(string digest, long? size = null)
    {
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.Ordinal)
            || digest.AsSpan(7).ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidDataException($"Invalid or unsupported OCI digest: {digest}");
        if (size < 0)
            throw new InvalidDataException($"Invalid descriptor size for {digest}: {size}");
    }

    internal static void CheckSize(string digest, long? expected, long actual)
    {
        if (expected.HasValue && expected.Value != actual)
            throw new InvalidDataException($"Size mismatch for {digest}: expected {expected}, got {actual}");
    }

    internal static void CheckDigest(string expected, string actual)
    {
        if (actual != expected)
            throw new InvalidDataException($"Digest mismatch: expected {expected}, got {actual}");
    }

    internal static void Verify(byte[] bytes, string digest, long? size = null)
    {
        Validate(digest, size);
        CheckSize(digest, size, bytes.LongLength);
        CheckDigest(digest, bytes.Digest());
    }

    internal static async Task CopyAsync(Stream source, Stream destination, string digest, long size,
        CancellationToken cancellationToken = default)
    {
        Validate(digest, size);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long count = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            count = checked(count + read);
            if (count > size)
                CheckSize(digest, size, count);
            hash.AppendData(buffer, 0, read);
            if (count == size)
            {
                // Don't complete a fixed-length HTTP body until the source has reached a verified EOF.
                if (await source.ReadAsync(new byte[1].AsMemory(), cancellationToken) != 0)
                    throw new InvalidDataException($"Trailing bytes after {size} bytes for {digest}");
                CheckDigest(digest, hash.GetHashAndReset().ToDigestString());
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                return;
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        CheckSize(digest, size, count);
        CheckDigest(digest, hash.GetHashAndReset().ToDigestString());
    }
}
