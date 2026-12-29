using System.Text.Json;
using Accounts.Application.Catalog;

namespace Accounts.Application.Administration;

/// <summary>The operator service and this provider each grant an operation to an exact Accounts subject.</summary>
public sealed class AdministrationOptions
{
    public bool Enabled { get; set; }
    public string InstanceId { get; set; } = "accounts";
    public string SigningKey { get; set; } = "";
    public AdministrationGrant[] Grants { get; set; } = [];
    public CatalogReviewOptions Catalog { get; set; } = new();

    public AdministrationGrant? For(string subject) => Enabled ? Grants.SingleOrDefault(g => g.Subject == subject) : null;

    public bool Valid()
    {
        if (!Enabled) return true;
        var key = new byte[64];
        return CatalogOptionsValidator.ValidId(InstanceId) && !InstanceId.Contains('_') &&
            Convert.TryFromBase64String(SigningKey, key, out var length) && length >= 32 &&
            Grants.Length > 0 && Grants.Select(g => g.Subject).Distinct().Count() == Grants.Length &&
            Grants.All(g => !string.IsNullOrWhiteSpace(g.Subject) && g.Subject.Trim() == g.Subject &&
                !g.Subject.Any(char.IsControl) && g.Subject.Length <= 255 && g.Permissions.Length > 0 &&
                g.Permissions.Distinct().Count() == g.Permissions.Length &&
                g.Permissions.All(p => p.Split('.') is [var id, _] && g.Allows(id + ".read")));
    }
}

public sealed class AdministrationGrant
{
    public string Subject { get; set; } = "";
    public string[] Permissions { get; set; } = [];
    public bool Allows(string capability) => Permissions.Contains(capability, StringComparer.Ordinal);
}

public sealed class CatalogReviewOptions
{
    public string Environment { get; set; } = "";
    public string? StripeAccount { get; set; }
    public string[] ProposalFiles { get; set; } = [];
}

public sealed record AdminColumn(string Key, string Label);
public sealed record AdminAction(string Id, string Label, string Description, bool RequiresReason = true);
public sealed record AdminResource(string Id, string Label, string Description, AdminColumn[] Columns, AdminAction[] Actions);
public sealed record AdminItem(string Id, string Revision, Dictionary<string, string> Values, string[] Actions);
public sealed record AdminPage(AdminItem[] Items, string? NextCursor);
public sealed record AdminChange(string ItemId, string Revision, string Reason, Guid RequestId);
public sealed record AdminReceipt(Guid RequestId, string Status, string Message, string Revision);

/// <summary>Implement once per resource. The shared endpoint handles credentials, transport and grants.</summary>
public interface IAdministrationResource
{
    AdminResource Description { get; }
    Task<AdminPage> ListAsync(AdministrationGrant grant, string? query, string? cursor, CancellationToken ct);
    Task<AdminReceipt> ExecuteAsync(AdministrationGrant grant, string action, AdminChange change, CancellationToken ct);
}

/// <summary>Shared by the offline review tool and the deployed provider, including byte ordering.</summary>
public static class AdministrationManifest
{
    public static byte[] Encode(string instanceId, IEnumerable<AdminResource> definitions)
    {
        if (!CatalogOptionsValidator.ValidId(instanceId) || instanceId.Contains('_'))
            throw new InvalidDataException("Invalid provider instance ID.");
        var resources = definitions.OrderBy(d => d.Id, StringComparer.Ordinal).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new { version = 1, instanceId, resources }, JsonSerializerOptions.Web);
    }
}
