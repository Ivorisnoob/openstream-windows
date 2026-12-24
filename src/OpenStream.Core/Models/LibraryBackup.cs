namespace OpenStream.Core.Models;

/// <summary>Everything the library holds, in one file. Downloads and the TMDB key are not in it.</summary>
public sealed class LibraryBackup
{
    public string App { get; set; } = "OpenStream for Windows";

    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public List<SavedTitle> WatchLater { get; set; } = [];

    public List<WatchProgress> Progress { get; set; } = [];

    public List<HistoryEntry> History { get; set; } = [];
}
