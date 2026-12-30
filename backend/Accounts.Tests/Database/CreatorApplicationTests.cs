using System.Net;
using Accounts.Application.Administration;
using Accounts.Tests.TestSupport;
using Xunit;

namespace Accounts.Tests.Database;

public sealed class CreatorApplicationTests
{
    private const string Market = "/api/marketplace";

    [PostgresFact]
    public async Task Deleting_a_pending_applicant_erases_the_application_and_unused_attestations()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        var applicant = new TestUser(setup.Factory, "Applicant");
        await applicant.MeAsync();
        await applicant.Client.PostJsonAsync(Market + "/apply", CreatorTest.Application(), HttpStatusCode.OK);
        await applicant.Client.PostJsonAsync("/api/account/delete", new { confirmation = applicant.Email }, HttpStatusCode.NoContent);
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_seller_applications"));
        Assert.Equal(0, await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
    }

    [PostgresFact]
    public async Task A_verified_US_adult_can_apply_without_an_invitation_and_only_staff_can_enable_onboarding()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        var user = new TestUser(setup.Factory,"Applicant");
        var unverified = new TestUser(setup.Factory,"Other",emailVerified:false);
        var id = await user.AccountIdAsync();
        var applicant = user.Client;
        var seller = new { country = "US" };
        await applicant.PostJsonAsync(Market+"/enroll",seller,HttpStatusCode.Forbidden);
        await unverified.Client.PostJsonAsync(Market+"/apply",CreatorTest.Application(),HttpStatusCode.Forbidden);
        foreach (var field in new[] { "adult","acceptsTerms","ownsRights","country","terms","termsUrl","description" })
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(CreatorTest.Application())!.AsObject();
            if (field is "country" or "terms" or "termsUrl" or "description") body[field]="xx";
            else body[field]=false;
            await applicant.PostJsonAsync(Market+"/apply",body,HttpStatusCode.BadRequest);
        }
        await applicant.PostJsonAsync(Market+"/apply",CreatorTest.Application(),HttpStatusCode.OK);
        await applicant.PostJsonAsync(Market+"/apply",CreatorTest.Application(),HttpStatusCode.Conflict);
        await applicant.PostJsonAsync(Market+"/enroll",seller,HttpStatusCode.Forbidden);
        Assert.Equal(1,await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync(user.Sub);
        var own = (await service.ListAsync(user.Sub,"creators",id)).Items.Single();
        Assert.Empty(own.Actions);
        var self = new AdminChange(own.Id,own.Revision,"My own application",Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden,(await service.SendAsync(user.Sub,"creators.admit",self)).StatusCode);

        await CreatorTest.Review(setup,"decline",id,"Please describe your work.");
        var program = (await applicant.GetJsonAsync(Market)).GetProperty("creatorProgram");
        Assert.Equal("declined",program.GetProperty("application").Str("status"));
        Assert.Equal("Please describe your work.",program.GetProperty("application").Str("reason"));
        Assert.DoesNotContain("Staff note",program.GetRawText());
        Assert.Equal(1000,program.GetProperty("policy").GetProperty("basisPoints").GetInt32());
        await applicant.PostJsonAsync(Market+"/apply",CreatorTest.Application(2),HttpStatusCode.OK);
        await CreatorTest.Review(setup,"admit",id);
        await applicant.PostJsonAsync(Market+"/enroll",seller,HttpStatusCode.OK);
        Assert.Equal(2,await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
        await CreatorTest.Review(setup,"suspend",id,"Contact Support for review.");
        await applicant.PostJsonAsync(Market+"/apply",CreatorTest.Application(5),HttpStatusCode.Conflict);
        await applicant.PostJsonAsync(Market+"/enroll",seller,HttpStatusCode.Forbidden);
        await CreatorTest.Review(setup,"reinstate",id);
        Assert.Equal("approved",(await applicant.GetJsonAsync(Market)).GetProperty("creatorProgram").GetProperty("application").Str("status"));
    }

    [PostgresFact]
    public async Task Future_terms_require_separate_review_and_an_approved_route()
    {
        await using var db = TemporaryDatabase.Create();
        using var stub = new MarketplaceStub { ProviderSettings = CreatorTest.Settings() };
        await using var setup = stub.Start(db);
        await CreatorTest.Review(setup,"terms","policy","commission=850");
        var first = new TestUser(setup.Factory,"operator");
        await first.Client.PostJsonAsync(Market+"/apply", CreatorTest.Application(), HttpStatusCode.Conflict);
        Assert.Equal(0,await db.ScalarAsync("SELECT count(*) FROM market_seller_consents"));
        var service = new ProviderRequests(setup.Factory);
        await service.ManifestAsync(first.Sub);
        var policy = (await service.ListAsync(first.Sub,"creators","policy")).Items.Single(i => i.Id=="policy");
        Assert.Equal(850,await db.ScalarAsync("SELECT basis_points FROM market_creator_policy"));
        foreach (var (field,value) in new[] { ("commission","10001"),("threshold","-1"),("hold","15"),
            ("hold","7"),("window","20"),("minimum","20000"),("maximum","0"),("commission","") })
        {
            var values = new[] { "commission","minimum","maximum","threshold","hold","window" }.ToDictionary(key => key,key => key == field ? value : "");
            var request = new AdminChange(policy.Id,policy.Revision,"Check limits",Guid.NewGuid(),values);
            Assert.Equal(HttpStatusCode.BadRequest,(await service.SendAsync(first.Sub,"creators.terms",request)).StatusCode);
        }
    }
}
