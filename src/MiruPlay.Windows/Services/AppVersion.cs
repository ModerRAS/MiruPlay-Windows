using System.Reflection;

namespace MiruPlay.Windows.Services;

/// <summary>Single source for the application version and the public client User-Agent derived from it.</summary>
public static class AppVersion
{
    public const string ProjectUrl = "https://github.com/ModerRAS/MiruPlay-Windows";

    /// <summary>Informational version without source-revision metadata (for example 0.2.0).</summary>
    public static string Current { get; } = ResolveCurrent();

    /// <summary>Identifies MiruPlay and the running build to public APIs such as Bangumi.</summary>
    public static string UserAgent { get; } = $"ModerRAS/MiruPlay-Windows/{Current} (Windows) ({ProjectUrl})";

    private static string ResolveCurrent()
    {
        var assembly = typeof(AppVersion).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var metadataStart = informational.IndexOf('+', StringComparison.Ordinal);
            return metadataStart >= 0 ? informational[..metadataStart] : informational;
        }
        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
