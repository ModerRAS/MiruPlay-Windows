namespace MiruPlay.Windows.Services;

/// <summary>
/// Display-only names for media paths. Remote media paths are playback URLs and stay
/// percent-encoded; only the text shown in the UI is decoded (once) for readability.
/// </summary>
public static class MediaDisplayText
{
    /// <summary>Last path component, decoded for HTTP(S) media URLs, with query and fragment removed.</summary>
    public static string FileName(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return string.Empty;
        if (TryGetHttpUri(mediaPath, out var uri))
        {
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segments.Length == 0 ? string.Empty : DecodeText(segments[^1]);
        }
        return Path.GetFileName(mediaPath);
    }

    /// <summary>File name without its final extension, decoded the same way as <see cref="FileName"/>.</summary>
    public static string FileStem(string? mediaPath)
    {
        var fileName = FileName(mediaPath);
        return fileName.Length == 0 ? string.Empty : Path.GetFileNameWithoutExtension(fileName);
    }

    /// <summary>Parent folder for local paths, or the decoded URL without query/fragment for remote media.</summary>
    public static string Location(string? mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return string.Empty;
        if (TryGetHttpUri(mediaPath, out var uri))
        {
            var server = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length <= 1) return server;
            return server + "/" + string.Join('/', segments.Take(segments.Length - 1).Select(DecodeText));
        }
        var local = mediaPath.Replace('/', '\\');
        var separator = local.LastIndexOf('\\');
        return separator > 0 ? local[..separator] : string.Empty;
    }

    /// <summary>Percent-decodes display text once; malformed escapes are left untouched instead of failing.</summary>
    public static string DecodeText(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%')) return value ?? string.Empty;
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static bool TryGetHttpUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https")
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }
}
