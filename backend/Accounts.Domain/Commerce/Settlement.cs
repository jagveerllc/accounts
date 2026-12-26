namespace Accounts.Domain.Commerce;

/// <summary>Use minor units throughout. A tip has its own fee schedule.</summary>
public sealed record FeeSchedule(int BasisPoints, long Minimum)
{
    public bool Valid => BasisPoints is >= 0 and <= 10_000 && Minimum >= 0;

    public long Fee(long eligible)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(eligible);
        if (!Valid) throw new InvalidOperationException("Invalid fee schedule.");
        return Math.Min(eligible, Math.Max(Minimum,
            checked((long)decimal.Round(eligible * (decimal)BasisPoints / 10_000, 0, MidpointRounding.AwayFromZero))));
    }
}

public sealed record Allocation(long BuyerNet, long Tax, long OperatorFee, long Creator, bool Review)
{
    // Refunds and disputes can cover the same payment. Never double-deduct an ambiguous pair.
    public static Allocation Calculate(long gross, long tax, long refunded, long disputed, FeeSchedule fee)
    {
        if (gross <= 0 || tax < 0 || tax > gross || refunded < 0 || disputed < 0 ||
            refunded > gross || disputed > gross)
            throw new ArgumentOutOfRangeException(nameof(gross));
        var net = gross - Math.Max(refunded, disputed);
        // An exact tax adjustment must be reconciled before partially refunded taxable sales settle.
        var remainingTax = net == 0 ? 0 : Math.Min(net, tax);
        var share = fee.Fee(net - remainingTax);
        return new(net, remainingTax, share, net - remainingTax - share,
            (refunded > 0 && disputed > 0) || (net > 0 && net < gross && tax > 0));
    }
}

/// <summary>Convert minor units using Stripe's actual gross settlement, including zero-decimal currencies.</summary>
public static class BalanceConversion
{
    public static long Prorate(long amount, long original, long settled)
    {
        if (amount < 0 || amount > original || original <= 0 || settled <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount));
        return checked((long)decimal.Round(amount * (decimal)settled / original, 0, MidpointRounding.AwayFromZero));
    }
}

public enum TransferAction { Hold, Transfer, Reverse, Settled, Review }

public sealed record SettlementDecision(TransferAction Action, long Amount)
{
    public static SettlementDecision Decide(Allocation funds, long transferred, DateTimeOffset releaseAt,
        DateTimeOffset now, bool disputed, bool eligible)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(transferred);
        if (funds.Review) return new(TransferAction.Review, 0);
        if (transferred > funds.Creator) return new(TransferAction.Reverse, transferred - funds.Creator);
        if (transferred == funds.Creator) return new(TransferAction.Settled, 0);
        if (now < releaseAt || disputed || !eligible) return new(TransferAction.Hold, 0);
        return new(TransferAction.Transfer, funds.Creator - transferred);
    }
}
