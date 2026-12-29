using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Connectors;
using Accounts.Application.Entitlements;
using Accounts.Application.Moderation;
using Accounts.Application.Profiles;
using Accounts.Application.Workspaces;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Accounts;

/// <summary>A data export: its file name, and a writer that streams the JSON from the database as it is read.</summary>
public sealed record AccountDataExport(string FileName, Func<Stream, CancellationToken, Task> WriteToAsync);

/// <summary>
/// Everything the control plane keeps about the signed-in person, as one JSON document (saas-design.md 12.17,
/// "Download your data"): the account, their profile with whom they follow and block, notification preferences, their settings in the apps, memberships and roles, invitations received and
/// sent, agents they added, their own usage records in every workspace, the activity entries they made or that were
/// about them, their requests for access and what became of them, their reports, the decisions about their own content and
/// their appeals, and their marketplace purchases, sales and payouts.
/// Other people appear only by ID, except where the person was shown them already (who invited them).
/// Billing records stay with the workspace (its Billing page). The products export their own data.
/// A new table with an account in it is exported here, or listed with a reason in the tests (AccountDataExportTests).
/// </summary>
public sealed record ExportAccountDataQuery(string AccountId) : IRequest<AccountDataExport>;

public sealed class ExportAccountDataQueryHandler : IRequestHandler<ExportAccountDataQuery, AccountDataExport>
{
    /// <summary>The <c>format</c> field: changes that remove or rename a field get a new number.</summary>
    public const string Format = "account-export/1";

    private const int FlushEvery = 200;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IAccountsDbContext _db;
    private readonly TimeProvider _time;
    private readonly ConnectorRegistry _connectors;
    private readonly IMarketplaceRecords _marketplace;

    public ExportAccountDataQueryHandler(
        IAccountsDbContext db, TimeProvider time, ConnectorRegistry connectors, IMarketplaceRecords marketplace)
    {
        _marketplace = marketplace;
        _db = db;
        _time = time;
        _connectors = connectors;
    }

    public async Task<AccountDataExport> Handle(ExportAccountDataQuery request, CancellationToken cancellationToken)
    {
        var account = await _db.Accounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == request.AccountId && a.DeletedAt == null, cancellationToken)
            ?? throw DomainException.NotFound("account-not-found", "Account not found.");
        var now = _time.GetUtcNow().UtcDateTime;
        return new AccountDataExport($"account-data-{now:yyyy-MM-dd}.json", (stream, ct) => WriteAsync(account, now, stream, ct));
    }

    private async Task WriteAsync(Account account, DateTime now, Stream stream, CancellationToken cancellationToken)
    {
        await using var json = new Utf8JsonWriter(stream, WriterOptions);
        json.WriteStartObject();
        json.WriteString("format", Format);
        json.WriteString("exportedAt", Time(now));

        json.WriteStartObject("account");
        json.WriteString("id", account.Id);
        json.WriteString("sub", account.Sub);
        json.WriteString("email", account.Email);
        json.WriteBoolean("emailVerified", account.EmailVerified);
        json.WriteString("name", account.Name);
        WriteNullable(json, "username", account.Username);
        json.WriteString("createdAt", Time(account.CreatedAt));
        json.WriteString("lastSeenAt", Time(account.LastSeenAt));
        WriteNullable(json, "lastSignInAt", account.LastSignInAt is { } signIn ? Time(signIn) : null);
        json.WriteEndObject();

        var preferences = await _db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.AccountId == account.Id, cancellationToken)
            ?? NotificationPreferences.Defaults(account.Id);
        json.WriteStartObject("notificationPreferences");
        json.WriteBoolean("activity", preferences.Activity);
        json.WriteString("digest", Lower(preferences.Digest));
        json.WriteStartObject("usageAlerts");
        WriteNumbers(json, "includedUsage", preferences.IncludedUsageAlerts);
        WriteNumbers(json, "spendLimit", preferences.SpendLimitAlerts);
        json.WriteEndObject();
        json.WriteEndObject();

        // Include the verified owner's invitation requests and outcomes without staff identities or case notes.
        json.WriteStartArray("invitationPreferences");
        await foreach (var entry in _db.StaffDecisions.AsNoTracking().Where(d => d.Target == account.Id &&
                           (d.Resource == "invitation-consent" && d.ActorId == account.Id ||
                            d.Resource == "invitations" && (d.Stage == "approved" || d.Stage == "rejected")))
                       .OrderBy(d => d.RecordedAt).ThenBy(d => d.Id).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("status", entry.Stage);
            json.WriteString("at", Time(entry.RecordedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        json.WriteStartArray("settings");
        await foreach (var setting in _db.AccountSettings.AsNoTracking().Where(s => s.AccountId == account.Id)
                           .OrderBy(s => s.Product).ThenBy(s => s.Key).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            WriteNullable(json, "app", setting.Product == AccountSetting.EveryApp ? null : setting.Product);
            json.WriteString("name", setting.Key);
            json.WritePropertyName("value");
            json.WriteRawValue(setting.Value);
            json.WriteString("updatedAt", Time(setting.UpdatedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        // Personal first, then Teams by name, as everywhere else.
        var memberships = await _db.Members.AsNoTracking()
            .Where(m => m.AccountId == account.Id)
            .Join(_db.Workspaces.AsNoTracking(), m => m.WorkspaceId, w => w.Id,
                (m, w) => new { w.Id, w.Slug, w.Name, w.Kind, w.DeletedAt, m.Role, m.JoinedAt })
            .Where(x => x.DeletedAt == null)
            .ToListAsync(cancellationToken);
        json.WriteStartArray("memberships");
        foreach (var m in WorkspaceDto.InClaimOrder(memberships, m => m.Kind, m => m.Name, m => m.Id))
        {
            json.WriteStartObject();
            json.WriteString("workspaceId", m.Id);
            json.WriteString("slug", m.Slug);
            json.WriteString("name", m.Name);
            json.WriteString("kind", Lower(m.Kind));
            json.WriteString("role", Workspace.RoleName(m.Role));
            json.WriteString("joinedAt", Time(m.JoinedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        await WriteProfileAsync(json, memberships.Single(m => m.Kind == WorkspaceKind.Personal).Id, cancellationToken);

        // Only granted permissions and dates belong in the export. Never serialize a grant entity.
        json.WriteStartArray("connections");
        var connections = _db.ConnectorGrants.AsNoTracking()
            .Where(g => g.AccountId == account.Id && g.AccessHash != null && g.ExpiresAt > now)
            .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id)
            .Select(g => new { g.ClientId, g.Product, g.WorkspaceId, g.Scope, g.CreatedAt, g.ExpiresAt });
        await foreach (var grant in connections.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("clientName", _connectors.Client(grant.ClientId)?.Name ?? "Disconnected client");
            json.WriteString("product", grant.Product);
            json.WriteString("workspaceId", grant.WorkspaceId);
            json.WriteString("scope", grant.Scope);
            json.WriteString("createdAt", Time(grant.CreatedAt));
            json.WriteString("expiresAt", Time(grant.ExpiresAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        var invitationsReceived = await _db.Invitations.AsNoTracking()
            .Where(i => i.AcceptedByAccountId == account.Id ||
                        (i.AcceptedByAccountId == null && account.EmailVerified && account.EmailNormalized != "" &&
                         i.EmailNormalized == account.EmailNormalized))
            .Join(_db.Workspaces.AsNoTracking(), i => i.WorkspaceId, w => w.Id, (i, w) => new { Invitation = i, WorkspaceName = w.Name })
            .OrderBy(x => x.Invitation.CreatedAt).ThenBy(x => x.Invitation.Id)
            .ToListAsync(cancellationToken);
        var inviterIds = invitationsReceived.Select(x => x.Invitation.InvitedByAccountId).Distinct().ToList();
        var inviters = await _db.Accounts.AsNoTracking()
            .Where(a => inviterIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        json.WriteStartArray("invitationsReceived");
        foreach (var x in invitationsReceived)
        {
            json.WriteStartObject();
            WriteInvitation(json, x.Invitation, x.WorkspaceName, now);
            json.WriteString("invitedByName", inviters.GetValueOrDefault(x.Invitation.InvitedByAccountId, ""));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        json.WriteStartArray("invitationsSent");
        await foreach (var x in _db.Invitations.AsNoTracking()
                           .Where(i => i.InvitedByAccountId == account.Id)
                           .Join(_db.Workspaces.AsNoTracking(), i => i.WorkspaceId, w => w.Id,
                               (i, w) => new { Invitation = i, WorkspaceName = w.Name })
                           .OrderBy(x => x.Invitation.CreatedAt).ThenBy(x => x.Invitation.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            WriteInvitation(json, x.Invitation, x.WorkspaceName, now);
            json.WriteEndObject();
        }
        json.WriteEndArray();

        // Invite links and allowed email domains the person created (never a link's token or its hash).
        json.WriteStartArray("inviteLinksCreated");
        await foreach (var x in _db.InviteLinks.AsNoTracking()
                           .Where(l => l.CreatedByAccountId == account.Id)
                           .Join(_db.Workspaces.AsNoTracking(), l => l.WorkspaceId, w => w.Id,
                               (l, w) => new { Link = l, WorkspaceName = w.Name })
                           .OrderBy(x => x.Link.CreatedAt).ThenBy(x => x.Link.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", x.Link.Id);
            json.WriteString("workspaceId", x.Link.WorkspaceId);
            json.WriteString("workspaceName", x.WorkspaceName);
            json.WriteString("role", Workspace.RoleName(x.Link.Role));
            json.WriteString("status", Camel(x.Link.StatusAt(now)));
            json.WriteString("createdAt", Time(x.Link.CreatedAt));
            json.WriteString("expiresAt", Time(x.Link.ExpiresAt));
            json.WriteNumber("maxUses", x.Link.MaxUses);
            json.WriteNumber("useCount", x.Link.UseCount);
            WriteNullable(json, "lastUsedAt", x.Link.LastUsedAt is { } used ? Time(used) : null);
            WriteNullable(json, "renewedAt", x.Link.RenewedAt is { } renewed ? Time(renewed) : null);
            WriteNullable(json, "revokedAt", x.Link.RevokedAt is { } revoked ? Time(revoked) : null);
            json.WriteEndObject();
        }
        json.WriteEndArray();

        json.WriteStartArray("emailDomainsAdded");
        await foreach (var x in _db.AllowedEmailDomains.AsNoTracking()
                           .Where(d => d.AddedByAccountId == account.Id)
                           .Join(_db.Workspaces.AsNoTracking(), d => d.WorkspaceId, w => w.Id,
                               (d, w) => new { Domain = d, WorkspaceName = w.Name })
                           .OrderBy(x => x.Domain.CreatedAt).ThenBy(x => x.Domain.Domain)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("workspaceId", x.Domain.WorkspaceId);
            json.WriteString("workspaceName", x.WorkspaceName);
            json.WriteString("domain", x.Domain.Domain);
            json.WriteString("createdAt", Time(x.Domain.CreatedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();
        await json.FlushAsync(cancellationToken);

        json.WriteStartArray("agentsCreated");
        await foreach (var x in _db.Agents.AsNoTracking()
                           .Where(a => a.CreatedBySub == account.Sub)
                           .Join(_db.Workspaces.AsNoTracking(), a => a.WorkspaceId, w => w.Id,
                               (a, w) => new { Agent = a, WorkspaceName = w.Name })
                           .OrderBy(x => x.Agent.CreatedAt).ThenBy(x => x.Agent.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", x.Agent.Id);
            json.WriteString("workspaceId", x.Agent.WorkspaceId);
            json.WriteString("workspaceName", x.WorkspaceName);
            json.WriteString("product", x.Agent.Product);
            json.WriteString("name", x.Agent.Name);
            json.WriteString("role", Workspace.RoleName(x.Agent.Role));
            json.WriteString("createdAt", Time(x.Agent.CreatedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        json.WriteStartArray("usageRecords");
        var written = 0;
        await foreach (var record in _db.UsageRecords.AsNoTracking()
                           .Where(r => r.AccountId == account.Id)
                           .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", record.Id);
            json.WriteString("workspaceId", record.WorkspaceId);
            json.WriteString("product", record.Product);
            json.WriteString("meter", record.Meter);
            json.WriteString("quantity", record.Quantity.ToString("0.#########", CultureInfo.InvariantCulture));
            json.WriteString("amountUsd", Money.FormatUsd(record.AmountMicros));
            json.WriteString("includedUsd", Money.FormatUsd(record.IncludedMicros));
            json.WriteString("creditUsd", Money.FormatUsd(record.CreditMicros));
            json.WriteString("onDemandUsd", Money.FormatUsd(record.OnDemandMicros));
            json.WriteString("onDemandBilledUsd", Money.FormatUsd(record.OnDemandBilledMicros));
            json.WriteString("periodStart", Time(record.PeriodStart));
            json.WriteString("createdAt", Time(record.CreatedAt));
            WriteNullable(json, "reservationId", record.ReservationId);
            json.WriteEndObject();
            if (++written % FlushEvery == 0)
                await json.FlushAsync(cancellationToken);
        }
        json.WriteEndArray();
        await json.FlushAsync(cancellationToken);

        json.WriteStartArray("activity");
        written = 0;
        await foreach (var entry in _db.WorkspaceActivities.AsNoTracking()
                           .Where(a => a.ActorAccountId == account.Id || a.TargetAccountId == account.Id)
                           .OrderBy(a => a.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteNumber("id", entry.Id);
            json.WriteString("workspaceId", entry.WorkspaceId);
            json.WriteString("at", Time(entry.At));
            json.WriteString("action", entry.Action);
            WriteNullable(json, "actorAccountId", entry.ActorAccountId);
            WriteNullable(json, "actorProduct", entry.ActorProduct);
            WriteNullable(json, "targetAccountId", entry.TargetAccountId);
            WriteNullable(json, "subject", entry.Subject);
            WriteNullable(json, "product", entry.Product);
            WriteNullable(json, "from", entry.From);
            WriteNullable(json, "to", entry.To);
            json.WriteEndObject();
            if (++written % FlushEvery == 0)
                await json.FlushAsync(cancellationToken);
        }
        json.WriteEndArray();

        await WriteAccessRequestsAsync(json, account, cancellationToken);
        await WriteReportsAsync(json, account.Id, cancellationToken);
        await WriteMarketplaceAsync(json, account.Id, cancellationToken);

        json.WriteEndObject();
        await json.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// The person's own profile, the handles they ever had, which apps know them, and whom they follow and block. Of those who
    /// follow them only the number: that is the others' choice.
    /// </summary>
    private async Task WriteProfileAsync(Utf8JsonWriter json, string id, CancellationToken cancellationToken)
    {
        var profile = await _db.DescribeAsync(id, _time.GetUtcNow().UtcDateTime, cancellationToken);
        json.WriteStartObject("profile");
        json.WriteString("id", profile.Id);
        WriteNullable(json, "handle", profile.Handle);
        json.WriteStartArray("handles");
        foreach (var handle in await _db.Handles.AsNoTracking().Where(h => h.ProfileId == id).OrderBy(h => h.TakenAt).ThenBy(h => h.Name)
                     .ToListAsync(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("handle", handle.Name);
            json.WriteString("chosenAt", Time(handle.TakenAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();
        WriteNullable(json, "name", profile.Name);
        WriteNullable(json, "bio", profile.Bio);
        json.WriteStartArray("links");
        foreach (var link in profile.Links)
            json.WriteStringValue(link);
        json.WriteEndArray();
        WriteNullable(json, "pictureJpeg", profile.Picture is null ? null : Convert.ToBase64String(profile.Picture));
        json.WriteBoolean("hidden", profile.Hidden);
        json.WriteNumber("followers", profile.Followers);
        json.WriteStartArray("knownToApps");
        foreach (var app in await _db.ProfileReaders.Where(r => r.ProfileId == id).Select(r => r.Product).Order().ToListAsync(cancellationToken))
            json.WriteStringValue(app);
        json.WriteEndArray();
        foreach (var (property, kind) in new[] { ("follows", RelationKind.Follow), ("blocks", RelationKind.Block) })
        {
            json.WriteStartArray(property);
            var relations = await _db.ProfileRelations.AsNoTracking().Where(r => r.SourceId == id && r.Kind == kind)
                .OrderBy(r => r.CreatedAt).ThenBy(r => r.TargetId).ToListAsync(cancellationToken);
            foreach (var page in relations.Chunk(FlushEvery))
            {
                var cards = await _db.CardsAsync(page.Select(r => r.TargetId).ToList(), cancellationToken);
                foreach (var relation in page)
                {
                    json.WriteStartObject();
                    json.WriteString("id", relation.TargetId);
                    WriteNullable(json, "handle", cards.GetValueOrDefault(relation.TargetId)?.Handle);
                    json.WriteString("since", Time(relation.CreatedAt));
                    json.WriteEndObject();
                }
                await json.FlushAsync(cancellationToken);
            }
            json.WriteEndArray();
        }
        json.WriteEndObject();
    }

    /// <summary>
    /// What the person reported, the decisions about their own content (never who reported it, as on the page that shows
    /// them), and the appeals they wrote.
    /// </summary>
    private async Task WriteReportsAsync(Utf8JsonWriter json, string accountId, CancellationToken cancellationToken)
    {
        json.WriteStartArray("reports");
        await foreach (var x in _db.Reports.AsNoTracking().Where(r => r.ReporterAccountId == accountId)
                           .Join(_db.ReportCases, r => r.CaseId, c => c.Id, (r, c) => new { Report = r, c.Kind, c.ItemId })
                           .OrderBy(x => x.Report.CreatedAt).ThenBy(x => x.Report.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", x.Report.Id);
            json.WriteString("app", x.Report.Product);
            json.WriteString("kind", x.Kind);
            json.WriteString("itemId", x.ItemId);
            json.WriteString("category", Lower(x.Report.Category));
            WriteNullable(json, "reason", x.Report.Reason);
            json.WriteString("createdAt", Time(x.Report.CreatedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        var personal = _db.Workspaces.Where(w => w.Kind == WorkspaceKind.Personal && w.Members.Any(m => m.AccountId == accountId))
            .Select(w => w.Id);
        json.WriteStartArray("contentDecisions");
        await foreach (var x in ContentDecisionHandlers.Told(_db, accountId)
                           .Join(_db.ReportCases, d => d.CaseId, c => c.Id, (d, c) => new { Decision = d, Case = c })
                           .Where(x => personal.Contains(x.Case.AuthorWorkspaceId))
                           .OrderBy(x => x.Decision.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteNumber("id", x.Decision.Id);
            json.WriteString("app", x.Case.Product);
            json.WriteString("kind", x.Case.Kind);
            json.WriteString("itemId", x.Case.ItemId);
            json.WriteBoolean("hidden", x.Decision.Hidden);
            WriteNullable(json, "reason", x.Decision.Reason);
            json.WriteString("decidedAt", Time(x.Decision.DecidedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();

        json.WriteStartArray("appeals");
        await foreach (var appeal in _db.ReportDecisions.AsNoTracking()
                           .Where(d => d.Appeal != null && d.Appeal.AccountId == accountId)
                           .OrderBy(d => d.Id).Select(d => d.Appeal!)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteNumber("decisionId", appeal.DecisionId);
            json.WriteString("text", appeal.Text);
            json.WriteString("createdAt", Time(appeal.CreatedAt));
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    /// <summary>
    /// The person's requests to join this installation or one of its apps, and each decision about them. An operator's
    /// own words stay out (<c>reason</c> is only what the person's request said).
    /// </summary>
    private async Task WriteAccessRequestsAsync(Utf8JsonWriter json, Account account, CancellationToken cancellationToken)
    {
        json.WriteStartArray("accessRequests");
        var suffix = ":" + account.Id;
        await foreach (var d in _db.OperatorDecisions.AsNoTracking()
                           .Where(d => (d.Scope == AdmissionOptions.Scope && d.Target == account.Sub) ||
                                       (d.Scope.StartsWith(InstanceMembership.Prefix) && d.Scope.EndsWith(suffix)))
                           .OrderBy(d => d.CreatedAt).ThenBy(d => d.Revision).ThenBy(d => d.Id)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var app = d.Scope.StartsWith(InstanceMembership.Prefix, StringComparison.Ordinal)
                ? d.Scope[InstanceMembership.Prefix.Length..^suffix.Length] : null;
            json.WriteStartObject();
            WriteNullable(json, "app", app);
            WriteNullable(json, "workspaceId", app is null ? null : d.Target);
            json.WriteString("status", d.Action);
            json.WriteString("createdAt", Time(d.CreatedAt));
            WriteNullable(json, "expiresAt", d.ExpiresAt is { } expires ? Time(expires) : null);
            WriteNullable(json, "replacedAt", d.ReplacedAt is { } replaced ? Time(replaced) : null);
            WriteNullable(json, "reason", d.Actor == account.Id || d.Actor == account.Sub ? d.Reason : null);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    /// <summary>Purchases and sales with their amounts in the currency's smallest unit; never who the other person was.</summary>
    private async Task WriteMarketplaceAsync(Utf8JsonWriter json, string accountId, CancellationToken cancellationToken)
    {
        json.WriteStartObject("marketplace");
        if (await _marketplace.CreatorAsync(accountId, cancellationToken) is { } creator)
        {
            json.WriteStartObject("creator");
            json.WriteString("country", creator.Country);
            WriteNullable(json, "stripeAccount", creator.StripeAccount);
            json.WriteBoolean("suspended", creator.Suspended);
            json.WriteString("createdAt", Time(creator.CreatedAt));
            json.WriteEndObject();
        }
        else
        {
            json.WriteNull("creator");
        }

        json.WriteStartArray("orders");
        var written = 0;
        await foreach (var order in _marketplace.OrdersAsync(accountId).WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", order.Id);
            json.WriteString("role", order.Bought ? "buyer" : "creator");
            json.WriteString("product", order.Product);
            json.WriteString("resource", order.Resource);
            json.WriteString("kind", order.Kind);
            json.WriteString("label", order.Label);
            json.WriteString("createdAt", Time(order.CreatedAt));
            json.WriteBoolean("closed", order.Closed);
            WriteNullable(json, "paidAt", order.PaidAt is { } paid ? Time(paid) : null);
            WriteNullable(json, "currency", order.Currency);
            WriteNullable(json, "gross", order.Gross);
            WriteNullable(json, "tax", order.Tax);
            WriteNullable(json, "refunded", order.Refunded);
            WriteNullable(json, "disputed", order.Disputed);
            if (order.TermsVersion != null)
            {
                WriteNullable(json, "revision", order.Revision);
                json.WriteString("version", order.Version);
                json.WriteString("license", order.License);
                json.WriteString("termsVersion", order.TermsVersion);
                if (order.Bought && order.Adult is { } adult)
                {
                    json.WriteBoolean("adult", adult);
                    json.WriteString("buyerCountry", order.BuyerCountry);
                }
            }
            if (order.Bought)
            {
                WriteNullable(json, "refundRequestedAt", order.RefundRequestedAt is { } asked ? Time(asked) : null);
                WriteNullable(json, "taxRegion", order.TaxRegion);
            }
            else
            {
                WriteNullable(json, "creatorShare", order.CreatorShare);
                WriteNullable(json, "transferred", order.Transferred);
            }
            json.WriteEndObject();
            if (++written % FlushEvery == 0)
                await json.FlushAsync(cancellationToken);
        }
        json.WriteEndArray();

        json.WritePropertyName("application");
        // WriteTo buffers one record without synchronously flushing the HTTP response.
        JsonSerializer.SerializeToElement(await _marketplace.ApplicationAsync(accountId, cancellationToken),
            JsonSerializerOptions.Web).WriteTo(json);
        await WriteRows("consents", _marketplace.ConsentsAsync(accountId));
        await WriteRows("listingRevisions", _marketplace.RevisionsAsync(accountId));
        await WriteRows("support", _marketplace.SupportAsync(accountId));
        await WriteRows("quotes", _marketplace.QuotesAsync(accountId));

        async Task WriteRows<T>(string name, IAsyncEnumerable<T> rows)
        {
            json.WriteStartArray(name);
            await foreach (var row in rows.WithCancellation(cancellationToken))
            {
                JsonSerializer.SerializeToElement(row, JsonSerializerOptions.Web).WriteTo(json);
                if (++written % FlushEvery == 0)
                    await json.FlushAsync(cancellationToken);
            }
            json.WriteEndArray();
        }

        json.WriteStartArray("payouts");
        await foreach (var payout in _marketplace.PayoutsAsync(accountId).WithCancellation(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("id", payout.Id);
            json.WriteNumber("amount", payout.Amount);
            json.WriteString("currency", payout.Currency);
            json.WriteString("status", payout.Status);
            json.WriteString("arrival", Time(payout.Arrival));
            WriteNullable(json, "failure", payout.Failure);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteInvitation(Utf8JsonWriter json, Domain.Invitations.Invitation invitation, string workspaceName, DateTime now)
    {
        json.WriteString("id", invitation.Id);
        json.WriteString("workspaceId", invitation.WorkspaceId);
        json.WriteString("workspaceName", workspaceName);
        json.WriteString("email", invitation.Email);
        json.WriteString("role", Workspace.RoleName(invitation.Role));
        json.WriteString("status", Lower(invitation.StatusAt(now)));
        json.WriteString("createdAt", Time(invitation.CreatedAt));
        json.WriteString("expiresAt", Time(invitation.ExpiresAt));
        WriteNullable(json, "lastSentAt", invitation.LastSentAt is { } sent ? Time(sent) : null);
        WriteNullable(json, "acceptedAt", invitation.AcceptedAt is { } accepted ? Time(accepted) : null);
        WriteNullable(json, "revokedAt", invitation.RevokedAt is { } revoked ? Time(revoked) : null);
    }

    private static void WriteNumbers(Utf8JsonWriter json, string name, IEnumerable<int> values)
    {
        json.WriteStartArray(name);
        foreach (var value in values)
            json.WriteNumberValue(value);
        json.WriteEndArray();
    }

    private static void WriteNullable(Utf8JsonWriter json, string name, string? value)
    {
        if (value is null)
            json.WriteNull(name);
        else
            json.WriteString(name, value);
    }

    private static void WriteNullable(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } number)
            json.WriteNumber(name, number);
        else
            json.WriteNull(name);
    }

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static string Camel<T>(T value) where T : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string Time(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
