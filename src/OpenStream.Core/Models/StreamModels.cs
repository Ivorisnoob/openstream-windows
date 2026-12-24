using System.Text.RegularExpressions;

namespace OpenStream.Core.Models;

/// <summary>What a provider needs to find one playable thing.</summary>
public sealed record MediaIdentity
{
    public int TmdbId { get; init; }

    public MediaKind Kind { get; init; } = MediaKind.Tv;

    public string Title { get; init; } = "";

    public string? OriginalTitle { get; init; }

    public int? Year { get; init; }

    public int Season { get; init; } = 1;

    public int Episode { get; init; } = 1;

    public string? ImdbId { get; init; }

    /// <summary>True when TMDB lists the title as animation. Null when the caller did not
    /// say (a resume from history, for example), in which case anime engines may try.</summary>
    public bool? IsAnime { get; init; }

    public string TmdbType => Kind.Slug();

    public string Key => MediaKey.Of(Kind, TmdbId, Season, Episode);
}

public sealed record SubtitleTrack
{
    public string Url { get; init; } = "";

    public string Label { get; init; } = "Subtitle";

    public string? Language { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>One playable URL and everything needed to label it in the player.</summary>
public sealed record StreamSource
{
    public string Id { get; init; } = "";

    public string ProviderId { get; init; } = "";

    public string ProviderName { get; init; } = "";

    public string Name { get; init; } = "";

    public string Url { get; init; } = "";

    public int Height { get; init; }

    public string QualityLabel { get; init; } = "";

    /// <summary>The language the source itself advertises (usually only known for one lane).</summary>
    public string? AudioLanguage { get; init; }

    /// <summary>Every audio rendition the HLS master advertises, in playlist order. Empty when
    /// the stream has a single muxed track or the master could not be read.</summary>
    public IReadOnlyList<string> AudioLanguages { get; init; } = [];

    public bool IsHls { get; init; }

    /// <summary>Some web players disguise MPEG-TS segments as PNG images. The player has to
    /// strip the wrapper before Media Foundation sees it.</summary>
    public bool NeedsSegmentUnwrap { get; init; }

    public bool IsDownloadable { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<SubtitleTrack> Subtitles { get; init; } = [];
}

public sealed record StreamFailure(string ProviderId, string ProviderName, string Message);

public sealed record StreamResolution
{
    public IReadOnlyList<StreamSource> Sources { get; init; } = [];

    public IReadOnlyList<StreamFailure> Failures { get; init; } = [];

    public bool HasSources => Sources.Count > 0;

    /// <summary>The source the player starts with: the best picture at or under the cap, but
    /// a stream that advertises the listener's audio language beats a taller one that does not.
    /// A lane can carry a single dub with no choice at all, so language is worth more than a
    /// few extra pixels.</summary>
    public StreamSource? Best(int capHeight, bool preferAdaptive = true, string? preferredAudioLanguage = null)
    {
        if (Sources.Count == 0)
        {
            return null;
        }

        IEnumerable<StreamSource> candidates = Sources;
        if (capHeight > 0)
        {
            var capped = Sources.Where(source => source.Height <= 0 || source.Height <= capHeight).ToArray();
            if (capped.Length > 0)
            {
                candidates = capped;
            }
        }

        var preferred = preferredAudioLanguage?.Trim() ?? "";
        return candidates
            .OrderByDescending(source => MatchesAudioLanguage(source, preferred) ? 1 : 0)
            .ThenByDescending(source => source.Height)
            .ThenByDescending(source => preferAdaptive && source.IsHls)
            .ThenBy(source => source.ProviderName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static bool MatchesAudioLanguage(StreamSource source, string preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred))
        {
            return false;
        }

        return source.AudioLanguages.Any(language =>
            language.Contains(preferred, StringComparison.OrdinalIgnoreCase) ||
            preferred.Contains(language, StringComparison.OrdinalIgnoreCase));
    }
}

public static partial class StreamQuality
{
    [GeneratedRegex(@"(\d{3,4})\s*[pP]?", RegexOptions.CultureInvariant)]
    private static partial Regex ResolutionPattern();

    public static int ParseHeight(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
        {
            return 0;
        }

        var value = quality.Trim();
        if (value.Contains("4k", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("2160", StringComparison.OrdinalIgnoreCase))
        {
            return 2160;
        }

        if (value.Contains("1440", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("2k", StringComparison.OrdinalIgnoreCase))
        {
            return 1440;
        }

        if (value.Contains("fhd", StringComparison.OrdinalIgnoreCase))
        {
            return 1080;
        }

        var match = ResolutionPattern().Match(value);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var height) && height >= 240)
        {
            return height switch
            {
                >= 2000 => 2160,
                >= 1400 => 1440,
                >= 1000 => 1080,
                >= 700 => 720,
                >= 480 => 480,
                _ => 360,
            };
        }

        if (value.Contains("hd", StringComparison.OrdinalIgnoreCase))
        {
            return 720;
        }

        if (value.Contains("sd", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("cam", StringComparison.OrdinalIgnoreCase))
        {
            return 480;
        }

        return 0;
    }

    public static string Label(int height) => height switch
    {
        >= 2160 => "4K",
        >= 1440 => "1440p",
        >= 1080 => "1080p",
        >= 720 => "720p",
        >= 480 => "480p",
        >= 360 => "360p",
        _ => "Auto",
    };
}
