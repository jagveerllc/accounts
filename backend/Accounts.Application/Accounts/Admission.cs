using Accounts.Application.Abstractions;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Accounts;

/// <summary>The people who run this installation (<c>Operator:Subjects</c>, their sign-in subjects).</summary>
public sealed class OperatorOptions
{
    public const string SectionName = "Operator";
    public string[] Subjects { get; set; } = [];

    /// <summary>Those of them, or of <c>Administration:Grants</c>, whose own workspaces have no limits (<see cref="Entitlements.WithoutLimits"/>).</summary>
    public string[] Unlimited { get; set; } = [];
}

/// <summary>One authority per installation. The persisted scope includes the issuer to prevent subject collisions.</summary>
public sealed class AdmissionOptions
{
    public string Admission { get; set; } = "open";
    public bool ManagedAccess { get; set; }
    public string[] Operators { get; set; } = [];
    public string[] InvitedSubjects { get; set; } = [];
    public string[] ApprovedSubjects { get; set; } = [];
    /// <summary>The decisions about joining the installation: <see cref="OperatorDecision.Target"/> is the person's subject.</summary>
    public const string Scope = "admission";
    public bool IsOperator(string sub) => Operators.Contains(sub, StringComparer.Ordinal);

    public async Task RequireAsync(IAccountsDbContext db, string sub, DateTime now, CancellationToken ct)
    {
        if (Admission == "open" || !ManagedAccess && IsOperator(sub)) return;
        if (Admission == "closed")
            throw DomainException.Forbidden("admission-closed", "This installation is closed to new accounts.");
        var decision = await db.OperatorDecisions.AsNoTracking()
            .SingleOrDefaultAsync(d => d.Scope == Scope && d.Target == sub && d.ReplacedAt == null, ct);
        if (decision?.Action == "deny")
            throw DomainException.Forbidden("admission-denied", "The operator declined your request.");
        var listed = Admission == "invite" ? InvitedSubjects : ApprovedSubjects;
        if (decision?.Action == "allow" || listed.Contains(sub, StringComparer.Ordinal)) return;
        if (Admission == "invite")
            throw DomainException.Forbidden("admission-required", "Contact the operator for an invitation.");
        if (decision is null)
        {
            db.OperatorDecisions.Add(new OperatorDecision
            {
                Id = Guid.NewGuid(), Scope = Scope, Target = sub, Revision = 1, Action = "pending",
                Actor = "registration", Reason = "Awaiting approval", CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
        throw DomainException.Forbidden("admission-pending", "Your request is waiting for operator approval.");
    }
}
