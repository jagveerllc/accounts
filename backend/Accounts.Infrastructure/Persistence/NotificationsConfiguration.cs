using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using Jagveer.Platform.Contracts.Accounts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Accounts.Infrastructure.Persistence;

internal sealed class NotificationPreferencesConfiguration : IEntityTypeConfiguration<NotificationPreferences>
{
    public void Configure(EntityTypeBuilder<NotificationPreferences> preferences)
    {
        var thresholds = new ValueConverter<IReadOnlyList<int>, string>(
            list => ThresholdList.Write(list), text => ThresholdList.Read(text));
        var thresholdsComparer = new ValueComparer<IReadOnlyList<int>>(
            (a, b) => a!.SequenceEqual(b!), list => list.Aggregate(17, (hash, t) => hash * 31 + t), list => list.ToList());

        preferences.ToTable("NotificationPreferences");
        preferences.HasKey(p => p.AccountId);
        preferences.Property(p => p.AccountId).HasMaxLength(Ids.MaxLength);
        preferences.Property(p => p.Digest).HasConversion<string>().HasMaxLength(16);
        preferences.HasIndex(p => p.Digest);
        preferences.Property(p => p.UnsubscribeToken).HasMaxLength(NotificationPreferences.UnsubscribeTokenMaxLength);
        preferences.HasIndex(p => p.UnsubscribeToken).IsUnique();
        preferences.Property(p => p.IncludedUsageAlerts).HasConversion(thresholds, thresholdsComparer).HasMaxLength(32).IsRequired();
        preferences.Property(p => p.SpendLimitAlerts).HasConversion(thresholds, thresholdsComparer).HasMaxLength(32).IsRequired();
        preferences.HasOne<Account>().WithOne().HasForeignKey<NotificationPreferences>(p => p.AccountId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AccountSettingConfiguration : IEntityTypeConfiguration<AccountSetting>
{
    public void Configure(EntityTypeBuilder<AccountSetting> setting)
    {
        setting.ToTable("AccountSettings");
        setting.HasKey(s => new { s.AccountId, s.Product, s.Key });
        setting.Property(s => s.AccountId).HasMaxLength(Ids.MaxLength);
        setting.Property(s => s.Product).HasMaxLength(NotificationEmail.ProductMaxLength);
        setting.Property(s => s.Key).HasMaxLength(PersonSettings.MaxKeyLength);
        setting.Property(s => s.Value).HasMaxLength(PersonSettings.MaxValueLength);
        setting.HasOne<Account>().WithMany().HasForeignKey(s => s.AccountId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NotificationEmailConfiguration : IEntityTypeConfiguration<NotificationEmail>
{
    public void Configure(EntityTypeBuilder<NotificationEmail> email)
    {
        email.ToTable("NotificationEmails");
        email.HasKey(e => e.Id);
        email.Property(e => e.Id).ValueGeneratedOnAdd();
        email.Property(e => e.Kind).HasConversion<string>().HasMaxLength(32);
        email.Property(e => e.AccountId).HasMaxLength(Ids.MaxLength).IsRequired();
        email.Property(e => e.Address).HasMaxLength(NotificationEmail.AddressMaxLength);
        email.Property(e => e.WorkspaceId).HasMaxLength(Ids.MaxLength);
        email.Property(e => e.ActorAccountId).HasMaxLength(Ids.MaxLength);
        email.Property(e => e.SubjectAccountId).HasMaxLength(Ids.MaxLength);
        email.Property(e => e.FromRole).HasMaxLength(NotificationEmail.RoleMaxLength);
        email.Property(e => e.ToRole).HasMaxLength(NotificationEmail.RoleMaxLength);
        email.Property(e => e.LastError).HasMaxLength(NotificationEmail.ErrorMaxLength);
        email.Property(e => e.Product).HasMaxLength(NotificationEmail.ProductMaxLength);
        email.Property(e => e.IdempotencyKey).HasMaxLength(NotificationEmail.IdempotencyKeyMaxLength);
        email.HasIndex(e => new { e.Product, e.IdempotencyKey }).IsUnique();
        email.Ignore(e => e.IsDue);
        email.HasIndex(e => e.NextAttemptAt).HasFilter("\"SentAt\" IS NULL AND \"DroppedAt\" IS NULL");
        email.HasIndex(e => e.CreatedAt);
    }
}

internal sealed class UsageAlertConfiguration : IEntityTypeConfiguration<UsageAlert>
{
    public void Configure(EntityTypeBuilder<UsageAlert> alert)
    {
        alert.ToTable("UsageAlerts");
        alert.HasKey(a => a.Id);
        alert.Property(a => a.Id).ValueGeneratedOnAdd();
        alert.Property(a => a.WorkspaceId).HasMaxLength(Ids.MaxLength);
        alert.Property(a => a.Kind).HasConversion<string>().HasMaxLength(32);
        alert.Property(a => a.LastError).HasMaxLength(500);
        alert.Ignore(a => a.IsDue);
        alert.HasIndex(a => new { a.WorkspaceId, a.PeriodStart, a.Kind, a.Threshold }).IsUnique();
        alert.HasIndex(a => a.NextAttemptAt).HasFilter("\"SentAt\" IS NULL AND \"DroppedAt\" IS NULL");
        alert.HasOne<Workspace>().WithMany().HasForeignKey(a => a.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Notification thresholds as stored: <c>"80,100"</c>, empty for none.</summary>
internal static class ThresholdList
{
    public static string Write(IReadOnlyList<int> thresholds) =>
        string.Join(',', thresholds.Select(t => t.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    public static IReadOnlyList<int> Read(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => int.Parse(t, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
}
