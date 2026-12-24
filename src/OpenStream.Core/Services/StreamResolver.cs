using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

/// <summary>
/// Asks every turned-on provider at once, keeps the answers that arrived, and names the ones
/// that failed. The player never talks to a provider directly.
/// </summary>
public sealed class StreamResolver
{
    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(25);

    private readonly ExtensionCatalog _catalog;
    private readonly VidkingDirectApi _vidking;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    public StreamResolver(ExtensionCatalog catalog, VidkingDirectApi vidking)
    {
        _catalog = catalog;
        _vidking = vidking;
    }

    public async Task<StreamResolution> ResolveAsync(
        MediaIdentity identity,
        IReadOnlyCollection<string> disabled,
        CancellationToken cancellation)
    {
        var providers = _catalog.EnabledManifests(disabled)
            .Select(CreateProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .OrderBy(provider => provider.Priority)
            .ToArray();

        if (providers.Length == 0)
        {
            return new StreamResolution
            {
                Failures = [new StreamFailure("none", "Sources", "No sources are turned on. Enable one in Settings, under Sources.")],
            };
        }

        var tasks = providers.Select(provider => ResolveProviderAsync(provider, identity, cancellation)).ToArray();
        var results = await Task.WhenAll(tasks);

        var sources = new List<StreamSource>();
        var failures = new List<StreamFailure>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var result in results)
        {
            if (result.Error is not null)
            {
                failures.Add(new StreamFailure(result.Provider.Id, result.Provider.DisplayName, result.Error));
                continue;
            }

            foreach (var source in result.Sources)
            {
                if (seen.Add(source.Url))
                {
                    sources.Add(source);
                }
            }
        }

        return new StreamResolution
        {
            Sources = sources,
            Failures = failures,
        };
    }

    private IStreamProvider? CreateProvider(ExtensionManifest manifest)
    {
        return manifest.Engine.Type.ToLowerInvariant() switch
        {
            "vidking-direct" => new VidkingDirectProvider(
                _vidking,
                new VidkingServerSpec(
                    manifest.Id,
                    manifest.Name,
                    manifest.Engine.Endpoint,
                    manifest.Engine.Priority,
                    manifest.Engine.Language,
                    manifest.Engine.QualityFilter)),
            "stremio" => new StremioProvider(_http, manifest),
            "anikoto" => new AnikotoProvider(_http, manifest),
            "web-embed" => new WebEmbedProvider(_http, manifest),
            _ => null,
        };
    }

    private static async Task<ProviderResult> ResolveProviderAsync(
        IStreamProvider provider,
        MediaIdentity identity,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(ProviderTimeout);
        try
        {
            var sources = await provider.ResolveAsync(identity, timeout.Token);
            return new ProviderResult(provider, sources.ToArray(), null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new ProviderResult(provider, [], $"{provider.DisplayName} timed out.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return new ProviderResult(provider, [], error is StreamResolveException
                ? error.Message
                : $"{provider.DisplayName} failed: {error.Message}");
        }
    }

    private sealed record ProviderResult(
        IStreamProvider Provider,
        IReadOnlyList<StreamSource> Sources,
        string? Error);
}
