namespace Accounts.Domain.Common;

/// <summary>Keep external text within its column limit without cutting a UTF-16 surrogate pair in half.</summary>
internal static class StoredText
{
    public static string Clip(string value, int maxLength)
    {
        var length = Math.Min(value.Length, maxLength);
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
            length--;
        return value[..length].Replace('\0', '\uFFFD');
    }
}
