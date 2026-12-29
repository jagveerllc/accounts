using Accounts.Domain.Common;

namespace Accounts.Application.Catalog;

/// <summary>
/// The catalog of an installation that sells nothing (<c>Billing:Provider=none</c>). Nobody can choose a higher tier there,
/// so Free, which every workspace is on, gives what Enterprise gives, with no end to the included usage. The owner sets
/// limits in the catalog's Enterprise tier, or turns Free's own on with <c>Billing:FreeLimits</c>.
/// </summary>
public static class WithoutBilling
{
    /// <summary>Included usage of this much counts as unlimited: more than one charge can be.</summary>
    public const decimal UnlimitedUsd = Money.MaxChargeMicros / (decimal)Money.MicrosPerUsd;

    public static void LiftLimits(CatalogOptions catalog)
    {
        if (catalog.Tiers.TryGetValue(Tiers.Free, out var free))
        {
            free.IncludedUsagePersonalUsd = free.IncludedUsagePerSeatUsd = UnlimitedUsd;
            free.TeamsPerOwner = null;
        }
        foreach (var (id, product) in catalog.Products)
        {
            var paid = catalog.Descriptors.GetValueOrDefault(product.ProductId ?? id)?.PaidFeatures ?? [];
            if (product.Tiers.TryGetValue(Tiers.Enterprise, out var best) && product.Tiers.TryGetValue(Tiers.Free, out var own))
                product.Tiers[Tiers.Free] = new CatalogProductTierOptions
                {
                    Name = own.Name, Version = own.Version, Limits = best.Limits,
                    Features = best.Features?.Where(f => !paid.Contains(f)).ToList()
                };
        }
    }
}
