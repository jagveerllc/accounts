using System.Net;
using System.Net.Http.Json;
using Accounts.Application.Administration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Accounts.Tests.TestSupport;

internal static class CreatorTest
{
    /// <param name="alone">One operator whose decisions apply at once, instead of independent pairs.</param>
    public static Dictionary<string,string?> Settings(bool alone = false)
    {
        static AdministrationGrant Support(string actor) => new()
        {
            Subject = "sub-" + actor,
            Permissions = ["marketplace.read","marketplace.reply","marketplace.close","marketplace.approve","marketplace.reject"]
        };
        static AdministrationGrant Grant(string actor) => new()
        {
            Subject = "sub-" + actor,
            Permissions = ["creators.read","creators.admit","creators.decline","creators.suspend","creators.reinstate",
                "creators.accept","creators.return","creators.restrict","creators.restore","creators.approve","creators.reject",
                "creators.terms","creators.withhold","creators.payout",
                .. Support(actor).Permissions,"marketplace.qualify","marketplace.absorb","marketplace.refund","marketplace.release","marketplace.resolve","marketplace.reconcile",
                "marketplace.loss","taxes.read","taxes.done","taxes.approve"]
        };
        var settings = alone ? ProviderRequests.Settings(Grant("operator")) :
            ProviderRequests.Settings(Grant("operator"), Grant("finance"), Grant("applicant"),
                Support("reader"), Support("support"), Support("appeals"));
        settings["Administration:SoleOperator"] = alone.ToString();
        settings["Administration:ManageMarketplace"] = "true";
        settings["Marketplace:CreatorMarketplace"] = "true";
        settings["Marketplace:CreatorProducts:0"] = "ayrport";
        settings["Marketplace:DeliveryChecks:ayrport:Url"] = "https://delivery.example.test/check";
        settings["Marketplace:DeliveryChecks:ayrport:Secret"] = new string('k', 32);
        settings["Marketplace:CreatorTerms"] = "seller-v1";
        settings["Marketplace:CreatorTermsUrl"] = "https://example.org/seller-v1";
        settings["App:ProductLinks:ayrport:AppUrl"] = "https://app.ayrport.test/";
        return settings;
    }

    public static object Application(int revision = 0, int policyRevision = 1) => new
    {
        adult = true, acceptsTerms = true, ownsRights = true, country = "US", description = "I write original short stories.",
        terms = "seller-v1", termsUrl = "https://example.org/seller-v1", policyRevision, revision
    };

    /// <param name="value">The message to the seller. For the fees and limits what changes, such as <c>hold=14</c>.</param>
    public static async Task Review(BillingSetup setup, string action, string target, string? value = null, string resource = "creators")
    {
        var alone = setup.Factory.Services.GetRequiredService<IOptions<AdministrationOptions>>().Value.SoleOperator;
        var first = new TestUser(setup.Factory,"operator");
        await first.MeAsync();
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync(first.Sub);
        var row = (await service.ListAsync(first.Sub,resource,target)).Items.Single(i =>
            (i.Id == target || i.Values["details"].Contains(target)) && i.Actions.Contains(action));
        var proposed = new AdminChange(row.Id,row.Revision,"Staff note",Guid.NewGuid(),value == null ? null :
            action != "terms" ? new() { ["response"] = value } : new[] { "commission","minimum","maximum","threshold","hold","window" }
                .ToDictionary(key => key,key => value.Split(' ').Select(v => v.Split('=')).SingleOrDefault(v => v[0] == key)?[1] ?? ""));
        (await service.SendAsync(first.Sub,resource+"."+action,proposed)).EnsureSuccessStatusCode();
        if (alone)
        {
            (await service.SendAsync(first.Sub,resource+"."+action,proposed)).EnsureSuccessStatusCode();
            return;
        }
        var second = new TestUser(setup.Factory,"finance");
        await second.MeAsync();
        var review = (await service.ListAsync(second.Sub,resource,target)).Items.Single(i => i.Actions.Contains("approve"));
        var decision = new AdminChange(review.Id,review.Revision,"Independent check",Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden,(await service.SendAsync(first.Sub,resource+".approve",decision)).StatusCode);
        (await service.SendAsync(second.Sub,resource+".approve",decision)).EnsureSuccessStatusCode();
        (await service.SendAsync(second.Sub,resource+".approve",decision)).EnsureSuccessStatusCode();
    }

    public static async Task Enroll(BillingSetup setup, TestUser seller)
    {
        await seller.Client.PostJsonAsync("/api/marketplace/apply",Application(),HttpStatusCode.OK);
        await Review(setup,"admit",await seller.AccountIdAsync());
        await seller.Client.PostJsonAsync("/api/marketplace/enroll",new {country="US"},HttpStatusCode.OK);
    }
}
