using MiruPlay.Windows.Models;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvEpisodeVersionsTests
{
    [Fact]
    public void RepresentativePrefersLatestInProgressThenLatestCompletedThenDefault()
    {
        var group = Group(
            Episode("bd", @"bd\01.mkv", number: 1),
            Episode("web", @"web\01.mkv", number: 1, watchedMs: 600_000, lastWatched: 20));

        Assert.Equal("web", TvEpisodeVersions.Representative(group).ProgressKey);
        Assert.Equal(1, TvEpisodeVersions.InitialChoiceIndex(group));
        Assert.False(TvEpisodeVersions.IsWatched(group));

        var completed = Group(
            Episode("bd", @"bd\01.mkv", number: 1),
            Episode("web", @"web\01.mkv", number: 1, watchedMs: 1_440_000, durationMs: 1_440_000, playCount: 1, lastWatched: 30));
        Assert.Equal("web", TvEpisodeVersions.Representative(completed).ProgressKey);
        Assert.Equal(1, TvEpisodeVersions.InitialChoiceIndex(completed));
        Assert.True(TvEpisodeVersions.IsWatched(completed));

        var untouched = Group(
            Episode("bd", @"bd\01.mkv", number: 1),
            Episode("web", @"web\01.mkv", number: 1));
        Assert.Equal("bd", TvEpisodeVersions.Representative(untouched).ProgressKey);
        Assert.Equal(0, TvEpisodeVersions.InitialChoiceIndex(untouched));
    }

    [Fact]
    public void LatestInProgressVersionWinsWhenSeveralHaveProgress()
    {
        var group = Group(
            Episode("bd", @"bd\01.mkv", number: 1, watchedMs: 300_000, lastWatched: 10),
            Episode("web", @"web\01.mkv", number: 1, watchedMs: 900_000, lastWatched: 40));
        Assert.Equal("web", TvEpisodeVersions.Representative(group).ProgressKey);
        Assert.Equal(1, TvEpisodeVersions.InitialChoiceIndex(group));
    }

    [Fact]
    public void ChoiceTextKeepsFileNameFolderBySourceAndPlaybackStatus()
    {
        var episode = Episode("web", @"S:\Anime\Show\WEB\Show - 01.mkv", number: 1, watchedMs: 720_000, lastWatched: 10);
        Assert.Equal(@"S:\Anime\Show\WEB", TvEpisodeVersions.ChoiceLocation(episode));
        var meta = TvEpisodeVersions.ChoiceMeta(episode);
        Assert.Contains("24 分钟", meta);
        Assert.Contains("已看 50%", meta);
        var group = Group(episode);
        var accessible = TvEpisodeVersions.ChoiceAccessibleName(group, episode);
        Assert.Contains("第 1 集", accessible);
        Assert.Contains("Show - 01.mkv", accessible);
        Assert.Contains("WEB", accessible);
    }

    [Fact]
    public void RemoteChoiceTextDecodesFolderAndFileNameWithoutLeakingQuery()
    {
        const string url = "https://dav.example.com:8443/dav/%E5%8A%A8%E6%BC%AB/Show/Season%201/Show%20-%2001.mkv?token=a%2Bb";
        var episode = Episode("remote", url, number: 1);

        Assert.Equal("https://dav.example.com:8443/dav/动漫/Show/Season 1", TvEpisodeVersions.ChoiceLocation(episode));
        var accessible = TvEpisodeVersions.ChoiceAccessibleName(Group(episode), episode);
        Assert.Contains("Show - 01.mkv", accessible);
        Assert.Contains("动漫", accessible);
        Assert.DoesNotContain("%E5", accessible, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%20", accessible, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", accessible, StringComparison.OrdinalIgnoreCase);
    }

    private static LibraryEpisodeGroup Group(params LibraryEpisode[] versions) => new(1, versions);

    private static LibraryEpisode Episode(string key, string path, int number, long watchedMs = 0, long durationMs = 1_440_000, int playCount = 0, long lastWatched = 0) =>
        new(1, key, key, 1, number, number, key, path, TimeSpan.FromMinutes(24), [])
        {
            WatchedPositionMs = watchedMs,
            WatchedDurationMs = durationMs,
            PlayCount = playCount,
            LastWatchedEpochMs = lastWatched,
        };
}
