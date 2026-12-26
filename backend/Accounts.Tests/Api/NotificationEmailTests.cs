using System.Net;
using Accounts.Application.Notifications;
using Accounts.Domain.Accounts;
using Accounts.Infrastructure.Email;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

/// <summary>
/// Membership and security emails (saas-design.md 12.17): queued with the change that sends them, sent by the
/// notification worker with names as they are then, retried with backoff, dropped when stale or no longer true, and
/// pruned after 30 days. A deleted account's email goes to the address it had, which the outbox then forgets.
/// </summary>
public sealed class NotificationEmailTests
{
    private static Task<int> SendAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<IMediator>().Send(new SendNotificationEmailsCommand()));

    private static Task<List<NotificationEmail>> OutboxAsync(AccountsApiFactory factory) =>
        factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationEmails.AsNoTracking()
            .OrderBy(e => e.Id).ToListAsync());

    private static (AccountsApiFactory Factory, RecordingEmailSender Sender) Create()
    {
        var sender = new RecordingEmailSender();
        return (new AccountsApiFactory(configureServices: s => s.AddSingleton<Accounts.Application.Email.IEmailSender>(sender)), sender);
    }

    [Fact]
    public async Task RoleChanges_ToAdminOrOwner_EmailThePerson()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob, "viewer");
        var bobId = await bob.AccountIdAsync();
        (await SendAsync(factory)).Should().Be(1, "the Owner hears that Bob joined");
        sender.Notifications.Clear();

        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "member" }, HttpStatusCode.OK);
        (await OutboxAsync(factory)).Where(e => e.AccountId == bobId).Should().BeEmpty("Member isn't a role worth an email");

        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "admin" }, HttpStatusCode.OK);
        (await SendAsync(factory)).Should().Be(1);
        var email = sender.Notifications.Should().ContainSingle().Subject;
        email.To.Should().Be(bob.Email);
        email.Kind.Should().Be(NotificationKind.RoleChanged);
        email.WorkspaceName.Should().Be("Acme");
        email.ActorName.Should().Be("Owner");
        (email.FromRole, email.ToRole).Should().Be(("member", "admin"));
        email.Url.Should().Be($"{AccountsApiFactory.PublicUrl}/w/{team}/members");
        AccountNotificationMessage.Subject(email).Should().Be("You're now an Admin of Acme");
        AccountNotificationMessage.Body(email).Should()
            .StartWith("Owner changed your role in the team \"Acme\" from Member to Admin on October 15, 2026 at 12:00 UTC.");

        (await OutboxAsync(factory)).Should().HaveCount(2).And.OnlyContain(e => e.SentAt != null);
        (await SendAsync(factory)).Should().Be(0, "each email is sent once");
    }

    [Fact]
    public async Task OwnershipTransfer_EmailsTheNewOwner_AndConfirmsToThePreviousOne()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        sender.Notifications.Clear();

        await owner.Client.PostJsonAsync($"/api/workspaces/{team}/transfer-ownership",
            new { accountId = await bob.AccountIdAsync() }, HttpStatusCode.OK);
        (await SendAsync(factory)).Should().Be(3, "the inviter's email for Bob joining, and the two for the transfer");

        var transfer = sender.Notifications.Where(n => n.Kind != NotificationKind.InvitationAccepted).ToList();
        transfer.Select(n => (n.To, n.Kind)).Should().BeEquivalentTo(new[]
        {
            (bob.Email, NotificationKind.OwnershipReceived),
            (owner.Email, NotificationKind.OwnershipHandedOver)
        });
        var received = transfer.Single(n => n.Kind == NotificationKind.OwnershipReceived);
        AccountNotificationMessage.Subject(received).Should().Be("You're now an Owner of Acme");
        AccountNotificationMessage.Body(received).Should().StartWith("Owner transferred ownership of the team \"Acme\" to you");
        var handedOver = transfer.Single(n => n.Kind == NotificationKind.OwnershipHandedOver);
        handedOver.SubjectName.Should().Be("Bob");
        AccountNotificationMessage.Body(handedOver).Should().StartWith("You transferred ownership of the team \"Acme\" to Bob");
    }

    [Fact]
    public async Task Removal_EmailsThePersonRemoved_LeavingSendsNothing()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var carol = new TestUser(factory, "Carol");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        await owner.AddMemberAsync(team, carol);
        await SendAsync(factory);
        sender.Notifications.Clear();

        await owner.Client.DeleteAsync($"/api/workspaces/{team}/members/{await bob.AccountIdAsync()}", HttpStatusCode.NoContent);
        await carol.Client.PostJsonAsync($"/api/workspaces/{team}/leave", null, HttpStatusCode.NoContent);
        (await SendAsync(factory)).Should().Be(1);

        var removed = sender.Notifications.Should().ContainSingle().Subject;
        removed.To.Should().Be(bob.Email);
        removed.Kind.Should().Be(NotificationKind.RemovedFromTeam);
        removed.Url.Should().BeNull();
        AccountNotificationMessage.Subject(removed).Should().Be("You were removed from Acme");
        AccountNotificationMessage.Body(removed).Should().Contain("You no longer have access to the team in any product.");
    }

    [Fact]
    public async Task AcceptedInvitations_EmailTheInviter()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob", email: "bob@example.com");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        var invitation = await owner.InviteAsync(team, "BOB@example.com", "viewer");
        (await OutboxAsync(factory)).Should().BeEmpty("nothing is sent until it is accepted");

        await bob.AcceptAsync(invitation.Str("acceptUrl"));
        await bob.AcceptAsync(invitation.Str("acceptUrl"));
        (await SendAsync(factory)).Should().Be(1, "accepting again changes nothing");
        var email = sender.Notifications.Should().ContainSingle().Subject;
        email.To.Should().Be(owner.Email);
        email.Kind.Should().Be(NotificationKind.InvitationAccepted);
        (email.SubjectName, email.SubjectEmail, email.ToRole).Should().Be(("Bob", "bob@example.com", "viewer"));
        AccountNotificationMessage.Subject(email).Should().Be("Bob joined Acme");
        AccountNotificationMessage.Body(email).Should()
            .StartWith("Bob (bob@example.com) accepted your invitation and joined the team \"Acme\" as a Viewer");
    }

    [Fact]
    public async Task DeletedAccounts_AreEmailedAtTheirFormerAddress_WhichIsThenForgotten()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var ada = new TestUser(factory, "Ada", email: "ada@example.com");
        var unverified = new TestUser(factory, "Bob", email: "bob@example.com", emailVerified: false);
        await ada.Client.PutJsonAsync("/api/account/notifications",
            new { activity = true, digest = "weekly", usageAlerts = new { includedUsage = new[] { 50 }, spendLimit = Array.Empty<int>() } }, HttpStatusCode.OK);
        await ada.Client.PostJsonAsync("/api/account/delete", new { confirmation = "ada@example.com" }, HttpStatusCode.NoContent);
        await unverified.Client.PostJsonAsync("/api/account/delete", new { confirmation = "bob@example.com" }, HttpStatusCode.NoContent);

        var queued = (await OutboxAsync(factory)).Should().ContainSingle("an unverified address may not be the person's").Subject;
        queued.Kind.Should().Be(NotificationKind.AccountDeleted);
        queued.Address.Should().Be("ada@example.com");
        (await factory.WithScopeAsync(sp => sp.GetRequiredService<AccountsDbContext>().NotificationPreferences.CountAsync()))
            .Should().Be(0, "the tombstone keeps no preferences");

        (await SendAsync(factory)).Should().Be(1);
        var email = sender.Notifications.Should().ContainSingle().Subject;
        email.To.Should().Be("ada@example.com");
        AccountNotificationMessage.Subject(email).Should().Be("Your account was deleted");
        AccountNotificationMessage.Body(email).Should().StartWith("Your account (ada@example.com) was deleted on October 15, 2026");
        var sent = (await OutboxAsync(factory)).Single();
        sent.SentAt.Should().NotBeNull();
        sent.Address.Should().BeNull("the address is forgotten once sent");
    }

    [Fact]
    public async Task FailedSends_AreRetriedWithBackoff_StaleOnesDropped_AndOldRowsPruned()
    {
        var (factory, sender) = Create();
        await using var _ = factory;
        var owner = new TestUser(factory, "Owner");
        var bob = new TestUser(factory, "Bob");
        var team = (await owner.CreateTeamAsync("Acme", "acme")).Str("id");
        await owner.AddMemberAsync(team, bob);
        var bobId = await bob.AccountIdAsync();
        sender.Failing.Add(owner.Email);
        (await SendAsync(factory)).Should().Be(1);
        (await SendAsync(factory)).Should().Be(0, "the failed one waits for its backoff");
        var failed = (await OutboxAsync(factory)).Single();
        (failed.Attempts, failed.LastError).Should().Be((1, "InvalidOperationException"));

        factory.Time.Advance(TimeSpan.FromMinutes(1));
        sender.Failing.Clear();
        (await SendAsync(factory)).Should().Be(1);
        sender.Notifications.Should().ContainSingle().Which.Kind.Should().Be(NotificationKind.InvitationAccepted);

        // Made an Admin, then a Member again before the email went out: it no longer holds, so it isn't sent.
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "admin" }, HttpStatusCode.OK);
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "member" }, HttpStatusCode.OK);
        (await SendAsync(factory)).Should().Be(1);
        (await OutboxAsync(factory)).Last().LastError.Should().Be("changed-since");

        // An email nobody could send for two days is dropped rather than sent late.
        await owner.Client.PatchJsonAsync($"/api/workspaces/{team}/members/{bobId}", new { role = "admin" }, HttpStatusCode.OK);
        sender.Failing.Add(bob.Email);
        (await SendAsync(factory)).Should().Be(1);
        factory.Time.Advance(NotificationEmail.SendWindow + TimeSpan.FromMinutes(1));
        sender.Failing.Clear();
        (await SendAsync(factory)).Should().Be(1);
        (await OutboxAsync(factory)).Last().LastError.Should().Be("stale");
        sender.Notifications.Should().HaveCount(1);

        // Rows sent or dropped 30 days ago go.
        factory.Time.Advance(NotificationEmail.Retention + TimeSpan.FromMinutes(1));
        (await SendAsync(factory)).Should().Be(0);
        (await OutboxAsync(factory)).Should().BeEmpty();
    }
}
