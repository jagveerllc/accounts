using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Common;
using Accounts.Domain.Accounts;
using Accounts.Domain.Moderation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Moderation;

/// <summary>
/// The installation's operators, who decide on reports (saas-design.md 12.18). Nobody decides about the content of a
/// workspace they are in while another moderator could. Where none could, such as with a single moderator, they decide
/// themselves: otherwise three reports would hide their content for good.
/// </summary>
public sealed class Moderators(IAccountsDbContext db, IOptions<OperatorOptions> options)
{
    public IQueryable<Account> All
    {
        get
        {
            var subjects = options.Value.Subjects;
            return db.Accounts.AsNoTracking().Where(a => subjects.Contains(a.Sub) && a.DeletedAt == null);
        }
    }

    /// <summary>Whether a moderator is there who isn't in the workspace.</summary>
    public Task<bool> AnyOutsideAsync(string workspaceId, CancellationToken cancellationToken) =>
        All.AnyAsync(a => !db.Members.Any(m => m.WorkspaceId == workspaceId && m.AccountId == a.Id), cancellationToken);

    /// <summary>The cases a moderator may decide.</summary>
    public IQueryable<ReportCase> CasesFor(string accountId)
    {
        var all = All;
        return db.ReportCases.Where(c => !db.Members.Any(m => m.WorkspaceId == c.AuthorWorkspaceId && m.AccountId == accountId) ||
                                         !all.Any(a => !db.Members.Any(m => m.WorkspaceId == c.AuthorWorkspaceId && m.AccountId == a.Id)));
    }
}
