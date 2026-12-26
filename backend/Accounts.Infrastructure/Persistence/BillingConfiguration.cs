using System.Text.Json;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Accounts.Infrastructure.Persistence;

internal sealed class WorkspaceBillingConfiguration : IEntityTypeConfiguration<WorkspaceBilling>
{
    public void Configure(EntityTypeBuilder<WorkspaceBilling> billing)
    {
        var planItems = new ValueConverter<IReadOnlyList<PlanItem>, string>(
            items => PlanItemsJson.Write(items),
            json => PlanItemsJson.Read(json));
        var planItemsComparer = new ValueComparer<IReadOnlyList<PlanItem>>(
            (a, b) => PlanItemsJson.Write(a!) == PlanItemsJson.Write(b!),
            items => PlanItemsJson.Write(items).GetHashCode(),
            items => PlanItemsJson.Read(PlanItemsJson.Write(items)));
        var optionalPlanItems = new ValueConverter<IReadOnlyList<PlanItem>?, string?>(
            items => items == null ? null : PlanItemsJson.Write(items),
            json => json == null ? null : PlanItemsJson.Read(json));
        var optionalPlanItemsComparer = new ValueComparer<IReadOnlyList<PlanItem>?>(
            (a, b) => (a == null ? null : PlanItemsJson.Write(a)) == (b == null ? null : PlanItemsJson.Write(b)),
            items => items == null ? 0 : PlanItemsJson.Write(items).GetHashCode(),
            items => items == null ? null : PlanItemsJson.Read(PlanItemsJson.Write(items)));

        billing.ToTable("WorkspaceBillings");
        billing.HasKey(b => b.WorkspaceId);
        billing.Property(b => b.WorkspaceId).HasMaxLength(Ids.MaxLength);
        billing.Property(b => b.StripeCustomerId).HasMaxLength(255);
        billing.HasIndex(b => b.StripeCustomerId).IsUnique().HasFilter("\"StripeCustomerId\" IS NOT NULL");
        billing.Property(b => b.StripeSubscriptionId).HasMaxLength(255);
        // A subscription belongs to one workspace.
        billing.HasIndex(b => b.StripeSubscriptionId).IsUnique().HasFilter("\"StripeSubscriptionId\" IS NOT NULL");
        billing.Property(b => b.CheckoutSessionId).HasMaxLength(255);
        billing.Property(b => b.CheckoutSessionUrl).HasMaxLength(2000);
        billing.Property(b => b.CheckoutKey).HasMaxLength(255);
        billing.HasIndex(b => b.PendingEffectiveAt);
        billing.Property(b => b.Status).HasConversion<string>().HasMaxLength(24);
        billing.Property(b => b.Interval).HasConversion<string>().HasMaxLength(16);
        billing.Property(b => b.Items).HasConversion(planItems, planItemsComparer).HasMaxLength(4000).IsRequired();
        billing.Property(b => b.PendingItems).HasConversion(optionalPlanItems, optionalPlanItemsComparer).HasMaxLength(4000);
        billing.Property(b => b.RetainedItems).HasConversion(optionalPlanItems, optionalPlanItemsComparer).HasMaxLength(4000);
        billing.Property(b => b.OnDemandItemId).HasMaxLength(255);
        billing.Property(b => b.PendingRequestedBy).HasMaxLength(Ids.MaxLength);
        billing.Property(b => b.Version).IsConcurrencyToken();
        billing.Ignore(b => b.HasLiveSubscription);
        billing.Ignore(b => b.RenewingItems);
        billing.HasIndex(b => b.NextEntitlementChangeAt);
        billing.HasIndex(b => b.CurrentPeriodEnd);
        billing.HasOne<Workspace>().WithOne().HasForeignKey<WorkspaceBilling>(b => b.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class BillingCustomerUpdateConfiguration : IEntityTypeConfiguration<BillingCustomerUpdate>
{
    public void Configure(EntityTypeBuilder<BillingCustomerUpdate> update)
    {
        update.ToTable("BillingCustomerUpdates");
        update.HasKey(u => u.Id);
        update.Property(u => u.Id).ValueGeneratedOnAdd();
        update.Property(u => u.WorkspaceId).HasMaxLength(Ids.MaxLength);
        update.Property(u => u.AccountId).HasMaxLength(Ids.MaxLength);
        update.Property(u => u.Field).HasConversion<string>().HasMaxLength(16);
        update.Property(u => u.From).HasMaxLength(BillingCustomerUpdate.ValueMaxLength);
        update.Property(u => u.LastError).HasMaxLength(500);
        update.HasIndex(u => u.NextAttemptAt);
        update.HasIndex(u => u.WorkspaceId);
    }
}

internal sealed class OnDemandPeriodConfiguration : IEntityTypeConfiguration<OnDemandPeriod>
{
    public void Configure(EntityTypeBuilder<OnDemandPeriod> period)
    {
        period.ToTable("OnDemandPeriods");
        period.HasKey(p => new { p.WorkspaceId, p.PeriodStart });
        period.Property(p => p.WorkspaceId).HasMaxLength(Ids.MaxLength);
        period.Property(p => p.Version).IsConcurrencyToken();
        period.Ignore(p => p.BilledCents);
        period.HasIndex(p => p.ReconciledAt);
    }
}

internal sealed class MeterEventReportConfiguration : IEntityTypeConfiguration<MeterEventReport>
{
    public void Configure(EntityTypeBuilder<MeterEventReport> report)
    {
        report.ToTable("MeterEventReports");
        report.HasKey(r => r.Identifier);
        report.Property(r => r.Identifier).HasMaxLength(100);
        report.Property(r => r.WorkspaceId).HasMaxLength(Ids.MaxLength);
        report.Property(r => r.LastError).HasMaxLength(500);
        report.Ignore(r => r.IsPending);
        report.HasIndex(r => new { r.ReportedAt, r.NextAttemptAt });
        report.HasIndex(r => new { r.WorkspaceId, r.PeriodStart });
    }
}

internal sealed class ProcessedStripeEventConfiguration : IEntityTypeConfiguration<ProcessedStripeEvent>
{
    public void Configure(EntityTypeBuilder<ProcessedStripeEvent> processed)
    {
        processed.ToTable("ProcessedStripeEvents");
        processed.HasKey(p => p.EventId);
        processed.Property(p => p.EventId).HasMaxLength(255);
        processed.Property(p => p.Type).HasMaxLength(100);
        processed.Property(p => p.Outcome).HasMaxLength(40);
        processed.Property(p => p.ReviewChargeId).HasMaxLength(255);
        processed.HasIndex(p => p.ProcessedAt);
    }
}

internal sealed class DuplicateSubscriptionConfiguration : IEntityTypeConfiguration<DuplicateSubscription>
{
    public void Configure(EntityTypeBuilder<DuplicateSubscription> duplicate)
    {
        duplicate.ToTable("DuplicateSubscriptions");
        duplicate.HasKey(d => d.SubscriptionId);
        duplicate.Property(d => d.SubscriptionId).HasMaxLength(255);
        duplicate.Property(d => d.WorkspaceId).HasMaxLength(Ids.MaxLength);
        duplicate.Property(d => d.LastError).HasMaxLength(500);
        duplicate.Property(d => d.Reason).HasConversion<string>().HasMaxLength(32);
        duplicate.Ignore(d => d.IsResolved);
        duplicate.HasIndex(d => d.WorkspaceId);
        duplicate.HasIndex(d => d.NextAttemptAt);
    }
}

/// <summary>Plan items as compact JSON (<c>[{"item":"chaox_team_monthly","quantity":5}]</c>).</summary>
public static class PlanItemsJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Write(IReadOnlyList<PlanItem> items) => JsonSerializer.Serialize(items, Options);

    public static IReadOnlyList<PlanItem> Read(string json) =>
        JsonSerializer.Deserialize<List<PlanItem>>(json, Options) ?? [];
}
