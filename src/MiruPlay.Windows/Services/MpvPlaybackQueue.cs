using MiruPlay.Windows.Models;

namespace MiruPlay.Windows.Services;

public sealed record MpvPlaybackQueueEntry(
    int Season,
    double Number,
    IReadOnlyList<LibraryEpisode> Versions)
{
    public LibraryEpisode DefaultVersion => Versions[0];
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "Queue is the playback-domain name exposed to UI integration.")]
public sealed class MpvPlaybackQueue
{
    private readonly IReadOnlyList<MpvPlaybackQueueEntry> _entries;
    private int _index;
    private LibraryEpisode? _selectedVersion;

    public MpvPlaybackQueue(IReadOnlyList<LibraryEpisode> episodes, string currentEpisodeIdentity)
    {
        _entries = NextEpisodeResolver.BuildVersionQueue(episodes);
        _index = FindIndex(currentEpisodeIdentity);
        if (_index < 0)
        {
            _index = -1;
        }
        else
        {
            _selectedVersion = ResolveVersion(_entries[_index], currentEpisodeIdentity);
        }
    }

    public IReadOnlyList<MpvPlaybackQueueEntry> Entries => _entries;
    public MpvPlaybackQueueEntry? Current => _index >= 0 ? _entries[_index] : null;
    public MpvPlaybackQueueEntry? PreviousEntry => CanPlayPrevious ? _entries[_index - 1] : null;
    public MpvPlaybackQueueEntry? NextEntry => CanPlayNext ? _entries[_index + 1] : null;
    public LibraryEpisode? CurrentVersion => _selectedVersion ?? Current?.DefaultVersion;
    public bool CanPlayPrevious => _index > 0;
    public bool CanPlayNext => _index >= 0 && _index + 1 < _entries.Count;

    public LibraryEpisode? Previous() => Move(-1);

    public LibraryEpisode? Next() => Move(1);

    private LibraryEpisode? Move(int offset)
    {
        if (offset < 0 ? !CanPlayPrevious : !CanPlayNext) return null;
        var currentPath = CurrentVersion?.MediaPath;
        _index += offset;
        _selectedVersion = currentPath is null ? null : NearestVersion(_entries[_index], currentPath);
        return CurrentVersion;
    }

    public LibraryEpisode? SelectVersion(string mediaPath)
    {
        var current = Current;
        if (current is null) return null;
        _selectedVersion = NearestVersion(current, mediaPath);
        return _selectedVersion;
    }

    public void ResetTo(string episodeIdentity)
    {
        _index = FindIndex(episodeIdentity);
        _selectedVersion = _index >= 0 ? ResolveVersion(_entries[_index], episodeIdentity) : null;
    }

    // MLIP stores one progress key per logical episode, so all versions of an episode can share it.
    // Callers that know the concrete file pass MediaPath; legacy callers may still pass ProgressKey.
    private int FindIndex(string identity)
    {
        for (var index = 0; index < _entries.Count; index++)
            if (_entries[index].Versions.Any(version => Matches(version, identity))) return index;
        return -1;
    }

    private static LibraryEpisode? ResolveVersion(MpvPlaybackQueueEntry entry, string identity) =>
        entry.Versions.FirstOrDefault(version => string.Equals(version.MediaPath, identity, StringComparison.Ordinal))
        ?? entry.Versions.FirstOrDefault(version => string.Equals(version.ProgressKey, identity, StringComparison.Ordinal));

    private static bool Matches(LibraryEpisode version, string identity) =>
        string.Equals(version.MediaPath, identity, StringComparison.Ordinal) ||
        string.Equals(version.ProgressKey, identity, StringComparison.Ordinal);

    private static LibraryEpisode? NearestVersion(MpvPlaybackQueueEntry entry, string mediaPath) =>
        entry.Versions
            .OrderByDescending(version => CommonPathSegmentCount(mediaPath, version.MediaPath))
            .ThenByDescending(version => CommonPrefixLength(mediaPath, version.MediaPath))
            .ThenBy(version => version.MediaPath, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    private static int CommonPathSegmentCount(string left, string right)
    {
        var leftParts = PathSegments(left);
        var rightParts = PathSegments(right);
        return leftParts.Zip(rightParts).TakeWhile(parts =>
            parts.First.Equals(parts.Second, StringComparison.OrdinalIgnoreCase)).Count();
    }

    private static int CommonPrefixLength(string left, string right)
    {
        var length = 0;
        while (length < left.Length && length < right.Length &&
            char.ToUpperInvariant(left[length]) == char.ToUpperInvariant(right[length])) length++;
        return length;
    }

    private static string[] PathSegments(string path) =>
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
}
