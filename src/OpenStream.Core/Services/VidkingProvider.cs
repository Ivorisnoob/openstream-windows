using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

public sealed record VidkingServerSpec(
    string Id,
    string Name,
    string Endpoint,
    int Priority,
    string? Language = null,
    string? QualityFilter = null);

public interface IStreamProvider
{
    string Id { get; }

    string DisplayName { get; }

    int Priority { get; }

    Task<IReadOnlyList<StreamSource>> ResolveAsync(MediaIdentity identity, CancellationToken cancellation);
}

/// <summary>
/// The direct Videasy engine (the catalog still calls it <c>vidking-direct</c>). It asks the
/// API for a seed, requests the encrypted source list, decrypts it and turns it into ordinary
/// stream URLs. No browser and no WebView involved.
/// </summary>
public sealed class VidkingDirectProvider : IStreamProvider
{
    private readonly VidkingDirectApi _api;
    private readonly VidkingServerSpec _spec;

    public VidkingDirectProvider(VidkingDirectApi api, VidkingServerSpec spec)
    {
        _api = api;
        _spec = spec;
    }

    public string Id => $"vidking-{_spec.Id}";

    public string DisplayName => $"Videasy \u00B7 {_spec.Name}";

    public int Priority => _spec.Priority;

    public Task<IReadOnlyList<StreamSource>> ResolveAsync(MediaIdentity identity, CancellationToken cancellation) =>
        _api.ResolveAsync(_spec, identity, cancellation);
}

public sealed class VidkingDirectApi : IDisposable
{
    private const string DefaultBaseUrl = "https://api.wecollege.net";
    private const string Origin = "https://vidy.st";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly SemaphoreSlim _seedGate = new(1, 1);
    private readonly Dictionary<int, SeedEntry> _seeds = [];
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
    };

    public VidkingDirectApi(HttpClient? http = null)
    {
        _baseUrl = (Environment.GetEnvironmentVariable("OPENSTREAM_VIDEASY_API")
                    ?? Environment.GetEnvironmentVariable("OPENSTREAM_VIDKING_API")
                    ?? DefaultBaseUrl).TrimEnd('/');
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _http.DefaultRequestHeaders.Referrer = new Uri(Origin + "/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", Origin);
    }

    public async Task<IReadOnlyList<StreamSource>> ResolveAsync(
        VidkingServerSpec spec,
        MediaIdentity identity,
        CancellationToken cancellation)
    {
        var seed = await SeedAsync(identity.TmdbId, false, cancellation);
        var body = await RequestSourcesAsync(spec, identity, seed.Value, cancellation);

        if (body.StatusCode == HttpStatusCode.Unauthorized)
        {
            body.Dispose();
            seed = await SeedAsync(identity.TmdbId, true, cancellation);
            body = await RequestSourcesAsync(spec, identity, seed.Value, cancellation);
        }

        using (body)
        {
            if (!body.IsSuccessStatusCode)
            {
                throw new StreamResolveException($"{spec.Name} returned HTTP {(int)body.StatusCode}.");
            }

            var encrypted = await body.Content.ReadAsStringAsync(cancellation);
            var payload = Decrypt(encrypted, seed.Value, identity.TmdbId);
            var sources = Map(payload, spec);
            return await AnnotateAudioLanguagesAsync(sources, cancellation);
        }
    }

    /// <summary>
    /// HLS masters list their dub tracks in <c>#EXT-X-MEDIA:TYPE=AUDIO</c> lines. Reading that
    /// small playlist lets the player prefer a lane that actually has the listener's language,
    /// instead of opening a single-dub stream that happens to be first alphabetically.
    /// </summary>
    private async Task<IReadOnlyList<StreamSource>> AnnotateAudioLanguagesAsync(
        IReadOnlyList<StreamSource> sources,
        CancellationToken cancellation)
    {
        if (sources.Count == 0)
        {
            return sources;
        }

        var tasks = sources.Select(source => ProbeAudioLanguagesAsync(source, cancellation)).ToArray();
        return await Task.WhenAll(tasks);
    }

    private async Task<StreamSource> ProbeAudioLanguagesAsync(StreamSource source, CancellationToken cancellation)
    {
        if (!source.IsHls || string.IsNullOrWhiteSpace(source.Url))
        {
            return source;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            foreach (var header in source.Headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseContentRead,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return source;
            }

            var playlist = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!playlist.Contains("#EXT-X-MEDIA", StringComparison.OrdinalIgnoreCase))
            {
                return source;
            }

            var languages = new List<string>();
            foreach (var line in playlist.Split('\n'))
            {
                var value = line.Trim();
                if (!value.StartsWith("#EXT-X-MEDIA", StringComparison.OrdinalIgnoreCase) ||
                    !value.Contains("TYPE=AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = AttributeValue(value, "NAME") ?? AttributeValue(value, "LANGUAGE");
                if (!string.IsNullOrWhiteSpace(name) &&
                    !languages.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    languages.Add(name);
                }
            }

            return languages.Count == 0 ? source : source with { AudioLanguages = languages };
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return source;
        }
        catch (Exception)
        {
            // A readable master is a bonus, not a reason to lose the source.
            return source;
        }
    }

    private static string? AttributeValue(string line, string name)
    {
        var marker = name + "=\"";
        var start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = line.IndexOf('"', start);
        return end > start ? line[start..end] : null;
    }

    private async Task<HttpResponseMessage> RequestSourcesAsync(
        VidkingServerSpec spec,
        MediaIdentity identity,
        string seed,
        CancellationToken cancellation)
    {
        // Videasy's backend wants the title twice encoded; it looks like a malformed
        // query string to the router otherwise.
        var title = Uri.EscapeDataString(Uri.EscapeDataString(identity.Title));
        var query = new Dictionary<string, string>
        {
            ["title"] = title,
            ["mediaType"] = identity.TmdbType,
            ["year"] = identity.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            ["episodeId"] = identity.Episode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["seasonId"] = identity.Season.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["tmdbId"] = identity.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["imdbId"] = identity.ImdbId ?? "",
            ["enc"] = "2",
            ["seed"] = seed,
        };

        if (!string.IsNullOrWhiteSpace(spec.Language))
        {
            query["language"] = spec.Language;
        }

        var url = _baseUrl + "/" + LaneFor(spec).Trim('/') + "/sources?" +
                  string.Join("&", query.Select(pair => pair.Key == "title"
                      ? $"title={pair.Value}"
                      : $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue
        {
            NoCache = true,
            NoStore = true,
            MustRevalidate = true,
        };
        request.Headers.TryAddWithoutValidation("Pragma", "no-cache");
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    private async Task<SeedEntry> SeedAsync(int mediaId, bool forceRefresh, CancellationToken cancellation)
    {
        await _seedGate.WaitAsync(cancellation);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh && _seeds.TryGetValue(mediaId, out var cached) &&
                cached.ExpiresAt - TimeSpan.FromSeconds(5) > now)
            {
                return cached;
            }

            var url = _baseUrl + "/seed?mediaId=" +
                      Uri.EscapeDataString(mediaId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var response = await _http.GetAsync(url, cancellation);
            if (!response.IsSuccessStatusCode)
            {
                throw new StreamResolveException($"The source seed returned HTTP {(int)response.StatusCode}.");
            }

            var json = await response.Content.ReadAsStringAsync(cancellation);
            var seed = JsonSerializer.Deserialize<SeedResponse>(json, _json)
                ?? throw new StreamResolveException("The source seed was empty.");
            if (string.IsNullOrWhiteSpace(seed.Seed))
            {
                throw new StreamResolveException("The source seed was empty.");
            }

            var ttl = seed.TtlMs > 0 ? TimeSpan.FromMilliseconds(seed.TtlMs) : TimeSpan.FromSeconds(30);
            var entry = new SeedEntry(seed.Seed, now + ttl);
            _seeds[mediaId] = entry;
            return entry;
        }
        finally
        {
            _seedGate.Release();
        }
    }

    private SourcesPayload Decrypt(string body, string seed, int mediaId)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new StreamResolveException("The source returned an empty payload.");
        }

        try
        {
            var decrypted = VidkingCipher.Decrypt(body, seed, mediaId);
            return JsonSerializer.Deserialize<SourcesPayload>(decrypted, _json)
                ?? throw new StreamResolveException("The source payload was empty.");
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or JsonException)
        {
            throw new StreamResolveException("The source payload could not be read.", error);
        }
    }

    private static IReadOnlyList<StreamSource> Map(SourcesPayload payload, VidkingServerSpec spec)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = BrowserUserAgent,
            ["Referer"] = Origin + "/",
            ["Origin"] = Origin,
        };

        var subtitles = payload.Subtitles
            .Where(subtitle => !string.IsNullOrWhiteSpace(subtitle.Url))
            .Select(subtitle => new SubtitleTrack
            {
                Url = subtitle.Url!,
                Label = string.IsNullOrWhiteSpace(subtitle.Label)
                    ? subtitle.Lang ?? "Subtitle"
                    : subtitle.Label,
                Language = subtitle.Lang,
                Headers = headers,
            })
            .ToArray();

        var audioLanguage = (spec.QualityFilter ?? spec.Language)?.Trim();
        if (!string.IsNullOrWhiteSpace(audioLanguage))
        {
            audioLanguage = char.ToUpperInvariant(audioLanguage[0]) + audioLanguage[1..];
        }

        var bestHeight = payload.Sources
            .Select(source => StreamQuality.ParseHeight(source.Quality))
            .DefaultIfEmpty(0)
            .Max();

        var master = payload.Playlist;
        if (!string.IsNullOrWhiteSpace(master) &&
            master.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
            payload.Sources.Count > 0)
        {
            return
            [
                new StreamSource
                {
                    Id = $"vidking-{spec.Id}-master",
                    ProviderId = $"vidking-{spec.Id}",
                    ProviderName = "Videasy",
                    Name = spec.Name,
                    Url = master,
                    Height = bestHeight,
                    QualityLabel = bestHeight > 0 ? $"{StreamQuality.Label(bestHeight)} adaptive" : "Adaptive",
                    AudioLanguage = audioLanguage,
                    IsHls = true,
                    IsDownloadable = false,
                    Headers = headers,
                    Subtitles = subtitles,
                },
            ];
        }

        return payload.Sources
            .Where(source => !string.IsNullOrWhiteSpace(source.Url) &&
                             source.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                             !IsDash(source.Url))
            .Select(source =>
            {
                var height = StreamQuality.ParseHeight(source.Quality);
                var isHls = source.Url!.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                            source.Type?.Contains("hls", StringComparison.OrdinalIgnoreCase) == true;
                return new StreamSource
                {
                    Id = $"vidking-{spec.Id}-{source.Url!.GetHashCode()}",
                    ProviderId = $"vidking-{spec.Id}",
                    ProviderName = "Videasy",
                    Name = spec.Name,
                    Url = source.Url!,
                    Height = height,
                    QualityLabel = StreamQuality.Label(height),
                    AudioLanguage = audioLanguage,
                    IsHls = isHls,
                    IsDownloadable = !isHls,
                    Headers = headers,
                    Subtitles = subtitles,
                };
            })
            .ToArray();
    }

    /// <summary>
    /// The catalog names the Cineby/Videasy routes; the current backend exposes them as city
    /// lanes. A missing mapping falls back to the primary original-audio lane.
    /// </summary>
    private static string LaneFor(VidkingServerSpec spec) => spec.Id.ToLowerInvariant() switch
    {
        "yoru" => "miami",
        "cypher" => "boise",
        "breach" => "vegas",
        "neon" => "oakland",
        "vyse" => "austin",
        "killjoy" => "munich",
        "fade" => "delhi",
        "omen" => "cancun",
        _ => "miami",
    };

    private static bool IsDash(string url) =>
        url.Contains(".mpd", StringComparison.OrdinalIgnoreCase);

    public void Dispose() => _http.Dispose();

    private sealed record SeedEntry(string Value, DateTimeOffset ExpiresAt);

    private sealed class SeedResponse
    {
        public string Seed { get; set; } = "";

        [JsonPropertyName("ttlMs")]
        public long TtlMs { get; set; }
    }

    private sealed class SourcesPayload
    {
        public List<SourceDto> Sources { get; set; } = [];

        public List<SubtitleDto> Subtitles { get; set; } = [];

        public string? Playlist { get; set; }
    }

    private sealed class SourceDto
    {
        public string? Url { get; set; }

        public string? Quality { get; set; }

        public string? Type { get; set; }
    }

    private sealed class SubtitleDto
    {
        public string? Url { get; set; }

        public string? Lang { get; set; }

        public string? Label { get; set; }
    }
}

public sealed class StreamResolveException : Exception
{
    public StreamResolveException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

