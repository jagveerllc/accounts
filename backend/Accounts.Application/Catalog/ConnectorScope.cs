namespace Accounts.Application.Catalog;

/// <summary>Approved consent wording and current workspace checks for one product operation.</summary>
public sealed record ConnectorScope
{
    public required string Scope { get; init; }
    public required string Label { get; init; }
    public string? Detail { get; init; }
    public string? Warning { get; init; }
    public bool Viewers { get; init; }
    public string? Feature { get; init; }
    public string? TeamFeature { get; init; }

    private static bool Text(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && value.Trim() == value &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    internal bool Valid(string product, string[] features) =>
        Scope != null && Scope.StartsWith(product + ".", StringComparison.Ordinal) &&
        CatalogOptionsValidator.ValidId(Scope[(product.Length + 1)..]) && Text(Label, 180) &&
        Warning is null or "publish" or "share-views" &&
        (Detail == null || Text(Detail, 400)) &&
        (Feature == null || features.Contains(Feature)) && (TeamFeature == null || features.Contains(TeamFeature));
}
