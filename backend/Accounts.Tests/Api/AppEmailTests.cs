using System.Net;
using Accounts.Application.Email;
using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Domain.Invitations;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace Accounts.Tests.Api;

/// <summary>
/// Email for every app (saas-design.md 12.17): an app hands over what to tell someone, Accounts knows whether they want
/// it, sends it and lets them turn it off without signing in.
/// </summary>
public sealed class AppEmailTests
{
    private const string App = "https://app.arxtic.example.com";

    private static (AccountsApiFactory Factory, RecordingEmailSender Sender, HttpClient Arxtic) Create()
    {
        var sender = new RecordingEmailSender();
        var factory = new AccountsApiFactory(
            new Dictionary<string, string?> { ["App:ProductLinks:arxtic:AppUrl"] = App },
            services => services.AddSingleton<IEmailSender>(sender));
        return (factory, sender, factory.ClientFor(TestTokens.Service("arxtic-service")));
    }

    private static object Body(string sub, string key = "k1", string kind = "activity", string? url = App + "/w/acme/d/1") => new
    {
        product = "arxtic", accountSub = sub, kind, subject = "Bob replied to you", intro = "Bob wrote:\nLooks good <b>now</b>.",
        items = new[] { new { title = "Launch plan", text = "2 new comments", url } },
        action = new { label = "Open the document", url = App + "/w/acme/d/1#c2" }, idempotencyKey = key
    };

    private static object Preferences(bool activity, string digest) =>
        new { activity, digest, usageAlerts = new { includedUsage = new[] { 80 }, spendLimit = new[] { 100 } } };

    private static Task<int> SendAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));

    private static Task<List<NotificationEmail>> OutboxAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails.AsNoTracking()
            .OrderBy(e => e.Id).ToListAsync());

    [Fact]
    public async Task AnApp_TellsSomeone_OncePerKey_InItsOwnName()
    {
        var (factory, sender, arxtic) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        await ada.MeAsync();

        (await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub), HttpStatusCode.Accepted)).Str("status").Should().Be("queued");
        (await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub), HttpStatusCode.Accepted)).Str("status").Should().Be("queued");
        (await SendAsync(factory)).Should().Be(1, "the same key is the same email");

        var email = sender.AppEmails.Should().ContainSingle().Subject;
        (email.To, email.ProductName, email.Kind).Should().Be(("ada@example.com", "Arxtic", NotificationKind.AppActivity));
        email.PreferencesUrl.Should().Be($"{AccountsApiFactory.PublicUrl}/email");
        var row = (await OutboxAsync(factory)).Single();
        row.SentAt.Should().NotBeNull();
        row.Content.Should().BeNull("what an app wrote is forgotten once sent");

        using var message = SmtpEmailSender.Message(new EmailOptions { From = "no-reply@example.com", FromName = "Studio", Footer = "Studio & Co" }, email);
        message.From.Mailboxes.Single().Should().BeEquivalentTo(new MailboxAddress("Arxtic", "no-reply@example.com"));
        message.Subject.Should().Be("Bob replied to you");
        message.TextBody.Should().Contain("Looks good <b>now</b>.").And.Contain("Launch plan\n2 new comments\n" + App + "/w/acme/d/1\n")
            .And.Contain("Open the document:\n" + App + "/w/acme/d/1#c2").And.EndWith("Studio & Co");
        message.HtmlBody.Should().Contain("Bob wrote:<br>Looks good &lt;b&gt;now&lt;/b&gt;.")
            .And.Contain($"<a href=\"{App}/w/acme/d/1\">Launch plan</a>").And.Contain("Studio &amp; Co");
        message.Headers[HeaderId.ListUnsubscribe].Should().Be($"<{email.OneClickUnsubscribeUrl}>");
        message.Headers[HeaderId.ListUnsubscribePost].Should().Be("List-Unsubscribe=One-Click");
    }

    [Fact]
    public async Task ADeliveredEmailIsWhatThePersonWants()
    {
        var (factory, sender, arxtic) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada");
        var unverified = new TestUser(factory, "Bob", emailVerified: false);
        await ada.MeAsync();
        await unverified.MeAsync();

        async Task<string> Send(object body) =>
            (await arxtic.PostJsonAsync("/v1/emails", body, HttpStatusCode.Accepted)) is var answer &&
            answer.TryGetProperty("reason", out var reason) && reason.GetString() is { } why ? why : answer.Str("status");

        (await Send(Body(ada.Sub, kind: "digest"))).Should().Be("turned-off", "summaries are opt-in");
        (await Send(Body(unverified.Sub))).Should().Be("no-verified-email");
        (await Send(Body("nobody"))).Should().Be("unknown-account");
        (await Send(Body(ada.Sub))).Should().Be("queued", "messages about you are on");

        await ada.Client.PutJsonAsync("/api/account/notifications", Preferences(activity: false, "weekly"), HttpStatusCode.OK);
        (await Send(Body(ada.Sub, "k2"))).Should().Be("turned-off");
        (await Send(Body(ada.Sub, "k3", "digest"))).Should().Be("queued");
        (await SendAsync(factory)).Should().Be(2);
        sender.AppEmails.Should().ContainSingle("the first was turned off before it went out").Which.Kind.Should().Be(NotificationKind.AppDigest);
        (await OutboxAsync(factory))[0].LastError.Should().Be("turned-off");

        // Only Accounts sends notices, which nobody can turn off (ReportTests).
        await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub, "k4", "notice"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnApp_SpeaksForItselfOnly()
    {
        var (factory, _, arxtic) = Create();
        await using var __ = factory;
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();

        (await factory.ClientFor(TestTokens.Service("chaox-service")).PostJsonAsync("/v1/emails", Body(ada.Sub), HttpStatusCode.Forbidden))
            .Code().Should().Be("product-mismatch");
        (await factory.ClientFor(TestTokens.Service("other-service")).PostJsonAsync("/v1/emails", Body(ada.Sub), HttpStatusCode.Forbidden))
            .Code().Should().Be("unknown-client");
        (await ada.Client.GetAsync("/v1/digests/recipients?product=arxtic&period=daily")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        foreach (var link in new[] { "https://evil.example.com/", "http://app.arxtic.example.com/", "javascript:alert(1)", "/w/acme", App + ".evil.example.com/" })
            (await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub, url: link), HttpStatusCode.BadRequest)).Code().Should().Be("invalid-link", link);
        (await arxtic.PostJsonAsync("/v1/emails", new { product = "arxtic", accountSub = ada.Sub, kind = "activity",
            subject = "Hi\r\nBcc: everyone@example.com", idempotencyKey = "k" }, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await OutboxAsync(factory)).Should().BeEmpty();
    }

    [Fact]
    public async Task Digests_AreAskedForByPeriod_APageAtATime()
    {
        var (factory, _, arxtic) = Create();
        await using var __ = factory;
        var weekly = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var person = new TestUser(factory, $"Weekly {i}");
            await person.Client.PutJsonAsync("/api/account/notifications", Preferences(true, "weekly"), HttpStatusCode.OK);
            weekly.Add(person.Sub);
        }
        var daily = new TestUser(factory, "Daily");
        await daily.Client.PutJsonAsync("/api/account/notifications", Preferences(true, "daily"), HttpStatusCode.OK);
        await new TestUser(factory, "Off").MeAsync();

        var first = await arxtic.GetJsonAsync("/v1/digests/recipients?product=arxtic&period=weekly&limit=2");
        var rest = await arxtic.GetJsonAsync($"/v1/digests/recipients?product=arxtic&period=weekly&limit=2&after={first.Str("nextCursor")}");
        rest.GetProperty("nextCursor").GetString().Should().BeNull();
        first.GetProperty("recipients").EnumerateArray().Concat(rest.GetProperty("recipients").EnumerateArray())
            .Select(r => r.GetString()).Should().BeEquivalentTo(weekly);
        (await arxtic.GetJsonAsync("/v1/digests/recipients?product=arxtic&period=daily")).GetProperty("recipients")
            .EnumerateArray().Select(r => r.GetString()).Should().Equal(daily.Sub);
        await arxtic.GetJsonAsync("/v1/digests/recipients?product=arxtic&period=off", HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnUnsubscribeLink_TurnsItsKindOff_WithoutSigningIn()
    {
        var (factory, sender, arxtic) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada");
        await ada.Client.PutJsonAsync("/api/account/notifications", Preferences(true, "daily"), HttpStatusCode.OK);
        await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub, kind: "digest"), HttpStatusCode.Accepted);
        await SendAsync(factory);
        var link = new Uri(sender.AppEmails.Single().OneClickUnsubscribeUrl!).PathAndQuery;
        new Uri(sender.AppEmails[0].UnsubscribeUrl!).Query.Should().Be(new Uri(sender.AppEmails[0].OneClickUnsubscribeUrl!).Query);

        using var stranger = factory.CreateClient();
        (await stranger.PostAsync(link, new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")])))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        var preferences = await ada.Client.GetJsonAsync("/api/account/notifications");
        preferences.Str("digest").Should().Be("off");
        preferences.GetProperty("activity").GetBoolean().Should().BeTrue("a link turns off its own kind only");

        (await stranger.PostJsonAsync("/api/email/unsubscribe?token=nope&kind=digest", null, HttpStatusCode.NotFound))
            .Code().Should().Be("unsubscribe-link-not-found");
        await stranger.PostJsonAsync("/api/email/unsubscribe?kind=digest", null, HttpStatusCode.NotFound);
    }

    private static object Invitation(string fromSub, string address, string key = "i1", string title = "Launch plan", string url = App + "/s/1") =>
        new { product = "arxtic", fromSub, address, title, url, idempotencyKey = key };

    private static async Task<string> InviteAsync(HttpClient arxtic, object body)
    {
        var answer = await arxtic.PostJsonAsync("/v1/emails/invitations", body, HttpStatusCode.Accepted);
        return answer.GetProperty("reason").GetString() ?? answer.Str("status");
    }

    [Fact]
    public async Task SomeoneWithoutAnAccount_IsInvited_AndCanStopEveryInvitation()
    {
        var (factory, sender, arxtic) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        await ada.MeAsync();

        (await InviteAsync(arxtic, Invitation(ada.Sub, " Guest@Example.com "))).Should().Be("queued");
        (await InviteAsync(arxtic, Invitation(ada.Sub, "guest@example.com"))).Should().Be("queued");
        (await SendAsync(factory)).Should().Be(1, "the same key is the same email");

        var email = sender.AppEmails.Single();
        (email.To, email.ProductName, email.Content.Subject, email.PreferencesUrl)
            .Should().Be(("Guest@Example.com", "Arxtic", "Ada shared \"Launch plan\" with you", (string?)null));
        using var message = SmtpEmailSender.Message(new EmailOptions { From = "no-reply@example.com" }, email);
        message.TextBody.Should().Contain("Ada (ada@example.com) shared \"Launch plan\" with you in Arxtic.")
            .And.Contain("Sign in with this email address (Guest@Example.com)").And.Contain("Open in Arxtic:\n" + App + "/s/1")
            .And.Contain("Turn off invitations to this address: " + email.UnsubscribeUrl).And.NotContain("Choose which emails");
        message.HtmlBody.Should().Contain("Turn off invitations to this address").And.NotContain("Choose which emails");
        message.Headers[HeaderId.ListUnsubscribe].Should().Be($"<{email.OneClickUnsubscribeUrl}>");
        var row = (await OutboxAsync(factory)).Single();
        (row.Address, row.Content).Should().Be((null, null), "only the hash of the address stays");

        // Queued before the link was used: not sent any more. The answer to the next one says why.
        (await InviteAsync(arxtic, Invitation(ada.Sub, "guest@example.com", "i2"))).Should().Be("queued");
        using var guest = factory.CreateClient();
        await guest.PostJsonAsync(new Uri(email.OneClickUnsubscribeUrl!).PathAndQuery, null, HttpStatusCode.NoContent);
        await SendAsync(factory);
        sender.AppEmails.Should().ContainSingle();
        (await OutboxAsync(factory))[1].LastError.Should().Be("turned-off");
        (await InviteAsync(arxtic, Invitation(ada.Sub, "GUEST@example.com", "i3"))).Should().Be("turned-off");

        // Teams neither: the invitation exists, and its link can be shared by hand.
        var team = (await ada.CreateTeamAsync("Acme")).Str("id");
        var invitation = await ada.Client.PostJsonAsync($"/api/workspaces/{team}/invitations",
            new { email = "guest@example.com", role = "member" }, HttpStatusCode.Created);
        invitation.GetProperty("emailSent").GetBoolean().Should().BeFalse();
        sender.Invitations.Should().BeEmpty();
    }

    [Fact]
    public async Task ATeamsInvitation_HasTheSameLink()
    {
        var (factory, sender, arxtic) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada");
        var team = (await ada.CreateTeamAsync("Acme")).Str("id");
        await ada.Client.PostJsonAsync($"/api/workspaces/{team}/invitations",
            new { email = "guest@example.com", role = "member" }, HttpStatusCode.Created);

        var email = sender.Invitations.Single();
        using var message = SmtpEmailSender.Message(new EmailOptions { From = "no-reply@example.com" }, email);
        message.TextBody.Should().Contain("Turn off invitations to this address: " + email.UnsubscribeUrl);
        message.Headers[HeaderId.ListUnsubscribePost].Should().Be("List-Unsubscribe=One-Click");
        using var guest = factory.CreateClient();
        await guest.PostJsonAsync(new Uri(email.OneClickUnsubscribeUrl).PathAndQuery, null, HttpStatusCode.NoContent);
        (await InviteAsync(arxtic, Invitation(ada.Sub, "guest@example.com"))).Should().Be("turned-off");
        await guest.PostJsonAsync("/api/email/unsubscribe?token=nope&kind=invitation", null, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Invitations_AreLimited_PerAddressAndPerSender()
    {
        var (factory, _, arxtic) = Create();
        await using var __ = factory;
        var (ada, bob) = (new TestUser(factory, "Ada"), new TestUser(factory, "Bob"));
        await ada.MeAsync();
        await bob.MeAsync();

        for (var i = 0; i < InvitedAddress.DailyLimit; i++)
            (await InviteAsync(arxtic, Invitation(ada.Sub, "guest@example.com", $"a{i}"))).Should().Be("queued");
        (await arxtic.PostJsonAsync("/v1/emails/invitations", Invitation(bob.Sub, "guest@example.com", "b"), HttpStatusCode.TooManyRequests))
            .Code().Should().Be("too-many-invitations");
        (await InviteAsync(arxtic, Invitation(ada.Sub, "guest@example.com", "a0"))).Should().Be("queued", "it was queued before");

        for (var i = InvitedAddress.DailyLimit; i < InvitedAddress.SenderDailyLimit; i++)
            (await InviteAsync(arxtic, Invitation(ada.Sub, $"guest{i}@example.com", $"a{i}"))).Should().Be("queued");
        (await arxtic.PostJsonAsync("/v1/emails/invitations", Invitation(ada.Sub, "one-more@example.com", "c"), HttpStatusCode.TooManyRequests))
            .Code().Should().Be("too-many-invitations");
        (await InviteAsync(arxtic, Invitation(bob.Sub, "one-more@example.com", "d"))).Should().Be("queued");
    }

    [Fact]
    public async Task AnInvitation_ComesFromAKnownPerson_AndOpensTheApp()
    {
        var (factory, _, arxtic) = Create();
        await using var __ = factory;
        var unverified = new TestUser(factory, "Bob", emailVerified: false);
        await unverified.MeAsync();

        (await InviteAsync(arxtic, Invitation("nobody", "guest@example.com"))).Should().Be("unknown-account");
        (await InviteAsync(arxtic, Invitation(unverified.Sub, "guest@example.com"))).Should().Be("no-verified-email");
        (await arxtic.PostJsonAsync("/v1/emails/invitations", Invitation(unverified.Sub, "guest@example.com", url: "https://evil.example.com/"),
            HttpStatusCode.BadRequest)).Code().Should().Be("invalid-link");
        foreach (var body in new[]
        {
            Invitation(unverified.Sub, "nobody"),
            Invitation(unverified.Sub, "guest@example.com\r\n"),
            Invitation(unverified.Sub, "Guest <guest@example.com>"),
            Invitation(unverified.Sub, "guest@example.com, other@example.com"),
            Invitation(unverified.Sub, "guest@example.com", title: "Hi\nBcc: x")
        })
            (await arxtic.PostJsonAsync("/v1/emails/invitations", body, HttpStatusCode.BadRequest)).Code().Should().Be("validation");
        (await OutboxAsync(factory)).Should().BeEmpty();
    }

    [Fact]
    public async Task AnInvitedAddress_IsForgottenAfter30Days_UnlessItWantsNoInvitations()
    {
        var (factory, _, _) = Create();
        await using var __ = factory;
        var now = factory.Time.GetUtcNow().UtcDateTime;
        var old = now - InvitedAddress.Retention - TimeSpan.FromHours(1);
        await factory.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var (quiet, blocked) = (InvitedAddress.Create("a", "t1", old), InvitedAddress.Create("b", "t2", old));
            blocked.Block(old);
            db.InvitedAddresses.AddRange(quiet, blocked, InvitedAddress.Create("c", "t3", now));
            return await db.SaveChangesAsync();
        });

        await SendAsync(factory);

        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().InvitedAddresses.AsNoTracking()
            .Select(a => a.AddressHash).ToListAsync())).Should().BeEquivalentTo("b", "c");
    }

    [Fact]
    public async Task ADeletedAccount_LeavesNoEmailFromAnAppBehind()
    {
        var (factory, _, arxtic) = Create();
        await using var __ = factory;
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        await ada.MeAsync();
        await arxtic.PostJsonAsync("/v1/emails", Body(ada.Sub), HttpStatusCode.Accepted);

        await ada.Client.PostJsonAsync("/api/account/delete", new { confirmation = "ada@example.com" }, HttpStatusCode.NoContent);

        (await OutboxAsync(factory)).Should().ContainSingle().Which.Kind.Should().Be(NotificationKind.AccountDeleted);
    }
}
