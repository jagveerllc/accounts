using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Administration;
using Accounts.Application.Catalog;
using Accounts.Infrastructure.Persistence;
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
            var provider = new ProviderRequests(factory.CreateClient());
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
}
