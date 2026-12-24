using System.Text.Json;
using OpenStream.Core.Services;

namespace OpenStream.Core.Tests;

public sealed class ExtensionCatalogTests
{
    private const string Catalog = """
        {
          "manifestVersion": 1,
          "name": "Test",
          "extensions": [
            {
              "id": "yoru",
              "name": "Yoru",
              "versionCode": 2,
              "installedByDefault": true,
              "engine": { "type": "vidking-direct", "endpoint": "cdn/sources-with-title", "priority": 0 }
            },
            {
              "id": "market",
              "name": "Market",
              "versionCode": 2,
              "installedByDefault": false,
              "engine": { "type": "vidking-direct", "endpoint": "other/sources-with-title", "priority": 3 }
            },
            {
              "id": "anime",
              "name": "Anime",
              "versionCode": 2,
              "installedByDefault": true,
              "engine": { "type": "anikoto", "endpoint": "https://example.test", "priority": 1 }
            }
          ]
        }
        """;

    [Fact]
    public void OnlyDefaultWindowsEnginesBecomeProviders()
    {
        var path = WriteCatalog();
        try
        {
            var catalog = new ExtensionCatalog(path);
            var providers = catalog.DefaultProviders;

            Assert.Single(providers);
            Assert.Equal("yoru", providers[0].Id);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DisabledProvidersAreLeftOutOfResolution()
    {
        var path = WriteCatalog();
        try
        {
            var catalog = new ExtensionCatalog(path);
            var specs = catalog.ServerSpecs(["yoru"]);

            Assert.Empty(specs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ProviderInfoExplainsWhyAnEngineIsUnavailable()
    {
        var path = WriteCatalog();
        try
        {
            var catalog = new ExtensionCatalog(path);
            var infos = catalog.ProviderInfos([]);

            var anime = Assert.Single(infos, info => info.Id == "anime");
            Assert.False(anime.Available);
            Assert.False(anime.Enabled);

            var yoru = Assert.Single(infos, info => info.Id == "yoru");
            Assert.True(yoru.Available);
            Assert.True(yoru.Enabled);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheShippedCatalogMapsItsDefaultDirectProviders()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "OpenStream.Desktop", "Assets", "extensions.json"));

        Assert.True(File.Exists(path), path);
        var catalog = new ExtensionCatalog(path);
        Assert.Contains(catalog.DefaultProviders, provider => provider.Id == "yoru");
        Assert.True(catalog.DefaultProviders.Count >= 5);
    }

    private static string WriteCatalog()
    {
        var path = Path.Combine(Path.GetTempPath(), "openstream-catalog-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, Catalog);
        return path;
    }
}
