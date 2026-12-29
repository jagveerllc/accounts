using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.Json;
using Accounts.Application.Catalog;

namespace Accounts.Application.Administration;

/// <summary>The operator service and this provider each grant an operation to an exact Accounts subject.</summary>
public sealed class AdministrationOptions
{
    public bool Enabled { get; set; }
    public bool ManageAccess { get; set; }
    public bool ManageIdentity { get; set; }
    public bool ManageMarketplace { get; set; }
    public LiveMarketplaceApproval? LiveMarketplace { get; set; }
    public bool ReviewCatalog => !string.IsNullOrEmpty(Catalog.Environment);
    public string InstanceId { get; set; } = "accounts";
    public string SigningKey { get; set; } = "";
    public AdministrationGrant[] Grants { get; set; } = [];
    /// <summary>One person runs this installation, so nobody else can approve what they request.</summary>
    public bool SoleOperator { get; set; }
    public CatalogReviewOptions Catalog { get; set; } = new();

    public AdministrationGrant? For(string subject) => Enabled ? Grants.SingleOrDefault(g => g.Subject == subject) : null;

    public bool Valid()
    {
        if (LiveMarketplace != null && (!ManageMarketplace || !LiveMarketplace.Valid())) return false;
        if (Catalog.Activation != null && (!Enabled || !ReviewCatalog || Catalog.StripeAccount == null)) return false;
        // Prices and other people's money always need a second person.
        if (SoleOperator && (Grants.Length != 1 || ReviewCatalog || ManageMarketplace)) return false;
        if (!Enabled) return !ManageIdentity && !ManageAccess && !ManageMarketplace && !SoleOperator;
        if (!ReviewCatalog && (!ManageIdentity && !ManageAccess && !ManageMarketplace || Catalog.ProposalFiles.Length > 0 || Catalog.StripeAccount != null)) return false;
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
    public string[] MemberInstances { get; set; } = [];
    public string[] GrantInstances { get; set; } = [];
    public bool Allows(string capability) => Permissions.Contains(capability, StringComparer.Ordinal);
    internal string? ResourceGrantsDigest { get; private init; }
    private string[]? Assignments { get; init; }

    // A reviewer exclusion applies if either authority assigns the role, even if the
    // other withholds permission to act. Only the intersection may authorize an action.
    public bool Assigned(string capability) => (Assignments ?? Permissions).Contains(capability, StringComparer.Ordinal);

    public AdministrationGrant? Delegated(string capability, string? actions, string? digest)
    {
        if (actions is not { Length: > 0 } || digest is not { Length: 64 } ||
            !digest.All(char.IsAsciiHexDigitLower)) return null;
        var prefix = capability[..(capability.IndexOf('.') + 1)];
        var names = actions.Split(' ');
        if (names.Length > 17 || names.Any(n => n.Length is 0 or > 63 || !char.IsAsciiLetterLower(n[0]) ||
                n.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')) ||
            names.Distinct(StringComparer.Ordinal).Count() != names.Length) return null;
        var signed = names.Select(name => prefix + name).ToArray();
        var effective = Permissions.Intersect(signed, StringComparer.Ordinal).ToArray();
        if (!effective.Contains(prefix + "read") || !effective.Contains(capability)) return null;
        return new()
        {
            Subject = Subject, Permissions = effective,
            MemberInstances = MemberInstances, GrantInstances = GrantInstances,
            Assignments = Permissions.Union(signed, StringComparer.Ordinal).ToArray(),
            ResourceGrantsDigest = digest
        };
    }
}

public sealed class CatalogReviewOptions
{
    public string Environment { get; set; } = "";
    public string? StripeAccount { get; set; }
    public CatalogActivation? Activation { get; set; }
    public string[] ProposalFiles { get; set; } = [];
}

public sealed record AdminColumn(string Key, string Label);
public sealed record AdminField(string Key, string Label, string Type, bool Required, int MaxLength);
public sealed record AdminAction(string Id, string Label, string Description, bool RequiresReason = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdminField[]? Fields = null)
{
    public bool Accepts(Dictionary<string, string>? values)
    {
        if (Fields == null) return values == null;
        if (values == null || values.Count != Fields.Length) return false;
        foreach (var field in Fields)
        {
            if (!values.TryGetValue(field.Key, out var value) || value is null ||
                field.Required && string.IsNullOrWhiteSpace(value) || value.Length > field.MaxLength ||
                value != value.Trim() || value.Any(char.IsControl)) return false;
            if (field.Type == "datetime" && value.Length > 0 && !DateTimeOffset.TryParseExact(value,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out _)) return false;
        }
        return true;
    }
}
public sealed record AdminResource(string Id, string Label, string Description, AdminColumn[] Columns, AdminAction[] Actions);
public sealed record AdminItem(string Id, string Revision, Dictionary<string, string> Values, string[] Actions)
{
    [JsonIgnore] public string? ScopeId { get; init; }
}
public sealed record AdminPage(AdminItem[] Items, string? NextCursor);
public sealed record AdminChange(string ItemId, string Revision, string Reason, Guid RequestId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Values = null);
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
