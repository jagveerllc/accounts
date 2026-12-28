using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Common;
using Accounts.Api.Startup;
using Accounts.Infrastructure.Persistence;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Api;

/// <summary>Which process's catalog counts while several run, and when claims are refreshed (RefreshClaimsForCatalogCommand).</summary>
public sealed class CatalogClaimsTests
{
    private static readonly TimeSpan Timeout = RefreshClaimsForCatalogCommand.HeartbeatTimeout;

    /// <summary>One API process: its catalog, start time and metrics, on the factory's database and clock.</summary>
    private sealed class Process(AccountsApiFactory factory, Action<CatalogOptions>? change = null, params string[] unlimited)
    {
        private readonly CatalogFingerprint _fingerprint = new(
            new ProductCatalog(Catalog(change)), Options.Create(new OperatorOptions { Unlimited = unlimited }), factory.Time);

        public OperationalMetrics Metrics { get; } = new();

        public Task<int> RoundAsync() => factory.WithScopeAsync(services =>
            new RefreshClaimsForCatalogCommandHandler(services.GetRequiredService<IAccountsDbContext>(), _fingerprint, Metrics,
                factory.Time, NullLogger<RefreshClaimsForCatalogCommandHandler>.Instance).Handle(new(BatchSize: 1), default));

        public Task<bool> StandsAsideAsync() => factory.WithScopeAsync(services =>
            _fingerprint.IsStaleAsync(services.GetRequiredService<IAccountsDbContext>(), default));
    }

    private static CatalogOptions Catalog(Action<CatalogOptions>? change)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        change?.Invoke(options);
        return options;
    }

    private static Task<long> RevisionAsync(AccountsApiFactory factory) => factory.WithScopeAsync(services =>
        services.GetRequiredService<AccountsDbContext>().Workspaces.Select(w => w.ClaimRevision).SingleAsync());

    private static async Task<AccountsApiFactory> OneAccountAsync()
    {
        var factory = new AccountsApiFactory();
        await new TestUser(factory, "Ada").MeAsync();
        return factory;
    }

    [Fact]
    public async Task After_a_rolled_back_deploy_the_old_processes_take_their_catalog_back()
    {
        await using var factory = await OneAccountAsync();
        var old = new Process(factory);
        (await old.RoundAsync()).Should().Be(1);
        factory.Time.Advance(TimeSpan.FromHours(1));

        // The new pod's first round comes before it is ready. The old one stands aside while the new one is seen.
        var next = new Process(factory, o => o.Products["chaox"].Tiers["pro"].Limits!["simulations"] = 4321);
        (await next.RoundAsync()).Should().Be(1);
        var revision = await RevisionAsync(factory);
        for (var i = 0; i < 6; i++)
        {
            factory.Time.Advance(Timeout / 2);
            (await next.RoundAsync()).Should().Be(0);
            (await old.RoundAsync()).Should().Be(0);
        }
        (await old.StandsAsideAsync()).Should().BeTrue();
        old.Metrics.CatalogStale.Should().BeTrue();
        next.Metrics.CatalogStale.Should().BeFalse();

        // Rolled back: the new pod is gone, and the old one was never restarted.
        factory.Time.Advance(Timeout - TimeSpan.FromSeconds(1));
        (await old.RoundAsync()).Should().Be(0);
        (await old.StandsAsideAsync()).Should().BeTrue();
        factory.Time.Advance(TimeSpan.FromSeconds(1));
        (await old.RoundAsync()).Should().Be(1, "every account gets the old catalog's claims again");
        (await old.StandsAsideAsync()).Should().BeFalse();
        old.Metrics.CatalogStale.Should().BeFalse();
        (await RevisionAsync(factory)).Should().Be(revision + 1);

        // The next deploy of the new catalog wins again.
        factory.Time.Advance(TimeSpan.FromMinutes(1));
        var retry = new Process(factory, o => o.Products["chaox"].Tiers["pro"].Limits!["simulations"] = 4321);
        (await retry.RoundAsync()).Should().Be(1);
        (await old.StandsAsideAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Two_live_processes_do_not_take_the_catalog_from_each_other_in_turns()
    {
        await using var factory = await OneAccountAsync();
        var old = new Process(factory);
        await old.RoundAsync();
        factory.Time.Advance(TimeSpan.FromHours(1));
        var next = new Process(factory, o => o.Products["chaox"].Tiers["pro"].Limits!["simulations"] = 4321);
        await next.RoundAsync();

        factory.Time.Advance(Timeout);
        (await old.RoundAsync()).Should().Be(1, "the other one was silent");
        for (var i = 0; i < 6; i++)
        {
            factory.Time.Advance(Timeout / 2);
            (await next.RoundAsync()).Should().Be(0, "the old one is alive");
            (await old.RoundAsync()).Should().Be(0);
        }
        factory.Time.Advance(Timeout);
        (await next.RoundAsync()).Should().Be(1, "the old one is gone");
    }

    [Fact]
    public async Task Claims_are_refreshed_when_someone_gets_or_loses_unlimited_workspaces()
    {
        await using var factory = await OneAccountAsync();
        await new Process(factory).RoundAsync();
        factory.Time.Advance(TimeSpan.FromHours(1));
        (await new Process(factory, null, "sub-ada", "sub-bob").RoundAsync()).Should().Be(1);
        factory.Time.Advance(TimeSpan.FromHours(1));
        (await new Process(factory, null, "sub-bob", "sub-ada").RoundAsync()).Should().Be(0, "the order means nothing");
        factory.Time.Advance(TimeSpan.FromHours(1));
        (await new Process(factory).RoundAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Prices_and_names_switch_the_catalog_without_touching_claims()
    {
        await using var factory = await OneAccountAsync();
        await new Process(factory).RoundAsync();
        var revision = await RevisionAsync(factory);

        factory.Time.Advance(TimeSpan.FromHours(1));
        var repriced = new Process(factory, o =>
        {
            o.Tiers["pro"].IncludedUsagePersonalUsd += 5;
            o.Products["chaox"].Name = "Chaox Simulations";
            o.Products["chaox"].Meters["chaox.ai_tokens"].UnitPriceUsd *= 2;
            o.Billing!.Items.Values.First().UnitAmountUsd += 1;
            o.Billing.CreditPacks.Clear();
        });
        (await repriced.StandsAsideAsync()).Should().BeTrue("it is another catalog");
        (await repriced.RoundAsync()).Should().Be(0);
        (await repriced.StandsAsideAsync()).Should().BeFalse();
        (await RevisionAsync(factory)).Should().Be(revision);

        factory.Time.Advance(TimeSpan.FromHours(1));
        var limits = new Process(factory, o => o.Products["chaox"].Tiers["free"].Features = ["something"]);
        (await limits.RoundAsync()).Should().Be(1);
        (await RevisionAsync(factory)).Should().Be(revision + 1);
    }

    [Theory]
    [InlineData("a limit increase")]
    [InlineData("free access")]
    [InlineData("an approved person")]
    [InlineData("what a price covers")]
    public void What_a_claim_can_contain_counts(string what)
    {
        CatalogHash.OfClaims(Catalog(null)).Should().Be(CatalogHash.OfClaims(Catalog(null)));
        CatalogHash.OfClaims(Catalog(o =>
        {
            var item = o.Billing!.Items.Values.First();
            switch (what)
            {
                case "a limit increase": item.LimitIncreases["chaox.simulations"] = 5; break;
                case "free access": o.Products["chaox"].FreeEnabled = false; break;
                case "an approved person": o.Products["chaox"].ApprovedSubjects = ["someone"]; break;
                default: item.Product = "chaox"; item.Tier = item.Tier == "pro" ? "team" : "pro"; break;
            }
        })).Should().NotBe(CatalogHash.OfClaims(Catalog(null)));
    }
}
