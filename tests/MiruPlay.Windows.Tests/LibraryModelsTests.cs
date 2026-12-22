using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class LibraryModelsTests
{
    [Fact]
    public void SeriesGroupsEpisodesBySeasonAndVersionWithoutLosingOrder()
    {
        var series = new LibrarySeries(
            1,
            "series",
            "Frieren",
            null,
            "",
            2024,
            null,
            ["Fantasy", "Drama"],
            null,
            [
                Episode("s2-e1", 2, 1, "Season 2 01.mkv"),
                Episode("s1-e1-b", 1, 1, "1080p.mkv"),
                Episode("s1-e1-a", 1, 1, "720p.mkv"),
                Episode("s1-e2", 1, 2, "02.mkv"),
            ],
            [new LibraryExtra(8, 1, 1, 1, "PV", "pv.mkv", TimeSpan.FromMinutes(2))]);

        Assert.Equal([1, 2], series.Seasons.Select(season => season.Number));
        Assert.Equal([1, 2], series.Seasons[0].Groups.Select(group => group.Number));
        Assert.True(series.Seasons[0].Groups[0].HasVersions);
        Assert.Equal(["1080p.mkv", "720p.mkv"], series.Seasons[0].Groups[0].Versions.Select(item => item.MediaPath));
        Assert.Equal("2 个版本", series.Seasons[0].Groups[0].VersionText);
        Assert.Equal(3, series.EpisodeCount);
        Assert.Contains("3 集", series.MetadataLine);
        Assert.True(series.HasExtras);
        Assert.Equal("PV", series.Extras[0].DisplayTitle);
    }

    [Fact]
    public void SeriesRecentAndCompletionMetadataUsesEpisodeProgress()
    {
        var watched = Episode("watched", 1, 1, "01.mkv") with
        {
            WatchedPositionMs = 9_000,
            WatchedDurationMs = 10_000,
            LastWatchedEpochMs = 42,
        };
        var inProgress = Episode("progress", 1, 2, "02.mkv") with
        {
            WatchedPositionMs = 2_000,
            WatchedDurationMs = 10_000,
            LastWatchedEpochMs = 84,
        };
        var series = new LibrarySeries(1, "series", "Test", null, "", null, null, [], null, [watched, inProgress], []);

        Assert.Equal(84, series.LastWatchedEpochMs);
        Assert.Equal(1, series.CompletedEpisodeCount);
        Assert.Equal("1/2 集已看", series.CompletionText);
        Assert.Equal("继续", inProgress.PlayActionLabel);
    }

    [Fact]
    public void EpisodeCountAndCompletionCollapseVersionsAndExtras()
    {
        LibraryEpisode Watched(string id, double number, string path) =>
            Episode(id, 1, number, path) with
            {
                WatchedPositionMs = 9_500,
                WatchedDurationMs = 10_000,
                LastWatchedEpochMs = 42,
            };
        var series = new LibrarySeries(
            1, "series", "Test", null, "", 2026, null, [], null,
            [
                Watched("ep1-a", 1, "1080p.mkv"),
                Watched("ep1-b", 1, "720p.mkv"),
                Episode("ep2-a", 1, 2, "02a.mkv"),
                Episode("ep2-b", 1, 2, "02b.mkv"),
            ],
            [new LibraryExtra(8, 1, 1, 1, "PV", "pv.mkv", TimeSpan.FromMinutes(2))]);

        Assert.Equal(2, series.EpisodeCount);
        Assert.Equal(1, series.CompletedEpisodeCount);
        Assert.Equal("1/2 集已看", series.CompletionText);
        Assert.Contains("2 集", series.MetadataLine);
        Assert.DoesNotContain("4 集", series.MetadataLine);
    }

    [Fact]
    public void RemoteEpisodeDisplayNamesDecodeUrlEncodingWhilePlaybackPathStaysEncoded()
    {
        const string url = "https://dav.example.com/dav/%E5%8A%A8%E6%BC%AB/Season%201/%E7%AC%AC%2001%20%E9%9B%86.mkv?token=x";
        var episode = Episode("remote", 1, 1, url);

        Assert.Equal(url, episode.MediaPath);
        Assert.Equal("第 01 集.mkv", episode.FileName);
        Assert.Equal("第 01 集", episode.DisplayTitle);
        Assert.Equal("第 01 集", episode.VersionLabel);

        var titled = episode with { Title = "%E7%AC%AC%2001%20%E9%9B%86%20%E6%A0%87%E9%A2%98" };
        Assert.Equal("第 01 集 标题", titled.DisplayTitle);
        Assert.Equal("https://dav.example.com/dav/动漫/Season 1", MediaDisplayText.Location(url));

        var extra = new LibraryExtra(8, 1, 1, 1, "", url, TimeSpan.FromMinutes(2));
        Assert.Equal("第 01 集", extra.DisplayTitle);
    }

    private static LibraryEpisode Episode(string id, int season, double number, string path) =>
        new(id.GetHashCode(), id, id, season, number, number, "", path, TimeSpan.Zero, []);
}
