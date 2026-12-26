using Accounts.Application.Email;
using MimeKit;

namespace Accounts.Infrastructure.Email;

internal sealed class InvitationMailbox : IInvitationMailbox
{
    public bool IsValid(string? address)
    {
        // Check the original input before trimming so a trailing newline is still rejected.
        if (string.IsNullOrWhiteSpace(address) || address.Any(char.IsControl)) return false;
        var trimmed = address.Trim();
        return MailboxAddress.TryParse(trimmed, out var mailbox) && mailbox.Domain.Length > 0 && mailbox.Address == trimmed;
    }
}
