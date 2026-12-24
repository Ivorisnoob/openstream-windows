using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

/// <summary>
/// The 2Embed catalog page only chooses a player; the real stream lives on a second site.
/// That site exposes a small JSON API (list servers, start one, list subtitles) whose HLS
/// answer wraps every MPEG-TS segment in a PNG header. The player strips the wrapper while
/// it reads, so this provider only has to walk the chain and hand back the master playlist.
/// </summary>
public sealed class WebEmbedProvider : IStreamProvider
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const string EmbedCatalogReferer = "https://www.2embed.cc/";

    private static readonly Regex EmbedPattern = new(
        @"https?://videm\.buzz/embed/[^""'\s<>\\]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ConfigPattern = new(
        @"var Q = (\{.*?\});\s*(?:\r?\n|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex ResolutionPattern = new(
        @"RESOLUTION=\d+x(\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly ExtensionManifest _manifest;

    public WebEmbedProvider(HttpClient http, ExtensionManifest manifest)
    {
        _http = http;
        _manifest = manifest;
    }

    public string Id => _manifest.Id;

    public string DisplayName => _manifest.Name;

    public int Priority => _manifest.Engine.Priority;

    public async Task<IReadOnlyList<StreamSource>> ResolveAsync(
        MediaIdentity identity,
        CancellationToken cancellation)
    {
        var pageUrl = BuildPageUrl(identity);
        var page = await GetStringAsync(
            pageUrl,
            referer: EmbedCatalogReferer,
            origin: null,
            accept: "text/html,application/xhtml+xml",
            xhr: false,
            cancellation);

        var embedUrl = FindEmbedUrl(page, identity);
        var embed = await GetStringAsync(
            embedUrl,
            referer: EmbedCatalogReferer,
            origin: null,
            accept: "text/html,application/xhtml+xml",
            xhr: false,
            cancellation);

        var config = ReadConfig(embed, embedUrl);
        var apiBase = config.Authority + "/api.php";
        var apiHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = BrowserUserAgent,
            ["Referer"] = config.EmbedUrl,
            ["Origin"] = config.Authority,
            ["X-Requested-With"] = "XMLHttpRequest",
            ["Accept"] = "application/json, text/javascript, */*; q=0.01",
        };

        var sourcesUrl = BuildApi(
            apiBase,
            "sources",
            config,
            includeRef: false);
        var servers = await ReadServersAsync(sourcesUrl, apiHeaders, cancellation);
        if (servers.Count == 0)
        {
            throw new StreamResolveException(
                $"{DisplayName} found no playable servers for this title.");
        }

        var subtitlesUrl = BuildApi(apiBase, "subs", config, includeRef: false);
        var subtitlesTask = ReadSubtitlesAsync(subtitlesUrl, apiBase, apiHeaders, cancellation);

        using var gate = new SemaphoreSlim(4);
        var plays = servers
            .Take(6)
            .Select(server => ResolveServerAsync(apiBase, config, apiHeaders, server, gate, cancellation))
            .ToArray();
        var resolved = await Task.WhenAll(plays);

        var subtitles = await subtitlesTask;
        var streamHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = BrowserUserAgent,
            ["Referer"] = config.EmbedUrl,
            ["Origin"] = config.Authority,
        };

        return resolved
            .Where(source => source is not null)
            .Select(source => source!)
            .GroupBy(source => source.Url, StringComparer.OrdinalIgnoreCase)
            .Select(group => group
                .OrderBy(source => source.Name, StringComparer.OrdinalIgnoreCase)
                .First())
            .Select(source => source with
            {
                Headers = streamHeaders,
                Subtitles = subtitles,
            })
            .OrderByDescending(source => source.Height)
            .ToArray();
    }

    private string BuildPageUrl(MediaIdentity identity)
    {
        var template = identity.Kind == MediaKind.Movie
            ? _manifest.Engine.MovieUrl
            : _manifest.Engine.TvUrl;
        if (string.IsNullOrWhiteSpace(template))
        {
            throw new StreamResolveException($"{DisplayName} has no address for this kind of title.");
        }

        return template
            .Replace("{tmdbId}", identity.TmdbId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{season}", identity.Season.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{episode}", identity.Episode.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private static string FindEmbedUrl(string page, MediaIdentity identity)
    {
        var match = EmbedPattern.Match(page);
        if (match.Success)
        {
            return WebUtility.HtmlDecode(match.Value).Trim();
        }

        // The catalog page is allowed to change its player list. The 2Embed host always
        // fronts the same backend, so the direct address still works when no iframe shows up.
        var id = identity.TmdbId.ToString(CultureInfo.InvariantCulture);
        return identity.Kind == MediaKind.Movie
            ? $"https://videm.buzz/embed/movie/{id}"
            : $"https://videm.buzz/embed/tv/{id}/{identity.Season.ToString(CultureInfo.InvariantCulture)}/{identity.Episode.ToString(CultureInfo.InvariantCulture)}";
    }

    private static WebEmbedConfig ReadConfig(string html, string fallbackEmbedUrl)
    {
        var match = ConfigPattern.Match(html);
        if (!match.Success)
        {
            throw new StreamResolveException("The web player sent an unreadable configuration.");
        }

        try
        {
            using var document = JsonDocument.Parse(match.Groups[1].Value);
            var root = document.RootElement;
            var type = ReadString(root, "type") ?? "movie";
            var id = ReadString(root, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new StreamResolveException("The web player did not name the title it would play.");
            }

            var token = ReadString(root, "t");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new StreamResolveException("The web player did not share a playback token.");
            }

            var origin = new Uri(fallbackEmbedUrl).GetLeftPart(UriPartial.Authority);
            return new WebEmbedConfig(
                type,
                id,
                ReadInt(root, "s"),
                ReadInt(root, "e"),
                token,
                fallbackEmbedUrl,
                origin);
        }
        catch (JsonException error)
        {
            throw new StreamResolveException(
                "The web player sent an unreadable configuration.",
                error);
        }
    }

    private static string BuildApi(
        string apiBase,
        string action,
        WebEmbedConfig config,
        bool includeRef,
        string? reference = null)
    {
        var builder = new StringBuilder(apiBase);
        builder.Append("?a=").Append(action);
        if (includeRef)
        {
            builder.Append("&ref=").Append(Uri.EscapeDataString(reference ?? ""));
        }
        else
        {
            builder.Append("&type=").Append(Uri.EscapeDataString(config.Type));
            builder.Append("&id=").Append(Uri.EscapeDataString(config.Id));
            builder.Append("&s=").Append(config.Season.ToString(CultureInfo.InvariantCulture));
            builder.Append("&e=").Append(config.Episode.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(config.Token))
        {
            builder.Append("&t=").Append(Uri.EscapeDataString(config.Token));
        }

        return builder.ToString();
    }

    private async Task<IReadOnlyList<WebEmbedServer>> ReadServersAsync(
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellation)
    {
        var json = await GetStringAsync(
            url,
            headers["Referer"],
            headers["Origin"],
            headers["Accept"],
            xhr: true,
            cancellation);

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("servers", out var servers) ||
                servers.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<WebEmbedServer>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in servers.EnumerateArray())
            {
                if (server.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var reference = ReadString(server, "ref");
                if (string.IsNullOrWhiteSpace(reference) || !seen.Add(reference))
                {
                    continue;
                }

                var name = ReadString(server, "name");
                result.Add(new WebEmbedServer(
                    reference,
                    string.IsNullOrWhiteSpace(name) ? "Web player" : name.Trim()));
            }

            return result;
        }
        catch (JsonException error)
        {
            throw new StreamResolveException(
                $"{DisplayName} sent an unreadable server list.",
                error);
        }
    }

    private async Task<StreamSource?> ResolveServerAsync(
        string apiBase,
        WebEmbedConfig config,
        IReadOnlyDictionary<string, string> headers,
        WebEmbedServer server,
        SemaphoreSlim gate,
        CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            var playUrl = BuildApi(apiBase, "play", config, includeRef: true, server.Ref);
            var json = await GetStringAsync(
                playUrl,
                headers["Referer"],
                headers["Origin"],
                headers["Accept"],
                xhr: true,
                cancellation);

            string? streamUrl;
            string type;
            try
            {
                using var document = JsonDocument.Parse(json);
                streamUrl = ReadString(document.RootElement, "url");
                type = ReadString(document.RootElement, "type")?.Trim().ToLowerInvariant() ?? "";
            }
            catch (JsonException)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(streamUrl))
            {
                return null;
            }

            var absolute = Uri.TryCreate(streamUrl, UriKind.Absolute, out var parsed)
                ? parsed.ToString()
                : new Uri(new Uri(config.Authority + "/"), streamUrl).ToString();

            var isHls = type == "hls" ||
                        absolute.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                        absolute.Contains("_stream", StringComparison.OrdinalIgnoreCase);

            var height = isHls
                ? await ProbeHeightAsync(absolute, headers, cancellation)
                : 0;

            return new StreamSource
            {
                Id = $"webembed-{_manifest.Id}-{Stable(absolute)}",
                ProviderId = Id,
                ProviderName = DisplayName,
                Name = server.Name,
                Url = absolute,
                Height = height,
                QualityLabel = height > 0 ? StreamQuality.Label(height) : "Auto",
                IsHls = isHls,
                NeedsSegmentUnwrap = isHls,
                IsDownloadable = false,
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // One dead mirror must not take the other servers down with it.
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<int> ProbeHeightAsync(
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellation)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var playlist = await GetStringAsync(
                url,
                headers["Referer"],
                headers["Origin"],
                "application/vnd.apple.mpegurl",
                xhr: false,
                timeout.Token);

            var height = 0;
            foreach (Match match in ResolutionPattern.Matches(playlist))
            {
                if (int.TryParse(match.Groups[1].Value, out var parsed) && parsed > height)
                {
                    height = parsed;
                }
            }

            return height;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private async Task<IReadOnlyList<SubtitleTrack>> ReadSubtitlesAsync(
        string url,
        string apiBase,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellation)
    {
        try
        {
            var json = await GetStringAsync(
                url,
                headers["Referer"],
                headers["Origin"],
                headers["Accept"],
                xhr: true,
                cancellation);

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("subs", out var subs) ||
                subs.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<SubtitleTrack>();
            foreach (var sub in subs.EnumerateArray())
            {
                if (sub.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var reference = ReadString(sub, "ref");
                if (string.IsNullOrWhiteSpace(reference))
                {
                    continue;
                }

                var label = ReadString(sub, "label");
                var language = ReadString(sub, "lang");
                result.Add(new SubtitleTrack
                {
                    Url = BuildApi(apiBase, "sub", new WebEmbedConfig(), includeRef: true, reference),
                    Label = string.IsNullOrWhiteSpace(label) ? "Subtitle" : label.Trim(),
                    Language = string.IsNullOrWhiteSpace(language) ? label?.Trim() : language.Trim(),
                    Headers = headers,
                });
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Captions are a bonus; the stream is still worth showing without them.
            return [];
        }
    }

    private async Task<string> GetStringAsync(
        string url,
        string referer,
        string? origin,
        string accept,
        bool xhr,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("Referer", referer);
        if (!string.IsNullOrWhiteSpace(origin))
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (xhr)
        {
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        }

        using var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseContentRead,
            timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new StreamResolveException(
                $"{DisplayName} returned HTTP {(int)response.StatusCode}.");
        }

        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : 0;
    }

    private static int Stable(string value)
    {
        unchecked
        {
            var hash = 17;
            foreach (var character in value)
            {
                hash = (hash * 31) + character;
            }

            return hash;
        }
    }

    private sealed record WebEmbedConfig(
        string Type = "movie",
        string Id = "",
        int Season = 0,
        int Episode = 0,
        string Token = "",
        string EmbedUrl = "",
        string Authority = "https://videm.buzz");

    private sealed record WebEmbedServer(string Ref, string Name);
}
