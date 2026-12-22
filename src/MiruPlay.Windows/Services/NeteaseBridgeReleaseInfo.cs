using System.Security.Cryptography;
using System.Text.Json;

namespace MiruPlay.Windows.Services;

/// <summary>
/// Release-time metadata for the bundled NetEase bridge payload. Written by
/// tools/Publish-Release.ps1 into release-manifest.json next to MiruPlay.exe.
/// </summary>
public sealed record NeteaseBridgeReleaseInfo(
    string PluginVersion,
    string PluginPath,
    string PluginSha256,
    string BetterNcmVersion,
    Uri BetterNcmDownloadUri,
    string BetterNcmSha256)
{
    public const string ManifestFileName = "release-manifest.json";

    public static NeteaseBridgeReleaseInfo? TryLoad(string applicationDirectory)
    {
        try
        {
            var manifestPath = Path.Combine(applicationDirectory, ManifestFileName);
            if (!File.Exists(manifestPath)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            if (!document.RootElement.TryGetProperty("neteaseBridge", out var bridge) || bridge.ValueKind != JsonValueKind.Object) return null;

            var version = ReadString(bridge, "version");
            var pluginRelativePath = ReadString(bridge, "plugin");
            var pluginSha256 = ReadString(bridge, "sha256");
            if (version is null || pluginRelativePath is null || !IsSha256(pluginSha256)) return null;
            if (!IsSafeRelativePath(pluginRelativePath)) return null;

            var root = Path.GetFullPath(applicationDirectory);
            var pluginPath = Path.GetFullPath(Path.Combine(root, pluginRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!pluginPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(pluginPath) || !Sha256Matches(pluginPath, pluginSha256!)) return null;

            if (!bridge.TryGetProperty("betterNcm", out var loader) || loader.ValueKind != JsonValueKind.Object) return null;
            var loaderVersion = ReadString(loader, "version");
            var downloadUrl = ReadString(loader, "downloadUrl");
            var loaderSha256 = ReadString(loader, "sha256");
            if (loaderVersion is null || downloadUrl is null || !IsSha256(loaderSha256)) return null;
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            {
                return null;
            }

            return new NeteaseBridgeReleaseInfo(
                version, pluginPath, pluginSha256!.ToLowerInvariant(), loaderVersion, uri, loaderSha256!.ToLowerInvariant());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool Sha256Matches(string path, string expectedSha256)
    {
        using var stream = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsSafeRelativePath(string path)
    {
        if (Path.IsPathRooted(path) || path.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0) return false;
        return !path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Any(part => part is ".." or ".");
    }
}
