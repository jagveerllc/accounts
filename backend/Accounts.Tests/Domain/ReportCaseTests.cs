using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using FluentAssertions;

namespace Accounts.Tests.Domain;

/// <summary>The rules of a reported item (saas-design.md 12.18): when it hides by itself, decisions and appeals.</summary>
public sealed class ReportCaseTests
{
    private static readonly DateTime Now = new(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
    private long _lastId;

    private static ReportCase Case(string kind = "post", string version = "1")
    {
        var item = ReportCase.Create("caxadia", kind, "item-1", "ws_author", Now);
        item.KeepCopy(Copy(version));
        return item;
    }

    private static ReportedCopy Copy(string version) => new(version, "https://app.caxadia.test/p/1", null, "Text " + version, null);

    private static ReportDecision? Report(ReportCase item, string person, DateTime? at = null) =>
        item.AddReport(person, "caxadia", ReportCategory.Spam, null, at ?? Now).Hidden;

    /// <summary>What saving does: the database gives a decision its ID.</summary>
    private ReportDecision Saved(ReportDecision decision)
    {
        typeof(ReportDecision).GetProperty(nameof(ReportDecision.Id))!.GetSetMethod(nonPublic: true)!.Invoke(decision, [++_lastId]);
        return decision;
    }

    [Fact]
    public void The_third_person_hides_an_item_and_the_case_stays_open()
    {
        var item = Case();
        Report(item, "a").Should().BeNull();
        Report(item, "b").Should().BeNull();

        var decision = Report(item, "c");

        decision.Should().NotBeNull();
        (decision!.Hidden, decision.ModeratorAccountId, decision.Reason).Should().Be((true, null, null));
        (item.Hidden, item.State).Should().Be((true, CaseState.Open));
        Report(item, "d").Should().BeNull("it is hidden already");
    }

    [Theory]
    [InlineData(ReportCase.ProfileKind)]
    [InlineData(ReportCase.AgentKind)]
    public void A_profile_and_an_agent_wait_for_a_moderator(string kind)
    {
        var item = Case(kind);
        foreach (var person in new[] { "a", "b", "c", "d" })
            Report(item, person).Should().BeNull();
        item.Hidden.Should().BeFalse();
    }

    [Fact]
    public void What_a_moderator_left_visible_isnt_hidden_by_itself_until_it_changes()
    {
        var item = Case();
        Report(item, "a");
        Report(item, "b");
        Saved(item.Decide("mod", hidden: false, "Fine", Now));
        item.State.Should().Be(CaseState.Closed);

        foreach (var person in new[] { "a", "b", "c", "d" })
            Report(item, person).Should().BeNull();
        item.State.Should().Be(CaseState.Open, "a moderator still looks");

        item.KeepCopy(Copy("2")).Should().BeTrue();
        Report(item, "e").Should().BeNull("the reports on the first version don't count");
        Report(item, "f").Should().BeNull();
        Report(item, "g").Should().NotBeNull();
    }

    [Fact]
    public void Editing_an_item_doesnt_reset_reports_nobody_decided_on()
    {
        var item = Case();
        Report(item, "a");
        Report(item, "b");
        item.KeepCopy(Copy("2"));
        Report(item, "c").Should().NotBeNull();
    }

    [Fact]
    public void Reports_from_before_a_decision_dont_count_again()
    {
        var item = Case();
        foreach (var person in new[] { "a", "b", "c" })
            Report(item, person);
        Saved(item.Decide("mod", hidden: false, "Fine", Now));
        item.KeepCopy(Copy("2"));

        Report(item, "a").Should().BeNull();
        Report(item, "a", Now.AddDays(1));
        Report(item, "b").Should().BeNull();
        item.Reports.Should().HaveCount(3, "one for each person");
    }

    [Fact]
    public void A_report_that_arrives_just_after_the_decision_doesnt_open_the_case_again()
    {
        var item = Case();
        Report(item, "a");
        Saved(item.Decide("mod", hidden: true, "Spam", Now));

        Report(item, "b");

        item.State.Should().Be(CaseState.Closed);
        item.OpenReportBy("b").Should().BeNull();
    }

    [Fact]
    public void The_first_copy_of_a_version_stays()
    {
        var item = Case();
        item.KeepCopy(new ReportedCopy("1", "https://app.caxadia.test/p/1", null, "Something else", null)).Should().BeFalse();
        item.Text.Should().Be("Text 1");
        item.DeleteCopy();
        item.KeepCopy(Copy("1")).Should().BeTrue("there is none any more");
    }

    [Fact]
    public void Deciding_the_same_twice_is_refused()
    {
        var item = Case();
        Report(item, "a");
        Saved(item.Decide("mod", hidden: true, "Spam", Now));
        FluentActions.Invoking(() => item.Decide("mod", hidden: true, "Spam", Now))
            .Should().Throw<DomainException>().Which.Code.Should().Be("already-decided");
        item.Decide("mod", hidden: false, "A mistake", Now).Hidden.Should().BeFalse();
    }

    [Fact]
    public void An_appeal_opens_the_case_once_and_its_answer_is_final()
    {
        var item = Case();
        foreach (var person in new[] { "a", "b" })
            Report(item, person);
        Saved(Report(item, "c")!);
        var automatic = item.Decisions.Single();
        item.AppealableUntil(automatic, Now).Should().BeNull("a moderator looks anyway");

        var first = Saved(item.Decide("mod", hidden: true, "Spam", Now));
        item.AppealableUntil(first, Now.AddDays(29)).Should().Be(Now.AddDays(30));
        item.AppealableUntil(first, Now.AddDays(30)).Should().BeNull();

        item.Appeal(first, "author", "It isn't", Now.AddDays(1));
        (item.State, item.Hidden).Should().Be((CaseState.Appealed, true));
        FluentActions.Invoking(() => item.Appeal(first, "author", "Really", Now.AddDays(1)))
            .Should().Throw<DomainException>().Which.Code.Should().Be("appeal-closed");

        var answer = Saved(item.Decide("mod", hidden: true, "It is", Now.AddDays(2)));
        item.State.Should().Be(CaseState.Closed);
        item.AppealableUntil(answer, Now.AddDays(2)).Should().BeNull();
    }

    [Fact]
    public void A_picture_is_what_its_type_says()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0];
        ReportImage.IsPicture("image/png", png).Should().BeTrue();
        ReportImage.IsPicture("image/jpeg", png).Should().BeFalse();
        ReportImage.IsPicture("image/svg+xml", "<svg/>"u8).Should().BeFalse();
    }
}
