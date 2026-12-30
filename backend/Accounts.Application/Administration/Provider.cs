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
    /// <summary>One person runs this installation. Nobody else can approve what they request or decide about what is theirs.</summary>
    public bool SoleOperator { get; set; }
    public CatalogReviewOptions Catalog { get; set; } = new();

    public AdministrationGrant? For(string subject) => Enabled ? Grants.SingleOrDefault(g => g.Subject == subject) : null;

    public bool Valid()
    {
        if (LiveMarketplace != null && (!ManageMarketplace || !LiveMarketplace.Valid())) return false;
        if (Catalog.Activation != null && (!Enabled || !ReviewCatalog || Catalog.StripeAccount == null)) return false;
        if (SoleOperator && Grants.Length != 1) return false;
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

/// <summary>A column of the type <c>link</c> holds an address of our own making, never one that a person wrote.</summary>
public sealed record AdminColumn(string Key, string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null);
public sealed record AdminField(string Key, string Label, string Type, bool Required, int MaxLength);
public sealed record AdminAction(string Id, string Label, string Description, bool RequiresReason = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdminField[]? Fields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null)
{
    public bool Accepts(AdminChange change) => change.RequestId != Guid.Empty && change.Reason.Length <= 500 &&
        (!RequiresReason || !string.IsNullOrWhiteSpace(change.Reason)) && Accepts(change.Values);

    private bool Accepts(Dictionary<string, string>? values)
    {
        if (Fields == null) return values == null;
        if (values == null || values.Count != Fields.Length) return false;
        foreach (var field in Fields)
        {
            if (!values.TryGetValue(field.Key, out var value) || value is null ||
                field.Required && string.IsNullOrWhiteSpace(value) || value.Length > field.MaxLength ||
                value != value.Trim() ||
                value.Any(c => char.IsControl(c) && (c != '\n' || field.Type != "textarea"))) return false;
            if (field.Type == "datetime" && value.Length > 0 && !DateTimeOffset.TryParseExact(value,
                ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out _)) return false;
        }
        return true;
    }
}
/// <summary>A tab of a resource. Every record is in one. What stands in a queue waits for a decision: the console counts it.</summary>
public sealed record AdminView(string Id, string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Queue = false);

/// <summary>The group, the views and the kind of an action only arrange what the console shows. They grant nothing.</summary>
public sealed record AdminResource(string Id, string Label, string Description, AdminColumn[] Columns, AdminAction[] Actions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdminView[]? Views = null)
{
    internal const string Requests = "requests";
    private bool Reviewed => Views?.Any(v => v.Id == Requests) == true;

    /// <summary>With one operator nothing waits for a second person, so there is no list of requests and nothing to approve in it.</summary>
    public AdminResource ForOneOperator() => !Reviewed ? this : this with
    {
        Actions = Actions.Where(a => a.Id is not ("approve" or "reject")).ToArray(), Views = Views!.Where(v => v.Id != Requests).ToArray()
    };
}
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
    /// <summary>The records of one of the resource's views, or of all of them without <paramref name="view"/>.</summary>
    Task<AdminPage> ListAsync(AdministrationGrant grant, string? query, string? cursor, string? view, CancellationToken ct);
    Task<AdminReceipt> ExecuteAsync(AdministrationGrant grant, string action, AdminChange change, CancellationToken ct);
}

/// <summary>The headings under which the console lists the resources.</summary>
public static class AdminGroups
{
    public const string Creators = "Creators";
    public const string People = "People and access";
    public const string Plans = "Plans and prices";
}

/// <summary>Shared by the offline review tool and the deployed provider, including byte ordering.</summary>
public static class AdministrationManifest
{
    // What an operator opens most often stands first in its group.
    private static readonly string[] Places =
    [
        "marketplace", "creators", "taxes", "admissions", "members", "entitlements", "profiles", "invitations", "catalog"
    ];

    /// <summary>Resources of one group stand together, as the console expects.</summary>
    public static AdminResource[] Order(IEnumerable<AdminResource> definitions) => definitions
        .OrderBy(d => d.Group, StringComparer.Ordinal).ThenBy(d => Array.IndexOf(Places, d.Id)).ToArray();

    public static byte[] Encode(string instanceId, IEnumerable<AdminResource> definitions)
    {
        if (!CatalogOptionsValidator.ValidId(instanceId) || instanceId.Contains('_'))
            throw new InvalidDataException("Invalid provider instance ID.");
        var resources = Order(definitions);
        return JsonSerializer.SerializeToUtf8Bytes(new { version = 1, instanceId, resources }, JsonSerializerOptions.Web);
    }
}
