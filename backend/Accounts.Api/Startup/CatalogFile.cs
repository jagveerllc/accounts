using Accounts.Application.Catalog;

namespace Accounts.Api.Startup;

/// <summary>
/// Reads the catalog from its own JSON file (<c>Catalog:Path</c>, default <c>config/catalog.json</c> under the
/// content root). The file replaces the catalog whole: it is never merged with appsettings or the environment.
/// <see cref="CatalogOptionsValidator"/> stops startup without one, or with one that isn't valid.
/// </summary>
public static class CatalogFile
{
    public static string ResolvePath(IConfiguration configuration, string contentRoot)
    {
        var path = configuration[CatalogOptions.PathKey];
        if (string.IsNullOrWhiteSpace(path))
            path = CatalogOptions.DefaultPath;
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(contentRoot, path));
    }

    public static void LoadInto(CatalogOptions options, string path)
    {
        options.SourcePath = path;
        if (!File.Exists(path))
        {
            options.LoadError = $"it doesn't exist. Set {CatalogOptions.PathKey} to the catalog file " +
                                "(deploy/catalog.example.json shows the format).";
            return;
        }

        try
        {
            options.BindFile(path, stream => new ConfigurationBuilder().AddJsonStream(stream).Build().Bind(options));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or FormatException or InvalidOperationException or IOException)
        {
            options.LoadError = ex.InnerException?.Message ?? ex.Message;
        }
    }
}
