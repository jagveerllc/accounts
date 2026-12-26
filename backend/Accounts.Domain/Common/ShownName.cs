using Jagveer.Platform.Contracts.Formats;

namespace Accounts.Domain.Common;

/// <summary>
/// The name of a person, a Team or an agent. Every app shows it, and emails, claims and invitations have it: one line in which
/// everything can be seen, so nobody looks like somebody else.
/// </summary>
internal static class ShownName
{
    public static string Valid(string? name, int max) =>
        ShownText.Clean(name, max) is { } clean && clean.Length <= max
            ? clean
            : throw DomainException.Invalid("invalid-name", $"A name is one line of 1 to {max} characters that can be seen.");
}
