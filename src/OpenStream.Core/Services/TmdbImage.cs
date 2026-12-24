namespace OpenStream.Core.Services;

/// <summary>TMDB stores a path, not a URL. Ask for the size actually drawn.</summary>
public static class TmdbImage
{
    private const string Base = "https://image.tmdb.org/t/p/";

    public static string? Poster(string? path, int width = 500) => Build(path, $"w{width}");

    public static string? Backdrop(string? path, int width = 1280) => Build(path, $"w{width}");

    public static string? Profile(string? path, int width = 185) => Build(path, $"w{width}");

    public static string? Still(string? path, int width = 300) => Build(path, $"w{width}");

    public static string? Original(string? path) => Build(path, "original");

    private static string? Build(string? path, string size)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        return $"{Base}{size}{path}";
    }
}
