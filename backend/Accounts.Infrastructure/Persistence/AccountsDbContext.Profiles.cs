using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Infrastructure.Persistence;

public sealed partial class AccountsDbContext
{
    public DbSet<Profile> Profiles => Set<Profile>();

    public DbSet<ProfilePicture> ProfilePictures => Set<ProfilePicture>();

    public DbSet<TakenHandle> Handles => Set<TakenHandle>();

    public DbSet<ProfileRelation> ProfileRelations => Set<ProfileRelation>();

    public DbSet<ProfileReader> ProfileReaders => Set<ProfileReader>();

    public DbSet<ProfileChange> ProfileChanges => Set<ProfileChange>();

    public DbSet<ProfileRestriction> ProfileRestrictions => Set<ProfileRestriction>();

    public DbSet<ProfileRestrictionCursor> ProfileRestrictionCursors => Set<ProfileRestrictionCursor>();

    public async Task<long> NextRestrictionIdAsync(CancellationToken ct)
    {
        if (Database.CurrentTransaction == null)
            throw new InvalidOperationException("The decision feed requires a transaction.");
        // Preserve the existing /v1/report-decisions cursor, including after pruning or deleting the last row.
        // Always take the profile lock first, just as SaveChanges does for legacy case decisions.
        await LockFeedAsync<ReportDecision>(ct);
        if (Database.IsNpgsql())
            return await Database.SqlQuery<long>($"""
                SELECT nextval(pg_get_serial_sequence('"ReportDecisions"', 'Id')) AS "Value"
                """).SingleAsync(ct);
        // In-memory SQLite test database. Advance the same AUTOINCREMENT counter used by the legacy writer.
        await Database.ExecuteSqlRawAsync("""
            INSERT INTO sqlite_sequence(name,seq)
            SELECT 'ReportDecisions',0 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name='ReportDecisions');
            UPDATE sqlite_sequence SET seq = seq + 1 WHERE name='ReportDecisions';
            """, ct);
        return await Database.SqlQuery<long>($"SELECT seq AS Value FROM sqlite_sequence WHERE name='ReportDecisions'")
            .SingleAsync(ct);
    }

    public Task LockProfilesAsync(CancellationToken cancellationToken) => LockFeedAsync<ProfileChange>(cancellationToken);

    /// <summary>
    /// Gives every new workspace and agent its profile, and writes down whose profile, follow or block this save changes for
    /// the apps to read (<see cref="ProfileChange"/>).
    /// </summary>
    /// <returns>The profiles that go with a workspace deleted here.</returns>
    private async Task<string[]> TrackProfilesAsync(CancellationToken cancellationToken)
    {
        ChangeTracker.DetectChanges();
        var workspaces = ChangeTracker.Entries<Workspace>().ToList();
        var agents = ChangeTracker.Entries<WorkspaceAgent>().ToList();
        // A save that is tried again has them already.
        var known = ChangeTracker.Entries<Profile>().Select(e => e.Entity.Id).ToHashSet(StringComparer.Ordinal);
        Profiles.AddRange(workspaces.Where(e => e.State == EntityState.Added && !known.Contains(e.Entity.Id)).Select(e => Profile.Of(e.Entity))
            .Concat(agents.Where(e => e.State == EntityState.Added && !known.Contains(e.Entity.Id)).Select(e => Profile.Of(e.Entity))));

        var closing = workspaces.Where(e => e.State == EntityState.Modified && e.Property(w => w.DeletedAt).IsModified && e.Entity.IsDeleted)
            .Select(e => e.Entity.Id).ToArray();
        var removed = agents.Where(e => e.State == EntityState.Deleted && !closing.Contains(e.Property(a => a.WorkspaceId).OriginalValue))
            .ToDictionary(e => e.Entity.Id, e => e.Entity, StringComparer.Ordinal);
        // One without a handle never did anything public, or a moderator took the handle back.
        var unknown = removed.Values.Where(a => a.Handle is null).Select(a => a.Id).ToArray();
        if (removed.Count > unknown.Length)
            foreach (var profile in await Profiles.Where(p => removed.Keys.Contains(p.Id) && !unknown.Contains(p.Id)).ToListAsync(cancellationToken))
                profile.Outlive(removed[profile.Id]);
        // A Team's agents go with it, the ones that it removed before too.
        string[] deleted = closing.Length == 0
            ? unknown
            : [.. unknown, .. closing, .. await Profiles.Where(p => closing.Contains(p.WorkspaceId) && p.Id != p.WorkspaceId).Select(p => p.Id)
                .ToListAsync(cancellationToken)];
        var changed = deleted
            .Concat(workspaces.Where(e => e.State == EntityState.Modified &&
                    (e.Property(w => w.Slug).IsModified || e.Property(w => w.Name).IsModified && !e.Entity.IsPersonal))
                .Select(e => e.Entity.Id))
            .Concat(agents.Where(e => e.State == EntityState.Modified &&
                    (e.Property(a => a.Name).IsModified || e.Property(a => a.Handle).IsModified))
                .Select(e => e.Entity.Id))
            .Concat(ChangeTracker.Entries<Profile>().Where(e => e.State == EntityState.Modified).Select(e => e.Entity.Id))
            // One that is taken back was its owner's before.
            .Concat(ChangeTracker.Entries<TakenHandle>().Where(e => e.State is EntityState.Added or EntityState.Modified)
                .Select(e => e.State == EntityState.Added ? e.Entity.ProfileId : e.Property(h => h.ProfileId).OriginalValue).OfType<string>())
            .Concat(ChangeTracker.Entries<ProfileRestriction>()
                .Where(e => e.State is EntityState.Added or EntityState.Modified).Select(e => e.Entity.ProfileId))
            .Concat(ChangeTracker.Entries<ReportCase>().Where(e =>
                    e.Entity.Kind is ReportCase.ProfileKind or ReportCase.AgentKind &&
                    (e.State == EntityState.Modified && e.Property(c => c.Hidden).IsModified || e.State == EntityState.Added && e.Entity.Hidden))
                .Select(e => e.Entity.ItemId));
        var now = _time.GetUtcNow().UtcDateTime;
        AddProfileChanges(changed.Distinct(StringComparer.Ordinal).Select(id => ProfileChange.Of(id, now))
            .Concat(ChangeTracker.Entries<ProfileRelation>().Where(e => e.State is EntityState.Added or EntityState.Deleted)
                .Select(e => ProfileChange.Of(e.Entity, now))));
        return deleted;
    }

    private void AddProfileChanges(IEnumerable<ProfileChange> changes)
    {
        var tracked = ChangeTracker.Entries<ProfileChange>().Where(e => e.State == EntityState.Added)
            .Select(e => (e.Entity.Kind, e.Entity.ProfileId, e.Entity.TargetId)).ToHashSet();
        ProfileChanges.AddRange(changes.Where(c => tracked.Add((c.Kind, c.ProfileId, c.TargetId))).ToList());
    }

    /// <summary>Deletes them with their pictures, follows and blocks. Their handles stay taken, and the apps still hear of it.</summary>
    private async Task DeleteProfilesAsync(string[] ids, CancellationToken cancellationToken)
    {
        await Profiles.Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync(cancellationToken);
        await ProfileChanges.Where(c => c.Kind != ProfileChangeKind.Profile && (ids.Contains(c.ProfileId) || ids.Contains(c.TargetId)))
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Each profile, follow and block is in the list once, at its newest place.</summary>
    private Task DropEarlierChangesAsync(string[] profileIds, CancellationToken cancellationToken) =>
        ProfileChanges.Where(c => profileIds.Contains(c.ProfileId) && ProfileChanges.Any(newer =>
                newer.ProfileId == c.ProfileId && newer.TargetId == c.TargetId && newer.Kind == c.Kind && newer.Id > c.Id))
            .ExecuteDeleteAsync(cancellationToken);
}
