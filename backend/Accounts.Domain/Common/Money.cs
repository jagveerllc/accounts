using System.Globalization;

namespace Accounts.Domain.Common;

/// <summary>
/// Money is USD, stored as whole micro-dollars (<c>long</c>, 1 USD = 1,000,000).
/// </summary>
public static class Money
{
    public const long MicrosPerUsd = 1_000_000;

    /// <summary>The largest single charge: 1,000,000 USD. Keeps every sum far from <see cref="long.MaxValue"/>.</summary>
    public const long MaxChargeMicros = 1_000_000 * MicrosPerUsd;

    /// <summary>USD to micro-dollars, rounded to the nearest micro-dollar.</summary>
    public static long ToMicros(decimal usd) =>
        (long)decimal.Round(usd * MicrosPerUsd, 0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The price of <paramref name="quantity"/> units at <paramref name="unitPriceUsd"/>, rounded up to a whole
    /// micro-dollar so that many tiny charges can't add up to free usage.
    /// </summary>
    public static long Price(decimal quantity, decimal unitPriceUsd) =>
        TryPrice(quantity, unitPriceUsd, out var micros)
            ? micros
            : throw new ArgumentOutOfRangeException(nameof(quantity), "The charge is larger than the maximum.");

    /// <summary>
    /// <see cref="Price"/> without exceptions: false when the inputs are negative or the charge would exceed
    /// <see cref="MaxChargeMicros"/>. Computed in <see cref="decimal"/> with the factors bounded first, so it can't
    /// overflow.
    /// </summary>
    public static bool TryPrice(decimal quantity, decimal unitPriceUsd, out long micros)
    {
        micros = 0;
        if (quantity < 0 || unitPriceUsd < 0)
            return false;
        if (quantity == 0 || unitPriceUsd == 0)
            return true;
        // Each factor alone must leave room for the other: (MaxCharge / MicrosPerUsd) USD in total.
        const decimal maxUsd = MaxChargeMicros / (decimal)MicrosPerUsd;
        if (quantity > maxUsd * 1_000_000_000m || unitPriceUsd > maxUsd)
            return false;
        var exact = quantity * unitPriceUsd;
        if (exact > maxUsd)
            return false;
        micros = (long)decimal.Ceiling(exact * MicrosPerUsd);
        return true;
    }

    /// <summary>Micro-dollars as a USD decimal string with six places, for example <c>0.000040</c>.</summary>
    public static string FormatUsd(long micros) =>
        (micros / (decimal)MicrosPerUsd).ToString("0.000000", CultureInfo.InvariantCulture);
}
