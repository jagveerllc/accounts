using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class SlugTests
{
    [Theory]
    [InlineData("abc", true)]
    [InlineData("acme-corp", true)]
    [InlineData("a1-b2-c3", true)]
    [InlineData("ab", false)]
    [InlineData("-abc", false)]
    [InlineData("abc-", false)]
    [InlineData("ABC", false)]
    [InlineData("a_b", false)]
    [InlineData("a b", false)]
    [InlineData("1234567890123456789012345678901234567890", true)]
    [InlineData("12345678901234567890123456789012345678901", false)]
    public void IsValid_FollowsThePlanRules(string slug, bool valid) => Slugs.IsValid(slug).Should().Be(valid);

    [Theory]
    [InlineData("Acme Corp", "acme-corp")]
    [InlineData("  Ünïcödé  Tëam!! ", "unicode-team")]
    [InlineData("ada.lovelace", "ada-lovelace")]
    [InlineData("__x__", "x")]
    [InlineData("", "")]
    public void FromText_MakesSlugCharacters(string text, string slug) => Slugs.FromText(text).Should().Be(slug);

    [Fact]
    public void Suggest_PadsShortText()
    {
        Slugs.Suggest("jo", "personal").Should().Be("jo-personal");
        Slugs.Suggest("", "team").Should().Be("team");
        Slugs.Suggest("!!", "team").Should().Be("team");
    }

    [Fact]
    public void WithSuffix_StaysWithinTheMaximum()
    {
        var slug = Slugs.WithSuffix(new string('a', 40), "x7k2");
        slug.Should().HaveLength(40).And.EndWith("-x7k2");
        Slugs.IsValid(slug).Should().BeTrue();
    }

    [Fact]
    public void ReservedWords_AreReserved() => Slugs.IsReserved("api").Should().BeTrue();
}

public class AccountProfileTests
{
    [Fact]
    public void ProfileAndClaimErrorsFitTheirColumnsWithoutBreakingSurrogatePairs()
    {
        var prefix = new string('x', 254);
        var account = Accounts.Domain.Accounts.Account.Create("sub", "ada@example.com", true,
            prefix + "🙂", prefix + "🙂", DateTime.UtcNow);
        account.Name.Should().Be(prefix);
        account.Username.Should().Be(prefix);
        account.RecordClaimSync(DateTime.UtcNow, new string('x', 1999) + "🙂 and more");
        account.ClaimSyncError.Should().Be(new string('x', 1999));
    }

    [Fact]
    public void LongProfiles_AreTruncated()
    {
        var account = Accounts.Domain.Accounts.Account.Create("sub-1", new string('e', 300) + "@x.io", true,
            new string('n', 600), new string('u', 300), DateTime.UtcNow);

        account.Email.Should().HaveLength(254);
        account.Name.Should().HaveLength(255);
        account.Username.Should().HaveLength(255);
    }

    [Theory]
    [InlineData("Ada\u202Eecalevol")]
    [InlineData("Ada\u200B")]
    [InlineData("\u3164")]
    public void ANameThatHidesSomething_IsTheUsername(string name) =>
        Accounts.Domain.Accounts.Account.Create("sub-1", "eve@example.com", true, name, "eve", DateTime.UtcNow).Name.Should().Be("eve");

    [Fact]
    public void ATruncatedEmail_IsUnverified_SoItCanNeverMatchAnInvitation()
    {
        // The first 254 characters of a longer verified address could be someone else's invited address.
        var invited = new string('e', 251) + "@x.io";
        var account = Accounts.Domain.Accounts.Account.Create("sub-1", invited + "m", true, "Eve", "eve", DateTime.UtcNow);

        account.Email.Should().Be(invited[..254]);
        account.EmailVerified.Should().BeFalse();
        account.HasVerifiedEmail(account.Email).Should().BeFalse();

        account.SyncProfile("eve@x.io", true, "Eve", "eve").Should().BeTrue();
        account.EmailVerified.Should().BeTrue("an address that fits is the provider's verified address");
    }
}

public class IdsTests
{
    [Fact]
    public void NewIds_ArePrefixedLowercaseUlids_ThatSortByTime()
    {
        var first = Ids.New(Ids.Workspace, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var second = Ids.New(Ids.Workspace, new DateTimeOffset(2026, 1, 1, 0, 0, 1, TimeSpan.Zero));

        first.Should().MatchRegex("^ws_[0-9a-hjkmnp-tv-z]{26}$");
        string.CompareOrdinal(first, second).Should().BeNegative();
        Ids.IsValid(first, Ids.Workspace).Should().BeTrue();
        Ids.IsValid(first.ToUpperInvariant().Replace("WS_", "ws_"), Ids.Workspace).Should().BeTrue();
        Ids.IsValid("ws_123", Ids.Workspace).Should().BeFalse();
        Ids.IsValid(first, Ids.Account).Should().BeFalse();
    }
}

public class MoneyTests
{
    [Theory]
    [InlineData("100", "0.000002", 200)]
    [InlineData("1", "0.0000001", 1)]
    [InlineData("0", "5", 0)]
    [InlineData("3.5", "0.00005", 175)]
    [InlineData("1", "1.0000001", 1_000_001)]
    public void Price_RoundsUpToWholeMicroDollars(string quantity, string unitPrice, long micros) =>
        Money.Price(decimal.Parse(quantity), decimal.Parse(unitPrice)).Should().Be(micros);

    [Theory]
    [InlineData("1000000000000", "1000")]
    [InlineData("79228162514264337593543950335", "1")]
    [InlineData("1", "79228162514264337593543950335")]
    [InlineData("1000001", "1")]
    public void TryPrice_RefusesChargesAboveTheMaximum_WithoutOverflowing(string quantity, string unitPrice)
    {
        Money.TryPrice(decimal.Parse(quantity), decimal.Parse(unitPrice), out _).Should().BeFalse();
        Money.TryPrice(1_000_000m, 1m, out var micros).Should().BeTrue();
        micros.Should().Be(Money.MaxChargeMicros);
    }

    [Fact]
    public void FormatUsd_HasSixPlaces()
    {
        Money.FormatUsd(40).Should().Be("0.000040");
        Money.FormatUsd(12_345_678).Should().Be("12.345678");
        Money.ToMicros(1.5m).Should().Be(1_500_000);
    }
}
