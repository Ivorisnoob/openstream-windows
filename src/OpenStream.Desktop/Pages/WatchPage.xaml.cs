using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using OpenStream.Controls;
using OpenStream.Core.Models;
using OpenStream.Core.Services;
using OpenStream.Helpers;
using OpenStream.Playback;

namespace OpenStream.Pages;

public sealed partial class WatchPage : Page
{
    private readonly DispatcherQueueTimer _controlsTimer;
    private PlaybackRequest? _request;
    private bool _active;
    private bool _scrubbing;
    private bool _syncingScrubber;
    private bool _syncingVolume;
    private bool _theater;
    private bool _theaterBeforeFullScreen;
    private bool _fullScreen;
    private bool _controlsVisible = true;
    private bool _controlsTimerRunning;
    private bool _pointerOverPlayer;
    private bool _cursorHidden;

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool show);

    public WatchPage()
    {
        InitializeComponent();
        // Slider marks its own pointer events handled, so handlers wired in XAML never run:
        // the thumb would move but the player would never be asked to seek. Register with
        // handledEventsToo so the drag is always seen.
        Scrubber.AddHandler(PointerPressedEvent, new PointerEventHandler(OnScrubberPressed), true);
        Scrubber.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnScrubberReleased), true);
        Scrubber.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnScrubberCaptureLost), true);
        _controlsTimer = DispatcherQueue.CreateTimer();
        _controlsTimer.Interval = TimeSpan.FromSeconds(3);
        _controlsTimer.IsRepeating = false;
        _controlsTimer.Tick += (_, _) =>
        {
            _controlsTimerRunning = false;
            if (App.Playback.IsPlaying && App.Playback.Error is null)
            {
                SetControlsVisible(false);
            }
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs args)
    {
        base.OnNavigatedTo(args);
        _active = true;
        App.Playback.CurrentChanged += OnPlaybackChanged;
        App.Playback.StateChanged += OnPlaybackChanged;
        App.Playback.PositionChanged += OnPlaybackChanged;
        App.Playback.SourcesChanged += OnPlaybackChanged;
        App.Playback.AutoplayChanged += OnPlaybackChanged;
        App.Library.WatchLaterChanged += OnLibraryChanged;
        if (App.Shell is { } shell)
        {
            shell.Activated += OnShellActivated;
        }

        _request = args.Parameter as PlaybackRequest ?? App.Playback.Current;
        if (_request is null)
        {
            ErrorHost.Visibility = Visibility.Visible;
            PlayerError.Show("Nothing to play", "This player did not receive a title.", "\uE8B2", "Go home", () => Navigator.Go(typeof(HomePage)));
            return;
        }

        UpdateRequestUi();
        _ = StartPlaybackAsync(_request);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs args)
    {
        base.OnNavigatedFrom(args);
        _active = false;
        _controlsTimer.Stop();
        App.Playback.CurrentChanged -= OnPlaybackChanged;
        App.Playback.StateChanged -= OnPlaybackChanged;
        App.Playback.PositionChanged -= OnPlaybackChanged;
        App.Playback.SourcesChanged -= OnPlaybackChanged;
        App.Playback.AutoplayChanged -= OnPlaybackChanged;
        App.Library.WatchLaterChanged -= OnLibraryChanged;
        if (App.Shell is { } shell)
        {
            shell.Activated -= OnShellActivated;
        }

        // Never leave the pointer hidden behind on another page or over another window.
        _pointerOverPlayer = false;
        SetCursorHidden(false);
        App.Playback.Detach(PlayerElement);

        if (App.Shell?.IsFullScreen == true)
        {
            App.Shell.ToggleFullScreen();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        App.Playback.Attach(PlayerElement);
        UpdatePlaybackUi();
        ApplyChromeLayout(ActualWidth);
        UpdatePlayerHeight();
    }

    private async Task StartPlaybackAsync(PlaybackRequest request)
    {
        try
        {
            await App.Playback.PlayAsync(request);
        }
        catch (Exception error)
        {
            if (_active)
            {
                ShowPlaybackError(ErrorText.Describe(error));
            }
        }
    }

    private void OnPlaybackChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_active)
        {
            return;
        }

        if (App.Playback.Current is { } current && !ReferenceEquals(current, _request))
        {
            _request = current;
            UpdateRequestUi();
        }

        UpdatePlaybackUi();
    });

    private void OnLibraryChanged() => DispatcherQueue.TryEnqueue(UpdateSaveButton);

    private void UpdateRequestUi()
    {
        if (_request is null)
        {
            return;
        }

        TitleText.Text = _request.Title;
        PlayerTitle.Text = _request.Title;
        EpisodeText.Text = _request.EpisodeLine;
        EpisodeText.Visibility = string.IsNullOrWhiteSpace(_request.EpisodeLine) ? Visibility.Collapsed : Visibility.Visible;
        PlayerEpisode.Text = _request.EpisodeLine;
        PlayerEpisode.Visibility = string.IsNullOrWhiteSpace(_request.EpisodeLine) ? Visibility.Collapsed : Visibility.Visible;

        var meta = new List<string>(3);
        if (_request.Year is { } year)
        {
            meta.Add(year.ToString());
        }

        meta.Add(_request.Kind.Label());
        if (_request.RuntimeMinutes is > 0)
        {
            meta.Add(MediaDetails.FormatMinutes(_request.RuntimeMinutes.Value));
        }

        if (_request.LocalFilePath is not null)
        {
            meta.Add("On this PC");
        }

        MetaText.Text = string.Join("  \u00B7  ", meta);
        OverviewText.Text = _request.Overview ?? "";
        OverviewText.Visibility = string.IsNullOrWhiteSpace(_request.Overview) ? Visibility.Collapsed : Visibility.Visible;

        var backdrop = TmdbImage.Backdrop(_request.BackdropPath, 1280);
        Art.SetPixels(PosterFallback, 1600);
        Art.SetSource(PosterFallback, backdrop);

        UpdateSaveButton();
        UpdateUpNext();
    }

    private void UpdateSaveButton()
    {
        if (_request is null)
        {
            return;
        }

        var item = ToMediaItem(_request);
        var saved = App.Library.IsSaved(item.Key);
        SaveIcon.Glyph = saved ? "\uE73E" : "\uE728";
        SaveText.Text = saved ? "In Watch Later" : "Watch Later";
        ToolTipService.SetToolTip(SaveButton, saved ? "Remove from Watch Later" : "Add to Watch Later");
    }

    private static MediaItem ToMediaItem(PlaybackRequest request) => new()
    {
        Id = request.TmdbId,
        Kind = request.Kind,
        Title = request.Title,
        PosterPath = request.PosterPath,
        BackdropPath = request.BackdropPath,
        AirDate = request.Year is { } year ? new DateOnly(year, 1, 1) : null,
    };

    private void UpdateUpNext()
    {
        if (_request?.Episodes is not { Count: > 0 } episodes || _request.Kind != MediaKind.Tv)
        {
            UpNextSection.Visibility = Visibility.Collapsed;
            return;
        }

        var index = -1;
        for (var position = 0; position < episodes.Count; position++)
        {
            if (episodes[position].Season == _request.Season && episodes[position].Episode == _request.Episode)
            {
                index = position;
                break;
            }
        }

        var next = index < 0
            ? episodes.Take(4).ToArray()
            : episodes.Skip(index + 1).Take(4).ToArray();
        UpNextList.ItemsSource = next;
        UpNextSection.Visibility = next.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.IsEnabled = _request.NextEpisode is not null;
    }

    private void UpdatePlaybackUi()
    {
        var playback = App.Playback;
        var playing = playback.IsPlaying;
        var loading = playback.IsLoading;
        var busy = playback.IsBusy;

        PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        CenterPlayIcon.Glyph = playing ? "\uE769" : "\uE768";
        CenterPlay.Visibility = !playing && !busy && playback.Error is null ? Visibility.Visible : Visibility.Collapsed;

        BusyHost.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Busy.IsActive = busy;
        BusyLabel.Text = playback.IsSeeking
            ? "Seeking\u2026"
            : loading ? "Finding a source\u2026" : "Buffering\u2026";

        var duration = playback.Duration;
        var position = playback.Position;
        _syncingScrubber = true;
        Scrubber.Maximum = Math.Max(1, duration);
        if (!_scrubbing)
        {
            Scrubber.Value = Math.Clamp(position, 0, Scrubber.Maximum);
        }

        _syncingScrubber = false;
        ElapsedText.Text = Format.Time(_scrubbing ? Scrubber.Value : position);
        TotalText.Text = Format.Time(duration);

        _syncingVolume = true;
        VolumeSlider.Value = playback.Volume;
        _syncingVolume = false;
        MuteIcon.Glyph = playback.IsMuted || playback.Volume <= 0 ? "\uE74F" : "\uE767";

        SourceLabel.Text = playback.Error is { Length: > 0 }
            ? ""
            : playback.CurrentSource is { } source
                ? $"{source.ProviderName}  \u00B7  {source.QualityLabel}"
                : loading ? "Finding a source..." : "";

        NextButton.IsEnabled = playback.Current?.NextEpisode is not null;

        if (playback.Error is { Length: > 0 } error)
        {
            ShowPlaybackError(error);
            Chrome.Visibility = Visibility.Collapsed;
            CenterPlay.Visibility = Visibility.Collapsed;
            BusyHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            ErrorHost.Visibility = Visibility.Collapsed;
            Chrome.Visibility = Visibility.Visible;
        }

        if (playback.AutoplayNext is { } next)
        {
            AutoplayCard.Visibility = Visibility.Visible;
            AutoplayTitle.Text = next.DisplayTitle;
            AutoplayCountdown.Text = $"Playing in {playback.AutoplayCountdown} seconds";
        }
        else
        {
            AutoplayCard.Visibility = Visibility.Collapsed;
        }

        if (playback.Error is null)
        {
            if (!playing || loading)
            {
                SetControlsVisible(true);
            }
            else if (_controlsVisible)
            {
                ArmControlsTimer();
            }
        }
    }

    private void ShowPlaybackError(string message)
    {
        ErrorHost.Visibility = Visibility.Visible;
        var details = App.Playback.Failures.Count == 0
            ? null
            : string.Join("\n", App.Playback.Failures.Select(failure => $"{failure.ProviderName}: {failure.Message}"));
        PlayerError.Show(
            "Playback stopped",
            message,
            "\uE8B2",
            "Try again",
            () => _ = App.Playback.PlayAsync(_request!, restart: true),
            details);
    }

    private void SetControlsVisible(bool visible)
    {
        _controlsVisible = visible;
        Chrome.Opacity = visible ? 1 : 0;
        Chrome.IsHitTestVisible = visible;
        if (visible)
        {
            // Any pointer movement that brings the transport back must bring the pointer
            // back with it.
            SetCursorHidden(false);
            if (App.Playback.IsPlaying)
            {
                ArmControlsTimer();
            }
        }
        else
        {
            DisarmControlsTimer();

            // Only over the film, and only while it is running: the pointer should never
            // vanish over the details panel, the sidebar or a paused frame.
            if (_pointerOverPlayer && App.Playback.IsPlaying && App.Playback.Error is null)
            {
                SetCursorHidden(true);
            }
        }
    }

    /// <summary>Windows keeps the mouse pointer visible on its own, so it is hidden through the
    /// cursor display counter. The flag keeps one hide paired with exactly one show.</summary>
    private void SetCursorHidden(bool hidden)
    {
        if (_cursorHidden == hidden)
        {
            return;
        }

        _cursorHidden = hidden;
        ShowCursor(!hidden);
    }

    private void ArmControlsTimer()
    {
        if (_controlsTimerRunning)
        {
            return;
        }

        _controlsTimerRunning = true;
        _controlsTimer.Start();
    }

    private void DisarmControlsTimer()
    {
        _controlsTimerRunning = false;
        _controlsTimer.Stop();
    }

    private void OnPlayerPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        _pointerOverPlayer = true;
    }

    private void OnPlayerPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        SetControlsVisible(true);

        // Movement keeps the controls up. Without this the timer set when they appeared can
        // fire mid-approach, and the click meant for the scrubber lands on the video instead.
        if (_controlsTimerRunning)
        {
            _controlsTimer.Stop();
            _controlsTimer.Start();
        }
    }

    private void OnPlayerPointerExited(object sender, PointerRoutedEventArgs args)
    {
        _pointerOverPlayer = false;
        SetCursorHidden(false);

        if (App.Playback.IsPlaying && App.Playback.Error is null)
        {
            SetControlsVisible(false);
        }
    }

    /// <summary>Switching away from the app must not leave the pointer invisible when the
    /// listener comes back with the mouse already over the video.</summary>
    private void OnShellActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            SetCursorHidden(false);
        }
    }

    private void OnPlayerTapped(object sender, TappedRoutedEventArgs args)
    {
        if (IsControlSurface(args.OriginalSource as DependencyObject))
        {
            return;
        }

        if (Chrome.Opacity < 1)
        {
            SetControlsVisible(true);
            return;
        }

        App.Playback.Toggle();
    }

    private void OnPlayerDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        if (IsControlSurface(args.OriginalSource as DependencyObject))
        {
            return;
        }

        if (_fullScreen)
        {
            ToggleFullScreen();
            return;
        }

        SetTheater(!_theater);
    }

    /// <summary>Taps on the transport or on any button belong to those controls. Without this
    /// check the tap bubbles to the player and pauses playback while seeking.</summary>
    private bool IsControlSurface(DependencyObject? source) =>
        FindAncestor<Button>(source) is not null ||
        FindAncestor<Slider>(source) is not null ||
        IsWithin(source, TransportBar);

    private void OnPlayPauseClick(object sender, RoutedEventArgs args) => App.Playback.Toggle();

    private void OnCenterPlayClick(object sender, RoutedEventArgs args) => App.Playback.Toggle();

    private void OnSkipBackClick(object sender, RoutedEventArgs args) => App.Playback.Skip(-10);

    private void OnSkipForwardClick(object sender, RoutedEventArgs args) => App.Playback.Skip(10);

    private async void OnNextClick(object sender, RoutedEventArgs args) => await App.Playback.PlayNextAsync();

    private void OnMuteClick(object sender, RoutedEventArgs args) => App.Playback.ToggleMute();

    private void OnScrubberPressed(object sender, PointerRoutedEventArgs args)
    {
        _scrubbing = true;
        ElapsedText.Text = Format.Time(Scrubber.Value);
    }

    private void OnScrubberReleased(object sender, PointerRoutedEventArgs args) => CommitSeek();

    private void OnScrubberCaptureLost(object sender, PointerRoutedEventArgs args) => CommitSeek();

    private void CommitSeek()
    {
        if (!_scrubbing)
        {
            return;
        }

        _scrubbing = false;
        if (!App.Playback.Seek(Scrubber.Value))
        {
            // The source cannot seek (yet): put the thumb back where the film really is.
            Scrubber.Value = Math.Clamp(App.Playback.Position, 0, Scrubber.Maximum);
            ElapsedText.Text = Format.Time(App.Playback.Position);
        }
    }

    private void OnScrubberValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_syncingScrubber)
        {
            return;
        }

        if (_scrubbing)
        {
            ElapsedText.Text = Format.Time(args.NewValue);
        }
    }

    private void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_syncingVolume)
        {
            return;
        }

        App.Playback.SetVolume(args.NewValue);
    }

    private void OnCaptionsMenuOpening(object sender, object args)
    {
        CaptionsMenu.Items.Clear();
        var preferred = App.Settings.Current.PreferredSubtitleLanguage;
        var subtitles = App.Playback.Subtitles
            .OrderByDescending(track => MatchesLanguage(track, preferred))
            .ThenBy(track => track.Label, StringComparer.CurrentCulture)
            .ToArray();
        var selected = App.Playback.SelectedSubtitle;

        var off = new MenuFlyoutItem { Text = "Off", Icon = selected is null ? new FontIcon { Glyph = "\uE73E" } : null };
        off.Click += async (_, _) => await App.Playback.SelectSubtitleAsync(null);
        CaptionsMenu.Items.Add(off);

        if (subtitles.Length == 0)
        {
            var none = new MenuFlyoutItem { Text = "No subtitles in this source", IsEnabled = false };
            CaptionsMenu.Items.Add(none);
            return;
        }

        CaptionsMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var track in subtitles)
        {
            var isSelected = selected is not null &&
                             string.Equals(selected.Url, track.Url, StringComparison.OrdinalIgnoreCase);
            var item = new MenuFlyoutItem
            {
                Text = string.IsNullOrWhiteSpace(track.Language)
                    ? track.Label
                    : $"{track.Label}  ({track.Language})",
                Icon = isSelected ? new FontIcon { Glyph = "\uE73E" } : null,
            };
            item.Click += async (_, _) => await App.Playback.SelectSubtitleAsync(track);
            CaptionsMenu.Items.Add(item);
        }
    }

    private static bool MatchesLanguage(SubtitleTrack track, string language) =>
        (!string.IsNullOrWhiteSpace(track.Language) &&
         track.Language.Contains(language, StringComparison.OrdinalIgnoreCase)) ||
        track.Label.Contains(language, StringComparison.OrdinalIgnoreCase);

    private void OnAudioMenuOpening(object sender, object args)
    {
        AudioMenu.Items.Clear();
        var tracks = App.Playback.AudioTracks;
        var selected = App.Playback.SelectedAudioTrackIndex;

        if (tracks.Count == 0)
        {
            AudioMenu.Items.Add(new MenuFlyoutItem
            {
                Text = App.Playback.IsLoading ? "Finding audio tracks..." : "No audio track information",
                IsEnabled = false,
            });
            return;
        }

        foreach (var track in tracks)
        {
            var showLanguage = !string.IsNullOrWhiteSpace(track.Language) &&
                               !string.Equals(track.Language, track.Label, StringComparison.OrdinalIgnoreCase);
            var item = new MenuFlyoutItem
            {
                Text = showLanguage ? $"{track.Label}  ({track.Language})" : track.Label,
                Icon = track.Index == selected ? new FontIcon { Glyph = "\uE73E" } : null,
            };
            var index = track.Index;
            item.Click += (_, _) => App.Playback.SelectAudioTrack(index);
            AudioMenu.Items.Add(item);
        }
    }

    private void OnSourcesMenuOpening(object sender, object args)
    {
        SourcesMenu.Items.Clear();
        var sources = App.Playback.Sources;
        if (sources.Count == 0)
        {
            SourcesMenu.Items.Add(new MenuFlyoutItem
            {
                Text = App.Playback.IsLoading ? "Finding sources..." : "No sources found",
                IsEnabled = false,
            });
            return;
        }

        foreach (var source in sources)
        {
            var isCurrent = App.Playback.CurrentSource is { } current &&
                            string.Equals(current.Id, source.Id, StringComparison.Ordinal);
            var audio = source.AudioLanguages.Count > 0
                ? string.Join(", ", source.AudioLanguages)
                : source.AudioLanguage;
            var label = string.IsNullOrWhiteSpace(audio)
                ? $"{source.Name}  \u00B7  {source.QualityLabel}"
                : $"{source.Name}  \u00B7  {source.QualityLabel}  \u00B7  {audio}";
            var item = new MenuFlyoutItem
            {
                Text = label,
                Icon = isCurrent ? new FontIcon { Glyph = "\uE73E" } : null,
            };
            item.Click += async (_, _) => await App.Playback.SelectSourceAsync(source.Id);
            SourcesMenu.Items.Add(item);
        }

        SourcesMenu.Items.Add(new MenuFlyoutSeparator());
        var again = new MenuFlyoutItem { Text = "Search all sources again", Icon = new FontIcon { Glyph = "\uE72C" } };
        again.Click += async (_, _) => await App.Playback.PlayAsync(_request!, restart: true);
        SourcesMenu.Items.Add(again);
    }

    private void OnTheaterClick(object sender, RoutedEventArgs args)
    {
        if (!_fullScreen)
        {
            SetTheater(!_theater);
        }
    }

    private void SetTheater(bool enabled)
    {
        _theater = enabled;
        DetailsPanel.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        // The theater button's "on" glyph is the windowed arrow, so it never reads the same as
        // the full-screen button next to it.
        TheaterIcon.Glyph = enabled ? "\uE73F" : "\uE9A6";
        UpdatePlayerHeight();
    }

    public void ToggleFullScreen()
    {
        if (App.Shell is not { } shell)
        {
            return;
        }

        if (shell.IsFullScreen)
        {
            shell.ToggleFullScreen();
            _fullScreen = false;
            SetTheater(_theaterBeforeFullScreen);
            Scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            _theaterBeforeFullScreen = _theater;
            _fullScreen = true;
            shell.ToggleFullScreen();
            SetTheater(true);
            // A scrollbar over the film would give away the window frame.
            Scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }

        UpdateFullScreenButton();
        ApplyChromeLayout(ActualWidth);
        UpdatePlayerHeight();
    }

    /// <summary>The full-screen button promises the next click and shows it: whether it enters
    /// or leaves, the glyph and the label both change, so two look-alike buttons never appear.</summary>
    private void UpdateFullScreenButton()
    {
        FullScreenIcon.Glyph = _fullScreen ? "\uE73F" : "\uE740";
        var label = _fullScreen ? "Exit full screen" : "Full screen";
        ToolTipService.SetToolTip(FullScreenButton, $"{label} (F)");
        AutomationProperties.SetName(FullScreenButton, label);
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs args) => ToggleFullScreen();

    private void OnBackClick(object sender, RoutedEventArgs args)
    {
        if (App.Shell?.IsFullScreen == true)
        {
            ToggleFullScreen();
            return;
        }

        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        UpdatePlayerHeight();
        ApplyChromeLayout(args.NewSize.Width);
    }

    /// <summary>Under a narrow window the player keeps Play, the scrubber and the source picker;
    /// the volume slider, the source label and the secondary buttons step aside in that order.</summary>
    private void ApplyChromeLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var narrow = width < 720;
        var tight = width < 560;

        VolumeSlider.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        MuteButton.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        // Full screen has its own toggle; theater mode would only add a second exit button.
        TheaterButton.Visibility = (_fullScreen || tight) ? Visibility.Collapsed : Visibility.Visible;
        SourceLabel.Visibility = width < 640 ? Visibility.Collapsed : Visibility.Visible;

        AutoplayCard.Width = Math.Max(240, Math.Min(320, width - 32));
        SaveText.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;

        DetailsPanel.Margin = narrow ? new Thickness(20, 16, 20, 32) : new Thickness(36, 18, 36, 40);

        var stacked = width < 760;
        DetailsActionsColumn.Width = stacked ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(DetailsActions, stacked ? 0 : 1);
        Grid.SetRow(DetailsActions, stacked ? 1 : 0);
        DetailsActions.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(0);
    }

    private void UpdatePlayerHeight()
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        if (_fullScreen)
        {
            // Fill the window edge to edge: the app chrome above is gone, so no gap is left
            // for it.
            PlayerHost.Height = Math.Max(280, ActualHeight);
            return;
        }

        PlayerHost.Height = _theater
            ? Math.Max(280, ActualHeight - 8)
            : Math.Clamp(ActualWidth * 9 / 16, 280, 700);
    }

    private void OnSaveClick(object sender, RoutedEventArgs args)
    {
        if (_request is null)
        {
            return;
        }

        var item = ToMediaItem(_request);
        var saved = App.Library.ToggleSaved(item);
        UpdateSaveButton();
        App.Shell?.Note(saved
            ? $"Added \u201C{_request.Title}\u201D to Watch Later."
            : $"Removed \u201C{_request.Title}\u201D from Watch Later.");
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs args)
    {
        if (_request is null)
        {
            return;
        }

        DownloadButton.IsEnabled = false;
        try
        {
            await App.Downloads.EnqueueAsync(new DownloadRequest(
                _request.Identity,
                _request.Title,
                _request.EpisodeTitle,
                _request.PosterPath,
                _request.BackdropPath));
            App.Shell?.Note($"Download queued: {_request.DisplayTitle}.");
        }
        catch (DownloadException error)
        {
            App.Shell?.Note(error.Message, InfoBarSeverity.Warning, "Download");
        }
        catch (Exception error)
        {
            App.Shell?.Note(ErrorText.Describe(error), InfoBarSeverity.Error, "Download");
        }
        finally
        {
            DownloadButton.IsEnabled = true;
        }
    }

    private void OnGoToTitleClick(object sender, RoutedEventArgs args)
    {
        if (_request is not null)
        {
            Navigator.OpenMedia(ToMediaItem(_request));
        }
    }

    private async void OnUpNextClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not PlayableEpisode episode)
        {
            return;
        }

        var current = App.Playback.Current ?? _request;
        if (current is null)
        {
            return;
        }

        var next = current.ForEpisode(episode);
        _request = next;
        // Playing the next episode must not drop the film back to a windowed layout.
        if (!_fullScreen)
        {
            SetTheater(false);
        }
        await App.Playback.PlayAsync(next);
        UpdateRequestUi();
    }

    private void OnAutoplayNowClick(object sender, RoutedEventArgs args)
    {
        App.Playback.CancelAutoplay();
        _ = App.Playback.PlayNextAsync();
    }

    private void OnAutoplayCancelClick(object sender, RoutedEventArgs args) => App.Playback.CancelAutoplay();

    private void OnSkipBackAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        App.Playback.Skip(-10);
        args.Handled = true;
    }

    private void OnSkipForwardAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        App.Playback.Skip(10);
        args.Handled = true;
    }

    private void OnMuteAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        App.Playback.ToggleMute();
        args.Handled = true;
    }

    private void OnCaptionsAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        CaptionsButton.Flyout?.ShowAt(CaptionsButton);
        args.Handled = true;
    }

    private void OnFullScreenAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleFullScreen();
        args.Handled = true;
    }

    private void OnTheaterAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_fullScreen)
        {
            SetTheater(!_theater);
        }
        args.Handled = true;
    }

    private void OnEscapeAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (App.Shell?.IsFullScreen == true)
        {
            ToggleFullScreen();
            args.Handled = true;
            return;
        }

        if (_theater)
        {
            SetTheater(false);
            args.Handled = true;
            return;
        }

        if (Frame.CanGoBack)
        {
            Frame.GoBack();
            args.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : class
    {
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject container)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, container))
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }
}

