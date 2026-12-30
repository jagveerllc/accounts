using Accounts.Application.Billing;
using Accounts.Application.Commerce;
using Accounts.Infrastructure.Stripe;

namespace Accounts.Infrastructure.Commerce;

/// <summary>
/// Read-only payout checks for creator offers and seller guidance. A page can request many prices from the same creator at
/// once, so ongoing reads are shared. An offer that is only shown may rely on an answer of the last minute: without that, every
/// page view would ask Stripe twice. The seller's own status and checkout always ask Stripe.
/// </summary>
public sealed class CreatorPayoutChecks(MarketplaceStripe gateway, TimeProvider time)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Recent = TimeSpan.FromMinutes(1);
    private const int Remembered = 1000;
    private readonly Dictionary<string,(Seller Seller,DateTimeOffset At)> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<string,Lazy<Task<Seller?>>> _sellers = new(StringComparer.Ordinal);
    private Lazy<Task<bool>>? _platform;

    public async Task<Dictionary<string,bool>> ReadAsync(IEnumerable<string> destinations,
        MarketplaceOptions policy, int holdDays, CancellationToken ct, bool recent = false)
    {
        var states = new Dictionary<string,bool>(StringComparer.Ordinal);
        var unknown = destinations.Distinct(StringComparer.Ordinal).ToList();
        if (recent)
            lock (_sellers)
                foreach (var id in unknown)
                    if (_answers.TryGetValue(id,out var last) && time.GetUtcNow() - last.At < Recent)
                        states[id] = last.Seller.Eligible(policy,"US","usd",holdDays);
        unknown.RemoveAll(states.ContainsKey);
        var verified = new Lazy<Task<bool>>(PlatformAsync);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            foreach (var batch in unknown.Chunk(4))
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
            var seller = await gateway.SellerState(id,timeout.Token);
            lock (_sellers)
            {
                if (_answers.Count >= Remembered) _answers.Clear();
                _answers[id] = (seller,time.GetUtcNow());
            }
            return seller;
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
