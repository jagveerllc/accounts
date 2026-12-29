using System.Net;
using System.Text.Json;
using Accounts.Api.Startup;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.ClaimSync;
using Accounts.Application.Connectors;
using Accounts.Domain.Billing;
using Accounts.Domain.ClaimSync;
using Accounts.Domain.Common;
using Accounts.Tests.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accounts.Tests.Api;

public sealed class InstanceTests
{
    private static Dictionary<string, string?> Settings() => new()
    {
        ["App:ProductLinks:poems:AppUrl"] = "https://poetry.example.com",
        ["App:ProductLinks:arcade:AppUrl"] = "https://arcade.example.com",
        ["App:ProductLinks:gallery:AppUrl"] = "https://gallery.example.com",
        ["App:ProductLinks:research:AppUrl"] = "https://research.example.com",
        ["App:ReturnUrlOrigins:1"] = "https://gallery.example.com",
        ["Connectors:Enabled"] = "true",
    };

    internal static void Instances(CatalogOptions options)
    {
        // With instances a bundle names what it covers (an offer), so nothing sells All Apps.
        foreach (var key in options.Billing!.Items.Where(i => i.Value.Product == BillingCatalog.AllApps).Select(i => i.Key).ToList())
            options.Billing.Items.Remove(key);
        var publishing = options.Products["ayrport"];
        AccountsApiFactory.WithoutFreePublishing(options);
        foreach (var id in new[] { "poems", "arcade", "gallery" })
        {
            options.Products[id] = new CatalogProductOptions
            {
                ProductId = "ayrport", Name = id, Tiers = publishing.Tiers,
                Listed = id != "gallery", Admission = id == "gallery" ? "approval" : "open",
                OperatorSubjects = id == "gallery" ? ["sub-curator"] : []
            };
            options.Billing.Items[id + "_monthly"] = new CatalogBillingItemOptions
            {
                Product = id, Tier = "pro", Interval = "monthly", UnitAmountUsd = 20
            };
        }
        var source = options.Products["biostox"];
        options.Products["research"] = new CatalogProductOptions
        {
            ProductId = "biostox", Name = "Research", Tiers = source.Tiers,
            Meters = new() { ["research.ai_tokens"] = source.Meters["biostox.ai_tokens"] },
            OperatorSubjects = ["sub-editor"]
        };
        options.Billing.Items["creative_v1"] = new CatalogBillingItemOptions
        {
            Product = "creative-v1", Name = "Creative", Tier = "pro", WorkspaceKind = "personal", PerSeat = false,
            Interval = "monthly", UnitAmountUsd = 35, IncludedUsageUsd = 5,
            Profiles = new() { ["poems"] = "pro", ["gallery"] = "pro" }
        };
    }

    [Theory]
    [InlineData("poems-service")]
    [InlineData("poems-post-logout")]
    [InlineData("poems--west")]
    [InlineData("account-console")]
    public void Catalog_refuses_instance_ids_reserved_by_identity_and_the_installer(string id)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        Instances(options);
        options.Products[id] = options.Products["poems"];
        CatalogOptionsValidator.Errors(options).Should().Contain(
            error => error.Contains($"Catalog:Products:{id} needs an unreserved instance ID"));
    }

    private static ProductCatalog Catalog(Action<CatalogOptions>? mutate = null)
    {
        var options = new CatalogOptions();
        CatalogFile.LoadInto(options, AccountsApiFactory.CatalogPath);
        Instances(options);
        mutate?.Invoke(options);
        return new ProductCatalog(options);
    }

    private static HttpClient Service(AccountsApiFactory factory, string id) =>
        factory.ClientFor(TestTokens.Service(id + "-service"));

    private static async Task<bool> CanServe(HttpClient client, string id, string workspace) =>
        (await client.PostJsonAsync("/v1/entitlements/availability",
            new { product = id, workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0]
            .GetProperty("canServe").GetBoolean();

    [Fact]
    public void Price_coverage_is_explicit_and_existing_subscribers_keep_their_profiles_when_sales_close()
    {
        var catalog = Catalog(o => o.Products["poems"].CommerceState = "closed");
        var sale = catalog.Billing.FindItem("poems_monthly")!;
        sale.Retired.Should().BeTrue();
        catalog.Billing.FindItem("poems", "pro", BillingInterval.Monthly).Should().BeNull();
        var single = PlanCalculator.FromItems([new PlanItem(sale.Key, 1)], catalog)!;
        single.ProductTiers.Keys.Should().Equal("poems");
        var bundle = PlanCalculator.FromItems([new PlanItem("creative_v1", 1)], catalog)!;
        bundle.ProductTiers.Keys.Should().BeEquivalentTo("poems", "gallery");
        bundle.IncludedUsageMicros.Should().Be(5 * Money.MicrosPerUsd);
        catalog.Billing.FindItem("arcade_monthly")!.Retired.Should().BeFalse();
        var allApps = () => Catalog(o => o.Billing!.Items["all_apps_pro_monthly"] =
            new CatalogBillingItemOptions { Product = BillingCatalog.AllApps, Tier = "pro", Interval = "monthly", UnitAmountUsd = 45 });
        allApps.Should().Throw<InvalidOperationException>().WithMessage("*can't sell All Apps for instances*");
    }

    [Fact]
    public async Task Old_http_replicas_refuse_serving_and_checkout_after_the_catalog_worker_switches()
    {
        await using var factory = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(Instances));
        var owner = new TestUser(factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await factory.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<IAccountsDbContext>();
            db.SystemStates.Add(SystemState.Create(SystemState.CatalogFingerprint, "new-catalog",
                factory.Time.GetUtcNow().UtcDateTime));
            await db.SaveChangesAsync(default);
            return true;
        });
        using var service = Service(factory, "poems");
        await service.PostJsonAsync("/v1/entitlements/availability",
            new { product = "poems", workspaceIds = new[] { workspace } }, HttpStatusCode.ServiceUnavailable);
        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/checkout",
            new { product = "poems", interval = "monthly", tier = "pro" }, HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Public_configuration_and_connector_scopes_distinguish_instances_without_disclosing_private_ones()
    {
        await using var factory = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(Instances));
        var browser = factory.CreateClient();
        var config = await browser.GetJsonAsync("/api/config");
        config.GetProperty("settings").GetProperty("products").EnumerateArray()
            .Where(p => p.GetProperty("appUrl").ValueKind == JsonValueKind.String).Select(p => p.Str("key"))
            .Should().BeEquivalentTo("poems", "arcade", "research");
        config.GetRawText().Should().NotContain("gallery").And.NotContain("sub-curator");
        var registry = factory.Services.GetRequiredService<ConnectorRegistry>();
        registry.Product("https://poetry.example.com/mcp").Should().Be("poems");
        registry.Product("https://arcade.example.com/mcp").Should().Be("arcade");
        registry.Permissions.AreValid(registry.ProductId("poems"), ["ayrport.read"]).Should().BeTrue();
        registry.SupportedScopes.Count(s => s == "ayrport.read").Should().Be(1);
    }

    [Fact]
    public async Task The_same_workspace_has_separate_admission_and_roles_and_service_tokens_are_not_interchangeable()
    {
        await using var factory = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(Instances));
        var owner = new TestUser(factory, "Owner");
        var curator = new TestUser(factory, "Curator");
        var workspace = (await owner.CreateTeamAsync("Poets", "poets")).Str("id");
        using var publicClient = Service(factory, "poems");
        using var privateClient = Service(factory, "gallery");
        const string memberships = "/v1/entitlements/workspaces";
        const string endpoint = "/api/operator/instance-members";
        var personal = new { product = "poems", accountSub = owner.Sub };
        var restricted = personal with { product = "gallery" };
        (await publicClient.PostJsonAsync(memberships, personal, HttpStatusCode.OK))[0].Str("role").Should().Be("owner");
        await publicClient.PostJsonAsync(memberships, restricted, HttpStatusCode.Forbidden);
        (await privateClient.PostJsonAsync(memberships, restricted, HttpStatusCode.OK)).GetArrayLength().Should().Be(0);
        var status = $"/api/me/instance-access?workspaceId={workspace}";
        (await owner.Client.GetJsonAsync(status)).GetRawText().Should().NotContain("gallery");
        (await owner.MeAsync()).GetProperty("appAccess").GetBoolean().Should().BeTrue("the gallery approves people one by one");
        await curator.Client.GetJsonAsync(status, HttpStatusCode.NotFound);
        var join = new { requestId = Guid.NewGuid(), instanceId = "gallery", workspaceId = workspace };
        await owner.Client.PostJsonAsync("/api/me/instance-requests", join, HttpStatusCode.Accepted);
        await owner.Client.PostJsonAsync("/api/me/instance-requests", join, HttpStatusCode.Accepted);
        (await owner.Client.GetJsonAsync(status)).EnumerateArray().Single(x => x.Str("id") == "gallery")
            .Str("state").Should().Be("pending");
        const string queue = "/api/operator/instance-requests/gallery";
        const string recipients = "/v1/digests/recipients?product=gallery&period=weekly";
        await owner.Client.PutJsonAsync("/api/account/notifications",
            new { activity = true, digest = "weekly", usageAlerts = new { includedUsage = new[] { 80 }, spendLimit = new[] { 100 } } },
            HttpStatusCode.OK);
        (await privateClient.GetJsonAsync(recipients)).GetProperty("recipients").GetArrayLength().Should().Be(0);
        (await curator.SignedInAt(null).GetJsonAsync(queue, HttpStatusCode.Forbidden)).Code().Should().Be("sign-in-needed");
        (await curator.Client.GetJsonAsync(queue)).GetProperty("items").EnumerateArray().Single().Str("workspaceKind").Should().Be("team");
        await owner.Client.GetJsonAsync(queue, HttpStatusCode.Forbidden);
        (await owner.Client.GetJsonAsync("/api/me/apps")).GetRawText().Should().NotContain("gallery");
        (await owner.Client.GetJsonAsync("/api/billing/pricing")).GetRawText().Should().NotContain("gallery");
        var decision = new { requestId = Guid.NewGuid(), instanceId = "gallery", workspaceId = workspace,
            subject = owner.Sub, action = "allow", reason = "Joining as a reader", role = (string?)"viewer",
            pendingRequestId = (Guid?)join.requestId };
        (await curator.SignedInAt(null).PostJsonAsync(endpoint, decision, HttpStatusCode.Forbidden)).Code().Should().Be("sign-in-needed");
        await curator.Client.PostJsonAsync(endpoint, decision with { instanceId = "poems" }, HttpStatusCode.Forbidden);
        await curator.Client.PostJsonAsync(endpoint, decision, HttpStatusCode.OK);
        await curator.Client.PostJsonAsync(endpoint, decision, HttpStatusCode.OK);
        (await privateClient.GetJsonAsync(recipients)).GetProperty("recipients").EnumerateArray()
            .Select(x => x.GetString()).Should().Equal(owner.Sub);
        (await curator.Client.GetJsonAsync(queue)).GetProperty("items").GetArrayLength().Should().Be(0);
        await curator.Client.PostJsonAsync(endpoint, decision with { requestId = Guid.NewGuid() }, HttpStatusCode.Conflict);
        (await owner.Client.GetJsonAsync(status)).EnumerateArray().Single(x => x.Str("id") == "gallery")
            .Str("role").Should().Be("viewer");
        var apps = (await owner.Client.GetJsonAsync("/api/me/apps")).GetProperty("instances").EnumerateArray().ToArray();
        apps.Single(i => i.Str("id") == "gallery").Str("allowedReturnOrigin").Should().Be("https://gallery.example.com");
        apps.Single(i => i.Str("id") == "poems").GetProperty("allowedReturnOrigin").ValueKind.Should().Be(JsonValueKind.Null);
        (await privateClient.PostJsonAsync(memberships, restricted, HttpStatusCode.OK))[0].Str("role").Should().Be("viewer");
        await curator.Client.PostJsonAsync(endpoint,
            decision with { requestId = Guid.NewGuid(), action = "deny", role = null, pendingRequestId = null }, HttpStatusCode.OK);
        (await privateClient.PostJsonAsync(memberships, restricted, HttpStatusCode.OK)).GetArrayLength().Should().Be(0);
        (await publicClient.PostJsonAsync(memberships, personal, HttpStatusCode.OK))[0].Str("role").Should().Be("owner");
    }

    [Fact]
    public async Task Team_billing_omits_private_offer_details_until_an_ordinary_member_is_admitted()
    {
        await using var setup = BillingSetup.Create(Settings(), extension: options =>
        {
            Instances(options);
            options.Billing!.Items["gallery_team_monthly"] = new CatalogBillingItemOptions
            {
                Product = "gallery", Tier = "team", Interval = "monthly", UnitAmountUsd = 25
            };
        });
        var owner = new TestUser(setup.Factory, "Owner");
        var viewer = new TestUser(setup.Factory, "Viewer");
        var curator = new TestUser(setup.Factory, "Curator");
        var workspace = (await owner.CreateTeamAsync("Artists", "artists")).Str("id");
        await owner.AddMemberAsync(workspace, viewer, "viewer");
        async Task Admit(TestUser person) =>
            await curator.Client.PostJsonAsync("/api/operator/instance-members", new
            {
                requestId = Guid.NewGuid(), instanceId = "gallery", workspaceId = workspace,
                subject = person.Sub, action = "allow", reason = "Exhibitor"
            }, HttpStatusCode.OK);
        await Admit(owner);
        await setup.SubscribeAsync(owner, workspace, "gallery", "team");
        var url = $"/api/workspaces/{workspace}/billing";
        (await owner.Client.GetJsonAsync(url)).GetRawText().Should().Contain("gallery_team_monthly");
        (await viewer.Client.GetJsonAsync(url)).GetRawText().Should().NotContain("gallery");
        await Admit(viewer);
        (await viewer.Client.GetJsonAsync(url)).GetRawText().Should().Contain("gallery_team_monthly");
    }

    [Fact]
    public async Task Same_key_reservations_are_distinct_and_a_sibling_cannot_settle_them()
    {
        await using var factory = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(Instances));
        var owner = new TestUser(factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        using var a = factory.ClientFor(TestTokens.Service("biostox-service"));
        using var b = factory.ClientFor(TestTokens.Service("research-service"));
        const string reserve = "/v1/usage/reservations";
        var body = new { workspaceId = workspace, accountSub = owner.Sub, quantity = 500, meter = "ai_tokens",
            product = "biostox", idempotencyKey = "identical-key" };
        var one = (await a.PostJsonAsync(reserve, body, HttpStatusCode.Created)).Str("reservationId");
        var two = (await b.PostJsonAsync(reserve, body with { product = "research" }, HttpStatusCode.Created)).Str("reservationId");
        two.Should().NotBe(one);
        await b.PostJsonAsync($"{reserve}/{one}/commit", new { quantity = 100 }, HttpStatusCode.NotFound);
        await a.PostJsonAsync($"{reserve}/{two}/release", null, HttpStatusCode.NotFound);
        await a.PostJsonAsync($"{reserve}/{one}/commit", new { quantity = 100 }, HttpStatusCode.OK);
        await b.PostJsonAsync($"{reserve}/{two}/release", null, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Per_client_claims_and_pulled_memberships_match_and_role_changes_cannot_cross_instances()
    {
        await using var factory = new AccountsApiFactory(Settings(), AccountsApiFactory.Catalog(Instances));
        var person = new TestUser(factory, "Person");
        var editor = new TestUser(factory, "Editor");
        var personal = (await person.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var workspace = (await person.CreateTeamAsync("Lab", "lab-team")).Str("id");
        var account = await person.AccountIdAsync();
        var decision = new { requestId = Guid.NewGuid(), instanceId = "research", workspaceId = personal,
            subject = person.Sub, action = "allow", reason = "Personal workspace", role = (string?)"viewer" };
        await editor.Client.PostJsonAsync("/api/operator/instance-members", decision, HttpStatusCode.BadRequest);
        await editor.Client.PostJsonAsync("/api/operator/instance-members",
            decision with { requestId = Guid.NewGuid(), role = null }, HttpStatusCode.OK);
        await editor.Client.PostJsonAsync("/api/operator/instance-members", new
        {
            requestId = Guid.NewGuid(), instanceId = "research", workspaceId = workspace, subject = person.Sub,
            action = "allow", reason = "Read only", role = "viewer"
        }, HttpStatusCode.OK);
        using var usage = factory.ClientFor(TestTokens.Service("research-service"));
        await usage.PostJsonAsync("/v1/usage/reservations", new
        {
            product = "research", accountSub = person.Sub, workspaceId = workspace, meter = "ai_tokens",
            quantity = 10, idempotencyKey = "local-viewer"
        }, HttpStatusCode.Forbidden);
        var entries = await factory.WithScopeAsync(s => s.GetRequiredService<WorkspacesClaimBuilder>().BuildAsync(account, default));
        var json = WorkspacesClaimBuilder.SerializeFor("research", entries);
        json.Should().NotContain("biostox").And.NotContain("gallery");
        JsonDocument.Parse(json).RootElement[0].Str("role").Should().Be("owner");
        JsonDocument.Parse(json).RootElement[1].Str("role").Should().Be("viewer");
        JsonDocument.Parse(WorkspacesClaimBuilder.SerializeFor("biostox", entries)).RootElement[1].Str("role").Should().Be("owner");
        WorkspacesClaimBuilder.SerializeFor("gallery", entries).Should().Be("[]");
        using var client = factory.ClientFor(TestTokens.Service("research-service"));
        var url = $"/v1/accounts/{person.Sub}/workspaces?product=";
        (await client.GetJsonAsync(url + "research")).GetProperty("workspaces")[1].Str("role").Should().Be("viewer");
        await client.GetJsonAsync(url + "biostox", HttpStatusCode.Forbidden);
        await editor.Client.PostJsonAsync("/api/operator/instance-members", new
        {
            requestId = Guid.NewGuid(), instanceId = "research", workspaceId = workspace, subject = person.Sub,
            action = "deny", reason = "Leaving research"
        }, HttpStatusCode.OK);
        await client.GetJsonAsync($"/v1/workspaces/{workspace}?product=research", HttpStatusCode.NotFound);
        var batch = await client.PostJsonAsync("/v1/workspaces/state", new
        {
            product = "research", workspaceIds = new[] { workspace }
        }, HttpStatusCode.OK);
        batch.GetProperty("workspaces").GetArrayLength().Should().Be(0);
        batch.GetProperty("missing")[0].GetString().Should().Be(workspace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_sales_keeps_paid_access_and_only_removes_affected_items_from_the_next_renewal(bool other)
    {
        await using var setup = BillingSetup.Create(Settings(), extension: Instances);
        var owner = new TestUser(setup.Factory, "Owner");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, id, "poems", "pro");
        if (other)
            await owner.Client.ConfirmPlanAsync($"/api/workspaces/{id}/billing/changes",
                new { products = new[] { "poems", "arcade" }, interval = "monthly" }, HttpStatusCode.OK);
        var closed = Catalog(o => o.Products["poems"].CommerceState = "closed");
        await setup.Factory.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<IAccountsDbContext>();
            var handler = ActivatorUtilities.CreateInstance<CloseSalesHandler>(services, closed);
            (await handler.Handle(new(), default)).Should().Be(1);
            (await handler.Handle(new(), default)).Should().Be(0);
            var row = await db.WorkspaceBillings.AsNoTracking().SingleAsync(b => b.WorkspaceId == id);
            row.CancelAtPeriodEnd.Should().Be(!other);
            if (other) row.PendingItems!.Select(p => p.Item).Should().Equal("arcade_monthly");
            return true;
        });
        using var service = Service(setup.Factory, "poems");
        (await CanServe(service, "poems", id)).Should().BeTrue();
        if (other)
        {
            setup.Factory.Time.Advance(new DateTimeOffset(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow() -
                TimeSpan.FromMinutes(1));
            (await setup.RunAsync(new ApplyPendingChangesCommand())).Should().Be(1);
            subscription.Items.Where(i => !i.Price.Metered).Select(i => i.Price.LookupKey).Should().Equal("arcade_monthly");
            (await CanServe(service, "poems", id)).Should().BeTrue();
        }
        setup.Factory.Time.Advance(new DateTimeOffset(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow());
        (await CanServe(service, "poems", id)).Should().BeFalse();
    }

    [Fact]
    public async Task Resuming_looks_at_what_renews_not_at_an_item_the_scheduled_change_drops()
    {
        await using var setup = BillingSetup.Create(Settings(), extension: Instances);
        var owner = new TestUser(setup.Factory, "Owner");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, id, "poems", "pro");
        var url = $"/api/workspaces/{id}/billing/changes";
        await owner.Client.ConfirmPlanAsync(url, new { products = new[] { "poems", "arcade" }, interval = "monthly" }, HttpStatusCode.OK);
        await owner.Client.ConfirmPlanAsync(url, new { products = new[] { "arcade" }, interval = "monthly" }, HttpStatusCode.OK);
        var account = (await owner.MeAsync()).Str("id");

        Task Set(string closed, bool cancel) => setup.Factory.WithScopeAsync(services =>
            ActivatorUtilities.CreateInstance<PlanChangeCommandHandlers>(services, Catalog(o => o.Products[closed].CommerceState = "closed"))
                .Handle(new SetCancelAtPeriodEndCommand(account, id, cancel), default));
        await Set("poems", cancel: true);
        await Set("poems", cancel: false);
        await Set("arcade", cancel: true);
        (await FluentActions.Awaiting(() => Set("arcade", cancel: false)).Should().ThrowAsync<DomainException>())
            .Which.Code.Should().Be("sales-closed");
    }

    [Fact]
    public async Task Billing_cannot_stop_while_usage_reporting_or_meter_reconciliation_is_pending()
    {
        await using var setup = BillingSetup.Create();
        var id = await new TestUser(setup.Factory, "Meter").PersonalIdAsync();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var now = setup.Factory.Time.GetUtcNow().UtcDateTime;
            var db = services.GetRequiredService<IAccountsDbContext>();
            var period = OnDemandPeriod.Create(id, now.AddDays(-31), now.AddDays(-1));
            period.Add(5 * OnDemandPeriod.MicrosPerCent);
            var report = period.QueueReport(now)!;
            db.OnDemandPeriods.Add(period);
            db.MeterEventReports.Add(report);
            await db.SaveChangesAsync(default);
            var guard = ActivatorUtilities.CreateInstance<InstanceBindings>(services,
                Microsoft.Extensions.Options.Options.Create(new BillingOptions()));
            Task Disable() => guard.StartAsync(default);
            await FluentActions.Invoking(Disable).Should().ThrowAsync<InvalidOperationException>().WithMessage("*metered usage*");
            report.MarkReported(now);
            await db.SaveChangesAsync(default);
            await FluentActions.Invoking(Disable).Should().ThrowAsync<InvalidOperationException>().WithMessage("*metered usage*");
            period.Reconcile(5, now);
            await db.SaveChangesAsync(default);
            await Disable();
            return true;
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Billing_cannot_stop_before_both_unwanted_subscription_remedies_finish(bool bound, bool refundFirst)
    {
        await using var setup = bound ? BillingSetup.Create(Settings(), extension: Instances) : BillingSetup.Create();
        await setup.Factory.WithScopeAsync(async services =>
        {
            var now = setup.Factory.Time.GetUtcNow().UtcDateTime;
            var db = services.GetRequiredService<IAccountsDbContext>();
            var row = DuplicateSubscription.Detect("sub_unwanted", "ws_removed", now, UnwantedSubscriptionReason.DeletedWorkspace);
            db.DuplicateSubscriptions.Add(row);
            await db.SaveChangesAsync(default);
            var guard = ActivatorUtilities.CreateInstance<InstanceBindings>(services,
                Microsoft.Extensions.Options.Options.Create(new BillingOptions()));
            Task Disable() => guard.StartAsync(default);
            await FluentActions.Invoking(Disable).Should().ThrowAsync<InvalidOperationException>().WithMessage("*unwanted subscriptions*");
            if (refundFirst) row.MarkRefunded(true, now);
            else row.MarkCanceled(now);
            await db.SaveChangesAsync(default);
            await FluentActions.Invoking(Disable).Should().ThrowAsync<InvalidOperationException>().WithMessage("*unwanted subscriptions*");
            if (refundFirst) row.MarkCanceled(now);
            else row.MarkRefunded(true, now);
            await db.SaveChangesAsync(default);
            await Disable();
            return true;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_waits_for_provider_confirmation_even_after_a_checkout_deadline(bool paid)
    {
        await using var setup = BillingSetup.Create(Settings(), extension: Instances);
        var owner = new TestUser(setup.Factory, "Owner");
        var id = await owner.PersonalIdAsync();
        var checkout = await owner.Client.PostJsonAsync($"/api/workspaces/{id}/billing/checkout",
            new { product = "poems", tier = "pro", interval = "monthly" }, HttpStatusCode.OK);
        var session = FakeStripe.SessionIdFrom(checkout.Str("url"));
        if (paid) setup.Stripe.CompleteSubscriptionCheckout(session);
        setup.Factory.Time.Advance(TimeSpan.FromHours(2));
        await setup.Factory.WithScopeAsync(async services =>
        {
            var guard = ActivatorUtilities.CreateInstance<InstanceBindings>(services,
                Catalog(o => o.Products["poems"].CommerceState = "retired"));
            Task Restart() => guard.StartAsync(default);
            await FluentActions.Invoking(Restart).Should().ThrowAsync<InvalidOperationException>().WithMessage("*checkouts*");
            if (!paid) await setup.Stripe.ExpireCheckoutSessionAsync(session, default);
            (await setup.RunAsync(new ReconcileAbandonedCheckoutsCommand())).Should().Be(paid ? 0 : 1);
            if (paid)
                await FluentActions.Invoking(Restart).Should().ThrowAsync<InvalidOperationException>().WithMessage("*checkouts*");
            else await Restart();
            return true;
        });
    }

    [Fact]
    public async Task Restart_rejects_retargeted_prices_and_retiring_a_live_subscription_but_allows_closure()
    {
        await using var setup = BillingSetup.Create(Settings(), extension: Instances);
        var owner = new TestUser(setup.Factory, "Owner");
        var id = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        await setup.SubscribeAsync(owner, id, "poems", "pro");
        await setup.Factory.WithScopeAsync(async services =>
        {
            Task Restart(Action<CatalogOptions> update) =>
                ActivatorUtilities.CreateInstance<InstanceBindings>(services, Catalog(update)).StartAsync(default);
            await Restart(o => o.Products["poems"].CommerceState = "closed");
            await FluentActions.Invoking(() => Restart(o => o.Products["poems"].CommerceState = "retired"))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*subscriptions*");
            await FluentActions.Invoking(() => Restart(o => o.Billing!.Items["creative_v1"].Profiles["arcade"] = "pro"))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*new ID*");
            return true;
        });
    }

    [Fact]
    public async Task Subscription_deadlines_and_loss_events_belong_only_to_the_affected_release()
    {
        await using var setup = BillingSetup.Create(Settings(), extension: Instances);
        var owner = new TestUser(setup.Factory, "Owner");
        var workspace = (await owner.MeAsync()).GetProperty("workspaces")[0].Str("id");
        var subscription = await setup.SubscribeAsync(owner, workspace, "poems", "pro");
        using var poems = Service(setup.Factory, "poems");
        using var arcade = Service(setup.Factory, "arcade");
        (await CanServe(poems, "poems", workspace)).Should().BeTrue();
        (await CanServe(arcade, "arcade", workspace)).Should().BeFalse();
        var sibling = (await arcade.PostJsonAsync("/v1/entitlements/availability",
            new { product = "arcade", workspaceIds = new[] { workspace } }, HttpStatusCode.OK))[0];
        sibling.GetProperty("paidThrough").ValueKind.Should().Be(JsonValueKind.Null);
        var deadlines = await setup.Factory.WithScopeAsync(s =>
            s.GetRequiredService<IAccountsDbContext>().ServingDeadlines.ToListAsync());
        deadlines.Should().ContainSingle().Which.InstanceId.Should().Be("poems");
        await owner.Client.PostJsonAsync($"/api/workspaces/{workspace}/billing/cancel", null, HttpStatusCode.OK);
        setup.Factory.Time.Advance(new DateTimeOffset(subscription.PeriodEnd) - setup.Factory.Time.GetUtcNow());
        const string url = "/v1/entitlements/events?after=0";
        (await arcade.GetJsonAsync(url)).GetProperty("events").GetArrayLength().Should().Be(0);
        for (var i = 0; i < 2; i++)
        {
            var events = (await poems.GetJsonAsync(url)).GetProperty("events");
            events.GetArrayLength().Should().Be(1);
            events[0].Str("product").Should().Be("poems");
        }
    }
}
