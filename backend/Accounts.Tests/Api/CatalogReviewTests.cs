using System.Net;
using System.Text.Json;
using Accounts.Application.Billing;
using System.Net.Http.Json;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Infrastructure.Persistence;
using Accounts.Domain.Billing;
using Accounts.StripeBootstrap;
using Accounts.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class CatalogReviewTests
{
    private static CatalogDocument Current() => CatalogReviewCli.ReadCatalog(AccountsApiFactory.CatalogPath);
    private static readonly CommercialScope Scope = new("legacy", "test", "acct_fixture");

    private static CatalogProposal Candidate()
    {
        var catalog = Current();
        var revision = catalog.Revision();
        catalog.Billing!.Items["chaox_pro_monthly"].Retired = true;
        catalog.Billing.Items["new_chaox_price"] = new()
        {
            Product = "chaox", Tier = "pro", Interval = "monthly", UnitAmountUsd = 25, IncludedUsageUsd = 10
        };
        return new(1, "spring", Scope, revision, "new-buyers", DateTimeOffset.UtcNow.AddYears(10),
            "New monthly price", catalog);
    }

    [Fact]
    public void New_price_requires_immutable_previous_terms_and_exact_scope()
    {
        var current = Current();
        var proposal = Candidate();
        CommercialAssessment Check(CatalogProposal p) => CommercialReview.Assess(current, Scope, p, DateTimeOffset.UtcNow);
        var assessment = Check(CatalogProposal.Parse(proposal.Encode()));
        Assert.Empty(assessment.Errors);
        Assert.Equal(2, assessment.Changes.Length);
        Assert.False(Check(proposal with { Audience = "existing" }).Valid);
        Assert.False(Check(proposal with { Scope = Scope with { Environment = "production" } }).Valid);
        Assert.False(Check(proposal with { Scope = Scope with { StripeAccount = "acct_other" } }).Valid);
        Assert.False(Check(proposal with { BaseRevision = "wrong" }).Valid);
        Assert.False(Check(proposal with { EffectiveAt = DateTimeOffset.UnixEpoch }).Valid);
        proposal.Catalog.Billing!.Items["chaox_pro_monthly"].UnitAmountUsd++;
        Assert.False(Check(proposal).Valid);
        proposal = Candidate();
        proposal.Catalog.Products["chaox"].Tiers["pro"].Limits!["members"] = 100;
        Assert.False(Check(proposal).Valid);
        proposal = Candidate();
        proposal.Catalog.Billing!.Items["new_chaox_price"].UnitAmountUsd = 0.555m;
        Assert.False(Check(proposal).Valid);
    }

    [Fact]
    public void Public_projection_never_exposes_the_private_catalog()
    {
        var proposal = Candidate();
        var preview = CommercialReview.Preview(proposal.Catalog, 5).ToDictionary(c => c.Key);
        Assert.DoesNotContain("chaox_pro_monthly", preview.Keys);
        Assert.Contains("1 × 25.00", preview["new_chaox_price"].After);
        Assert.Contains("5 ×", preview["chaox_team_monthly"].After);
        var snapshot = CommercialReview.PublicSnapshot(proposal);
        Assert.Equal(25, Assert.Single(snapshot.Offers, o => o.Product == "chaox" && o.Tier == "pro" &&
            o.Interval == "monthly").Amount);
        var text = System.Text.Json.JsonSerializer.Serialize(snapshot, CatalogProposal.Json);
        foreach (var secret in new[] { "acct_fixture", "new_chaox_price", "creditPacks", "operators", "meters", "contactUrl" })
            Assert.DoesNotContain(secret, text);
        var privateProducts = Current().Options();
        InstanceTests.Instances(privateProducts);
        privateProducts.Products["arcade"].CommerceState = "closed";
        var offer = privateProducts.Billing!.Items["creative_v1"];
        offer.Profiles.Remove("gallery");
        offer.Profiles.Add("research", "pro");
        var filtered = CommercialReview.PublicSnapshot(proposal with { Catalog = CatalogDocument.Capture(privateProducts) });
        Assert.DoesNotContain(filtered.Free, item => item.Product == "gallery");
        Assert.DoesNotContain(filtered.Offers, item => item.Product is "gallery" or "arcade" or "creative-v1");
        Assert.Contains(filtered.Offers, item => item.Product == "poems");
        Assert.Empty(CommercialReview.PublicSnapshot(proposal with { Scope = Scope with { StripeAccount = null } }).Offers);
    }

    [Fact]
    public async Task Delegation_and_independent_approval_are_required_and_checkout_is_unchanged()
    {
        var proposal = Candidate();
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, proposal.Encode());
            var settings = ProviderRequests.Settings(
                new() { Subject = "sub-editor", Permissions = ["catalog.read", "catalog.import", "catalog.validate", "catalog.submit", "catalog.approve"] },
                new() { Subject = "sub-finance", Permissions = ["catalog.read", "catalog.approve"] });
            settings["Administration:Catalog:Environment"] = "test";
            settings["Administration:Catalog:StripeAccount"] = Scope.StripeAccount;
            settings["Administration:Catalog:ProposalFiles:0"] = file;
            await using var setup = BillingSetup.Create(settings);
            var factory = setup.Factory;
            var editor = new TestUser(factory, "editor");
            var finance = new TestUser(factory, "finance");
            var provider = new ProviderRequests(factory);
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(editor.Sub, "manifest")).StatusCode);
            await editor.MeAsync();
            await finance.MeAsync();
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await editor.Client.GetAsync("/internal/administration/v1/manifest")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(editor.Sub, "catalog.read")).StatusCode);
            Assert.Equal(System.Text.Encoding.UTF8.GetString(AdministrationManifest.Encode("accounts",
                [CatalogReviewResource.Definition])), await provider.ManifestAsync(editor.Sub));
            Assert.Equal(HttpStatusCode.Forbidden,
                (await provider.SendAsync(editor.Sub, "catalog.read", signedCapability: "catalog.import")).StatusCode);
            var item = (await provider.ListAsync(editor.Sub, "catalog")).Items.Single(i => i.Id == "spring");
            Assert.Equal(["import"], item.Actions);
            var change = new AdminChange("spring", item.Revision, "Test approved offer", Guid.NewGuid());
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(finance.Sub, "catalog.import", change)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(editor.Sub, "catalog.import", change, alterBody: true)).StatusCode);
            foreach (var action in new[] { "import", "validate", "submit", "approve" })
            {
                if (action == "approve")
                {
                    Assert.Equal(HttpStatusCode.Forbidden, (await provider.SendAsync(editor.Sub, "catalog.approve", change)).StatusCode);
                    var row = (await provider.ListAsync(editor.Sub, "catalog")).Items.Single(i => i.Id == "spring");
                    Assert.Empty(row.Actions);
                }
                var actor = action == "approve" ? finance.Sub : editor.Sub;
                var permission = "catalog." + action;
                var response = await provider.SendAsync(actor, permission, change);
                response.EnsureSuccessStatusCode();
                var receipt = await response.Content.ReadFromJsonAsync<AdminReceipt>();
                Assert.Equal(receipt, await (await provider.SendAsync(actor, permission, change)).Content.ReadFromJsonAsync<AdminReceipt>());
                Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(actor, permission, change with { Reason = "different" })).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await provider.SendAsync(actor, permission, change with { RequestId = Guid.NewGuid() })).StatusCode);
                change = change with { Revision = receipt!.Revision, RequestId = Guid.NewGuid() };
            }
            await factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                Assert.Equal(5, await db.CatalogJournal.CountAsync());
                Assert.True(await CatalogReviewCli.ApprovedAsync(db, proposal));
                Assert.False(await CatalogReviewCli.ApprovedAsync(db, proposal with { Summary = "altered" }));
                Assert.Equal(proposal.BaseRevision, sp.GetRequiredService<ProductCatalog>().Revision);
                db.CatalogJournal.Remove(await db.CatalogJournal.FirstAsync(e => e.State == "draft"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            });
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task A_sole_operator_reviews_prices_alone()
    {
        var file = Path.GetTempFileName();
        try
        {
            var proposal = Candidate();
            await File.WriteAllTextAsync(file, proposal.Encode());
            var settings = ProviderRequests.Settings(new AdministrationGrant
            {
                Subject = "sub-owner", Permissions = ["catalog.read", "catalog.import", "catalog.validate", "catalog.submit", "catalog.approve"]
            });
            settings["Administration:SoleOperator"] = "true";
            settings["Administration:Catalog:Environment"] = "test";
            settings["Administration:Catalog:StripeAccount"] = Scope.StripeAccount;
            settings["Administration:Catalog:ProposalFiles:0"] = file;
            await using var setup = BillingSetup.Create(settings);
            var owner = new TestUser(setup.Factory, "owner");
            await owner.MeAsync();
            var provider = new ProviderRequests(setup.Factory);
            await provider.ManifestAsync(owner.Sub);
            foreach (var action in new[] { "import", "validate", "submit", "approve" })
            {
                var item = (await provider.ListAsync(owner.Sub, "catalog")).Items.Single(i => i.Id == "spring");
                Assert.Contains(action, item.Actions);
                (await provider.SendAsync(owner.Sub, "catalog." + action,
                    new AdminChange(item.Id, item.Revision, "Checked", Guid.NewGuid()))).EnsureSuccessStatusCode();
            }
            await setup.Factory.WithScopeAsync(async sp =>
                Assert.True(await CatalogReviewCli.ApprovedAsync(sp.GetRequiredService<AccountsDbContext>(), proposal)));
        }
        finally { File.Delete(file); }
    }

    [PostgresFact]
    public async Task Exact_approval_and_reconciled_provider_evidence_activate_once_and_fence_rollback()
    {
        await using var database = TemporaryDatabase.Create();
        var folder = Directory.CreateTempSubdirectory();
        var file = Path.Combine(folder.FullName, "proposal.json");
        var export = Path.Combine(folder.FullName, "provider.json");
        var settings = ProviderRequests.Settings(
            new() { Subject = "sub-editor", Permissions = ["catalog.read", "catalog.import", "catalog.validate", "catalog.submit"] },
            new() { Subject = "sub-finance", Permissions = ["catalog.read", "catalog.approve"] });
        settings["Administration:Catalog:Environment"] = "test";
        settings["Administration:Catalog:StripeAccount"] = Scope.StripeAccount;
        settings["Administration:Catalog:ProposalFiles:0"] = file;
        await using var prior = BillingSetup.Create(settings, postgresConnectionString: database.ConnectionString);
        var now = prior.Factory.Time.GetUtcNow();
        var release = Candidate() with { EffectiveAt = now.AddMinutes(1) };
        await File.WriteAllTextAsync(file, release.Encode());
        var customer = await new TestUser(prior.Factory, "editor").PersonalIdAsync();
        await new TestUser(prior.Factory, "finance").MeAsync();
        var api = new ProviderRequests(prior.Factory);
        await api.ManifestAsync("sub-editor");
        foreach (var action in new[] { "import", "validate", "submit", "approve" })
        {
            var actor = action == "approve" ? "sub-finance" : "sub-editor";
            var item = (await api.ListAsync(actor, "catalog")).Items.Single(i => i.Id == release.Id);
            (await api.SendAsync(actor, "catalog." + action, new AdminChange(item.Id, item.Revision,
                "Checked independently", Guid.NewGuid()))).EnsureSuccessStatusCode();
        }
        await prior.Factory.WithScopeAsync(async sp =>
            Assert.False(await CatalogReviewCli.ActiveAsync(sp.GetRequiredService<AccountsDbContext>(), release)));
        void CandidatePrices(CatalogOptions catalog) => catalog.Billing!.Items = release.Catalog.Billing!.Items;
        var source = new FakeStripe(prior.Factory.Time, new ProductCatalog(release.Catalog.Options()).Billing);
        var evidence = new CatalogEvidence(1, Scope, now, release.Catalog.Revision(), source.MeterId,
            source.Prices.Values.Select(p => p with { ManagedBy = "accounts-stripe-bootstrap" }).ToArray(), []);
        var occupied = new SubscriptionEvidence("sub_existing", "cus_existing", customer, "active", false,
            now.AddDays(-1), now.AddDays(29), null, null, [new("price_chaox_pro_monthly", 1)]);
        await prior.Factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var billing = WorkspaceBilling.Create(customer);
            billing.ApplySubscription(new SubscriptionState(occupied.Id, occupied.CustomerId, SubscriptionStatus.Active,
                BillingInterval.Monthly, [new("chaox_pro_monthly", 1)], null, occupied.Start.UtcDateTime,
                occupied.End.UtcDateTime, false), now.UtcDateTime, TimeSpan.FromDays(7));
            db.WorkspaceBillings.Add(billing);
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => evidence.ReconcileAsync(db, release, now, now, "test", default));
            var monthly = evidence.Prices.Single(p => p.LookupKey == "chaox_pro_monthly");
            var meter = evidence.Prices.First(p => p.Metered);
            foreach (var bad in new[]
            {
                monthly with { IntervalCount = 3 }, monthly with { ProductId = "wrong" },
                monthly with { MeterId = source.MeterId }, meter with { MeterId = "mtr_other" },
                meter with { MeterId = null }, meter with { ProductId = monthly.ProductId }
            })
            {
                var invalid = evidence with
                {
                    Subscriptions = [occupied], Prices = evidence.Prices.Select(p => p.Id == bad.Id ? bad : p).ToArray()
                };
                await Assert.ThrowsAsync<InvalidOperationException>(() => invalid.ReconcileAsync(db, release, now, now, "test", default));
            }
            var changed = evidence with { Subscriptions = [occupied with { Items = [new("price_new_chaox_price", 1)] }] };
            await Assert.ThrowsAsync<InvalidOperationException>(() => changed.ReconcileAsync(db, release, now, now, "test", default));
        });
        evidence = evidence with { Subscriptions = [occupied] };
        const string prefix = "Administration:Catalog:Activation:";
        settings[prefix + "Proposal"] = release.Id;
        settings[prefix + "ApprovedDigest"] = CatalogProposal.Digest(release);
        settings[prefix + "EvidenceFile"] = export;
        async Task Write(CatalogEvidence data)
        {
            await File.WriteAllTextAsync(export, JsonSerializer.Serialize(data, CatalogProposal.Json));
            settings[prefix + "EvidenceDigest"] = CatalogEvidence.Read(export).Digest;
        }
        BillingSetup Restart(int minutes)
        {
            var setup = BillingSetup.Create(settings, postgresConnectionString: database.ConnectionString, extension: CandidatePrices);
            setup.Factory.Time.Advance(TimeSpan.FromMinutes(minutes));
            return setup;
        }
        async Task Blocked(int minutes)
        {
            await using var blocked = Restart(minutes);
            Assert.Throws<InvalidOperationException>(() => blocked.Factory.CreateClient());
        }
        await Write(evidence);
        settings["App:Environment"] = "Production";
        await using (var production = Restart(2))
        {
            var error = Assert.Throws<InvalidOperationException>(() => production.Factory.CreateClient());
            Assert.Contains("Catalog activation mode", error.Message);
        }
        settings.Remove("App:Environment");
        await Blocked(0);
        await Blocked(16);
        await Write(evidence with { Prices = evidence.Prices.Skip(1).ToArray() });
        await Blocked(2);
        await Write(evidence with { Scope = Scope with { StripeAccount = "acct_other" } });
        await Blocked(2);
        await Write(evidence);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var active = Restart(attempt == 0 ? 2 : 100);
            var config = await active.Factory.CreateClient().GetJsonAsync("/api/config");
            Assert.Equal(release.Catalog.Revision(), config.GetProperty("settings").Str("catalogRevision"));
            await active.Factory.WithScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<AccountsDbContext>();
                Assert.True(await CatalogReviewCli.ActiveAsync(db, release));
                Assert.Equal(1, await db.CatalogJournal.CountAsync(e => e.State == "activated"));
                Assert.Equal("chaox_pro_monthly", Assert.Single((await db.WorkspaceBillings.SingleAsync()).Items).Item);
                Assert.DoesNotContain("cus_existing", (await db.CatalogJournal.SingleAsync(e => e.State == "activated")).Document);
                var prices = sp.GetRequiredService<PriceBook>();
                foreach (var price in evidence.Prices) active.Stripe.Prices[price.LookupKey!] = price;
                Assert.True(await prices.RefreshAsync(active.Stripe, default));
                const string key = "new_chaox_price";
                active.Stripe.Prices[key] = active.Stripe.Prices[key] with { Id = "price_unapproved" };
                Assert.False(await prices.RefreshAsync(active.Stripe, default));
                Assert.Null(prices.Find(key));
            });
            settings.Remove(prefix + "EvidenceFile");
        }
        await using var legacy = BillingSetup.Create(postgresConnectionString: database.ConnectionString);
        Assert.Throws<InvalidOperationException>(() => legacy.Factory.CreateClient());
        folder.Delete(true);
    }
}
