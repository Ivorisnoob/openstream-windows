using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

public sealed record DownloadRequest(
    MediaIdentity Identity,
    string Title,
    string? EpisodeTitle,
    string? PosterPath,
    string? BackdropPath,
    StreamSource? Source = null);

public sealed class DownloadException : Exception
{
    public DownloadException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// A small, honest download queue: direct files are written to disk, resumed with a Range
/// request and played from the file. HLS is not silently half-downloaded.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private readonly object _gate = new();
    private readonly SettingsStore _settings;
    private readonly StreamResolver _resolver;
    private readonly HttpClient _http;
    private readonly List<DownloadEntry> _entries;
    private CancellationTokenSource? _activeCancellation;
    private string? _activeId;
    private Task? _worker;
    private bool _disposed;

    public DownloadManager(SettingsStore settings, StreamResolver resolver)
    {
        _settings = settings;
        _resolver = resolver;
        DataPaths.EnsureCreated();
        _entries = JsonFile.Load(DataPaths.DownloadsFile, () => new List<DownloadEntry>());
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.State == DownloadState.Downloading || entry.State == DownloadState.Queued)
                {
                    entry.State = DownloadState.Paused;
                }

                if (entry.State == DownloadState.Completed && !File.Exists(entry.FilePath))
                {
                    entry.State = DownloadState.Failed;
                    entry.Error = "The file is no longer on this PC.";
                }
            }

            Save();
        }

        StartWorker();
    }

    public event Action? Changed;

    public IReadOnlyList<DownloadEntry> Downloads
    {
        get
        {
            lock (_gate)
            {
                return _entries
                    .OrderByDescending(entry => entry.CreatedAt)
                    .ToArray();
            }
        }
    }

    public DownloadEntry? Find(string key)
    {
        lock (_gate)
        {
            return _entries.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        }
    }

    public async Task<DownloadEntry> EnqueueAsync(DownloadRequest request, CancellationToken cancellation = default)
    {
        var existing = Find(request.Identity.Key);
        if (existing is not null && existing.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Completed)
        {
            return existing;
        }

        var source = request.Source ?? await ResolveSourceAsync(request.Identity, cancellation);
        var extension = ExtensionOf(source.Url);
        var entry = new DownloadEntry
        {
            Key = request.Identity.Key,
            Kind = request.Identity.Kind,
            TmdbId = request.Identity.TmdbId,
            Season = request.Identity.Season,
            Episode = request.Identity.Episode,
            Title = request.Title,
            EpisodeTitle = request.EpisodeTitle,
            PosterPath = request.PosterPath,
            BackdropPath = request.BackdropPath,
            Url = source.Url,
            Headers = new Dictionary<string, string>(source.Headers, StringComparer.OrdinalIgnoreCase),
            FilePath = Path.Combine(DataPaths.DownloadsFolder, SafeFileName($"{request.Title}-{request.Identity.Key}{extension}")),
            State = DownloadState.Queued,
            TotalBytes = 0,
            DownloadedBytes = 0,
        };

        lock (_gate)
        {
            var old = _entries.FindIndex(item => string.Equals(item.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
            if (old >= 0)
            {
                var previous = _entries[old];
                if (previous.State == DownloadState.Completed && File.Exists(previous.FilePath))
                {
                    return previous;
                }

                TryDelete(previous.FilePath + ".part");
                _entries.RemoveAt(old);
            }

            _entries.Insert(0, entry);
            Save();
        }

        Changed?.Invoke();
        StartWorker();
        return entry;
    }

    public void Pause(string id)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Id == id);
            if (entry is null || entry.State != DownloadState.Downloading)
            {
                return;
            }

            entry.State = DownloadState.Paused;
            _activeCancellation?.Cancel();
            Save();
        }

        Changed?.Invoke();
    }

    public void Resume(string id)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Id == id);
            if (entry is null || entry.State is not (DownloadState.Paused or DownloadState.Failed))
            {
                return;
            }

            entry.State = DownloadState.Queued;
            entry.Error = null;
            Save();
        }

        Changed?.Invoke();
        StartWorker();
    }

    public void Retry(string id) => Resume(id);

    public void Remove(string id)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(item => item.Id == id);
            if (entry is null)
            {
                return;
            }

            if (_activeId == id)
            {
                _activeCancellation?.Cancel();
            }

            TryDelete(entry.FilePath);
            TryDelete(entry.FilePath + ".part");
            _entries.Remove(entry);
            Save();
        }

        Changed?.Invoke();
    }

    public void ClearCompleted()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Where(item => item.State == DownloadState.Completed).ToArray())
            {
                TryDelete(entry.FilePath);
                _entries.Remove(entry);
            }

            Save();
        }

        Changed?.Invoke();
    }

    private async Task<StreamSource> ResolveSourceAsync(MediaIdentity identity, CancellationToken cancellation)
    {
        var resolution = await _resolver.ResolveAsync(identity, cancellation);
        var settings = _settings.Current;
        var files = resolution.Ranked(settings.StreamQualityCap, settings.PreferredAudioLanguage)
            .Where(item => item.IsDownloadable && !item.IsHls)
            .ToArray();
        foreach (var source in files)
        {
            if (await _resolver.Probe.CheckAsync(source, cancellation) == StreamHealth.Playable)
            {
                return source;
            }
        }

        throw new DownloadException(resolution.Sources.Count == 0
            ? "No source could be found for this title."
            : files.Length == 0
                ? "This title's streams are adaptive only. Downloads need a direct file source."
                : "Every file link for this title is dead right now. Try again later.");
    }

    private void StartWorker()
    {
        lock (_gate)
        {
            if (_disposed || (_worker is { IsCompleted: false }))
            {
                return;
            }

            _worker = Task.Run(ProcessQueueAsync);
        }
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            DownloadEntry? next;
            CancellationToken token;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                next = _entries
                    .Where(entry => entry.State == DownloadState.Queued)
                    .OrderBy(entry => entry.CreatedAt)
                    .FirstOrDefault();
                if (next is null)
                {
                    _worker = null;
                    return;
                }

                next.State = DownloadState.Downloading;
                _activeId = next.Id;
                _activeCancellation = new CancellationTokenSource();
                token = _activeCancellation.Token;
                Save();
            }

            Changed?.Invoke();
            try
            {
                await DownloadFileAsync(next, token);
                lock (_gate)
                {
                    next.State = DownloadState.Completed;
                    next.DownloadedBytes = next.TotalBytes > 0 ? next.TotalBytes : next.DownloadedBytes;
                    next.Error = null;
                    Save();
                }
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    if (next.State == DownloadState.Downloading)
                    {
                        next.State = DownloadState.Paused;
                    }

                    Save();
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    next.State = DownloadState.Failed;
                    next.Error = error is DownloadException ? error.Message : "The download stopped: " + error.Message;
                    Save();
                }
            }
            finally
            {
                lock (_gate)
                {
                    _activeId = null;
                    _activeCancellation?.Dispose();
                    _activeCancellation = null;
                }

                Changed?.Invoke();
            }
        }
    }

    private async Task DownloadFileAsync(DownloadEntry entry, CancellationToken cancellation)
    {
        Directory.CreateDirectory(DataPaths.DownloadsFolder);
        var part = entry.FilePath + ".part";
        var existing = File.Exists(part) ? new FileInfo(part).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, entry.Url);
        foreach (var header in entry.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode)
        {
            throw new DownloadException($"The server returned HTTP {(int)response.StatusCode}.");
        }

        // A link that expired often answers 200 with a web page. That must never become the film.
        if (response.Content.Headers.ContentType?.MediaType is { } type &&
            type.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadException("The link has expired. Remove this download and start it again.");
        }

        var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append)
        {
            existing = 0;
            TryDelete(part);
        }

        var total = response.Content.Headers.ContentLength ?? 0;
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(part))!).AvailableFreeSpace;
        if (total > 0 && free < total + (500L * 1024 * 1024))
        {
            throw new DownloadException(
                $"Not enough space. This needs {DownloadEntry.FormatBytes(total)} and {DownloadEntry.FormatBytes(free)} is free.");
        }

        lock (_gate)
        {
            entry.TotalBytes = total > 0 ? total + existing : 0;
            entry.DownloadedBytes = existing;
            Save();
        }

        Changed?.Invoke();
        await using var input = await response.Content.ReadAsStreamAsync(cancellation);
        await using var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true);

        var buffer = new byte[128 * 1024];
        var stopwatch = Stopwatch.StartNew();
        long lastReport = 0;

        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellation);
            if (read <= 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
            entry.DownloadedBytes += read;

            if (stopwatch.ElapsedMilliseconds - lastReport >= 300)
            {
                lastReport = stopwatch.ElapsedMilliseconds;
                lock (_gate)
                {
                    Save();
                }

                Changed?.Invoke();
            }
        }

        await output.FlushAsync(cancellation);
        output.Close();

        if (total > 0 && entry.DownloadedBytes < total + existing)
        {
            throw new DownloadException("The connection dropped before the file was complete. Resume to carry on.");
        }

        lock (_gate)
        {
            entry.TotalBytes = entry.DownloadedBytes;
            Save();
        }

        if (File.Exists(entry.FilePath))
        {
            TryDelete(entry.FilePath);
        }

        File.Move(part, entry.FilePath, true);
    }

    private void Save()
    {
        JsonFile.Save(DataPaths.DownloadsFile, _entries);
    }

    private static string ExtensionOf(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath;
            var extension = Path.GetExtension(path);
            return extension.Length is > 1 and <= 5 && extension[1..].All(char.IsLetterOrDigit)
                ? extension.ToLowerInvariant()
                : ".mp4";
        }
        catch (UriFormatException)
        {
            return ".mp4";
        }
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        if (text.Length > 140)
        {
            text = text[..140];
        }

        return text.Trim();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _activeCancellation?.Cancel();
            _activeCancellation?.Dispose();
            _activeCancellation = null;
        }

        _http.Dispose();
    }
}

