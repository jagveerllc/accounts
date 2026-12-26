using Accounts.Domain.Common;

namespace Accounts.Domain.Connectors;

/// <summary>
/// One consent request becomes one grant, for one membership. Deleting the grant (including via
/// membership removal) revokes the entire family. Revision is an optimistic concurrency token.
/// </summary>
public sealed class ConnectorGrant
{
    /// <summary>The permission that lets a connection renew itself. It belongs to no app and needs nothing.</summary>
    public const string StayConnected = "offline_access";

    private ConnectorGrant() { }

    public string Id { get; private set; } = "";
    public string ClientId { get; private set; } = "";
    public int? LoopbackPort { get; private set; }
    public string Product { get; private set; } = "";
    public string Resource { get; private set; } = "";
    public string Scope { get; private set; } = "";
    public string Challenge { get; private set; } = "";
    public string? State { get; private set; }
    public string? TicketHash { get; private set; }
    public string? AccountId { get; private set; }
    public string? WorkspaceId { get; private set; }
    public string? CodeHash { get; private set; }
    public string? AccessHash { get; private set; }
    // Gemini keeps one refresh token across servers. A brief overlap lets a concurrent request finish.
    public string? PreviousAccessHash { get; private set; }
    public string? PreviousAccessScope { get; private set; }
    public DateTime? PreviousAccessExpiresAt { get; private set; }
    public DateTime? AccessExpiresAt { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public int Revision { get; private set; }

    public static ConnectorGrant Request(DateTimeOffset now, string clientId, string product, string resource,
        string scope, string challenge, string state, string ticketHash, int? loopbackPort = null) => new()
    {
        Id = Ids.New("con", now),
        ClientId = clientId,
        LoopbackPort = loopbackPort,
        Product = product,
        Resource = resource,
        Scope = scope,
        Challenge = challenge,
        State = state,
        TicketHash = ticketHash,
        CreatedAt = now.UtcDateTime,
        ExpiresAt = now.UtcDateTime.AddMinutes(10)
    };

    public void Bind(string accountId)
    {
        if (AccountId != null || TicketHash == null)
            throw new InvalidOperationException("Consent request already bound.");
        AccountId = accountId;
        Revision++;
    }

    public void Approve(DateTime now, string workspaceId, string scope, string codeHash)
    {
        if (AccountId == null || TicketHash == null || now >= ExpiresAt)
            throw new InvalidOperationException("No active consent request.");
        TicketHash = State = null;
        WorkspaceId = workspaceId;
        Scope = scope;
        CodeHash = codeHash;
        ExpiresAt = now.AddMinutes(1);
        Revision++;
    }

    /// <summary>Optional subset for the current access token only. Consent and refresh token scopes stay unchanged.</summary>
    public string? AccessScope { get; private set; }

    public void Issue(DateTime now, string accessHash, string? scope = null, bool overlap = false)
    {
        if (CodeHash == null || now >= ExpiresAt)
            throw new InvalidOperationException("No active authorization.");
        if (AccessHash == null)
        {
            CreatedAt = now;
            ExpiresAt = Scope.Split(' ').Contains(StayConnected) ? now.AddDays(30) : now.AddMinutes(10);
        }
        PreviousAccessHash = overlap && AccessExpiresAt > now ? AccessHash : null;
        PreviousAccessScope = PreviousAccessHash == null ? null : AccessScope;
        PreviousAccessExpiresAt = PreviousAccessHash == null ? null :
            AccessExpiresAt < now.AddMinutes(1) ? AccessExpiresAt : now.AddMinutes(1);
        AccessScope = scope;
        AccessHash = accessHash;
        AccessExpiresAt = ExpiresAt < now.AddMinutes(10) ? ExpiresAt : now.AddMinutes(10);
        Revision++;
    }
}

/// <summary>Keep spent hashes only until the grant ends, so reuse can invalidate its descendants.</summary>
public sealed class ConnectorRefresh
{
    public string Hash { get; init; } = "";
    public string GrantId { get; init; } = "";
    public bool Spent { get; private set; }

    public void Consume() => Spent = true;
}
