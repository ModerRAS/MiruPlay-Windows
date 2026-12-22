using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvPresentationTests
{
    private static LibraryEpisode Episode(long id, int season, double number, long watchedMs, long durationMs, int playCount = 0) =>
        new(id, $"episode-{id}", $"progress-{id}", season, number, number, $"Episode {number}", $"C:/media/{id}.mkv",
            TimeSpan.FromMinutes(24), [])
        {
            WatchedPositionMs = watchedMs,
            WatchedDurationMs = durationMs,
            LastWatchedEpochMs = id,
            PlayCount = playCount,
        };

    private static LibrarySeries Series(params LibraryEpisode[] episodes) =>
        new(1, "series-1", "Test series", null, string.Empty, 2026, "2026-01-01", ["Action"], "C:/poster.jpg", episodes, []);

    [Fact]
    public void SeriesProgressUsesTheLatestInProgressEpisode()
    {
        var series = Series(
            Episode(1, 1, 1, 900_000, 1_440_000, 1),
            Episode(2, 1, 2, 300_000, 1_440_000, 1));
        var (percent, label, completed) = TvAppContext.SeriesProgress(series);
        Assert.Equal(2, series.Episodes.Count(episode => episode.IsInProgress));
        Assert.InRange(percent, 20, 21);
        Assert.False(completed);
        Assert.Equal("第 2 集", label);
    }

    [Fact]
    public void ResumeEpisodeFallsBackToFirstUnwatchedThenFirstEpisode()
    {
        var inProgress = Series(Episode(1, 1, 1, 60_000, 1_440_000), Episode(2, 1, 2, 0, 1_440_000));
        Assert.Equal(1, TvAppContext.ResumeEpisode(inProgress)?.Id);

        var unwatched = Series(Episode(3, 1, 1, 1_440_000, 1_440_000, 1), Episode(4, 1, 2, 0, 1_440_000));
        Assert.Equal(4, TvAppContext.ResumeEpisode(unwatched)?.Id);
        Assert.Equal(3, TvAppContext.FirstEpisode(unwatched)?.Id);
        Assert.Null(TvAppContext.FirstEpisode(Series()));
    }

    [Fact]
    public void EpisodeLabelFormattingMatchesTheDesignSpec()
    {
        Assert.Equal("0:00", TvPresentation.FormatTime(0));
        Assert.Equal("1:05", TvPresentation.FormatTime(65_000));
        Assert.Equal("1:01:05", TvPresentation.FormatTime(3_665_000));
        Assert.Equal("1.5x", TvPresentation.FormatSpeed(1.5));
        Assert.Equal("1x", TvPresentation.FormatSpeed(1));
    }

    [Theory]
    [InlineData("H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10", "H.264")]
    [InlineData("hevc / HEVC / H.265", "hevc")]
    [InlineData("AAC (LC)", "AAC (LC)")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void OsdTechnicalLabelUsesTheFriendlyFirstCodecAlias(string? codec, string expected)
    {
        Assert.Equal(expected, TvPresentation.ShortTechnicalLabel(codec));
    }

    [Fact]
    public void MetadataLineCombinesYearGenreEpisodeCountAndWatchedState()
    {
        var series = Series(Episode(1, 1, 1, 1_440_000, 1_440_000, 1));
        var line = TvPresentation.MetadataLine(series);
        Assert.Contains("2026", line);
        Assert.Contains("Action", line);
        Assert.Contains("1", line);
    }

    [Fact]
    public void OsdEpisodeLineDecodesRemoteNameOrEncodedTitle()
    {
        const string folder = "https://dav.example.com/dav/%E5%8A%A8%E6%BC%AB/Season%201";
        var url = $"{folder}/%E7%AC%AC%2001%20%E9%9B%86%20WEB.mkv?token=x";
        var remote = Episode(1, 1, 1, 0, 1_440_000) with
        {
            Title = "",
            MediaPath = url,
        };

        var fromPath = TvPresentation.EpisodeLine(remote);
        Assert.Equal("第 1 集  ·  第 01 集 WEB", fromPath);
        Assert.DoesNotContain("%E7", fromPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token=", fromPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(url, remote.MediaPath);

        var fromTitle = remote with { Title = "%E7%AC%AC%2001%20%E9%9B%86%20%E6%A0%87%E9%A2%98" };
        var titledLine = TvPresentation.EpisodeLine(fromTitle);
        Assert.Equal("第 1 集  ·  第 01 集 标题", titledLine);
        Assert.DoesNotContain("%E7", titledLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SeriesProgressAndCompletionUseLogicalEpisodesNotFileVersions()
    {
        var series = Series(
            Episode(1, 1, 1, 1_440_000, 1_440_000, 1),
            Episode(2, 1, 1, 1_440_000, 1_440_000, 1),
            Episode(3, 1, 2, 0, 1_440_000));

        Assert.Equal(2, series.EpisodeCount);
        Assert.Equal(1, series.CompletedEpisodeCount);
        var (_, label, completed) = TvAppContext.SeriesProgress(series);
        Assert.Equal(AppStrings.Get("tv.card.watched", 1, 2), label);
        Assert.False(completed);
        Assert.Contains("2 集", TvPresentation.MetadataLine(series));
        Assert.DoesNotContain("3 集", TvPresentation.MetadataLine(series));
    }

    [Fact]
    public void ProjectedProgressAndResumeUseTheVersionActuallyWatched()
    {
        const string episodeKey = "episode-1";
        var versionA = Episode(1, 1, 1, 0, 1_440_000) with
        {
            ProgressKey = episodeKey,
            MediaPath = @"C:\Library\A\01.mkv",
        };
        var versionB = Episode(2, 1, 1, 0, 1_440_000) with
        {
            ProgressKey = episodeKey,
            MediaPath = @"C:\Library\B\01.mkv",
        };
        var next = Episode(3, 1, 2, 0, 1_440_000) with
        {
            ProgressKey = "episode-2",
            MediaPath = @"C:\Library\A\02.mkv",
        };
        var series = Series(versionA, versionB, next);
        var progress = new Dictionary<string, PlaybackProgress>
        {
            [episodeKey] = new(episodeKey, 600_000, 1_440_000, 1_000, 1),
        };
        var playedVersions = new Dictionary<string, string>
        {
            [episodeKey] = versionB.MediaPath,
        };

        var projected = PlaybackProgressProjection.Apply([series], progress, playedVersions);
        var resolved = Assert.Single(projected);
        var resolvedA = resolved.Episodes.Single(item => item.Id == 1);
        var resolvedB = resolved.Episodes.Single(item => item.Id == 2);

        Assert.False(resolvedA.IsInProgress);
        Assert.Equal(0, resolvedA.WatchedPositionMs);
        Assert.True(resolvedB.IsInProgress);
        Assert.Equal(600_000, resolvedB.WatchedPositionMs);
        Assert.Equal(2, TvAppContext.ResumeEpisode(resolved)?.Id);
        var (percent, label, completed) = TvAppContext.SeriesProgress(resolved);
        Assert.InRange(percent, 41, 42);
        Assert.Equal("第 1 集", label);
        Assert.False(completed);
    }

    [Fact]
    public void OsdTransportAndOptionsUseCompactFluentGlyphs()
    {
        // Playing offers Pause as the next action; paused offers Play.
        Assert.Equal("\uE769", TvOsdPresentation.PlayPauseGlyph(isPaused: false));
        Assert.Equal("\uE768", TvOsdPresentation.PlayPauseGlyph(isPaused: true));
        Assert.Equal("\uE892", TvOsdPresentation.PreviousGlyph);
        Assert.Equal("\uE893", TvOsdPresentation.NextGlyph);
        // Segoe Fluent Icons' supplied double-triangle rewind / fast-forward pair.
        Assert.Equal("\uEB9E", TvOsdPresentation.SeekRewindGlyph);
        Assert.Equal("\uEB9D", TvOsdPresentation.SeekForwardGlyph);
        Assert.Equal("\uE7F0", TvOsdPresentation.CaptionsGlyph);
        Assert.Equal("\uE767", TvOsdPresentation.AudioGlyph);
        Assert.Equal("\uE946", TvOsdPresentation.InformationGlyph);
        Assert.All(new[]
        {
            TvOsdPresentation.PreviousGlyph, TvOsdPresentation.NextGlyph,
            TvOsdPresentation.SeekRewindGlyph, TvOsdPresentation.SeekForwardGlyph,
            TvOsdPresentation.PlayGlyph, TvOsdPresentation.PauseGlyph, TvOsdPresentation.CaptionsGlyph,
            TvOsdPresentation.AudioGlyph, TvOsdPresentation.InformationGlyph,
        }, glyph => Assert.Single(glyph));
    }
}
