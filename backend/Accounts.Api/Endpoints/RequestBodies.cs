namespace Accounts.Api.Endpoints;

internal static class RequestBodies
{
    /// <summary>
    /// The whole body, or null when it has more than <paramref name="limit"/> bytes. A request that doesn't say its length
    /// (a chunked one) is read up to one byte past the limit, never further.
    /// </summary>
    public static async ValueTask<byte[]?> ReadBodyAsync(this HttpRequest request, int limit, CancellationToken ct)
    {
        if (request.ContentLength > limit)
            return null;
        var bytes = new byte[(request.ContentLength ?? limit) + 1];
        var count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        return count > limit ? null : bytes[..count];
    }
}
