using System.Text.RegularExpressions;
using Accounts.Application.Abstractions;
using Accounts.Application.Common;
using Accounts.Application.Moderation;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Profiles;

/// <summary>Dedicated support queue. Ownership lookup uses a separate key and can run independently.</summary>
public sealed class ProfileSupportOptions
{
    public bool Enabled { get; set; }
    public bool FreezeLegacy { get; set; }
    public bool RetireLegacy { get; set; }
    public bool LegacyDisabled => FreezeLegacy || RetireLegacy;
    public string? PublicOrigin { get; set; }
    public LegacyReceipt[] LegacyReceipts { get; set; } = [];
    public string InstanceId { get; set; } = "accounts";
    public string Origin { get; set; } = "";
    public string? ServiceKey { get; set; }
    public string? OwnerKey { get; set; }
    public string? DeletionReceiptKey { get; set; }
    /// <summary>Lets Administration have reviewers, owners and people who asked something told by email.</summary>
    public string? DispatchKey { get; set; }
    /// <summary>Where reviewers open the case desk, for those emails.</summary>
    public string? ConsoleOrigin { get; set; }
    public string? ReviewerKey { get; set; }
    /// <summary>Explicit legacy interoperability permission for direct consumers of personal subjects.</summary>
    public string[] SubjectProducts { get; set; } = [];
    public bool AllowPrivateHttp { get; set; }

    public bool Valid(string? providerKey)
    {
        static bool Key(string value) => Convert.TryFromBase64String(value, new byte[64], out var size) &&
            size >= 32 && !value.Any(char.IsWhiteSpace) && Convert.ToBase64String(Convert.FromBase64String(value)) == value;
        Span<byte> bytes = stackalloc byte[64];
        if (providerKey != null && Convert.TryFromBase64String(providerKey, bytes, out var keyLength))
            providerKey = Convert.ToBase64String(bytes[..keyLength]);
        if (!Regex.IsMatch(InstanceId, @"\A[a-z][a-z0-9-]{0,62}\z")) return false;
        if (OwnerKey != null && (!Key(OwnerKey) || OwnerKey == ServiceKey || OwnerKey == providerKey)) return false;
        if (ReviewerKey != null && (!Key(ReviewerKey) || ReviewerKey == OwnerKey || ReviewerKey == ServiceKey ||
            ReviewerKey == providerKey)) return false;
        if (DeletionReceiptKey is { } proof && (!Key(proof) || proof == providerKey || proof == OwnerKey ||
            proof == ReviewerKey || proof == ServiceKey)) return false;
        if (DispatchKey is { } dispatch && (!Key(dispatch) || dispatch == providerKey || dispatch == OwnerKey ||
            dispatch == ReviewerKey || dispatch == ServiceKey || dispatch == DeletionReceiptKey)) return false;
        if (DispatchKey == null ? ConsoleOrigin != null : !Site(ConsoleOrigin) || !Site(PublicOrigin)) return false;
        static bool Site(string? origin) => Uri.TryCreate(origin, UriKind.Absolute, out var site) && site.UserInfo == "" &&
            origin == site.GetLeftPart(UriPartial.Authority) && (site.Scheme == "https" || site.IsLoopback);
        static bool ValidDigest(string digest) => digest.Length == 64 && digest.All(char.IsAsciiHexDigitLower);
        if (LegacyDisabled && (!Enabled || FreezeLegacy && RetireLegacy || OwnerKey == null || ReviewerKey == null ||
            !Site(PublicOrigin) || !PublicOrigin!.StartsWith("https:", StringComparison.Ordinal) ||
            string.Equals(PublicOrigin, Origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))) return false;
        if (!LegacyDisabled && DispatchKey == null && PublicOrigin != null || !RetireLegacy && LegacyReceipts.Length > 0 ||
            LegacyReceipts.Any(r => !Regex.IsMatch(r.Product, @"\A[a-z][a-z0-9_-]{0,63}\z") ||
                !Regex.IsMatch(r.Instance, @"\A[a-z][a-z0-9-]{0,62}\z") || r.Product == ReportCase.EveryProduct ||
                r.Instance == InstanceId || !ValidDigest(r.Digest) || !ValidDigest(r.SourceRevision)) ||
            LegacyReceipts.Select(r => r.Product).Distinct().Count() != LegacyReceipts.Length ||
            LegacyReceipts.Select(r => r.Instance).Distinct().Count() != LegacyReceipts.Length ||
            LegacyReceipts.Select(r => r.Digest).Distinct().Count() != LegacyReceipts.Length) return false;
        if (!Enabled) return true;
        return ServiceKey != null && Key(ServiceKey) && ServiceKey != providerKey &&
            Uri.TryCreate(Origin, UriKind.Absolute, out var uri) && uri.UserInfo == "" && uri.Query == "" &&
            uri.Fragment == "" && uri.AbsolutePath == "/" && Origin.TrimEnd('/') == uri.GetLeftPart(UriPartial.Authority) &&
            (uri.Scheme == "https" || uri.Scheme == "http" && (uri.IsLoopback || AllowPrivateHttp));
    }
}

public sealed record ProfileNotice(Guid RequestId, string Reporter, string Category, string? Reason,
    string Kind, string ItemId, string Version, string Author, bool MembershipChecked, string? Summary, ProfileCopy Copy);
/// <summary>What the person who reports it saw, for the reviewer alone.</summary>
public sealed record ProfileCopy(string Url, string? Text, string? Context, IReadOnlyList<ReportedImage>? Images);
public sealed record VisibilityDecision(long Position, string ItemId, string Kind, string Version, bool Hidden, DateTime At);
public sealed record VisibilityPage(Guid Epoch, long Position, VisibilityDecision[] Events);
public sealed class ProfileSupportUnavailable : Exception;

public interface IProfileSupport
{
    Task<Guid> ReportAsync(ProfileNotice notice, CancellationToken ct);
    Task<VisibilityPage> ReadAsync(Guid? epoch, long after, CancellationToken ct);
    Task AcknowledgeAsync(Guid epoch, long position, CancellationToken ct);
}

/// <summary>Each queue's effective restriction is independent of any existing local decision or earlier queue.</summary>
public sealed class ProfileRestrictionProcessor(IAccountsDbContext db, IOptions<ProfileSupportOptions> options, IProfileSupport service)
{
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled) return false;
        var source = options.Value.InstanceId;
        var previous = await db.ProfileRestrictionCursors.AsNoTracking().SingleOrDefaultAsync(c => c.Source == source, ct);
        var after = previous?.Position ?? 0;
        if (previous != null && previous.Acknowledged < after)
            await AcknowledgeAsync(previous.Epoch, after, ct);

        var page = await service.ReadAsync(previous?.Epoch, after, ct);
        if (page.Epoch == Guid.Empty || previous != null && previous.Epoch != page.Epoch || page.Position < after ||
            page.Events == null || page.Events.Length > 100 || page.Events.Length > page.Position - after ||
            page.Position > after && page.Events.Length == 0)
            throw new ProfileSupportUnavailable();
        var current = after;
        foreach (var item in page.Events)
        {
            if (item == null || item.Position != ++current || item.At.Kind != DateTimeKind.Utc ||
                string.IsNullOrWhiteSpace(item.Version) || item.Version.Length > 128 ||
                item.ItemId != item.ItemId?.ToLowerInvariant() ||
                !(item.Kind == ReportCase.ProfileKind && Ids.IsValid(item.ItemId, Ids.Workspace) ||
                  item.Kind == ReportCase.AgentKind && Ids.IsValid(item.ItemId, Ids.Agent)))
                throw new ProfileSupportUnavailable();
        }
        if (previous != null && after == current) return false;

        // No remote calls in the transaction. Concurrent leases may have applied this page already.
        var written = await db.RetryOnConflictAsync(_ => db.InTransactionAsync(async token =>
        {
            db.ClearChanges();
            await db.LockProfilesAsync(token);
            var cursor = await db.ProfileRestrictionCursors.SingleOrDefaultAsync(c => c.Source == source, token);
            if (cursor?.Epoch != previous?.Epoch || (cursor?.Position ?? 0) != after) return false;
            if (cursor == null)
            {
                cursor = new() { Source = source, Epoch = page.Epoch };
                db.ProfileRestrictionCursors.Add(cursor);
            }
            var ids = page.Events.Select(e => e.ItemId).Distinct().ToArray();
            // A deleted target is an acknowledged no-op. IDs are never recycled.
            var live = await (from profile in db.Profiles.AsNoTracking()
                              join workspace in db.Workspaces on profile.WorkspaceId equals workspace.Id
                              where ids.Contains(profile.Id) && workspace.DeletedAt == null
                              select profile.Id).ToHashSetAsync(token);
            var existing = await db.ProfileRestrictions.Where(r => r.Source == source && ids.Contains(r.ProfileId))
                .ToDictionaryAsync(r => r.ProfileId, token);
            foreach (var item in page.Events.GroupBy(e => e.ItemId).Select(group => group.Last()).OrderBy(e => e.Position))
            {
                if (!live.Contains(item.ItemId)) continue;
                if (!existing.TryGetValue(item.ItemId, out var restriction))
                {
                    restriction = new ProfileRestriction { Source = source, ProfileId = item.ItemId };
                    db.ProfileRestrictions.Add(restriction);
                }
                if (restriction.Position >= item.Position) throw new ProfileSupportUnavailable();
                restriction.FeedId = await db.NextRestrictionIdAsync(token);
                restriction.Position = item.Position;
                restriction.Hidden = item.Hidden;
                restriction.ChangedAt = item.At;
            }
            cursor.Position = current;
            await db.SaveChangesAsync(token);
            return true;
        }, ct), ct);
        if (written && current > 0) await AcknowledgeAsync(page.Epoch, current, ct);
        return current < page.Position;
    }

    private async Task AcknowledgeAsync(Guid epoch, long position, CancellationToken ct)
    {
        await service.AcknowledgeAsync(epoch, position, ct);
        var source = options.Value.InstanceId;
        await db.ProfileRestrictionCursors.Where(c => c.Source == source && c.Epoch == epoch &&
            c.Position >= position && c.Acknowledged < position).ExecuteUpdateAsync(
                set => set.SetProperty(c => c.Acknowledged, position), ct);
    }
}
