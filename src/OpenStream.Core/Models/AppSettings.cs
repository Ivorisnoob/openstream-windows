namespace OpenStream.Core.Models;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Everything the listener can change, in one JSON file.</summary>
public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>TMDB language, for example en-US. Changing it refreshes the visible pages.</summary>
    public string Language { get; set; } = "en-US";

    /// <summary>TMDB watch region, for example US. Empty means the system's region.</summary>
    public string Region { get; set; } = "";

    /// <summary>Home, Browse, Search, Watch Later, History or Downloads.</summary>
    public string StartPage { get; set; } = "Home";

    public bool AutoplayNext { get; set; } = true;

    public bool SaveHistory { get; set; } = true;

    public bool ShowContinueWatching { get; set; } = true;

    /// <summary>0 means no cap. 1080 is the default, as on Android.</summary>
    public int StreamQualityCap { get; set; } = 1080;

    public string PreferredSubtitleLanguage { get; set; } = "English";

    /// <summary>The audio language the player picks when a stream offers more than one. Empty
    /// means keep whatever the stream selects.</summary>
    public string PreferredAudioLanguage { get; set; } = "English";

    public double Volume { get; set; } = 100;

    public bool Muted { get; set; }

    /// <summary>How long TMDB answers stay fresh in memory, in hours.</summary>
    public int MetadataCacheHours { get; set; } = 6;

    /// <summary>Sources turned off in Settings. The catalog still lists them.</summary>
    public List<string> DisabledSources { get; set; } = [];

    public AppSettings Clone() => new()
    {
        Theme = Theme,
        Language = Language,
        Region = Region,
        StartPage = StartPage,
        AutoplayNext = AutoplayNext,
        SaveHistory = SaveHistory,
        ShowContinueWatching = ShowContinueWatching,
        StreamQualityCap = StreamQualityCap,
        PreferredSubtitleLanguage = PreferredSubtitleLanguage,
        PreferredAudioLanguage = PreferredAudioLanguage,
        Volume = Volume,
        Muted = Muted,
        MetadataCacheHours = MetadataCacheHours,
        DisabledSources = [.. DisabledSources],
    };
}
