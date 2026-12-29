using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Accounts.Application.Abstractions;
using Accounts.Application.WorkspaceService;
using Accounts.Domain.Common;
using Accounts.Domain.Connectors;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Connectors;

/// <summary>The secret of a request, which the consent page gets in the fragment of its address.</summary>
public sealed record ConsentRequest(string? Request);
public sealed record ConsentDecision(string? Request, bool Approve, string? WorkspaceId, string[]? Scopes);
public sealed record ConnectorIntrospection(string? Product, string? Resource, string? Token, string? ConnectionId, string? Sub);

/// <summary>
/// Each grant has exactly one client, account, workspace and resource. The resource server gets
/// a current, product-filtered membership on every call. There is no offline verification path.
/// </summary>
public sealed class ConnectorService(IAccountsDbContext db, ConnectorRegistry registry, IMediator mediator, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static string Secret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    private static string Hash(string value) => Convert.ToHexString(Digest(value));

    public async Task<string> RequestAsync(ConnectorClient client, string product, string resource,
        string[] scopes, string challenge, string state, CancellationToken ct)
    {
        var ticket = Secret();
        db.ConnectorGrants.Add(ConnectorGrant.Request(clock.GetUtcNow(), client.Id, product, resource,
            string.Join(' ', scopes), challenge, state, Hash(ticket), client.LoopbackPort));
        await db.SaveChangesAsync(ct);
        // Whoever has the ticket can open the request. A browser sends no fragment to a server, so no log ever holds it.
        return $"{registry.Issuer}/connect/consent#request={ticket}";
    }

    private async Task<ConnectorGrant> PendingAsync(string? ticket, string accountId, CancellationToken ct)
    {
        if (ticket is not { Length: 43 })
            throw MissingRequest();
        var hash = Hash(ticket);
        var grant = await db.ConnectorGrants.SingleOrDefaultAsync(g => g.TicketHash == hash, ct);
        if (grant == null || !Current(grant) || (grant.AccountId != null && grant.AccountId != accountId))
            throw MissingRequest();
        return grant;
    }

    private static DomainException MissingRequest() =>
        DomainException.NotFound("request-not-found", "This connection request is unavailable. Start again from your assistant.");

    private bool Current(ConnectorGrant grant) => grant.ExpiresAt > Now && registry.Callback(grant.ClientId, grant.LoopbackPort) != null
        && registry.Product(grant.Resource) == grant.Product;

    public async Task<object> PreviewAsync(string? ticket, string accountId, CancellationToken ct)
    {
        var grant = await PendingAsync(ticket, accountId, ct);
        if (grant.AccountId == null)
        {
            grant.Bind(accountId);
            if (!await SaveAsync(grant, ct))
                throw MissingRequest();
        }
        var client = registry.Callback(grant.ClientId, grant.LoopbackPort)!;
        var (_, memberships) = await MembershipsAsync(grant, ct);
        return new
        {
            clientName = client.Name,
            redirectHost = new Uri(client.RedirectUri).Host,
            client.RedirectUri,
            grant.Product,
            productId = registry.ProductId(grant.Product),
            scopeGuide = registry.Permissions.Guide(registry.ProductId(grant.Product)),
            grant.Resource,
            scopes = grant.Scope.Split(' '),
            workspaces = memberships.Select(w => new
            {
                id = (string?)w["id"], name = (string?)w["name"], slug = (string?)w["slug"],
                kind = (string?)w["kind"], role = (string?)w["role"], allowedScopes = Allowed(grant, w)
            })
        };
    }

    public async Task<string> DecideAsync(string accountId, ConsentDecision decision, CancellationToken ct)
    {
        var grant = await PendingAsync(decision.Request, accountId, ct);
        if (grant.AccountId != accountId)
            throw MissingRequest();
        var client = registry.Callback(grant.ClientId, grant.LoopbackPort)!;
        var state = grant.State!;
        string result;
        if (!decision.Approve)
        {
            db.ConnectorGrants.Remove(grant);
            result = "error=access_denied";
        }
        else
        {
            var (_, memberships) = await MembershipsAsync(grant, ct);
            var workspace = memberships.SingleOrDefault(w => (string?)w["id"] == decision.WorkspaceId);
            if (workspace == null || decision.WorkspaceId == null || decision.Scopes is not { } scopes
                || !registry.Permissions.AreValid(registry.ProductId(grant.Product), scopes) || scopes.Except(Allowed(grant, workspace)).Any())
                throw DomainException.Invalid("invalid-grant", "Choose a current workspace and its available permissions.");
            var code = Secret();
            if (!Current(grant))
                throw MissingRequest();
            grant.Approve(Now, decision.WorkspaceId, string.Join(' ', scopes), Hash(code));
            result = $"code={code}";
        }
        if (!await SaveAsync(grant, ct))
            throw MissingRequest();
        return $"{client.RedirectUri}?{result}&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString(registry.Issuer)}";
    }

    private async Task<(string? Sub, List<JsonObject> Workspaces)> MembershipsAsync(ConnectorGrant grant, CancellationToken ct)
    {
        var sub = await db.Accounts.AsNoTracking().Where(a => a.Id == grant.AccountId && a.DeletedAt == null)
            .Select(a => a.Sub).SingleOrDefaultAsync(ct);
        if (sub == null)
            return (null, []);
        try
        {
            var snapshot = await mediator.Send(new GetAccountWorkspacesQuery(grant.Product, sub), ct);
            return (sub, snapshot["workspaces"]!.AsArray().OfType<JsonObject>()
                .Where(w => w["products"]?[grant.Product] != null && (string?)w["kind"] is "team" or "personal"
                    && (string?)w["role"] is "owner" or "admin" or "member" or "viewer").ToList());
        }
        catch (DomainException ex) when (ex.Code == "account-not-found")
        {
            return (null, []);
        }
    }

    private string[] Allowed(ConnectorGrant grant, JsonObject workspace) => registry.Permissions.Allowed(
        registry.ProductId(grant.Product), grant.Scope.Split(' '), workspace, workspace["products"]![grant.Product]!["features"]!.AsArray());

    /// <summary>
    /// The grant as it works now: the person's current membership of the workspace and the granted permissions their
    /// role and plan still allow. Permissions that lapse (a demotion, a plan without the feature) are left out until
    /// they apply again; the connection stops only when no product permission is left, or the membership is gone.
    /// </summary>
    private async Task<(string Sub, JsonObject Workspace, string[] Scopes)?> LiveAsync(ConnectorGrant grant, CancellationToken ct)
    {
        var (sub, workspaces) = await MembershipsAsync(grant, ct);
        var workspace = workspaces.SingleOrDefault(w => (string?)w["id"] == grant.WorkspaceId);
        if (sub == null || workspace == null)
            return null;
        var scopes = Allowed(grant, workspace);
        return scopes.Length > 0 ? (sub, workspace, scopes) : null;
    }

    // One atomic save increments Revision (or deletes the row). Concurrent approval, exchange or
    // refresh cannot succeed twice. A FK race with closing the membership is a failed grant too.
    private async Task<bool> SaveAsync(ConnectorGrant grant, CancellationToken ct)
    {
        void Detach()
        {
            db.ConnectorGrants.Entry(grant).State = EntityState.Detached;
            foreach (var refresh in db.ConnectorRefreshes.Local.Where(r => r.GrantId == grant.Id).ToArray())
                db.ConnectorRefreshes.Entry(refresh).State = EntityState.Detached;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            Detach();
            return false;
        }
        catch (DbUpdateException)
        {
            Detach();
            if (!await db.ConnectorGrants.AnyAsync(g => g.Id == grant.Id, ct) ||
                !await db.Members.AnyAsync(m => m.AccountId == grant.AccountId && m.WorkspaceId == grant.WorkspaceId, ct))
                return false;
            throw;
        }
    }

    public async Task<object?> ExchangeAsync(ConnectorClient client, string? resource, string code, string verifier, CancellationToken ct)
    {
        var hash = Hash(code);
        var grant = await db.ConnectorGrants.SingleOrDefaultAsync(g => g.CodeHash == hash, ct);
        if (grant == null || !Bound(grant, client, resource) || grant.LoopbackPort != client.LoopbackPort ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(grant.Challenge),
                Encoding.ASCII.GetBytes(Base64Url.EncodeToString(Digest(verifier)))))
            return null;
        return await IssueAsync(grant, replay: grant.AccessHash != null, ct);
    }

    public async Task<object?> RefreshAsync(ConnectorClient client, string? resource, string token, string? scope, CancellationToken ct)
    {
        var hash = Hash(token);
        // Read together: a refresh token read before a parallel rotation must not meet the grant as that rotation left it.
        var stored = await db.ConnectorRefreshes.Where(r => r.Hash == hash)
            .Join(db.ConnectorGrants, r => r.GrantId, g => g.Id, (refresh, grant) => new { refresh, grant })
            .SingleOrDefaultAsync(ct);
        if (stored is not { refresh: var refresh, grant: var grant } || !Bound(grant, client, resource))
            return null;
        if (scope != null)
        {
            var requested = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!registry.Permissions.AreValid(registry.ProductId(grant.Product), requested) ||
                requested.Except(grant.Scope.Split(' '), StringComparer.Ordinal).Any())
                return null;
            scope = string.Join(' ', requested);
        }
        if (!client.KeepsRefreshToken)
            return await IssueAsync(grant, refresh.Spent, ct, refresh, scope);

        // One shared Google connection can renew from several servers. Reload after a lost
        // optimistic write, but never chase a contended or revoked grant indefinitely.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0)
            {
                var current = await db.ConnectorGrants.SingleOrDefaultAsync(g => g.Id == grant.Id, ct);
                if (current == null || !Bound(current, client, resource)) return null;
                grant = current;
            }
            var issued = await IssueAsync(grant, replay: false, ct, scope: scope, kept: token);
            if (issued != null || db.ConnectorGrants.Entry(grant).State != EntityState.Detached) return issued;
        }
        return null;
    }

    private bool Bound(ConnectorGrant grant, ConnectorClient client, string? resource) =>
        Current(grant) && grant.ClientId == client.Id && (resource == null || resource == grant.Resource);

    private async Task<object?> IssueAsync(ConnectorGrant grant, bool replay, CancellationToken ct,
        ConnectorRefresh? rotation = null, string? scope = null, string? kept = null)
    {
        if (replay)
        {
            await RevokeConnectorAsync(grant.Id, ct);
            return null;
        }
        // Temporary loss of a product feature pauses the connection. It must not destroy
        // consent or spend a refresh token. Membership and account removal still delete the grant.
        if (await LiveAsync(grant, ct) == null)
            return null;
        var now = Now;
        if (grant.ExpiresAt <= now)
            return null;
        var access = "jgmcp_" + Secret();
        rotation?.Consume();
        grant.Issue(now, Hash(access), scope, overlap: kept != null);
        var result = new Dictionary<string, object>
        {
            ["access_token"] = access,
            ["expires_in"] = (int)(grant.AccessExpiresAt!.Value - now).TotalSeconds,
            ["scope"] = scope ?? grant.Scope,
            ["token_type"] = "Bearer"
        };
        if (kept != null)
            result["refresh_token"] = kept;
        else if (grant.Scope.Split(' ').Contains(ConnectorGrant.StayConnected))
        {
            var refresh = "jgmrt_" + Secret();
            result["refresh_token"] = refresh;
            db.ConnectorRefreshes.Add(new ConnectorRefresh { Hash = Hash(refresh), GrantId = grant.Id });
        }
        if (await SaveAsync(grant, ct))
            return result;

        if (kept != null) return null;

        // A parallel exchange or refresh won. Treat reuse like a sequential replay.
        await RevokeConnectorAsync(grant.Id, ct);
        return null;
    }

    public async Task<object> IntrospectAsync(string product, ConnectorIntrospection request, CancellationToken ct)
    {
        var inactive = new { active = false };
        if (registry.Product(request.Resource) != product)
            return inactive;
        string? presented = null;
        var query = db.ConnectorGrants.AsNoTracking().Where(g => g.Product == product && g.Resource == request.Resource);
        if (request.Token is { Length: 49 } token && token.StartsWith("jgmcp_", StringComparison.Ordinal)
            && request.ConnectionId == null && request.Sub == null)
        {
            presented = Hash(token);
            query = query.Where(g => g.AccessHash == presented || g.PreviousAccessHash == presented);
        }
        else if (request.Token == null && Ids.IsValid(request.ConnectionId, "con") && !string.IsNullOrWhiteSpace(request.Sub))
            query = query.Where(g => g.Id == request.ConnectionId);
        else
            return inactive;

        var grant = await query.SingleOrDefaultAsync(ct);
        if (grant?.AccessHash == null || !Current(grant))
            return inactive;
        var previous = presented != null && grant.PreviousAccessHash == presented;
        var scope = previous ? grant.PreviousAccessScope : grant.AccessScope;
        var expiry = previous ? grant.PreviousAccessExpiresAt.GetValueOrDefault() :
            request.Token == null ? grant.ExpiresAt : grant.AccessExpiresAt!.Value;
        if (expiry <= Now || await LiveAsync(grant, ct) is not { } membership ||
            (request.Token == null && request.Sub != membership.Sub))
            return inactive;
        return new
        {
            active = true,
            sub = membership.Sub,
            client_id = grant.ClientId,
            client_name = registry.Client(grant.ClientId)!.Name,
            aud = grant.Resource,
            exp = new DateTimeOffset(expiry).ToUnixTimeSeconds(),
            scope = string.Join(' ', scope == null
                ? membership.Scopes : membership.Scopes.Intersect(scope.Split(' '), StringComparer.Ordinal)),
            connection_id = grant.Id,
            workspace = membership.Workspace
        };
    }

    public async Task<object> ConnectionsAsync(string accountId, CancellationToken ct)
    {
        var now = Now;
        var grants = await db.ConnectorGrants.AsNoTracking()
            .Where(g => g.AccountId == accountId && g.AccessHash != null && g.ExpiresAt > now)
            .Join(db.Workspaces.Where(w => w.DeletedAt == null), g => g.WorkspaceId, w => w.Id,
                (g, w) => new { Grant = g, WorkspaceName = w.Name })
            .OrderByDescending(row => row.Grant.CreatedAt).ToListAsync(ct);
        // One membership snapshot per product: which granted permissions the role and plan allow now.
        var memberships = new Dictionary<string, List<JsonObject>>();
        foreach (var grant in grants.Select(row => row.Grant).DistinctBy(g => g.Product))
            memberships[grant.Product] = (await MembershipsAsync(grant, ct)).Workspaces;
        return new
        {
            enabled = registry.Enabled,
            connections = grants.Select(row =>
            {
                var workspace = memberships[row.Grant.Product].SingleOrDefault(w => (string?)w["id"] == row.Grant.WorkspaceId);
                var allowed = workspace == null || !Current(row.Grant) ? [] : Allowed(row.Grant, workspace);
                return new
                {
                    row.Grant.Id,
                    clientName = registry.Client(row.Grant.ClientId)?.Name ?? "Disconnected client",
                    row.Grant.Product,
                    productId = registry.ProductId(row.Grant.Product),
                    scopeGuide = registry.Permissions.Guide(registry.ProductId(row.Grant.Product)),
                    row.Grant.WorkspaceId,
                    row.WorkspaceName,
                    scopes = row.Grant.Scope.Split(' '),
                    // Granted, but not allowed by the current role or plan: unavailable until they are again.
                    pausedScopes = row.Grant.Scope.Split(' ').Except(allowed).ToArray(),
                    row.Grant.CreatedAt,
                    row.Grant.ExpiresAt
                };
            })
        };
    }

    public async Task DisconnectAsync(string accountId, string id, CancellationToken ct)
    {
        if (await db.ConnectorGrants.AnyAsync(g => g.AccountId == accountId && g.Id == id && g.AccessHash != null, ct))
            await RevokeConnectorAsync(id, ct);
    }

    // A revocation wins even when a concurrent refresh has just committed a newer revision.
    private Task RevokeConnectorAsync(string id, CancellationToken ct) =>
        db.ConnectorGrants.Where(g => g.Id == id).ExecuteDeleteAsync(ct);

    public async Task RevokeAsync(ConnectorClient client, string token, CancellationToken ct)
    {
        var hash = Hash(token);
        var id = await db.ConnectorGrants.Where(g => g.ClientId == client.Id &&
            (g.AccessHash == hash || g.PreviousAccessHash == hash || db.ConnectorRefreshes.Any(r => r.GrantId == g.Id && r.Hash == hash)))
            .Select(g => g.Id).SingleOrDefaultAsync(ct);
        if (id != null)
            await RevokeConnectorAsync(id, ct);
    }
}
