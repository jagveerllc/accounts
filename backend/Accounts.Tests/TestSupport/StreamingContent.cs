using System.Net;

namespace Accounts.Tests.TestSupport;

/// <summary>A body that doesn't say its length, so it is sent in chunks.</summary>
internal sealed class StreamingContent(byte[] bytes) : HttpContent
{
    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(bytes.AsMemory(0, bytes.Length - 1));
        await stream.WriteAsync(bytes.AsMemory(bytes.Length - 1));
    }
}
