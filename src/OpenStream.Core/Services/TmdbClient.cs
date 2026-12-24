using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OpenStream.Core.Models;

namespace OpenStream.Core.Services;

public enum CatalogKind
{
    PopularMovies,
    PopularSeries,
    TopRatedMovies,
    OnTheAir,
    TrendingAnime,
    AnimeMovies,
    CriticallyAcclaimed,
}

public enum SearchFilter
{
    All,
    Movies,
    Series,
}

public enum BrowseSort
{
    Popularity,
    Rating,
    Newest,
}

public sealed record SearchResultPage(IReadOnlyList<MediaItem> Items, int Page, int TotalPages);

public sealed record DiscoverResultPage(IReadOnlyList<MediaItem> Items, int Page, int TotalPages);

public sealed class TmdbException : Exception
{
    public TmdbException(string message, HttpStatusCode? status = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }

    public static string Describe(Exception error) => error switch
    {
        TmdbException tmdb => tmdb.Message,
        OperationCanceledException => "The request was cancelled.",
        HttpRequestException => "TMDB could not be reached. Check the connection and try again.",
        _ => "Something went wrong while talking to TMDB.",
    };
}

/// <summary>
/// The TMDB client: one key, the listener's language and region, a small memory cache and
/// a stale answer when the network is not there. No page talks to TMDB directly.
/// </summary>
public sealed class TmdbClient
{
    private const string BaseUrl = "https://api.themoviedb.org/3/";
    private const string DemoKey = "DEMO_KEY";

    private readonly HttpClient _http;
    private readonly SettingsStore _settings;
    private readonly SemaphoreSlim _gate = new(6, 6);
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private string _apiKey = "";

    public TmdbClient(SettingsStore settings)
    {
        _settings = settings;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenStream/0.1 (Windows; +https://github.com/Ivorisnoob/OpenStream)");
    }

    public string ApiKey => _apiKey;

    public bool UsingDemoKey => string.IsNullOrWhiteSpace(_apiKey) || string.Equals(_apiKey, DemoKey, StringComparison.Ordinal);

    public void Configure(string? apiKey)
    {
        var normalized = string.IsNullOrWhiteSpace(apiKey) ? DemoKey : apiKey.Trim();
        if (string.Equals(normalized, _apiKey, StringComparison.Ordinal))
        {
            return;
        }

        _apiKey = normalized;
        _cache.Clear();
    }

    public void ClearCache() => _cache.Clear();

    // Catalog -------------------------------------------------------------

    public async Task<IReadOnlyList<MediaItem>> GetTrendingAsync(CancellationToken cancellation = default)
    {
        var page = await GetAsync<TmdbPage<TmdbMediaDto>>(
            "trending/all/week",
            null,
            TimeSpan.FromHours(CacheHours),
            cancellation);
        return MapPage(page, null);
    }

    public Task<IReadOnlyList<MediaItem>> GetCatalogAsync(CatalogKind kind, CancellationToken cancellation = default)
    {
        var (path, query, fallback) = kind switch
        {
            CatalogKind.PopularMovies => ("movie/popular", null, MediaKind.Movie),
            CatalogKind.PopularSeries => ("tv/popular", null, MediaKind.Tv),
            CatalogKind.TopRatedMovies => ("movie/top_rated", null, MediaKind.Movie),
            CatalogKind.OnTheAir => ("tv/on_the_air", null, MediaKind.Tv),
            CatalogKind.TrendingAnime => ("discover/tv", new Dictionary<string, string>
            {
                ["with_genres"] = "16",
                ["with_original_language"] = "ja",
                ["sort_by"] = "popularity.desc",
                ["vote_count.gte"] = "25",
            }, MediaKind.Tv),
            CatalogKind.AnimeMovies => ("discover/movie", new Dictionary<string, string>
            {
                ["with_genres"] = "16",
                ["with_original_language"] = "ja",
                ["sort_by"] = "popularity.desc",
                ["vote_count.gte"] = "10",
            }, MediaKind.Movie),
            CatalogKind.CriticallyAcclaimed => ("discover/movie", new Dictionary<string, string>
            {
                ["sort_by"] = "vote_average.desc",
                ["vote_count.gte"] = "1000",
            }, MediaKind.Movie),
            _ => ("movie/popular", null, MediaKind.Movie),
        };

        return GetCatalogPageAsync(path, query, fallback, cancellation);
    }

    private async Task<IReadOnlyList<MediaItem>> GetCatalogPageAsync(
        string path,
        Dictionary<string, string>? query,
        MediaKind fallback,
        CancellationToken cancellation)
    {
        var page = await GetAsync<TmdbPage<TmdbMediaDto>>(
            path,
            query,
            TimeSpan.FromHours(CacheHours),
            cancellation);
        return MapPage(page, fallback);
    }

    // Search --------------------------------------------------------------

    public async Task<SearchResultPage> SearchAsync(
        string query,
        SearchFilter filter,
        int page = 1,
        CancellationToken cancellation = default)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return new SearchResultPage([], 1, 0);
        }

        var path = filter switch
        {
            SearchFilter.Movies => "search/movie",
            SearchFilter.Series => "search/tv",
            _ => "search/multi",
        };

        var parameters = new Dictionary<string, string>
        {
            ["query"] = trimmed,
            ["include_adult"] = "false",
            ["page"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
        };

        var result = await GetAsync<TmdbPage<TmdbMediaDto>>(
            path,
            parameters,
            TimeSpan.FromHours(Math.Min(CacheHours, 1)),
            cancellation);

        var items = MapPage(result, filter switch
        {
            SearchFilter.Movies => MediaKind.Movie,
            SearchFilter.Series => MediaKind.Tv,
            _ => null,
        });

        return new SearchResultPage(items, result.Page, result.TotalPages);
    }

    // Details -------------------------------------------------------------

    public async Task<MediaDetails> GetDetailsAsync(
        MediaKind kind,
        int id,
        CancellationToken cancellation = default)
    {
        var details = await GetAsync<TmdbDetailsDto>(
            $"{kind.Slug()}/{id}",
            new Dictionary<string, string>
            {
                ["append_to_response"] = "videos,credits,aggregate_credits,recommendations,external_ids",
                ["include_image_language"] = "en,null",
            },
            TimeSpan.FromHours(CacheHours),
            cancellation);

        return MapDetails(details, kind);
    }

    public async Task<Season> GetSeasonAsync(
        int tvId,
        int seasonNumber,
        CancellationToken cancellation = default)
    {
        var season = await GetAsync<TmdbSeasonDto>(
            $"tv/{tvId}/season/{seasonNumber}",
            null,
            TimeSpan.FromHours(CacheHours),
            cancellation);

        return MapSeason(season);
    }

    public async Task<PersonDetails> GetPersonAsync(int id, CancellationToken cancellation = default)
    {
        var person = await GetAsync<TmdbPersonDto>(
            $"person/{id}",
            new Dictionary<string, string> { ["append_to_response"] = "combined_credits" },
            TimeSpan.FromHours(CacheHours),
            cancellation);

        return MapPerson(person);
    }

    public async Task<IReadOnlyList<Genre>> GetGenresAsync(MediaKind kind, CancellationToken cancellation = default)
    {
        var response = await GetAsync<TmdbGenreListDto>(
            $"genre/{kind.Slug()}/list",
            null,
            TimeSpan.FromDays(1),
            cancellation);
        return response.Genres
            .Select(genre => new Genre(genre.Id, genre.Name))
            .OrderBy(genre => genre.Name, StringComparer.CurrentCulture)
            .ToArray();
    }

    public async Task<DiscoverResultPage> DiscoverAsync(
        MediaKind kind,
        int? genreId,
        BrowseSort sort,
        int page = 1,
        CancellationToken cancellation = default)
    {
        var query = new Dictionary<string, string>
        {
            ["include_adult"] = "false",
            ["page"] = Math.Max(1, page).ToString(CultureInfo.InvariantCulture),
            ["sort_by"] = sort switch
            {
                BrowseSort.Rating => "vote_average.desc",
                BrowseSort.Newest => kind == MediaKind.Movie ? "primary_release_date.desc" : "first_air_date.desc",
                _ => "popularity.desc",
            },
        };

        if (genreId is > 0)
        {
            query["with_genres"] = genreId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (sort == BrowseSort.Rating)
        {
            query["vote_count.gte"] = "300";
        }

        var response = await GetAsync<TmdbPage<TmdbMediaDto>>(
            $"discover/{kind.Slug()}",
            query,
            TimeSpan.FromHours(CacheHours),
            cancellation);

        return new DiscoverResultPage(MapPage(response, kind), response.Page, response.TotalPages);
    }

    // Transport -----------------------------------------------------------

    private int CacheHours => Math.Max(0, _settings.Current.MetadataCacheHours);

    private async Task<T> GetAsync<T>(
        string path,
        Dictionary<string, string>? query,
        TimeSpan ttl,
        CancellationToken cancellation)
    {
        var language = _settings.Current.Language;
        var region = _settings.EffectiveRegion;
        var parameters = new Dictionary<string, string>(query ?? []);
        parameters.TryAdd("language", language);
        if (path.StartsWith("discover/", StringComparison.OrdinalIgnoreCase))
        {
            parameters.TryAdd("region", region);
        }

        var cacheKey = BuildCacheKey(path, parameters);
        if (ttl > TimeSpan.Zero && _cache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.Fetched < ttl &&
            cached.Value is T fresh)
        {
            return fresh;
        }

        try
        {
            var value = await FetchAsync<T>(path, parameters, cancellation);
            if (ttl > TimeSpan.Zero)
            {
                _cache[cacheKey] = new CacheEntry(value!, DateTimeOffset.UtcNow);
                TrimCache();
            }

            return value;
        }
        catch (Exception error) when (error is TmdbException or HttpRequestException or JsonException)
        {
            // A stale answer is better than an empty page when TMDB is briefly unreachable.
            if (_cache.TryGetValue(cacheKey, out var stale) && stale.Value is T fallback)
            {
                return fallback;
            }

            throw error is TmdbException
                ? error
                : new TmdbException(TmdbException.Describe(error), null, error);
        }
    }

    private async Task<T> FetchAsync<T>(
        string path,
        Dictionary<string, string> parameters,
        CancellationToken cancellation)
    {
        var key = string.IsNullOrWhiteSpace(_apiKey) ? DemoKey : _apiKey;
        var query = new Dictionary<string, string>(parameters);
        if (!key.StartsWith("eyJ", StringComparison.Ordinal))
        {
            query["api_key"] = key;
        }

        var requestUri = new Uri(_http.BaseAddress!, BuildUri(path, query));
        HttpResponseMessage response;
        await _gate.WaitAsync(cancellation);
        try
        {
            response = await SendWithRetryAsync(requestUri, key, cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellation);
                var status = response.StatusCode;
                // Authentication and rate limiting get our explanation, not TMDB's terse one.
                var message = status is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests
                    ? DescribeStatus(status)
                    : ReadError(body) ?? DescribeStatus(status);
                response.Dispose();
                throw new TmdbException(message, status);
            }

            var json = await response.Content.ReadAsStringAsync(cancellation);
            response.Dispose();
            return JsonSerializer.Deserialize<T>(json, JsonFile.Api)
                ?? throw new TmdbException("TMDB returned an empty answer.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Uri requestUri,
        string key,
        CancellationToken cancellation)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            if (key.StartsWith("eyJ", StringComparison.Ordinal))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 2)
            {
                return response;
            }

            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
            response.Dispose();
            await Task.Delay(wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait, cancellation);
        }
    }

    private static string BuildUri(string path, Dictionary<string, string> parameters)
    {
        var query = string.Join("&", parameters.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return path.TrimStart('/') + (query.Length > 0 ? "?" + query : "");
    }

    private static string BuildCacheKey(string path, Dictionary<string, string> parameters) =>
        path + "?" + string.Join("&", parameters
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));

    private void TrimCache()
    {
        if (_cache.Count <= 600)
        {
            return;
        }

        foreach (var entry in _cache.OrderBy(pair => pair.Value.Fetched).Take(_cache.Count - 500))
        {
            _cache.TryRemove(entry.Key, out _);
        }
    }

    private static string? ReadError(string body)
    {
        try
        {
            var error = JsonSerializer.Deserialize<TmdbErrorDto>(body, JsonFile.Api);
            return string.IsNullOrWhiteSpace(error?.StatusMessage) ? null : error.StatusMessage;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string DescribeStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "TMDB rejected the API key. Add your own key in Settings, under Metadata.",
        HttpStatusCode.NotFound => "TMDB could not find that title.",
        HttpStatusCode.TooManyRequests => "TMDB is rate limiting this app. Add your own API key in Settings, or try again shortly.",
        _ => $"TMDB returned HTTP {(int)status} ({status}).",
    };

    // Mapping -------------------------------------------------------------

    private static IReadOnlyList<MediaItem> MapPage(TmdbPage<TmdbMediaDto> page, MediaKind? fallback) =>
        page.Results
            .Select(item => MapMedia(item, fallback))
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();

    private static MediaItem? MapMedia(TmdbMediaDto dto, MediaKind? fallback)
    {
        if (string.Equals(dto.MediaType, "person", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var kind = MediaKindExtensions.TryParse(dto.MediaType, out var parsed)
            ? parsed
            : fallback ?? MediaKind.Movie;

        var title = FirstNonEmpty(dto.Title, dto.Name);
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return new MediaItem
        {
            Id = dto.Id,
            Kind = kind,
            Title = title,
            OriginalTitle = FirstNonEmpty(dto.OriginalTitle, dto.OriginalName),
            Overview = dto.Overview,
            PosterPath = dto.PosterPath,
            BackdropPath = dto.BackdropPath,
            AirDate = ParseDate(FirstNonEmpty(dto.ReleaseDate, dto.FirstAirDate)),
            VoteAverage = dto.VoteAverage,
            VoteCount = dto.VoteCount,
            GenreIds = dto.GenreIds?.ToArray() ?? [],
            OriginalLanguage = dto.OriginalLanguage,
            Popularity = dto.Popularity,
        };
    }

    private static MediaDetails MapDetails(TmdbDetailsDto dto, MediaKind kind)
    {
        var title = FirstNonEmpty(dto.Title, dto.Name) ?? "";
        var credits = dto.AggregateCredits?.Cast.Count > 0 ? dto.AggregateCredits : dto.Credits;

        return new MediaDetails
        {
            Id = dto.Id,
            Kind = kind,
            Title = title,
            OriginalTitle = FirstNonEmpty(dto.OriginalTitle, dto.OriginalName),
            Tagline = dto.Tagline,
            Overview = dto.Overview,
            PosterPath = dto.PosterPath,
            BackdropPath = dto.BackdropPath,
            AirDate = ParseDate(FirstNonEmpty(dto.ReleaseDate, dto.FirstAirDate)),
            VoteAverage = dto.VoteAverage,
            VoteCount = dto.VoteCount,
            RuntimeMinutes = dto.Runtime ?? dto.EpisodeRunTime?.FirstOrDefault(),
            NumberOfSeasons = dto.NumberOfSeasons,
            NumberOfEpisodes = dto.NumberOfEpisodes,
            Status = dto.Status,
            Homepage = dto.Homepage,
            ImdbId = dto.ExternalIds?.ImdbId,
            OriginalLanguage = dto.OriginalLanguage,
            NextEpisode = MapAiring(dto.NextEpisodeToAir),
            LastEpisode = MapAiring(dto.LastEpisodeToAir),
            Genres = dto.Genres?.Select(genre => new Genre(genre.Id, genre.Name)).ToArray() ?? [],
            Seasons = dto.Seasons?
                .Where(season => season.SeasonNumber >= 0)
                .Select(MapSeasonSummary)
                .ToArray() ?? [],
            Cast = credits?.Cast
                .Where(cast => !string.IsNullOrWhiteSpace(cast.Name))
                .Select(cast => new CastMember
                {
                    Id = cast.Id,
                    Name = cast.Name,
                    Character = FirstNonEmpty(cast.Character, cast.Roles?.FirstOrDefault()?.Character),
                    ProfilePath = cast.ProfilePath,
                    Order = cast.Order,
                })
                .ToArray() ?? [],
            Videos = dto.Videos?.Results
                .Where(video => !string.IsNullOrWhiteSpace(video.Key))
                .Select(video => new VideoClip
                {
                    Key = video.Key,
                    Name = video.Name,
                    Site = video.Site,
                    Type = video.Type,
                    Official = video.Official,
                })
                .ToArray() ?? [],
            Recommendations = dto.Recommendations is null
                ? []
                : MapPage(dto.Recommendations, kind).Take(20).ToArray(),
        };
    }

    private static Episode? MapAiring(TmdbEpisodeDto? dto) => dto is null ? null : new Episode
    {
        Id = dto.Id,
        Name = dto.Name ?? "",
        StillPath = dto.StillPath,
        EpisodeNumber = dto.EpisodeNumber,
        SeasonNumber = dto.SeasonNumber,
        AirDate = ParseDate(dto.AirDate),
    };

    private static Season MapSeasonSummary(TmdbSeasonDto season) => new()
    {
        Id = season.Id,
        Name = string.IsNullOrWhiteSpace(season.Name) ? $"Season {season.SeasonNumber}" : season.Name,
        Overview = season.Overview,
        PosterPath = season.PosterPath,
        SeasonNumber = season.SeasonNumber,
        EpisodeCount = season.EpisodeCount,
        AirDate = ParseDate(season.AirDate),
    };

    private static Season MapSeason(TmdbSeasonDto season) => new()
    {
        Id = season.Id,
        Name = string.IsNullOrWhiteSpace(season.Name) ? $"Season {season.SeasonNumber}" : season.Name,
        Overview = season.Overview,
        PosterPath = season.PosterPath,
        SeasonNumber = season.SeasonNumber,
        EpisodeCount = season.EpisodeCount > 0 ? season.EpisodeCount : season.Episodes?.Count ?? 0,
        AirDate = ParseDate(season.AirDate),
        Episodes = season.Episodes?
            .Where(episode => episode.EpisodeNumber > 0)
            .Select(episode => new Episode
            {
                Id = episode.Id,
                Name = string.IsNullOrWhiteSpace(episode.Name) ? $"Episode {episode.EpisodeNumber}" : episode.Name,
                Overview = episode.Overview,
                StillPath = episode.StillPath,
                EpisodeNumber = episode.EpisodeNumber,
                SeasonNumber = episode.SeasonNumber,
                AirDate = ParseDate(episode.AirDate),
                RuntimeMinutes = episode.Runtime,
                VoteAverage = episode.VoteAverage,
            })
            .ToArray() ?? [],
    };

    private static PersonDetails MapPerson(TmdbPersonDto person)
    {
        var credits = person.CombinedCredits?.Cast ?? [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mapped = new List<PersonCredit>();

        foreach (var credit in credits)
        {
            var media = MapMedia(credit, null);
            if (media is null || !seen.Add(media.Key))
            {
                continue;
            }

            mapped.Add(new PersonCredit(media, credit.Character));
        }

        return new PersonDetails
        {
            Id = person.Id,
            Name = person.Name,
            Biography = person.Biography,
            Birthday = person.Birthday,
            Deathday = person.Deathday,
            PlaceOfBirth = person.PlaceOfBirth,
            KnownForDepartment = person.KnownForDepartment,
            ProfilePath = person.ProfilePath,
            Credits = mapped
                .OrderByDescending(credit => credit.Media.Popularity)
                .ThenByDescending(credit => credit.Media.VoteAverage)
                .Take(30)
                .ToArray(),
        };
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private sealed record CacheEntry(object Value, DateTimeOffset Fetched);
}
