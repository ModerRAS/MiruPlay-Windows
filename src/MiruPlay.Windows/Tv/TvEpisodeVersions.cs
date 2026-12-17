using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tv;

/// <summary>Pure presentation rules for TV episodes that have several file versions (sources).</summary>
public static class TvEpisodeVersions
{
    /// <summary>The version whose progress represents a logical episode card.</summary>
    public static LibraryEpisode Representative(LibraryEpisodeGroup group)
    {
        LibraryEpisode? inProgress = null;
        LibraryEpisode? completed = null;
        foreach (var version in group.Versions)
        {
            if (version.IsInProgress && (inProgress is null || version.LastWatchedEpochMs > inProgress.LastWatchedEpochMs))
                inProgress = version;
            if (version.IsCompleted && (completed is null || version.LastWatchedEpochMs > completed.LastWatchedEpochMs))
                completed = version;
        }
        return inProgress ?? completed ?? group.DefaultEpisode;
    }

    /// <summary>True when any version of the logical episode has been watched to the end.</summary>
    public static bool IsWatched(LibraryEpisodeGroup group) =>
        group.Versions.Any(version => version.IsCompleted);

    /// <summary>Initial focus in the version chooser: the version last watched, else the default version.</summary>
    public static int InitialChoiceIndex(LibraryEpisodeGroup group)
    {
        var preferred = Representative(group);
        for (var index = 0; index < group.Versions.Count; index++)
            if (group.Versions[index].ProgressKey == preferred.ProgressKey) return index;
        return 0;
    }

    /// <summary>Parent folder of the media file; distinguishes same-named versions from different sources.</summary>
    public static string ChoiceLocation(LibraryEpisode episode)
    {
        var path = episode.MediaPath.Replace('/', '\\');
        var separator = path.LastIndexOf('\\');
        return separator > 0 ? path[..separator] : string.Empty;
    }

    public static string ChoiceMeta(LibraryEpisode episode)
    {
        var status = episode.IsInProgress
            ? AppStrings.Get("tv.detail.progress", episode.ProgressPercent.ToString("0", System.Globalization.CultureInfo.CurrentCulture))
            : episode.IsCompleted ? AppStrings.Get("tv.detail.watched") : string.Empty;
        return string.Join("  ·  ", new[] { episode.DurationText, status }.Where(value => value.Length > 0));
    }

    public static string ChoiceAccessibleName(LibraryEpisodeGroup group, LibraryEpisode version)
    {
        var label = $"{AppStrings.Get("tv.detail.versionPickTitle", group.DisplayNumber)} {version.FileName}";
        var location = ChoiceLocation(version);
        if (location.Length > 0) label += " " + location;
        var meta = ChoiceMeta(version);
        return meta.Length > 0 ? label + " " + meta : label;
    }
}
