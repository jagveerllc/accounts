using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Administration;
using Microsoft.Extensions.Options;
using Accounts.Application.Catalog;
using Accounts.Application.Entitlements;
using Accounts.Domain.Common;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Profiles;

/// <summary>
/// Handles only an operator may take, because they sound like the people who run this installation: the words of
/// <see cref="Slugs.IsReserved"/>, and the names of the installation and its products, alone or in front of a hyphen.
/// </summary>
public sealed class ReservedHandles
{
    private readonly string[] _names;

    /// <param name="installation">Its name (<c>Instance:Name</c>), or null. The first word counts as well: the rest is often "accounts".</param>
    public ReservedHandles(ProductCatalog catalog, string? installation)
    {
        var words = (installation ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(1);
        _names = catalog.Products.Values.SelectMany(p => new[] { p.Key, p.ProductId, p.Name }).Append(installation).Concat(words)
            .Select(Slugs.FromText).Where(n => n.Length >= Slugs.MinLength).Distinct(StringComparer.Ordinal).ToArray();
    }

    public bool Contains(string handle) =>
        Slugs.IsReserved(handle) || _names.Any(n => handle == n || handle.StartsWith(n + "-", StringComparison.Ordinal));
}

/// <summary>
/// Who may have which handle (saas-design.md 12.19). Every handle anyone ever chose stays taken. The unique keys have the last
/// word, so callers retry a race.
/// </summary>
public sealed class Handles(IAccountsDbContext db, ReservedHandles reserved, OperatorAccess operators, TimeProvider time, PrivacyHashes hashes,
    IOptions<AdministrationOptions> administration)
{
    private const string SuffixAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>
    /// Takes <paramref name="handle"/> for a profile, for the caller to put on the workspace or agent and save. A handle that
    /// was the profile's before is free to it.
    /// </summary>
    public async Task TakeAsync(string profileId, string handle, string actorSub, CancellationToken cancellationToken)
    {
        if (await RefusalAsync(handle, profileId, actorSub, cancellationToken) is { } refusal)
            throw refusal;
        var now = time.GetUtcNow().UtcDateTime;
        var own = await db.Handles.Where(h => h.ProfileId == profileId).ToListAsync(cancellationToken);
        if (NextChange(own, now) is { } next)
            throw DomainException.Conflict("handle-changed-recently", $"This handle can change again on {next:MMMM d, yyyy}.");
        if (own.Find(h => h.Name == handle) is { } earlier)
            earlier.TakeAgain(now);
        else
            db.Handles.Add(TakenHandle.Create(handle, profileId, now));
    }

    /// <summary>Why the profile (null: one that doesn't exist yet) can't have the handle, or null when it can.</summary>
    public async Task<DomainException?> RefusalAsync(string handle, string? profileId, string actorSub, CancellationToken cancellationToken)
    {
        if (!Slugs.IsValid(handle))
            return DomainException.Invalid("invalid-handle", Slugs.Rules);
        if (reserved.Contains(handle) && !await CanUseReservedAsync(handle, profileId, actorSub, cancellationToken))
            return DomainException.Invalid("handle-reserved", $"\"{handle}\" is reserved. Choose another handle.");
        return await IsTakenAsync(handle, profileId, cancellationToken)
            ? DomainException.Conflict("handle-taken", $"\"{handle}\" is taken. Choose another handle.")
            : null;
    }

    /// <summary>From when the handle can change again, or null when it can now. The first change is always possible.</summary>
    public static DateTime? NextChange(IReadOnlyCollection<TakenHandle> own, DateTime now) =>
        own.Count > 1 && own.Max(h => h.TakenAt) + TakenHandle.ChangeInterval is var next && next > now ? next : null;

    /// <summary>
    /// A free handle made of a Team's name, on the first attempt without a suffix when it can be. Not of a name that only an
    /// operator may use.
    /// </summary>
    public async Task<string> SuggestAsync(string name, int attempt, CancellationToken cancellationToken)
    {
        var candidate = Slugs.Suggest(name, fallback: "team");
        if (reserved.Contains(candidate))
            return await RandomAsync("team", cancellationToken);
        return attempt == 1 && Slugs.IsValid(candidate) && !await IsTakenAsync(candidate, null, cancellationToken)
            ? candidate
            : await RandomAsync(candidate, cancellationToken);
    }

    /// <summary>A free address <c>{prefix}-xxxxxx</c>, for a workspace whose handle isn't chosen.</summary>
    public async Task<string> RandomAsync(string prefix, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 20; i++)
        {
            var slug = Slugs.WithSuffix(prefix, new string(Random.Shared.GetItems<char>(SuffixAlphabet, i < 10 ? 6 : 8)));
            if (!await IsTakenAsync(slug, null, cancellationToken))
                return slug;
        }
        throw DomainException.Conflict("handle-taken", "Couldn't find a free handle. Choose one yourself.");
    }

    /// <summary>Of a deleted person's handles only hashes stay, and their own log no longer names them.</summary>
    public async Task ForgetAsync(string profileId, CancellationToken cancellationToken)
    {
        var own = await db.Handles.Where(h => h.ProfileId == profileId).ToListAsync(cancellationToken);
        db.Handles.RemoveRange(own);
        db.Handles.AddRange(own.Select(h => h.Scrambled(hashes.Handle(h.Name)[0])));
        await db.WorkspaceActivities.Where(a => a.WorkspaceId == profileId && a.Action == WorkspaceActivity.WorkspaceSlugChanged)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private Task<bool> CanUseReservedAsync(string handle, string? profileId, string actorSub, CancellationToken ct)
    {
        if (!administration.Value.ManageIdentity) return Task.FromResult(operators.IsOperator(actorSub));
        if (profileId == null || Slugs.IsReserved(handle)) return Task.FromResult(false);
        var since = time.GetUtcNow().UtcDateTime.AddHours(-24);
        return db.StaffDecisions.AnyAsync(d => d.Resource == "profiles" && d.Target == profileId &&
            d.Action == "reserve" && d.Stage == "approved" && d.Value == handle && d.RecordedAt > since, ct);
    }

    internal async Task<bool> IsTakenAsync(string handle, string? profileId, CancellationToken cancellationToken)
    {
        var candidates = hashes.Handle(handle);
        return await db.Handles.AnyAsync(h => candidates.Contains(h.Name) || h.Name == handle && (h.ProfileId == null || h.ProfileId != profileId), cancellationToken) ||
               await db.Workspaces.AnyAsync(w => w.Slug == handle && w.Id != profileId, cancellationToken);
    }
}
