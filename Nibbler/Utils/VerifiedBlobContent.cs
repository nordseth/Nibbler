using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Nibbler.Utils;

internal sealed class VerifiedBlobContent(Stream source, string digest, long size) : HttpContent
{
    private readonly long? _start = source.CanSeek ? source.Position : null;
    private bool _started;
    internal bool Verified { get; private set; }

    protected override bool TryComputeLength(out long length)
    {
        length = size;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken)
    {
        Verified = false;
        if (_start.HasValue)
            source.Position = _start.Value;
        else if (_started)
            throw new IOException("Cannot replay a streamed upload; reopen its source and start a fresh upload.");
        _started = true;
        await DescriptorVerifier.CopyAsync(source, stream, digest, size, cancellationToken);
        Verified = true;
    }
}
