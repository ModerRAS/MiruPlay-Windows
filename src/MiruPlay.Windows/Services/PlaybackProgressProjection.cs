using MiruPlay.Windows.Models;

namespace MiruPlay.Windows.Services;

/// <summary>
/// Projects shared logical-episode progress rows onto concrete media versions.
/// MLIP groups every version under one episode progress key, so without the
/// recorded played version all versions would receive the same progress and
/// Continue/Resume would pick the first path instead of the one actually watched.
/// </summary>
public static class PlaybackProgressProjection
{
    public static IReadOnlyList<LibrarySeries> Apply(
        IReadOnlyList<LibrarySeries> series,
        IReadOnlyDictionary<string, PlaybackProgress> progressByEpisode,
        IReadOnlyDictionary<string, string>? lastPlayedVersions = null)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(progressByEpisode);
        return series.Select(item => item with
        {
            Episodes = ApplyEpisodes(item.Episodes, progressByEpisode, lastPlayedVersions),
        }).ToList();
    }

    public static IReadOnlyList<LibraryEpisode> ApplyEpisodes(
        IReadOnlyList<LibraryEpisode> episodes,
        IReadOnlyDictionary<string, PlaybackProgress> progressByEpisode,
        IReadOnlyDictionary<string, string>? lastPlayedVersions = null)
    {
        var preferredPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lastPlayedVersions is not null)
        {
            foreach (var (episodeKey, versionPath) in lastPlayedVersions)
            {
                if (string.IsNullOrEmpty(versionPath)) continue;
                if (episodes.Any(episode => episode.ProgressKey == episodeKey &&
                        string.Equals(episode.MediaPath, versionPath, StringComparison.Ordinal)))
                    preferredPaths[episodeKey] = versionPath;
            }
        }

        return episodes.Select(episode =>
        {
            if (!progressByEpisode.TryGetValue(episode.ProgressKey, out var progress))
                return ResetProgress(episode);
            if (preferredPaths.TryGetValue(episode.ProgressKey, out var preferred) &&
                !string.Equals(episode.MediaPath, preferred, StringComparison.Ordinal))
                return ResetProgress(episode);
            return episode with
            {
                WatchedPositionMs = progress.PositionMs,
                WatchedDurationMs = progress.DurationMs,
                LastWatchedEpochMs = progress.LastWatchedEpochMs,
                PlayCount = progress.PlayCount,
            };
        }).ToList();
    }

    private static LibraryEpisode ResetProgress(LibraryEpisode episode) => episode with
    {
        WatchedPositionMs = 0,
        WatchedDurationMs = 0,
        LastWatchedEpochMs = 0,
        PlayCount = 0,
    };
}
