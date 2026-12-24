using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using OpenStream.Core.Models;
using OpenStream.Core.Services;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Storage.Streams;

namespace OpenStream.Playback;

/// <summary>
/// One MediaPlayer for the whole app. The watch page and the mini bar attach to it; leaving
/// the page never stops the film. Progress, next episode and source switching live here so
/// every surface agrees about what is playing.
/// </summary>
public sealed class PlaybackService : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly LibraryStore _library;
    private readonly StreamResolver _resolver;
    private readonly DispatcherQueue _dispatcher;
    private readonly MediaPlayer _player;
    private readonly DispatcherQueueTimer _ticker;
    private readonly DispatcherQueueTimer _autoplayTimer;
    private readonly DispatcherQueueTimer _volumeSaveTimer;
    private readonly DispatcherQueueTimer _seekSettleTimer;

    private MediaPlayerElement? _host;
    private CancellationTokenSource? _resolutionCancellation;
    private Windows.Web.Http.HttpClient? _adaptiveHttp;
    private MediaPlaybackItem? _playbackItem;
    private SubtitleTrack? _selectedSubtitle;
    private PlayableEpisode? _autoplayNext;
    private double _pendingStart;
    private bool _fallbackTried;
    private bool _disposed;
    private bool _isBuffering;
    private bool _isSeeking;
    private bool _audioPreferenceApplied;
    private double _lastSavedPosition;
    private DateTimeOffset _lastSavedAt;
    private IReadOnlyList<AudioTrackChoice> _audioTracks = [];

    /// <summary>Subtitle files are fetched here, not by the player: provider URLs need their
    /// Referer/Origin headers, which TimedTextSource cannot send.</summary>
    private readonly HttpClient _subtitleHttp = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly List<InMemoryRandomAccessStream> _subtitleStreams = [];
    private readonly Dictionary<string, List<TimedMetadataTrack>> _resolvedSubtitles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _attachedSubtitles = new(StringComparer.OrdinalIgnoreCase);

    public PlaybackService(SettingsStore settings, LibraryStore library, StreamResolver resolver)
    {
        _settings = settings;
        _library = library;
        _resolver = resolver;
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Playback needs a UI dispatcher.");

        _player = new MediaPlayer
        {
            AutoPlay = true,
            AudioCategory = MediaPlayerAudioCategory.Media,
            Volume = Math.Clamp(settings.Current.Volume / 100, 0, 1),
            IsMuted = settings.Current.Muted,
        };
        _player.MediaOpened += OnMediaOpened;
        _player.MediaEnded += OnMediaEnded;
        _player.MediaFailed += OnMediaFailed;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        _player.PlaybackSession.BufferingStarted += OnBufferingStarted;
        _player.PlaybackSession.BufferingEnded += OnBufferingEnded;

        _ticker = _dispatcher.CreateTimer();
        _ticker.Interval = TimeSpan.FromMilliseconds(500);
        _ticker.IsRepeating = true;
        _ticker.Tick += (_, _) => Tick();

        _seekSettleTimer = _dispatcher.CreateTimer();
        _seekSettleTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _seekSettleTimer.IsRepeating = false;
        _seekSettleTimer.Tick += (_, _) =>
        {
            // Some sources report a seek as busy for less than a frame; this stops the
            // spinner even when no buffering event follows the position change.
            _isSeeking = false;
            RaiseState();
        };

        _autoplayTimer = _dispatcher.CreateTimer();
        _autoplayTimer.Interval = TimeSpan.FromSeconds(1);
        _autoplayTimer.IsRepeating = true;
        _autoplayTimer.Tick += (_, _) => TickAutoplay();

        _volumeSaveTimer = _dispatcher.CreateTimer();
        _volumeSaveTimer.Interval = TimeSpan.FromMilliseconds(600);
        _volumeSaveTimer.IsRepeating = false;
        _volumeSaveTimer.Tick += (_, _) =>
        {
            var player = _player;
            _settings.Update(current =>
            {
                current.Volume = Math.Round(player.Volume * 100);
                current.Muted = player.IsMuted;
            });
        };
    }

    public event Action? CurrentChanged;

    public event Action? StateChanged;

    public event Action? PositionChanged;

    public event Action? SourcesChanged;

    public event Action? AutoplayChanged;

    public event Action<string>? Failed;

    public PlaybackRequest? Current { get; private set; }

    public IReadOnlyList<StreamSource> Sources { get; private set; } = [];

    public IReadOnlyList<StreamFailure> Failures { get; private set; } = [];

    public StreamSource? CurrentSource { get; private set; }

    public IReadOnlyList<SubtitleTrack> Subtitles => Sources
        .SelectMany(source => source.Subtitles)
        .GroupBy(track => track.Url, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.First())
        .ToArray();

    public SubtitleTrack? SelectedSubtitle => _selectedSubtitle;

    /// <summary>The dubs the open stream offers. Empty until the player has parsed the
    /// manifest; one entry means there is no choice to make.</summary>
    public IReadOnlyList<AudioTrackChoice> AudioTracks => _audioTracks;

    public int SelectedAudioTrackIndex => _playbackItem?.AudioTracks.SelectedIndex ?? -1;

    public bool HasAudioChoices => _audioTracks.Count > 1;

    public bool IsLoading { get; private set; }

    public bool IsBuffering => _isBuffering;

    public bool IsSeeking => _isSeeking;

    /// <summary>Every reason the picture can wait on the player, for the one busy indicator.</summary>
    public bool IsBusy => IsLoading || _isBuffering || _isSeeking;

    public bool IsPlaying => _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;

    public bool CanSeek => _player.PlaybackSession.CanSeek;

    public double Position => _player.PlaybackSession.Position.TotalSeconds;

    public double Duration => _player.PlaybackSession.NaturalDuration.TotalSeconds;

    public bool IsMuted => _player.IsMuted;

    public double Volume => _player.Volume * 100;

    public string? Error { get; private set; }

    public PlayableEpisode? AutoplayNext => _autoplayNext;

    public int AutoplayCountdown { get; private set; }

    public bool HasMedia => Current is not null;

    public async Task PlayAsync(PlaybackRequest request, bool restart = false)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => _ = PlayAsync(request, restart));
            return;
        }

        if (!restart &&
            Current is not null &&
            string.Equals(Current.Key, request.Key, StringComparison.OrdinalIgnoreCase) &&
            _player.Source is not null)
        {
            if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
                _ticker.Start();
                RaiseState();
            }

            return;
        }

        CancelAutoplay();
        SaveProgress(force: true);
        _resolutionCancellation?.Cancel();
        _resolutionCancellation?.Dispose();
        _resolutionCancellation = new CancellationTokenSource();
        var cancellation = _resolutionCancellation.Token;

        Current = request;
        Sources = [];
        Failures = [];
        CurrentSource = null;
        Error = null;
        _selectedSubtitle = null;
        _fallbackTried = false;
        IsLoading = true;
        _isBuffering = false;
        _isSeeking = false;
        _seekSettleTimer.Stop();
        _player.Pause();
        _player.Source = null;
        DetachPlaybackItem();
        ResetSubtitleCache();
        _audioTracks = [];
        DisposeAdaptiveHttp();
        RaiseCurrent();
        RaiseSources();
        RaiseState();

        var startAt = request.StartSeconds;
        if (startAt <= 0 && _settings.Current.SaveHistory)
        {
            var saved = _library.GetProgress(request.Key);
            if (saved is not null && !saved.IsFinished && saved.PositionSeconds >= 15)
            {
                startAt = saved.PositionSeconds;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.LocalFilePath))
        {
            if (File.Exists(request.LocalFilePath))
            {
                await StartSourceAsync(new StreamSource
                {
                    Id = "download",
                    ProviderId = "download",
                    ProviderName = "Download",
                    Name = "On this PC",
                    Url = new Uri(request.LocalFilePath).AbsoluteUri,
                    QualityLabel = "Local",
                    IsDownloadable = true,
                }, startAt, cancellation);
                return;
            }

            SetError("The downloaded file is missing. Download it again from the title page.");
            return;
        }

        try
        {
            var resolution = await _resolver.ResolveAsync(
                request.Identity,
                _settings.Current.DisabledSources,
                cancellation);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            Sources = resolution.Sources;
            Failures = resolution.Failures;
            RaiseSources();

            var source = resolution.Best(
                _settings.Current.StreamQualityCap,
                preferredAudioLanguage: _settings.Current.PreferredAudioLanguage);
            if (source is null)
            {
                SetError(
                    resolution.Sources.Count == 0
                        ? "No source found for this title."
                        : "None of the sources could be played at the chosen quality.");
                return;
            }

            await StartSourceAsync(source, startAt, cancellation);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            SetError(TmdbException.Describe(error));
        }
    }

    public void Toggle()
    {
        if (Current is null)
        {
            return;
        }

        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            _player.Pause();
            SaveProgress(force: true);
        }
        else
        {
            _player.Play();
        }

        RaiseState();
    }

    /// <summary>Moves the film and reports whether the source accepted it. A live or
    /// non-seekable stream answers no, and the caller puts the thumb back.</summary>
    public bool Seek(double seconds)
    {
        if (Current is null)
        {
            return false;
        }

        var session = _player.PlaybackSession;
        if (session.PlaybackState is MediaPlaybackState.None or MediaPlaybackState.Opening ||
            !session.CanSeek)
        {
            return false;
        }

        var duration = Duration;
        var target = duration > 0
            ? Math.Clamp(seconds, 0, Math.Max(0, duration - 0.25))
            : Math.Max(0, seconds);

        session.Position = TimeSpan.FromSeconds(target);
        _isSeeking = true;
        _seekSettleTimer.Stop();
        _seekSettleTimer.Start();
        RaisePosition();
        RaiseState();
        return true;
    }

    public void Skip(double seconds) => Seek(Position + seconds);

    public async Task SelectSourceAsync(string sourceId)
    {
        if (Current is null)
        {
            return;
        }

        var source = Sources.FirstOrDefault(item => string.Equals(item.Id, sourceId, StringComparison.Ordinal));
        if (source is null || ReferenceEquals(source, CurrentSource))
        {
            return;
        }

        var position = Position;
        _resolutionCancellation?.Cancel();
        _resolutionCancellation?.Dispose();
        _resolutionCancellation = new CancellationTokenSource();
        try
        {
            await StartSourceAsync(source, position, _resolutionCancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            SetError(error.Message);
        }
    }

    public async Task SelectSubtitleAsync(SubtitleTrack? track)
    {
        if (Current is null)
        {
            return;
        }

        var isAttached = track is null ||
                         _attachedSubtitles.Contains(NormalizeUrl(track.Url));
        _selectedSubtitle = track;

        // The preferred-language track is fetched with the film, so the common case flips
        // instantly. Only a language that was not preloaded needs the source to be rebuilt.
        if (isAttached)
        {
            ApplySubtitlePresentation();
            RaiseState();
            return;
        }

        if (CurrentSource is null)
        {
            return;
        }

        var position = Position;
        _resolutionCancellation?.Cancel();
        _resolutionCancellation?.Dispose();
        _resolutionCancellation = new CancellationTokenSource();
        try
        {
            await StartSourceAsync(CurrentSource, position, _resolutionCancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            SetError(error.Message);
        }
    }

    /// <summary>Switches the dub without touching the picture: MediaPlaybackItem's audio list
    /// does the work, so the film keeps its position and buffer.</summary>
    public void SelectAudioTrack(int index)
    {
        var item = _playbackItem;
        if (item is null || index < 0 || index >= item.AudioTracks.Count)
        {
            return;
        }

        try
        {
            if (item.AudioTracks.SelectedIndex == index)
            {
                return;
            }

            item.AudioTracks.SelectedIndex = index;
            _audioPreferenceApplied = true;
            RaiseState();
        }
        catch (Exception)
        {
            // A stream that refuses the switch keeps playing its current track.
        }
    }

    public async Task PlayNextAsync()
    {
        if (Current?.NextEpisode is not { } next)
        {
            return;
        }

        CancelAutoplay();
        await PlayAsync(Current.ForEpisode(next));
    }

    public void CancelAutoplay()
    {
        _autoplayTimer.Stop();
        if (_autoplayNext is not null || AutoplayCountdown != 0)
        {
            _autoplayNext = null;
            AutoplayCountdown = 0;
            RaiseAutoplay();
        }
    }

    public void SetVolume(double value)
    {
        _player.Volume = Math.Clamp(value / 100, 0, 1);
        _player.IsMuted = false;
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
        RaiseState();
    }

    public void ToggleMute()
    {
        _player.IsMuted = !_player.IsMuted;
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
        RaiseState();
    }

    public void Attach(MediaPlayerElement element)
    {
        if (ReferenceEquals(_host, element))
        {
            return;
        }

        _host?.SetMediaPlayer(null);
        _host = element;
        element.SetMediaPlayer(_player);
    }

    public void Detach(MediaPlayerElement element)
    {
        if (!ReferenceEquals(_host, element))
        {
            return;
        }

        element.SetMediaPlayer(null);
        _host = null;
    }

    public void Stop()
    {
        CancelAutoplay();
        _ticker.Stop();
        _resolutionCancellation?.Cancel();
        SaveProgress(force: true);
        _player.Pause();
        _player.Source = null;
        DetachPlaybackItem();
        ResetSubtitleCache();
        _audioTracks = [];
        DisposeAdaptiveHttp();
        Current = null;
        CurrentSource = null;
        Sources = [];
        Failures = [];
        Error = null;
        IsLoading = false;
        _isBuffering = false;
        _isSeeking = false;
        _seekSettleTimer.Stop();
        _selectedSubtitle = null;
        RaiseCurrent();
        RaiseSources();
        RaiseState();
        RaisePosition();
    }

    private async Task StartSourceAsync(StreamSource source, double startAt, CancellationToken cancellation)
    {
        IsLoading = true;
        _isBuffering = false;
        _isSeeking = false;
        _seekSettleTimer.Stop();
        Error = null;
        CurrentSource = source;
        _pendingStart = startAt;
        RaiseState();
        RaiseSources();

        try
        {
            // A new picture means a new MediaPlaybackItem; the old one's audio and caption
            // subscriptions belong to the previous source.
            DetachPlaybackItem();
            ResetSubtitleCache();
            _audioTracks = [];
            _audioPreferenceApplied = false;

            var mediaSource = await BuildMediaSourceAsync(source, cancellation);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            await AddSubtitleTracksAsync(mediaSource, cancellation);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            // AudioTracks and TimedMetadataTracks only exist on the item, never on the bare
            // source. TrimmedText needs the item's presentation modes to draw anything.
            var item = new MediaPlaybackItem(mediaSource);
            AttachPlaybackItem(item);
            _player.Source = item;
            _player.Play();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            SetError(error.Message);
            throw;
        }
    }

    private async Task<MediaSource> BuildMediaSourceAsync(StreamSource source, CancellationToken cancellation)
    {
        var uri = new Uri(source.Url);
        if (uri.IsFile)
        {
            return MediaSource.CreateFromUri(uri);
        }

        if (source.IsHls)
        {
            Windows.Web.Http.HttpClient client;
            if (source.NeedsSegmentUnwrap)
            {
                client = new Windows.Web.Http.HttpClient(
                    new SegmentUnwrapFilter(new Windows.Web.Http.Filters.HttpBaseProtocolFilter()));
            }
            else
            {
                client = new Windows.Web.Http.HttpClient();
            }

            foreach (var header in source.Headers)
            {
                client.DefaultRequestHeaders.TryAppendWithoutValidation(header.Key, header.Value);
            }

            var result = await AdaptiveMediaSource.CreateFromUriAsync(uri, client).AsTask(cancellation);
            if (result.Status != AdaptiveMediaSourceCreationStatus.Success || result.MediaSource is null)
            {
                client.Dispose();
                throw new InvalidOperationException(
                    $"The adaptive stream could not be opened ({result.Status}).");
            }

            DisposeAdaptiveHttp();
            _adaptiveHttp = client;
            return MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource);
        }

        return MediaSource.CreateFromUri(uri);
    }

    /// <summary>Preloads the tracks the listener is most likely to want: the current choice and
    /// the preferred language. Everything else stays in the menu and is fetched on demand.</summary>
    private async Task AddSubtitleTracksAsync(MediaSource mediaSource, CancellationToken cancellation)
    {
        var wanted = new List<SubtitleTrack>();
        void Consider(SubtitleTrack? track)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Url))
            {
                return;
            }

            if (!wanted.Any(item => SameAddress(item.Url, track.Url)))
            {
                wanted.Add(track);
            }
        }

        Consider(_selectedSubtitle);

        var preferred = _settings.Current.PreferredSubtitleLanguage;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            foreach (var track in Subtitles.Where(track => MatchesLanguage(track, preferred)).Take(3))
            {
                Consider(track);
            }
        }

        if (wanted.Count == 0)
        {
            return;
        }

        // Small files and few of them: fetching them in parallel costs a fraction of a second
        // and lets the captions menu work without restarting the film.
        await Task.WhenAll(wanted.Select(track => AddSubtitleTrackAsync(mediaSource, track, cancellation)));
    }

    private async Task AddSubtitleTrackAsync(
        MediaSource mediaSource,
        SubtitleTrack track,
        CancellationToken cancellation)
    {
        InMemoryRandomAccessStream? stream = null;
        try
        {
            var bytes = await FetchSubtitleAsync(track, cancellation);
            if (bytes is null || bytes.Length == 0)
            {
                return;
            }

            stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(PrepareSubtitleBytes(bytes));
                await writer.StoreAsync().AsTask(cancellation);
                await writer.FlushAsync().AsTask(cancellation);
                writer.DetachStream();
            }

            stream.Seek(0);
            var timedText = TimedTextSource.CreateFromStream(stream, LanguageTag(track));
            var key = NormalizeUrl(track.Url);
            timedText.Resolved += (_, args) =>
            {
                lock (_resolvedSubtitles)
                {
                    _resolvedSubtitles[key] = args.Tracks.ToList();
                }

                Post(ApplySubtitlePresentation);
            };

            mediaSource.ExternalTimedTextSources.Add(timedText);
            _subtitleStreams.Add(stream);
            _attachedSubtitles.Add(key);
            stream = null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // A broken caption file must never stop the film.
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private async Task<byte[]?> FetchSubtitleAsync(SubtitleTrack track, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, track.Url);
        foreach (var header in track.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (!request.Headers.Contains("User-Agent"))
        {
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await _subtitleHttp.SendAsync(
                request,
                HttpCompletionOption.ResponseContentRead,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            return bytes.Length <= 12 * 1024 * 1024 ? bytes : null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>Most provider tracks are WebVTT already. A SubRip file is converted on the way
    /// in so the same player path handles both.</summary>
    private static byte[] PrepareSubtitleBytes(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            return bytes;
        }

        var looksLikeSrt = trimmed.Length > 0 && char.IsDigit(trimmed[0]) &&
                           trimmed.Contains("-->", StringComparison.Ordinal);
        if (!looksLikeSrt)
        {
            // Unknown shapes are left for the player to sniff.
            return bytes;
        }

        var builder = new StringBuilder("WEBVTT\n\n");
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
        {
            builder.Append(line.Contains("-->", StringComparison.Ordinal)
                ? line.Replace(',', '.')
                : line);
            builder.Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static bool MatchesLanguage(SubtitleTrack track, string language) =>
        (!string.IsNullOrWhiteSpace(track.Language) &&
         track.Language.Contains(language, StringComparison.OrdinalIgnoreCase)) ||
        track.Label.Contains(language, StringComparison.OrdinalIgnoreCase);

    private static string LanguageTag(SubtitleTrack track)
    {
        var name = (track.Language ?? track.Label).Trim();
        foreach (var separator in new[] { " - ", " (", "/" })
        {
            var index = name.IndexOf(separator, StringComparison.Ordinal);
            if (index > 0)
            {
                name = name[..index].Trim();
                break;
            }
        }

        return name.ToLowerInvariant() switch
        {
            "english" => "en",
            "arabic" => "ar",
            "chinese" => "zh",
            "czech" => "cs",
            "danish" => "da",
            "dutch" => "nl",
            "finnish" => "fi",
            "french" => "fr",
            "german" => "de",
            "greek" => "el",
            "hebrew" => "he",
            "croatian" => "hr",
            "hungarian" => "hu",
            "indonesian" => "id",
            "italian" => "it",
            "japanese" => "ja",
            "korean" => "ko",
            "malay" => "ms",
            "norwegian" => "no",
            "polish" => "pl",
            "portuguese" => "pt",
            "romanian" => "ro",
            "russian" => "ru",
            "slovak" => "sk",
            "spanish" => "es",
            "swedish" => "sv",
            "thai" => "th",
            "turkish" => "tr",
            "vietnamese" => "vi",
            "hindi" => "hi",
            _ => name.Length is 2 or 3 ? name : "und",
        };
    }

    private static string NormalizeUrl(string url) => url.Trim();

    private static bool SameAddress(string left, string right) =>
        string.Equals(NormalizeUrl(left), NormalizeUrl(right), StringComparison.OrdinalIgnoreCase);

    private void AttachPlaybackItem(MediaPlaybackItem item)
    {
        _playbackItem = item;
        item.AudioTracksChanged += OnAudioTracksChanged;
        item.TimedMetadataTracksChanged += OnTimedMetadataTracksChanged;
        RebuildAudioTracks(item);
        ApplySubtitlePresentation();
    }

    private void DetachPlaybackItem()
    {
        if (_playbackItem is null)
        {
            return;
        }

        _playbackItem.AudioTracksChanged -= OnAudioTracksChanged;
        _playbackItem.TimedMetadataTracksChanged -= OnTimedMetadataTracksChanged;
        _playbackItem = null;
    }

    private void ResetSubtitleCache()
    {
        _attachedSubtitles.Clear();
        lock (_resolvedSubtitles)
        {
            _resolvedSubtitles.Clear();
        }

        foreach (var stream in _subtitleStreams)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _subtitleStreams.Clear();
    }

    private void OnAudioTracksChanged(MediaPlaybackItem sender, object args) => Post(() =>
    {
        if (!ReferenceEquals(sender, _playbackItem))
        {
            return;
        }

        RebuildAudioTracks(sender);
    });

    private void OnTimedMetadataTracksChanged(MediaPlaybackItem sender, object args) => Post(() =>
    {
        if (ReferenceEquals(sender, _playbackItem))
        {
            ApplySubtitlePresentation();
        }
    });

    private void RebuildAudioTracks(MediaPlaybackItem item)
    {
        var choices = new List<AudioTrackChoice>();
        for (uint index = 0; index < item.AudioTracks.Count; index++)
        {
            var track = item.AudioTracks[(int)index];
            var label = FirstNonEmpty(track.Name, track.Label, track.Language) ?? $"Track {index + 1}";
            choices.Add(new AudioTrackChoice((int)index, label.Trim(), track.Language));
        }

        _audioTracks = choices;

        // The manifest names its default dub, and it is not always the listener's language.
        // The track list can arrive in more than one event, so only stop looking once a
        // matching language has actually been selected (or the listener picked by hand).
        if (!_audioPreferenceApplied && choices.Count > 0)
        {
            var index = FindPreferredAudioTrack(item, _settings.Current.PreferredAudioLanguage);
            if (index >= 0)
            {
                try
                {
                    item.AudioTracks.SelectedIndex = index;
                    _audioPreferenceApplied = true;
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private static int FindPreferredAudioTrack(MediaPlaybackItem item, string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred) || item.AudioTracks.Count <= 1)
        {
            return -1;
        }

        for (uint index = 0; index < item.AudioTracks.Count; index++)
        {
            var track = item.AudioTracks[(int)index];
            if (MatchesLanguage(track.Name, preferred) ||
                MatchesLanguage(track.Language, preferred) ||
                MatchesLanguage(track.Label, preferred))
            {
                return (int)index;
            }
        }

        return -1;
    }

    private static bool MatchesLanguage(string? value, string preferred)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(preferred))
        {
            return false;
        }

        var name = value.Trim();
        return name.Contains(preferred, StringComparison.OrdinalIgnoreCase) ||
               preferred.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private void ApplySubtitlePresentation()
    {
        var item = _playbackItem;
        if (item is null)
        {
            return;
        }

        HashSet<string> ours;
        HashSet<string> presented;
        lock (_resolvedSubtitles)
        {
            ours = _resolvedSubtitles.Values
                .SelectMany(tracks => tracks)
                .Select(track => track.Id)
                .ToHashSet(StringComparer.Ordinal);

            presented = _selectedSubtitle is not null &&
                        _resolvedSubtitles.TryGetValue(NormalizeUrl(_selectedSubtitle.Url), out var selectedTracks)
                ? selectedTracks.Select(track => track.Id).ToHashSet(StringComparer.Ordinal)
                : [];
        }

        if (ours.Count == 0)
        {
            return;
        }

        var list = item.TimedMetadataTracks;
        for (uint index = 0; index < list.Count; index++)
        {
            var mode = ours.Contains(list[(int)index].Id)
                ? presented.Contains(list[(int)index].Id)
                    ? TimedMetadataTrackPresentationMode.PlatformPresented
                    : TimedMetadataTrackPresentationMode.Disabled
                : (TimedMetadataTrackPresentationMode?)null;
            if (mode is null)
            {
                continue;
            }

            try
            {
                if (list.GetPresentationMode(index) != mode.Value)
                {
                    list.SetPresentationMode(index, mode.Value);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private void OnMediaOpened(MediaPlayer sender, object args) => Post(() =>
    {
        if (_pendingStart > 0)
        {
            var duration = sender.PlaybackSession.NaturalDuration.TotalSeconds;
            var target = duration > 0 ? Math.Min(_pendingStart, Math.Max(0, duration - 2)) : _pendingStart;
            if (target > 0)
            {
                sender.PlaybackSession.Position = TimeSpan.FromSeconds(target);
            }

            _pendingStart = 0;
        }

        IsLoading = false;
        _isBuffering = false;
        _isSeeking = false;
        _ticker.Start();
        RaiseState();
        RaisePosition();
        SaveProgress(force: true);
    });

    private void OnMediaEnded(MediaPlayer sender, object args) => Post(() =>
    {
        SaveProgress(force: true, completed: true);
        RaiseState();

        if (!_settings.Current.AutoplayNext || Current is null || Current.NextEpisode is not { } next)
        {
            return;
        }

        _autoplayNext = next;
        AutoplayCountdown = 8;
        _autoplayTimer.Start();
        RaiseAutoplay();
    });

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => Post(() =>
    {
        if (Current is null || _disposed)
        {
            return;
        }

        var position = Position;

        // An adaptive master can fail where a direct rendition still plays. Try one.
        if (!_fallbackTried && CurrentSource?.IsHls == true)
        {
            _fallbackTried = true;
            var direct = Sources
                .Where(source => !source.IsHls && source.IsDownloadable)
                .OrderByDescending(source => source.Height)
                .FirstOrDefault();
            if (direct is not null)
            {
                _ = RestartAtAsync(direct, position);
                return;
            }
        }

        SetError(string.IsNullOrWhiteSpace(args.ErrorMessage)
            ? $"Playback stopped unexpectedly ({args.ExtendedErrorCode})."
            : args.ErrorMessage);
    });

    private async Task RestartAtAsync(StreamSource source, double position)
    {
        try
        {
            await StartSourceAsync(source, position, CancellationToken.None);
        }
        catch (Exception error)
        {
            SetError(error.Message);
        }
    }

    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args) => Post(() =>
    {
        _isBuffering = sender.PlaybackState == MediaPlaybackState.Buffering;
        if (sender.PlaybackState == MediaPlaybackState.Playing)
        {
            _isSeeking = false;
        }

        RaiseState();
        if (sender.PlaybackState == MediaPlaybackState.Paused)
        {
            SaveProgress(force: true);
        }
    });

    private void OnBufferingStarted(MediaPlaybackSession sender, object args) => Post(() =>
    {
        _isBuffering = true;
        RaiseState();
    });

    private void OnBufferingEnded(MediaPlaybackSession sender, object args) => Post(() =>
    {
        _isBuffering = false;
        _isSeeking = false;
        RaiseState();
    });

    private void Tick()
    {
        if (Current is null)
        {
            return;
        }

        RaisePosition();

        if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastSavedAt >= TimeSpan.FromSeconds(5) &&
                Math.Abs(Position - _lastSavedPosition) >= 2)
            {
                SaveProgress();
            }
        }
    }

    private void TickAutoplay()
    {
        if (AutoplayCountdown <= 1)
        {
            _autoplayTimer.Stop();
            var next = _autoplayNext;
            AutoplayCountdown = 0;
            _autoplayNext = null;
            RaiseAutoplay();
            if (next is not null && Current is not null)
            {
                _ = PlayAsync(Current.ForEpisode(next));
            }

            return;
        }

        AutoplayCountdown--;
        RaiseAutoplay();
    }

    private void SaveProgress(bool force = false, bool completed = false)
    {
        if (Current is null || !_settings.Current.SaveHistory)
        {
            return;
        }

        var duration = Duration;
        if (duration <= 0 && !completed)
        {
            return;
        }

        var position = Math.Clamp(Position, 0, duration > 0 ? duration : Position);
        if (!force && Math.Abs(position - _lastSavedPosition) < 2)
        {
            return;
        }

        _lastSavedPosition = position;
        _lastSavedAt = DateTimeOffset.UtcNow;

        _library.SaveProgress(new WatchProgress
        {
            Key = Current.Key,
            Kind = Current.Kind,
            TmdbId = Current.TmdbId,
            Season = Current.Season,
            Episode = Current.Episode,
            Title = Current.Title,
            EpisodeTitle = Current.EpisodeTitle,
            PosterPath = Current.PosterPath,
            BackdropPath = Current.BackdropPath,
            PositionSeconds = position,
            DurationSeconds = duration,
            Completed = completed || (duration > 0 && position >= duration * 0.95),
        });
    }

    private void SetError(string message)
    {
        Error = message;
        IsLoading = false;
        _isBuffering = false;
        _isSeeking = false;
        _seekSettleTimer.Stop();
        RaiseState();
        Failed?.Invoke(message);
    }

    private void RaiseCurrent() => CurrentChanged?.Invoke();

    private void RaiseState() => StateChanged?.Invoke();

    private void RaisePosition() => PositionChanged?.Invoke();

    private void RaiseSources() => SourcesChanged?.Invoke();

    private void RaiseAutoplay() => AutoplayChanged?.Invoke();

    private void Post(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }

    private void DisposeAdaptiveHttp()
    {
        _adaptiveHttp?.Dispose();
        _adaptiveHttp = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ticker.Stop();
        _autoplayTimer.Stop();
        _volumeSaveTimer.Stop();
        _seekSettleTimer.Stop();
        _resolutionCancellation?.Cancel();
        _resolutionCancellation?.Dispose();
        _player.MediaOpened -= OnMediaOpened;
        _player.MediaEnded -= OnMediaEnded;
        _player.MediaFailed -= OnMediaFailed;
        _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        _player.PlaybackSession.BufferingStarted -= OnBufferingStarted;
        _player.PlaybackSession.BufferingEnded -= OnBufferingEnded;
        _player.Pause();
        _player.Source = null;
        DetachPlaybackItem();
        ResetSubtitleCache();
        DisposeAdaptiveHttp();
        _subtitleHttp.Dispose();
        _player.Dispose();
    }
}

/// <summary>One selectable dub, named the way the stream names it.</summary>
public sealed record AudioTrackChoice(int Index, string Label, string? Language);

