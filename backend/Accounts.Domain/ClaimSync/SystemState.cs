namespace Accounts.Domain.ClaimSync;

/// <summary>A named value the control plane keeps between restarts, for example the catalog's fingerprint.</summary>
public sealed class SystemState
{
    public const string IdentityEventPage = "identity-event-page";
    /// <summary>The catalog that counts now, and since when: the process that stored it started then (or took it back).</summary>
    public const string CatalogFingerprint = "catalog-fingerprint";

    /// <summary>The stored catalog's fingerprint again, and when a process with it was last seen.</summary>
    public const string CatalogHeartbeat = "catalog-heartbeat";

    /// <summary>What claims contain of the catalog every account was last queued for; empty while that is under way.</summary>
    public const string CatalogClaims = "catalog-claims";

    private SystemState()
    {
    }

    public string Key { get; private set; } = string.Empty;

    public string Value { get; private set; } = string.Empty;

    public DateTime UpdatedAt { get; private set; }

    public static SystemState Create(string key, string value, DateTime now) => new() { Key = key, Value = value, UpdatedAt = now };

    public void Set(string value, DateTime now)
    {
        Value = value;
        UpdatedAt = now;
    }
}
