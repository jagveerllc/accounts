using System.Globalization;
using System.Text.Json;
using Accounts.Application.Catalog;
using Accounts.Application.Billing;
using Accounts.Application.Administration;
using Accounts.Infrastructure.Commerce;
using Accounts.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Accounts.StripeBootstrap;

internal static class CatalogReviewCli
{
    internal static CatalogDocument ReadCatalog(string path)
    {
        var options = new CatalogOptions();
        options.BindFile(path, stream => new ConfigurationBuilder().AddJsonStream(stream).Build().Bind(options));
        _ = new ProductCatalog(options);
        return CatalogDocument.Capture(options);
    }

    internal static CatalogProposal ReadProposal(string path)
    {
        if (new FileInfo(path).Length > CatalogProposal.MaxBytes) throw new InvalidDataException("Proposal too large.");
        return CatalogProposal.Parse(File.ReadAllText(path));
    }

    /// <summary>What Accounts serves as its manifest with these modules on, without the service itself.</summary>
    public static byte[] Manifest(string instance, string modules)
    {
        var definitions = new List<AdminResource>();
        var enabled = modules == "all" ? ["catalog", "access"] : modules.Split(',');
        // An installation with Administration:SoleOperator.
        var alone = enabled.Contains("one-operator");
        enabled = enabled.Where(m => m != "one-operator").ToArray();
        var live = enabled.Where(m => m.StartsWith("marketplace-live:", StringComparison.Ordinal)).ToArray();
        if (live.Length > 0)
        {
            if (live.Length != 1 || enabled.Contains("marketplace") ||
                live[0].Split(':') is not [_, var installation, var account, var approval, var actions])
                throw new InvalidDataException("Use marketplace-live:INSTALLATION:ACCOUNT:APPROVAL:action+action.");
            definitions.Add(MarketplaceResource.Describe(new LiveMarketplaceApproval
            {
                InstallationId = installation, PlatformAccount = account, ApprovalId = approval,
                Actions = actions.Split('+')
            }));
            enabled = enabled.Except(live).ToArray();
        }
        if (modules.Split(',').Distinct().Count() != modules.Split(',').Length ||
            enabled.Contains("creators") && !enabled.Contains("marketplace") && live.Length == 0 ||
            enabled.Any(m => m is not ("access" or "catalog" or "creators" or "marketplace" or "identity" or "identity-support")))
            throw new InvalidDataException("Choose registered modules.");
        if (enabled.Contains("catalog")) definitions.Add(CatalogReviewResource.Definition);
        if (enabled.Contains("marketplace")) definitions.Add(MarketplaceResource.Definition);
        if (enabled.Contains("creators")) definitions.AddRange([CreatorResource.Definition, CreatorBalanceResource.Definition, CreatorRemedyResource.Definition, TaxResource.Definition]);
        if (enabled.Contains("identity-support"))
        {
            if (enabled.Contains("identity")) throw new InvalidDataException("Choose one identity module.");
            definitions.AddRange([IdentityResource.MigratedDefinition, InvitationResource.Definition]);
        }
        if (enabled.Contains("identity"))
            definitions.AddRange([IdentityResource.Definition, InvitationResource.Definition]);
        if (enabled.Contains("access"))
            definitions.AddRange([AdmissionResource.Definition, MembershipResource.Definition, EntitlementResource.Definition]);
        return AdministrationManifest.Encode(instance, alone ? definitions.Select(d => d.ForOneOperator()) : definitions);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["manifest", var instance, var modules]:
                    await Console.OpenStandardOutput().WriteAsync(Manifest(instance, modules));
                    return 0;
                case ["prepare", var current, var candidate, var id, var environment, var account, var when, var summary]:
                {
                    if (!DateTimeOffset.TryParseExact(when, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                        throw new InvalidDataException("Use a future UTC effective time.");
                    var baseline = ReadCatalog(current);
                    var scope = new CommercialScope(baseline.InstallationId ?? "legacy", environment, account == "none" ? null : account);
                    var proposal = CatalogProposal.Parse(new CatalogProposal(1, id, scope, baseline.Revision(),
                        "new-buyers", at, summary, ReadCatalog(candidate)).Encode());
                    var result = CommercialReview.Assess(baseline, scope, proposal, DateTimeOffset.UtcNow);
                    if (!result.Valid)
                    {
                        foreach (var error in result.Errors) Console.Error.WriteLine(error);
                        return 1;
                    }
                    Console.WriteLine(proposal.Encode());
                    return 0;
                }
                case ["inspect", var current, var file]:
                {
                    var proposal = ReadProposal(file);
                    var baseline = ReadCatalog(current);
                    var assessment = CommercialReview.Assess(baseline, proposal.Scope, proposal, DateTimeOffset.UtcNow);
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        proposal.Id, proposal.Scope, proposal.Summary, proposal.Audience, proposal.EffectiveAt,
                        Revision = proposal.Catalog.Revision(), Digest = CatalogProposal.Digest(proposal), assessment,
                        Before = CommercialReview.Preview(baseline, 5), After = CommercialReview.Preview(proposal.Catalog, 5)
                    }, CatalogProposal.Json));
                    return assessment.Valid ? 0 : 1;
                }
                case ["reconcile", var file, var evidence]:
                {
                    var proposal = ReadProposal(file);
                    var (_, digest) = CatalogEvidence.Read(evidence);
                    var activation = new CatalogActivation
                    {
                        Proposal = proposal.Id, ApprovedDigest = CatalogProposal.Digest(proposal),
                        EvidenceDigest = digest, EvidenceFile = Path.GetFullPath(evidence)
                    };
                    await using var database = Database();
                    await using var tx = await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
                    await database.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
                    var previous = await database.CatalogJournal.AsNoTracking().Where(e => e.Proposal == "baseline" &&
                        e.Scope == proposal.Scope.Key).OrderByDescending(e => e.Sequence).FirstAsync();
                    var pins = await activation.ApplyAsync(database, proposal, previous, DateTimeOffset.UtcNow, sole: true, default, preflight: true);
                    Console.WriteLine(JsonSerializer.Serialize(new { activation.Proposal, activation.ApprovedDigest,
                        activation.EvidenceDigest, CatalogRevision = proposal.Catalog.Revision(), Prices = pins.PriceIds.Count },
                        CatalogProposal.Json));
                    return 0;
                }
                case ["active-snapshot", var active]:
                {
                    var proposal = ReadProposal(active);
                    await using var database = Database();
                    if (!await ActiveAsync(database, proposal)) throw new InvalidDataException("This release is not active.");
                    Console.WriteLine(JsonSerializer.Serialize(CommercialReview.PublicSnapshot(proposal), CatalogProposal.Json));
                    return 0;
                }
                case ["snapshot", var file]:
                {
                    var proposal = ReadProposal(file);
                    if (!await ApprovedAsync(proposal))
                        throw new InvalidDataException("This revision isn't approved.");
                    Console.WriteLine(JsonSerializer.Serialize(CommercialReview.PublicSnapshot(proposal), CatalogProposal.Json));
                    return 0;
                }
                default:
                    Console.Error.WriteLine("""
                        scripts/catalog-review manifest INSTANCE MODULES (comma-separated catalog,access,marketplace,creators,identity or identity-support; for live use marketplace-live:INSTALLATION:ACCOUNT:APPROVAL:action+action)
                        scripts/catalog-review prepare CURRENT CANDIDATE ID test|production ACCOUNT|none UTC_TIME SUMMARY
                        scripts/catalog-review inspect CURRENT PROPOSAL
                        scripts/catalog-review snapshot PROPOSAL
                        scripts/catalog-review reconcile PROPOSAL EVIDENCE
                        scripts/catalog-review active-snapshot PROPOSAL
                        Use a read-only ACCOUNTS_CATALOG_DATABASE connection for journal and billing checks.
                        """);
                    return 2;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or
             InvalidDataException or FormatException or System.Data.Common.DbException or ArgumentException)
        {
            Console.Error.WriteLine("Catalog review failed. Check the files, scope and approval database.");
            return 1;
        }
    }

    private static AccountsDbContext Database() => new(new DbContextOptionsBuilder<AccountsDbContext>()
        .UseNpgsql(Environment.GetEnvironmentVariable("ACCOUNTS_CATALOG_DATABASE") ??
            throw new InvalidOperationException("Missing read-only database.")).Options);

    internal static async Task<bool> ActiveAsync(AccountsDbContext database, CatalogProposal proposal)
    {
        var latest = await database.CatalogJournal.AsNoTracking().Where(e => e.Scope == proposal.Scope.Key &&
            e.Proposal == "baseline").OrderByDescending(e => e.Sequence).FirstOrDefaultAsync();
        return latest is { State: "activated", Document: not null } && latest.Reason == proposal.Id &&
            latest.RecordedAt >= proposal.EffectiveAt.UtcDateTime && latest.Revision == CatalogProposal.Digest(proposal) &&
            latest.Fingerprint == CatalogProposal.Digest(JsonSerializer.Deserialize<CatalogPins>(latest.Document, CatalogProposal.Json)) &&
            await ApprovedAsync(database, proposal);
    }

    internal static async Task<bool> ApprovedAsync(CatalogProposal proposal)
    {
        var connection = Environment.GetEnvironmentVariable("ACCOUNTS_CATALOG_DATABASE");
        if (string.IsNullOrWhiteSpace(connection)) return false;
        await using var database = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(connection).Options);
        return await ApprovedAsync(database, proposal);
    }

    internal static async Task<bool> ApprovedAsync(AccountsDbContext database, CatalogProposal proposal)
    {
        var entries = await database.CatalogJournal.AsNoTracking().Where(e =>
            e.Scope == proposal.Scope.Key && e.Proposal == proposal.Id).OrderBy(e => e.Sequence).ToListAsync();
        return CatalogActivation.Approved(entries, proposal, sole: true);
    }
}
