using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Accounts.Domain.Common;

/// <summary>
/// Prefixed ULIDs: <c>{prefix}_</c> plus a 26-character ULID in lowercase Crockford base32
/// (48-bit millisecond timestamp, 80 random bits). They sort by creation time.
/// </summary>
public static partial class Ids
{
    public const string Workspace = "ws";
    public const string Account = "acc";
    public const string Invitation = "inv";
    public const string Reservation = "rsv";
    public const string UsageRecord = "usg";
    public const string CreditGrant = "crd";
    public const string Agent = "agt";
    public const string InviteLink = "lnk";
    public const string ReportCase = "cas";
    public const string Report = "rep";
    public const string Picture = "pic";

    /// <summary>The longest any of these is (columns that hold an ID).</summary>
    public const int MaxLength = 32;

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    public static string New(string prefix, DateTimeOffset now) => $"{prefix}_{NewUlid(now)}";

    /// <summary>A ULID for <paramref name="now"/>, in lowercase.</summary>
    public static string NewUlid(DateTimeOffset now)
    {
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);

        var value = (UInt128)(ulong)now.ToUnixTimeMilliseconds() << 80;
        UInt128 randomBits = 0;
        foreach (var b in random)
            randomBits = (randomBits << 8) | b;
        value |= randomBits;

        Span<char> chars = stackalloc char[26];
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    /// <summary>True for <c>{prefix}_</c> plus a ULID (case-insensitive).</summary>
    public static bool IsValid(string? value, string prefix) =>
        value is not null &&
        value.Length == prefix.Length + 27 &&
        value.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase) &&
        UlidPattern().IsMatch(value.AsSpan(prefix.Length + 1));

    [GeneratedRegex("^[0-7][0-9a-hjkmnp-tv-z]{25}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UlidPattern();
}
