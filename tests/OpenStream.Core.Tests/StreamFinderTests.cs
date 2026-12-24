using OpenStream.Core.Models;
using OpenStream.Core.Services;

namespace OpenStream.Core.Tests;

public sealed class StreamFinderTests
{
    private static readonly MediaIdentity Film = new() { Kind = MediaKind.Movie, TmdbId = 1, Season = 0, Episode = 0 };
    private static readonly StreamWish Wish = new(1080, null);
    private static readonly HashSet<string> Nothing = [];

    [Fact]
    public async Task ADeadBestLinkIsSkippedWithoutAnyoneNoticing()
    {
        var finder = Finder([Source("page", 1080), Source("video", 720)], dead: ["page"]);

        Assert.Equal("video", (await finder.Get(Film).NextAsync(Wish, Nothing, default))!.Id);
    }

    [Fact]
    public async Task FailingOverNeverRepeatsALinkAndEndsWithNothing()
    {
        var search = Finder([Source("a", 1080), Source("b", 720)]).Get(Film);
        var tried = new HashSet<string>();
        var order = new List<string>();
        while (await search.NextAsync(Wish, tried, default) is { } next)
        {
            order.Add(next.Id);
            tried.Add(next.Url);
        }

        Assert.Equal(["a", "b"], order);
    }

    [Fact]
    public async Task ASlowSourceDoesNotHoldUpTheFilm()
    {
        var slow = new TaskCompletionSource<StreamResolution>();
        var finder = new StreamFinder(
            (_, _, progress) =>
            {
                progress!(new StreamResolution { Sources = [Source("quick", 1080)] });
                return slow.Task;
            },
            (_, _) => Task.FromResult(StreamHealth.Playable));

        var pick = await finder.Get(Film).NextAsync(Wish, Nothing, default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("quick", pick!.Id);
    }

    [Fact]
    public async Task WaitsForTheSlowSourceWhenTheQuickOneIsDead()
    {
        var slow = new TaskCompletionSource<StreamResolution>();
        var finder = new StreamFinder(
            (_, _, progress) =>
            {
                progress!(new StreamResolution { Sources = [Source("quick", 1080)] });
                return slow.Task;
            },
            (source, _) => Task.FromResult(source.Id == "quick" ? StreamHealth.Dead : StreamHealth.Playable));

        var pick = finder.Get(Film).NextAsync(Wish, Nothing, default);
        slow.SetResult(new StreamResolution { Sources = [Source("quick", 1080), Source("late", 720)] });

        Assert.Equal("late", (await pick.WaitAsync(TimeSpan.FromSeconds(10)))!.Id);
    }

    [Fact]
    public async Task PlayJoinsTheSearchThatTheTitlePageStarted()
    {
        var asked = 0;
        var finder = new StreamFinder(
            (_, _, _) =>
            {
                Interlocked.Increment(ref asked);
                return Task.FromResult(new StreamResolution { Sources = [Source("a", 1080)] });
            },
            (_, _) => Task.FromResult(StreamHealth.Playable));

        await finder.WarmAsync(Film, Wish);
        await finder.Get(Film).NextAsync(Wish, Nothing, default);

        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task ASearchThatFoundNothingIsNotRemembered()
    {
        var asked = 0;
        var finder = new StreamFinder(
            (_, _, _) => Task.FromResult(++asked == 1
                ? new StreamResolution()
                : new StreamResolution { Sources = [Source("a", 1080)] }),
            (_, _) => Task.FromResult(StreamHealth.Playable));

        Assert.Null(await finder.Get(Film).NextAsync(Wish, Nothing, default));
        Assert.NotNull(await finder.Get(Film).NextAsync(Wish, Nothing, default));
    }

    [Fact]
    public async Task AChosenQualityWinsOverTheCap()
    {
        var finder = Finder([Source("hd", 1080), Source("uhd", 2160)]);

        Assert.Equal("uhd", (await finder.Get(Film).NextAsync(Wish with { ExactHeight = 2160 }, Nothing, default))!.Id);
    }

    private static StreamFinder Finder(StreamSource[] sources, string[]? dead = null) => new(
        (_, _, _) => Task.FromResult(new StreamResolution { Sources = sources }),
        (source, _) => Task.FromResult(dead?.Contains(source.Id) == true ? StreamHealth.Dead : StreamHealth.Playable));

    private static StreamSource Source(string id, int height) => new() { Id = id, Url = "https://x.test/" + id, Height = height };
}
