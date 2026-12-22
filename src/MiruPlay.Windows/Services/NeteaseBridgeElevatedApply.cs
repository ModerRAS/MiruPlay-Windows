using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MiruPlay.Windows.Services;

/// <summary>Work performed by the elevated helper process (or in-process when the folder is already writable).</summary>
public sealed record NeteaseBridgeApplyRequest(
    string NeteaseDirectory,
    string? LoaderSourcePath,
    string? LoaderSha256,
    string ProfileDirectory,
    string? PluginSourcePath,
    string? PluginSha256);

/// <summary>
/// Installs the BetterNCM loader (msimg32.dll) and/or the MiruPlay bridge plugin into the
/// BetterNCM profile. Used in-process first and, on access denied, through a UAC-elevated
/// helper instance of MiruPlay.exe (--apply-netease-bridge).
/// </summary>
public static class NeteaseBridgeElevatedApply
{
    public const string Switch = "--apply-netease-bridge";
    public const string NeteaseExecutableName = "cloudmusic.exe";
    public const string LoaderFileName = "msimg32.dll";
    public const string PluginDirectoryName = "plugins";
    public const string PluginFileName = "MiruPlayBridge.plugin";
    private const string BetterNcmMarker = "BETTERNCM_PROFILE";

    public static bool TryParse(string[] args, out NeteaseBridgeApplyRequest? request)
    {
        request = null;
        if (args.Length != 7 || !string.Equals(args[0], Switch, StringComparison.Ordinal)) return false;
        var neteaseDirectory = args[1];
        var loaderSource = EmptyToNull(args[2]);
        var loaderSha256 = EmptyToNull(args[3]);
        var profileDirectory = args[4];
        var pluginSource = EmptyToNull(args[5]);
        var pluginSha256 = EmptyToNull(args[6]);
        if (string.IsNullOrWhiteSpace(neteaseDirectory) || string.IsNullOrWhiteSpace(profileDirectory)) return false;
        if (!Path.IsPathFullyQualified(neteaseDirectory) || !Path.IsPathFullyQualified(profileDirectory)) return false;
        if ((loaderSource is null) != (loaderSha256 is null) || (pluginSource is null) != (pluginSha256 is null)) return false;
        if (loaderSource is null && pluginSource is null) return false;
        if (loaderSource is not null && (!Path.IsPathFullyQualified(loaderSource) || !IsSha256(loaderSha256))) return false;
        if (pluginSource is not null && (!Path.IsPathFullyQualified(pluginSource) || !IsSha256(pluginSha256))) return false;
        request = new NeteaseBridgeApplyRequest(
            neteaseDirectory,
            loaderSource,
            loaderSha256?.ToLowerInvariant(),
            profileDirectory,
            pluginSource,
            pluginSha256?.ToLowerInvariant());
        return true;
    }

    /// <summary>Helper-process entry point: never throws, returns 0 on success and a stable error code otherwise.</summary>
    public static int Run(NeteaseBridgeApplyRequest request)
    {
        try
        {
            Apply(request);
            return 0;
        }
        catch (NeteaseBridgeInstallException error)
        {
            return error.Reason switch
            {
                NeteaseBridgeInstallError.NeteaseNotFound => 2,
                NeteaseBridgeInstallError.NeteaseRunning => 3,
                NeteaseBridgeInstallError.LoaderConflict => 4,
                NeteaseBridgeInstallError.DownloadHashMismatch => 5,
                NeteaseBridgeInstallError.PayloadCorrupt => 6,
                _ => 1
            };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return 1;
        }
    }

    /// <summary>Applies the request directly; throws on integrity, state or permission failures.</summary>
    public static void Apply(NeteaseBridgeApplyRequest request, Func<bool>? isNeteaseRunning = null)
    {
        if (!Path.IsPathFullyQualified(request.NeteaseDirectory) || !Directory.Exists(request.NeteaseDirectory))
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseNotFound);
        }
        if (!Path.IsPathFullyQualified(request.ProfileDirectory))
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.WriteFailed);
        }

        if (request.LoaderSourcePath is not null)
        {
            if (!File.Exists(Path.Combine(request.NeteaseDirectory, NeteaseExecutableName)))
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseNotFound);
            }
            if ((isNeteaseRunning ?? IsNeteaseRunning)())
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseRunning);
            }
            var loaderDestination = Path.Combine(request.NeteaseDirectory, LoaderFileName);
            if (File.Exists(loaderDestination) && !IsBetterNcmLoader(loaderDestination))
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.LoaderConflict);
            }
            if (!File.Exists(loaderDestination))
            {
                EnsureSource(request.LoaderSourcePath, request.LoaderSha256!, NeteaseBridgeInstallError.DownloadHashMismatch);
                AtomicCopy(request.LoaderSourcePath, loaderDestination, request.LoaderSha256!, NeteaseBridgeInstallError.DownloadHashMismatch);
            }
        }

        if (request.PluginSourcePath is not null)
        {
            EnsureSource(request.PluginSourcePath, request.PluginSha256!, NeteaseBridgeInstallError.PayloadCorrupt);
            var pluginsDirectory = Path.Combine(request.ProfileDirectory, PluginDirectoryName);
            Directory.CreateDirectory(pluginsDirectory);
            AtomicCopy(
                request.PluginSourcePath,
                Path.Combine(pluginsDirectory, PluginFileName),
                request.PluginSha256!,
                NeteaseBridgeInstallError.PayloadCorrupt);
        }
    }

    public static bool IsNeteaseRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("cloudmusic");
            try { return processes.Length > 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    /// <summary>Recognises the BetterNCM 1.x/2.x loader by its embedded profile-variable marker.</summary>
    public static bool IsBetterNcmLoader(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64L * 1024 * 1024) return false;
            var bytes = File.ReadAllBytes(path);
            return bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(BetterNcmMarker)) >= 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsureSource(string path, string expectedSha256, NeteaseBridgeInstallError mismatchReason)
    {
        if (!IsSha256(expectedSha256) || !File.Exists(path))
        {
            throw new NeteaseBridgeInstallException(mismatchReason);
        }
        if (!NeteaseBridgeReleaseInfo.Sha256Matches(path, expectedSha256))
        {
            throw new NeteaseBridgeInstallException(mismatchReason);
        }
    }

    private static void AtomicCopy(string source, string destination, string expectedSha256, NeteaseBridgeInstallError mismatchReason)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var temporary = Path.Combine(directory, "." + Path.GetFileName(destination) + ".miruplay-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, temporary, overwrite: false);
            if (!NeteaseBridgeReleaseInfo.Sha256Matches(temporary, expectedSha256))
            {
                throw new NeteaseBridgeInstallException(mismatchReason);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
