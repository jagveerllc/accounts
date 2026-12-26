using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Accounts.Domain.Accounts;

namespace Accounts.Application.Common;

/// <summary>
/// First candidate is always the write key. Look up previous keys and pre-upgrade digests as well.
/// Wrapping the original digest lets operators protect existing rows without recovering private data.
/// </summary>
public sealed class PrivacyHashes
{
    private readonly byte[][] _keys;

    public PrivacyHashes(string clientSecret, string? secret, IEnumerable<string> previous)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);
        var dedicated = previous.Prepend(secret).Where(key => !string.IsNullOrWhiteSpace(key)).Select(key => key!).ToArray();
        if (dedicated.Any(k => k.Trim().Length < 32))
            throw new InvalidOperationException("Privacy hash keys must be at least 32 characters.");
        _keys = dedicated.Append(clientSecret).Distinct(StringComparer.Ordinal).Select(k =>
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(k), "accounts/privacy/v1"u8)).ToArray();
    }

    public string[] Invitation(string? email) => Candidates("invitation", Account.NormalizeEmail(email));

    public string[] Usage(string? email) => Candidates("usage", Account.NormalizeEmail(email));

    public string[] Handle(string name) => Candidates("handle", "handle:" + name);

    private string[] Candidates(string purpose, string input)
    {
        var legacy = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
        return [.. _keys.Select(key => Wrap(key, purpose, legacy)), legacy];
    }

    private static string Wrap(byte[] key, string purpose, string digest) =>
        "v1-" + Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose + ":" + digest)));
}
