using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// Read-only payout checks for creator offers and seller guidance. A page can request many
/// titles from the same creator at once. Share ongoing reads within one installation, never
/// completed approvals. Checkout independently verifies the selected account with Stripe.
/// </summary>
public sealed class CreatorPayoutChecks(MarketplaceStripe gateway)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private readonly Dictionary<string,Lazy<Task<Seller?>>> _sellers = new(StringComparer.Ordinal);
    private Lazy<Task<bool>>? _platform;

    public async Task<Dictionary<string,bool>> ReadAsync(IEnumerable<string> destinations,
        MarketplaceOptions policy, int holdDays, CancellationToken ct)
    {
        var states = new Dictionary<string,bool>(StringComparer.Ordinal);
        var verified = new Lazy<Task<bool>>(PlatformAsync);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            foreach (var batch in destinations.Distinct(StringComparer.Ordinal).Chunk(4))
            {
                deadline.Token.ThrowIfCancellationRequested();
                // Cancelling one caller must not interrupt another caller's check.
                var pending = batch.Select(id => SellerAsync(id,verified));
                var answers = await Task.WhenAll(pending).WaitAsync(deadline.Token);
                foreach (var state in answers.OfType<Seller>())
                    states[state.Account] = state.Eligible(policy,"US","usd",holdDays);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return states;
    }

    private Task<Seller?> SellerAsync(string id, Lazy<Task<bool>> verified)
    {
        Lazy<Task<Seller?>> check;
        lock (_sellers)
        {
            if (!_sellers.TryGetValue(id,out check!))
            {
                // An overloaded provider is unavailable. Never queue unbounded work.
                if (_sellers.Count >= 16) return Task.FromResult<Seller?>(null);
                _sellers[id] = check = new(() => FetchAsync(id,verified));
            }
        }
        return check.Value;
    }

    private async Task<Seller?> FetchAsync(string id, Lazy<Task<bool>> verified)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            if (!await verified.Value.WaitAsync(timeout.Token)) return null;
            return await gateway.SellerState(id,timeout.Token);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
        finally { lock (_sellers) _sellers.Remove(id); }
    }

    private Task<bool> PlatformAsync()
    {
        Lazy<Task<bool>> check;
        lock (_sellers) check = _platform ??= new(VerifyAsync);
        return check.Value;
    }

    private async Task<bool> VerifyAsync()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            await gateway.VerifyPlatform(timeout.Token);
            return true;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
        finally { lock (_sellers) _platform = null; }
    }

    private static bool Unavailable(Exception ex) => ex is BillingProviderException or InvalidDataException
        or HttpRequestException or InvalidOperationException or KeyNotFoundException or OperationCanceledException;
}
