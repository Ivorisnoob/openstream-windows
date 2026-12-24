using System.Text.Json;
using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

/// <summary>
/// The bundled source catalog. On Windows the direct Vidking engine is the one that can run
/// without a WebView; the catalog's other engines are still listed so nobody wonders where
/// they went.
/// </summary>
public sealed class ExtensionCatalog
{
    private readonly List<ExtensionManifest> _manifests;

    public ExtensionCatalog(string? path = null)
    {
        var file = path ?? Path.Combine(AppContext.BaseDirectory, "Assets", "extensions.json");
        _manifests = Load(file);
    }

    public IReadOnlyList<ExtensionManifest> Manifests => _manifests;

    public IReadOnlyList<ExtensionManifest> DefaultProviders => _manifests
        .Where(manifest => manifest.InstalledByDefault && manifest.IsAvailableOnWindows)
        .OrderBy(manifest => manifest.Engine.Priority)
        .ToArray();

    public IReadOnlyList<VidkingServerSpec> ServerSpecs(IReadOnlyCollection<string> disabled)
    {
        return DefaultProviders
            .Where(manifest => !disabled.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
            .Select(manifest => new VidkingServerSpec(
                manifest.Id,
                manifest.Name,
                manifest.Engine.Endpoint,
                manifest.Engine.Priority,
                manifest.Engine.Language,
                manifest.Engine.QualityFilter))
            .ToArray();
    }

    /// <summary>Everything the resolver should try, whatever engine it speaks. The player
    /// builds one provider per manifest, so a new engine only needs a branch there.</summary>
    public IReadOnlyList<ExtensionManifest> EnabledManifests(IReadOnlyCollection<string> disabled)
    {
        return DefaultProviders
            .Where(manifest => !disabled.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
            .ToArray();
    }

    public IReadOnlyList<SourceProviderInfo> ProviderInfos(IReadOnlyCollection<string> disabled) =>
        _manifests
            .OrderBy(manifest => manifest.Engine.Priority)
            .ThenBy(manifest => manifest.Name, StringComparer.CurrentCulture)
            .Select(manifest => new SourceProviderInfo(
                manifest.Id,
                manifest.Name,
                manifest.Description,
                manifest.Engine.Type,
                manifest.Engine.Language,
                manifest.Engine.Priority,
                manifest.IsAvailableOnWindows,
                manifest.IsAvailableOnWindows &&
                manifest.InstalledByDefault &&
                !disabled.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase)))
            .ToArray();

    private static List<ExtensionManifest> Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                var catalog = JsonSerializer.Deserialize<ExtensionCatalogFile>(text, JsonFile.Catalog);
                if (catalog?.Extensions is { Count: > 0 })
                {
                    return catalog.Extensions;
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        // The asset should always be next to the app; this keeps a broken copy usable.
        return Fallback;
    }

    private static readonly List<ExtensionManifest> Fallback =
    [
        Manifest("yoru", "Yoru", "cdn/sources-with-title", 0),
        Manifest("cypher", "Cypher", "downloader2/sources-with-title", 1),
        Manifest("breach", "Breach", "m4uhd/sources-with-title", 2),
        Manifest("neon", "Neon", "vsrc/sources-with-title", 3),
        Manifest("vyse", "Vyse", "hdmovie/sources-with-title", 4, "English"),
        Manifest("killjoy", "Killjoy", "meine/sources-with-title", 5, "german"),
    ];

    private static ExtensionManifest Manifest(
        string id,
        string name,
        string endpoint,
        int priority,
        string? language = null) => new()
    {
        Id = id,
        Name = name,
        VersionCode = 1,
        InstalledByDefault = true,
        Engine = new ExtensionEngine
        {
            Type = "vidking-direct",
            Endpoint = endpoint,
            Priority = priority,
            Language = language,
        },
    };
}
