using System.Net;
using System.Text;
using Accounts.Application.BugReports;
using Accounts.Application.Email;
using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace Accounts.Tests.Api;

/// <summary>"Report a bug" in every app and in the account center becomes an email to the installation's one address (saas-design.md 12.17).</summary>
public sealed class BugReportTests
{
    private const string Address = "bugs@example.org";
    private static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 0xE0];
    private static readonly EmailOptions Sender = new() { From = "no-reply@example.org", FromName = "Studio account" };

    private static (AccountsApiFactory Factory, RecordingEmailSender Sent) Create(string? address = Address)
    {
        var sender = new RecordingEmailSender();
        return (new AccountsApiFactory(
            new Dictionary<string, string?> { ["BugReports:Email"] = address, ["App:ProductLinks:arxtic:AppUrl"] = "https://app.arxtic.example.com/" },
            services => services.AddSingleton<IEmailSender>(sender)), sender);
    }

    private static object Report(string? reporter = null, string text = "The list is empty.\nI added a paper.", string path = "/w/lab") => new
    {
        reporter, text, path, version = "1.4.0", browser = "Mozilla/5.0", window = "1280 × 800, 2x", language = "de",
        screenshot = Convert.ToBase64String(Picture), log = "12:03 error  GET /api/papers 500"
    };

    private static byte[] File(MimeMessage message, string name)
    {
        using var bytes = new MemoryStream();
        message.Attachments.OfType<MimePart>().Single(part => part.FileName == name).Content!.DecodeTo(bytes);
        return bytes.ToArray();
    }

    private static Task<int> SendAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));

    private static Task<NotificationEmail> RowAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails.AsNoTracking().SingleAsync());

    [Fact]
    public async Task AReportFromAnApp_IsAnEmailThatCanBeAnswered_WithWhatWasIncluded()
    {
        var (factory, sent) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        await ada.MeAsync();
        var arxtic = factory.ClientFor(TestTokens.Service("arxtic-service"));

        (await arxtic.GetJsonAsync("/v1/bug-reports")).GetProperty("open").GetBoolean().Should().BeTrue();
        await arxtic.PostJsonAsync("/v1/bug-reports", Report(ada.Sub), HttpStatusCode.Accepted);
        (await RowAsync(factory)).Content.Should().Contain("The list is empty.");
        (await SendAsync(factory)).Should().Be(1);

        var row = await RowAsync(factory);
        row.SentAt.Should().NotBeNull();
        row.Content.Should().BeNull("the picture and the log are forgotten once sent");
        using var message = SmtpEmailSender.Message(Sender, sent.BugReports.Should().ContainSingle().Subject);
        message.To.Mailboxes.Single().Address.Should().Be(Address);
        message.From.Mailboxes.Single().Should().BeEquivalentTo(new MailboxAddress("Arxtic", "no-reply@example.org"));
        message.ReplyTo.Mailboxes.Single().Address.Should().Be("ada@example.com");
        message.Subject.Should().Be("Bug in Arxtic: The list is empty.");
        message.TextBody.Should().StartWith("The list is empty.\nI added a paper.\n")
            .And.Contain("From: Ada (ada@example.com)\n").And.Contain("App: Arxtic 1.4.0\n")
            .And.Contain("Page: https://app.arxtic.example.com/w/lab\n").And.Contain("Browser: Mozilla/5.0\n");
        message.HtmlBody.Should().BeNull();
        File(message, "screenshot.jpg").Should().Equal(Picture);
        Encoding.UTF8.GetString(File(message, "browser-log.txt")).Should().Be("12:03 error  GET /api/papers 500");
    }

    [Fact]
    public async Task TheAccountCenter_SendsItsOwn_InTheNameOfWhoeverIsSignedIn()
    {
        var (factory, sent) = Create();
        await using var _ = factory;
        var bob = new TestUser(factory, "Bob", emailVerified: false);
        (await factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("bugReports").GetBoolean().Should().BeTrue();

        await bob.Client.PostJsonAsync("/api/bug-reports", new { reporter = "somebody-else", text = " Slow. ", path = "/usage" }, HttpStatusCode.NoContent);
        await SendAsync(factory);

        using var message = SmtpEmailSender.Message(Sender, sent.BugReports.Should().ContainSingle().Subject);
        message.Subject.Should().Be("Bug in Studio account: Slow.");
        message.ReplyTo.Mailboxes.Should().BeEmpty("nobody verified the address");
        message.TextBody.Should().Contain($"From: Bob (no verified address)\n").And.Contain($"Page: {AccountsApiFactory.PublicUrl}/usage\n")
            .And.Contain("Screenshot: not included\nBrowser logs: not included\n");
        message.Attachments.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAnAddress_NothingIsOfferedOrTaken()
    {
        var (factory, _) = Create(address: "");
        await using var __ = factory;
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        var arxtic = factory.ClientFor(TestTokens.Service("arxtic-service"));

        (await factory.CreateClient().GetJsonAsync("/api/config")).GetProperty("bugReports").GetBoolean().Should().BeFalse();
        (await arxtic.GetJsonAsync("/v1/bug-reports")).GetProperty("open").GetBoolean().Should().BeFalse();
        (await arxtic.PostJsonAsync("/v1/bug-reports", Report(ada.Sub), HttpStatusCode.NotFound)).Code().Should().Be("bug-reports-off");
    }

    [Fact]
    public async Task WhatIsNoReport_IsRefused_AndSoIsTheTwentyFirstOfADay()
    {
        var (factory, _) = Create();
        await using var __ = factory;
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        var arxtic = factory.ClientFor(TestTokens.Service("arxtic-service"));
        async Task<string?> Refused(object report, HttpStatusCode status) => (await arxtic.PostJsonAsync("/v1/bug-reports", report, status)).Code();

        (await Refused(Report(ada.Sub, text: " "), HttpStatusCode.BadRequest)).Should().Be("validation");
        (await Refused(Report(ada.Sub, path: "https://elsewhere.example"), HttpStatusCode.BadRequest)).Should().Be("validation");
        (await Refused(new { reporter = ada.Sub }, HttpStatusCode.BadRequest)).Should().Be("validation");
        (await Refused(Report("nobody"), HttpStatusCode.BadRequest)).Should().Be("unknown-person");
        await ada.Client.PostJsonAsync("/v1/bug-reports", Report(ada.Sub), HttpStatusCode.Unauthorized);

        for (var i = 0; i < SendBugReportCommandHandler.DailyLimit; i++)
            await arxtic.PostJsonAsync("/v1/bug-reports", Report(ada.Sub), HttpStatusCode.Accepted);
        (await Refused(Report(ada.Sub), HttpStatusCode.TooManyRequests)).Should().Be("too-many-bug-reports");
        factory.Time.Advance(TimeSpan.FromHours(25));
        await arxtic.PostJsonAsync("/v1/bug-reports", Report(ada.Sub), HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task DeletingTheAccount_DropsAReportThatWaits()
    {
        var (factory, sent) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada");
        await ada.MeAsync();
        await ada.Client.PostJsonAsync("/api/bug-reports", new { text = "Slow.", path = "/" }, HttpStatusCode.NoContent);

        await ada.Client.PostJsonAsync("/api/account/delete", new { confirmation = ada.Email }, HttpStatusCode.NoContent);
        await SendAsync(factory);
        sent.BugReports.Should().BeEmpty();
    }

    [Fact]
    public void ALongFirstLine_IsCutInTheSubject_AndStaysOneLine()
    {
        var report = new Jagveer.Platform.Contracts.Accounts.BugReport("sub", new string('a', 99) + "😀\tb", "/", "1.0.0");
        var email = new BugReportEmail(Address, null, "Ada", null, "/", report, DateTime.UnixEpoch);
        BugReportMessage.Subject(email, Sender).Should().Be($"Bug in Studio account: {new string('a', 99)}…");
        BugReportMessage.Subject(email with { Report = report with { Text = "a\tb\r\nBcc: c" } }, Sender).Should().Be("Bug in Studio account: a b");
    }
}
