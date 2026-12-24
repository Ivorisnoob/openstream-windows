using Windows.Media;
using Windows.Storage.Streams;

namespace OpenStream.Playback;

/// <summary>The film in Windows' own media controls: keyboard and headset keys, the volume
/// flyout and the lock screen.</summary>
internal sealed class MediaKeys
{
    private readonly SystemMediaTransportControls? _controls;
    private string? _shown;

    public MediaKeys(nint window, Action<SystemMediaTransportControlsButton> pressed, Action<double> seek)
    {
        try
        {
            _controls = SystemMediaTransportControlsInterop.GetForWindow(window);
            _controls.IsEnabled = false;
            _controls.IsPlayEnabled = _controls.IsPauseEnabled = _controls.IsStopEnabled = true;
            _controls.IsFastForwardEnabled = _controls.IsRewindEnabled = true;
            _controls.ButtonPressed += (_, args) => pressed(args.Button);
            _controls.PlaybackPositionChangeRequested += (_, args) => seek(args.RequestedPlaybackPosition.TotalSeconds);
        }
        catch (Exception error)
        {
            // Media keys are an extra. The film plays without them.
            App.WriteError("media keys", error);
        }
    }

    public void Update(PlaybackRequest? request, string? art, bool playing, double position, double duration)
    {
        if (_controls is null)
        {
            return;
        }

        try
        {
            if (request is null)
            {
                _shown = null;
                _controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                _controls.IsEnabled = false;
                return;
            }

            _controls.IsEnabled = true;
            _controls.IsNextEnabled = request.NextEpisode is not null;
            _controls.PlaybackStatus = playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
            if (_shown != request.Key)
            {
                _shown = request.Key;
                var display = _controls.DisplayUpdater;
                display.ClearAll();
                display.Type = MediaPlaybackType.Video;
                display.VideoProperties.Title = request.Title;
                display.VideoProperties.Subtitle = request.EpisodeLine;
                if (art is not null)
                {
                    display.Thumbnail = RandomAccessStreamReference.CreateFromUri(new Uri(art));
                }

                display.Update();
            }

            if (duration > 0)
            {
                _controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
                {
                    EndTime = TimeSpan.FromSeconds(duration),
                    MaxSeekTime = TimeSpan.FromSeconds(duration),
                    Position = TimeSpan.FromSeconds(Math.Clamp(position, 0, duration)),
                });
            }
        }
        catch (Exception)
        {
        }
    }
}
