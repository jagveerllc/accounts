using Accounts.Application.Commerce;
using Accounts.Infrastructure.Stripe;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Accounts.Tests.Billing;

public class MarketplaceGatewayTests
{
    [Theory]
    [InlineData(false, "payment", "payment_intent_data")]
    [InlineData(true, "subscription", "subscription_data")]
    public async Task Checkout_scopes_retries_and_routes_metadata_to_the_correct_object(
        bool recurring, string mode, string target)
    {
        using var provider = new MarketplaceStub { Recurring = recurring };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var gateway = services.GetRequiredService<MarketplaceStripe>();
            var policy = services.GetRequiredService<IOptions<MarketplaceOptions>>().Value;
            var terms = new OrderTerms(policy.Offers["story"], new FeeSnapshot(1000, 0), 1,
                "acct_creator", "US", "studio", false, "https://example.test/marketplace", false);

            await gateway.Checkout(provider.Order, terms, null, CancellationToken.None);
            await gateway.Checkout(provider.Order, terms, null, CancellationToken.None);

            var first = provider.Calls.First();
            first.Key.Should().Be("studio:checkout:" + provider.Order.ToString("N"));
            provider.Calls.Last().Should().Be(first);
            first.Field("mode").Should().Be(mode);
            first.Field("metadata[installation]").Should().Be("studio");
            first.Field(target + "[metadata][marketplace_order]").Should().Be(provider.Order.ToString("N"));
            first.Field("line_items[0][price_data][recurring][interval]").Should().Be(recurring ? "month" : "");
            first.Field("line_items[0][price_data][unit_amount]").Should().Be("2000");
            first.Body.Should().NotContain("workspace_id");
            first.Account.Should().BeNull();
            first.Body.Should().NotContain("tax_code").And.NotContain("email").And.NotContain("payment_method_types");
        });
    }

    [Fact]
    public async Task Refund_and_dispute_pages_keep_signed_fees_and_deduplicate_only_by_balance_id()
    {
        var refund = new { id = "txn_refund", currency = "cad", amount = -140, fee = -3, net = -137, exchange_rate = 1.4m };
        var returned = new { id = "txn_return", currency = "usd", amount = 2000, fee = 0 };
        using var provider = new MarketplaceStub
        {
            AdjustmentPage = uri => (uri.AbsolutePath, uri.Query.Contains("starting_after=", StringComparison.Ordinal)) switch
            {
                ("/v1/refunds", false) => new
                {
                    data = new[] { new { id = "re_1", charge = "ch_story", balance_transaction = refund } },
                    has_more = true
                },
                ("/v1/refunds", true) => new
                {
                    data = new[] { new { id = "re_2", charge = "ch_story", status = "failed",
                        balance_transaction = refund, failure_balance_transaction = new
                            { id = "txn_failure", currency = "cad", amount = 140, fee = 3 } } },
                    has_more = false
                },
                ("/v1/disputes", false) => new
                {
                    data = new[] { new { id = "dp_1", charge = "ch_story", status = "won",
                        balance_transactions = new object[]
                            { new { id = "txn_debit", currency = "usd", amount = -2000, fee = 100 }, "txn_return" } } },
                    has_more = true
                },
                _ => new
                {
                    data = new[] { new { id = "dp_2", charge = "ch_story", balance_transactions = new[] { returned } } },
                    has_more = false
                }
            }
        };
        await using var setup = provider.Start();
        var result = await setup.Factory.WithScopeAsync(sp =>
            sp.GetRequiredService<MarketplaceStripe>().Adjustments("ch_story", CancellationToken.None));
        result.Should().BeEquivalentTo(new[]
        {
            new BalanceAdjustment("txn_refund", "cad", -140, -3, 1.4m),
            new BalanceAdjustment("txn_failure", "cad", 140, 3, null),
            new BalanceAdjustment("txn_debit", "usd", -2000, 100, null),
            new BalanceAdjustment("txn_return", "usd", 2000, 0, null)
        });
        provider.Calls.Count(c => c.Path == "/v1/refunds").Should().Be(2);
        provider.Calls.Count(c => c.Path == "/v1/disputes").Should().Be(2);
    }

    [Theory]
    [InlineData("different_charge", false)]
    [InlineData("ch_story", true)]
    public async Task Adjustments_refuse_cross_charge_data_and_repeated_cursors(string charge, bool repeat)
    {
        using var provider = new MarketplaceStub
        {
            AdjustmentPage = _ => new { data = new[] { new { id = "re_stuck", charge } }, has_more = repeat }
        };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async sp =>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                sp.GetRequiredService<MarketplaceStripe>().Adjustments("ch_story", CancellationToken.None));
        });
        provider.Calls.Should().HaveCount(repeat ? 2 : 1);
    }

    [Fact]
    public async Task Charge_reads_one_dispute_snapshot_for_both_access_and_postings()
    {
        using var provider = new MarketplaceStub { DisputeStatus = "under_review" };
        await using var setup = provider.Start();
        var state = await setup.Factory.WithScopeAsync(sp =>
            sp.GetRequiredService<MarketplaceStripe>().Charge("ch_story", 0, null, null, CancellationToken.None));
        state.Pending.Should().BeTrue();
        state.Disputed.Should().Be(2000);
        state.Adjustments!.Single().Id.Should().Be("txn_debit");
        provider.Calls.Count(c => c.Path == "/v1/disputes").Should().Be(1);
    }

    [Theory]
    [InlineData("usd", 2300, 2000)]
    [InlineData("eur", 750, 1000)]
    [InlineData("eur", 1600, 2000)]
    [InlineData("gbp", 1000, -1)]
    public async Task Disputes_use_the_charge_exchange_rate_and_never_exceed_capture(string currency, long amount, long expected)
    {
        using var provider = new MarketplaceStub
        {
            SettlementCurrency = "eur", Settled = 1500, DisputeStatus = "lost",
            DisputeCurrency = currency, DisputeAmount = amount
        };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async sp =>
        {
            var gateway = sp.GetRequiredService<MarketplaceStripe>();
            var result = gateway.Charge("ch_story", 0, null, null, CancellationToken.None);
            if (expected < 0)
                await Assert.ThrowsAsync<InvalidDataException>(() => result);
            else
                (await result).Disputed.Should().Be(expected);
        });
    }

    [Fact]
    public async Task Charge_rejects_the_same_dispute_on_distinct_pages()
    {
        using var provider = new MarketplaceStub
        {
            AdjustmentPage = uri => uri.AbsolutePath == "/v1/refunds"
                ? (object)new { data = Array.Empty<object>(), has_more = false }
                : new
                {
                    data = new[] { new { id = "dp_repeated", charge = "ch_story", status = "lost", amount = 100, currency = "usd",
                        balance_transactions = Array.Empty<object>() } },
                    has_more = !uri.Query.Contains("starting_after=", StringComparison.Ordinal)
                }
        };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async sp =>
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                sp.GetRequiredService<MarketplaceStripe>().Charge("ch_story", 0, null, null, CancellationToken.None));
        });
        provider.Calls.Count(c => c.Path == "/v1/disputes").Should().Be(2);
    }

    [Fact]
    public async Task A_refund_completing_after_the_charge_read_blocks_release_until_refresh()
    {
        using var provider = new MarketplaceStub
        {
            AdjustmentPage = uri => new
            {
                has_more = false,
                data = uri.AbsolutePath == "/v1/refunds" ? new object[]
                {
                    new { id = "re_new", charge = "ch_story", amount = 2000, currency = "usd", status = "succeeded",
                        balance_transaction = new { id = "txn_new", currency = "usd", amount = -2000, fee = 0 } }
                } : Array.Empty<object>()
            }
        };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var gateway = services.GetRequiredService<MarketplaceStripe>();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                gateway.Charge("ch_story", 0, null, null, CancellationToken.None));
            provider.Refunded = 2000;
            var current = await gateway.Charge("ch_story", 0, null, null, CancellationToken.None);
            current.Refund.Should().Be(2000);
        });
    }

    [Fact]
    public async Task Mismatched_live_provider_response_cannot_be_used_for_a_sandbox_order()
    {
        using var provider = new MarketplaceStub { Live = true };
        await using var setup = provider.Start();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var gateway = services.GetRequiredService<MarketplaceStripe>();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                gateway.Charge("ch_story", 0, null, null, CancellationToken.None));
            provider.Calls.Should().NotContain(call => call.Path == "/v1/transfers");
        });
    }
}
