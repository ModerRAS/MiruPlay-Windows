using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Win32;

namespace MiruPlay.Windows.Services;

public enum NeteaseBridgeInstallStage { NeteaseMissing, NeedsBetterNcm, LoaderConflict, NeedsPlugin, UpdateAvailable, Installed }

public enum NeteaseBridgeInstallPhase { DownloadingLoader, Installing }

public enum NeteaseBridgeInstallError
{
    NeteaseNotFound,
    PayloadUnavailable,
    PayloadCorrupt,
    LoaderConflict,
    NeteaseRunning,
    BetterNcmMissing,
    DownloadFailed,
    DownloadHashMismatch,
    ElevationCancelled,
    WriteFailed
}

public sealed class NeteaseBridgeInstallException : Exception
{
    public NeteaseBridgeInstallException(NeteaseBridgeInstallError reason, Exception? inner = null) : base(reason.ToString(), inner)
    {
        Reason = reason;
    }

    public NeteaseBridgeInstallError Reason { get; }

    public string ResourceKey => Reason switch
    {
        NeteaseBridgeInstallError.NeteaseNotFound => "tv.music.install.error.neteaseMissing",
        NeteaseBridgeInstallError.PayloadUnavailable or NeteaseBridgeInstallError.PayloadCorrupt => "tv.music.install.error.payload",
        NeteaseBridgeInstallError.LoaderConflict => "tv.music.install.error.loaderConflict",
        NeteaseBridgeInstallError.NeteaseRunning => "tv.music.install.error.neteaseRunning",
        NeteaseBridgeInstallError.BetterNcmMissing => "tv.music.install.error.betterNcmMissing",
        NeteaseBridgeInstallError.DownloadFailed or NeteaseBridgeInstallError.DownloadHashMismatch => "tv.music.install.error.download",
        NeteaseBridgeInstallError.ElevationCancelled => "tv.music.install.error.elevationCancelled",
        _ => "tv.music.install.error.failed"
    };
}

/// <summary>Detected installation state of NetEase Cloud Music, BetterNCM and the MiruPlay bridge plugin.</summary>
public sealed record NeteaseBridgeInstallSnapshot(
    NeteaseBridgeInstallStage Stage,
    string? NeteaseDirectory,
    bool NeteaseRunning,
    string ProfileDirectory,
    string PluginPath,
    string? InstalledPluginVersion,
    string PayloadVersion,
    string LoaderVersion);

/// <summary>
/// Detects NetEase Cloud Music and BetterNCM, then installs the bridge plugin bundled with
/// MiruPlay. Installation is always an explicit user action; nothing is written to the
/// NetEase or BetterNCM directories until Install* is called.
/// </summary>
public sealed class NeteaseBridgeInstaller
{
    private const long MaximumLoaderBytes = 16L * 1024 * 1024;
    private static readonly HttpClient SharedHttpClient = new() { Timeout = TimeSpan.FromSeconds(120) };

    private readonly NeteaseBridgeReleaseInfo _release;
    private readonly HttpClient _httpClient;
    private readonly string? _applicationPath;
    private readonly Func<IEnumerable<string>> _neteaseDirectoryCandidates;
    private readonly Func<string?> _profileOverride;
    private readonly Func<bool> _isNeteaseRunning;
    private readonly Func<NeteaseBridgeApplyRequest, CancellationToken, Task<int>> _elevatedApply;

    public NeteaseBridgeInstaller(
        NeteaseBridgeReleaseInfo release,
        HttpClient? httpClient = null,
        string? applicationPath = null,
        Func<IEnumerable<string>>? neteaseDirectoryCandidates = null,
        Func<string?>? profileDirectoryOverride = null,
        Func<bool>? isNeteaseRunning = null,
        Func<NeteaseBridgeApplyRequest, CancellationToken, Task<int>>? elevatedApply = null)
    {
        _release = release;
        _httpClient = httpClient ?? SharedHttpClient;
        _applicationPath = applicationPath;
        _neteaseDirectoryCandidates = neteaseDirectoryCandidates ?? DefaultNeteaseDirectoryCandidates;
        _profileOverride = profileDirectoryOverride ?? (() => Environment.GetEnvironmentVariable("BETTERNCM_PROFILE"));
        _isNeteaseRunning = isNeteaseRunning ?? NeteaseBridgeElevatedApply.IsNeteaseRunning;
        _elevatedApply = elevatedApply ?? RunElevatedAsync;
    }

    /// <summary>Builds the installer from release-manifest.json and the payload next to the running app; null for non-release builds.</summary>
    public static NeteaseBridgeInstaller? TryCreateDefault()
    {
        var release = NeteaseBridgeReleaseInfo.TryLoad(AppContext.BaseDirectory);
        if (release is null) return null;
        return new NeteaseBridgeInstaller(release, SharedHttpClient, Environment.ProcessPath);
    }

    public NeteaseBridgeInstallSnapshot Inspect()
    {
        var running = _isNeteaseRunning();
        var profileDirectory = ResolveProfileDirectory();
        var pluginPath = Path.Combine(profileDirectory, NeteaseBridgeElevatedApply.PluginDirectoryName, NeteaseBridgeElevatedApply.PluginFileName);
        var neteaseDirectory = FindNeteaseDirectory();
        if (neteaseDirectory is null)
        {
            return new NeteaseBridgeInstallSnapshot(
                NeteaseBridgeInstallStage.NeteaseMissing, null, running, profileDirectory, pluginPath, null, _release.PluginVersion, _release.BetterNcmVersion);
        }

        var loaderPath = Path.Combine(neteaseDirectory, NeteaseBridgeElevatedApply.LoaderFileName);
        var installedVersion = ReadPluginVersion(pluginPath);
        NeteaseBridgeInstallStage stage;
        if (!File.Exists(loaderPath)) stage = NeteaseBridgeInstallStage.NeedsBetterNcm;
        else if (!NeteaseBridgeElevatedApply.IsBetterNcmLoader(loaderPath)) stage = NeteaseBridgeInstallStage.LoaderConflict;
        else if (!File.Exists(pluginPath)) stage = NeteaseBridgeInstallStage.NeedsPlugin;
        else stage = ShouldOfferUpdate(installedVersion, _release.PluginVersion)
            ? NeteaseBridgeInstallStage.UpdateAvailable
            : NeteaseBridgeInstallStage.Installed;

        return new NeteaseBridgeInstallSnapshot(
            stage, neteaseDirectory, running, profileDirectory, pluginPath, installedVersion, _release.PluginVersion, _release.BetterNcmVersion);
    }

    /// <summary>Installs or updates the bridge plugin into the already detected BetterNCM profile.</summary>
    public async Task<NeteaseBridgeInstallSnapshot> InstallPluginAsync(CancellationToken cancellationToken = default)
    {
        EnsurePayloadValid();
        var snapshot = Inspect();
        switch (snapshot.Stage)
        {
            case NeteaseBridgeInstallStage.NeteaseMissing:
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseNotFound);
            case NeteaseBridgeInstallStage.LoaderConflict:
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.LoaderConflict);
            case NeteaseBridgeInstallStage.NeedsBetterNcm:
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.BetterNcmMissing);
        }

        var request = new NeteaseBridgeApplyRequest(
            snapshot.NeteaseDirectory!, null, null, snapshot.ProfileDirectory, _release.PluginPath, _release.PluginSha256);
        await ApplyWithElevationAsync(request, cancellationToken).ConfigureAwait(false);
        return Inspect();
    }

    /// <summary>
    /// Installs BetterNCM (downloaded from the pinned official release and hash-verified) and then
    /// the bridge plugin. When BetterNCM is already present this only installs the plugin.
    /// </summary>
    public async Task<NeteaseBridgeInstallSnapshot> InstallBetterNcmAndPluginAsync(
        IProgress<NeteaseBridgeInstallPhase>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsurePayloadValid();
        var snapshot = Inspect();
        switch (snapshot.Stage)
        {
            case NeteaseBridgeInstallStage.NeteaseMissing:
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseNotFound);
            case NeteaseBridgeInstallStage.LoaderConflict:
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.LoaderConflict);
            case NeteaseBridgeInstallStage.NeedsPlugin:
            case NeteaseBridgeInstallStage.UpdateAvailable:
            case NeteaseBridgeInstallStage.Installed:
                return await InstallPluginAsync(cancellationToken).ConfigureAwait(false);
        }

        if (snapshot.NeteaseRunning)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseRunning);
        }

        progress?.Report(NeteaseBridgeInstallPhase.DownloadingLoader);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "MiruPlay", "BetterNcm", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var loaderPath = Path.Combine(temporaryDirectory, "BetterNCMII.dll");
            await DownloadLoaderAsync(loaderPath, cancellationToken).ConfigureAwait(false);
            progress?.Report(NeteaseBridgeInstallPhase.Installing);
            var request = new NeteaseBridgeApplyRequest(
                snapshot.NeteaseDirectory!, loaderPath, _release.BetterNcmSha256, snapshot.ProfileDirectory, _release.PluginPath, _release.PluginSha256);
            await ApplyWithElevationAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        return Inspect();
    }

    /// <summary>Removes the bridge plugin from the BetterNCM profile. Other plugins and NetEase files are untouched.</summary>
    public NeteaseBridgeInstallSnapshot UninstallPlugin()
    {
        var snapshot = Inspect();
        if (snapshot.NeteaseDirectory is null)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.NeteaseNotFound);
        }
        if (!File.Exists(snapshot.PluginPath)) return snapshot;
        try
        {
            File.Delete(snapshot.PluginPath);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.WriteFailed, error);
        }
        return Inspect();
    }

    private async Task ApplyWithElevationAsync(NeteaseBridgeApplyRequest request, CancellationToken cancellationToken)
    {
        try
        {
            NeteaseBridgeElevatedApply.Apply(request, _isNeteaseRunning);
        }
        catch (UnauthorizedAccessException error)
        {
            var exitCode = await _elevatedApply(request, cancellationToken).ConfigureAwait(false);
            ThrowForExitCode(exitCode, error);
        }
        catch (IOException error)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.WriteFailed, error);
        }
    }

    private async Task<int> RunElevatedAsync(NeteaseBridgeApplyRequest request, CancellationToken cancellationToken)
    {
        var applicationPath = _applicationPath;
        if (string.IsNullOrWhiteSpace(applicationPath) || !File.Exists(applicationPath))
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.WriteFailed);
        }

        var startInfo = new ProcessStartInfo(applicationPath) { UseShellExecute = true, Verb = "runas" };
        startInfo.ArgumentList.Add(NeteaseBridgeElevatedApply.Switch);
        startInfo.ArgumentList.Add(request.NeteaseDirectory);
        startInfo.ArgumentList.Add(request.LoaderSourcePath ?? string.Empty);
        startInfo.ArgumentList.Add(request.LoaderSha256 ?? string.Empty);
        startInfo.ArgumentList.Add(request.ProfileDirectory);
        startInfo.ArgumentList.Add(request.PluginSourcePath ?? string.Empty);
        startInfo.ArgumentList.Add(request.PluginSha256 ?? string.Empty);
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.WriteFailed);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.ElevationCancelled, error);
        }
    }

    private static void ThrowForExitCode(int exitCode, Exception? inner)
    {
        if (exitCode == 0) return;
        var reason = exitCode switch
        {
            2 => NeteaseBridgeInstallError.NeteaseNotFound,
            3 => NeteaseBridgeInstallError.NeteaseRunning,
            4 => NeteaseBridgeInstallError.LoaderConflict,
            5 => NeteaseBridgeInstallError.DownloadHashMismatch,
            6 => NeteaseBridgeInstallError.PayloadCorrupt,
            _ => NeteaseBridgeInstallError.WriteFailed
        };
        throw new NeteaseBridgeInstallException(reason, inner);
    }

    private async Task DownloadLoaderAsync(string destination, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient
                .GetAsync(_release.BetterNcmDownloadUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.DownloadFailed);
            }
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaximumLoaderBytes) throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.DownloadFailed);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
            if (!NeteaseBridgeReleaseInfo.Sha256Matches(destination, _release.BetterNcmSha256))
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.DownloadHashMismatch);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (NeteaseBridgeInstallException) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.DownloadFailed, error);
        }
    }

    private void EnsurePayloadValid()
    {
        var payloadPath = _release.PluginPath;
        if (!File.Exists(payloadPath))
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadUnavailable);
        }
        if (!NeteaseBridgeReleaseInfo.Sha256Matches(payloadPath, _release.PluginSha256))
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadCorrupt);
        }
        try
        {
            using var archive = ZipFile.OpenRead(payloadPath);
            var entries = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (entries.Length != 2 || entries[0] != "main.js" || entries[1] != "manifest.json")
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadCorrupt);
            }
            var manifestEntry = archive.GetEntry("manifest.json") ?? throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadCorrupt);
            using var stream = manifestEntry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (!root.TryGetProperty("slug", out var slug) || slug.GetString() != "miruplay-bridge" ||
                !root.TryGetProperty("version", out var version) || version.GetString() != _release.PluginVersion)
            {
                throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadCorrupt);
            }
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new NeteaseBridgeInstallException(NeteaseBridgeInstallError.PayloadCorrupt, error);
        }
    }

    private static string? ReadPluginVersion(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var archive = ZipFile.OpenRead(path);
            var manifestEntry = archive.GetEntry("manifest.json");
            if (manifestEntry is null) return null;
            using var stream = manifestEntry.Open();
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.TryGetProperty("slug", out var slug) && slug.GetString() == "miruplay-bridge" &&
                root.TryGetProperty("version", out var version) && version.GetString() is { Length: > 0 } value)
            {
                return value;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private string ResolveProfileDirectory()
    {
        var overridden = _profileOverride();
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            try { return Path.GetFullPath(overridden.Trim()); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        // BetterNCM 1.3.4 uses this fixed default when BETTERNCM_PROFILE is unset (src/dllmain.cpp).
        return @"C:\betterncm";
    }

    private static bool ShouldOfferUpdate(string? installedVersion, string bundledVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion)) return true;
        if (Version.TryParse(installedVersion, out var installed) && Version.TryParse(bundledVersion, out var bundled))
        {
            // Never offer to "update" to an older bundled plugin (for example after switching back to an older app build).
            return bundled > installed;
        }
        return !string.Equals(installedVersion, bundledVersion, StringComparison.Ordinal);
    }

    private string? FindNeteaseDirectory()
    {
        try
        {
            foreach (var candidate in _neteaseDirectoryCandidates())
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string directory;
                try { directory = Path.GetFullPath(candidate.Trim().Trim('"')); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (File.Exists(Path.Combine(directory, NeteaseBridgeElevatedApply.NeteaseExecutableName))) return directory;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static List<string> DefaultNeteaseDirectoryCandidates()
    {
        var candidates = new List<string>();
        AddRegistryCandidates(candidates);
        AddKnownCandidates(candidates);
        AddRunningProcessCandidates(candidates);
        return candidates;
    }

    private static void AddRunningProcessCandidates(List<string> candidates)
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName("cloudmusic"); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { return; }
        foreach (var process in processes)
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path)) AddIfDirectory(candidates, Path.GetDirectoryName(path));
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException) { }
            finally { process.Dispose(); }
        }
    }

    private static void AddKnownCandidates(List<string> candidates)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[] { programFiles, programFilesX86 })
        {
            if (!string.IsNullOrWhiteSpace(root)) AddIfDirectory(candidates, Path.Combine(root, "NetEase", "CloudMusic"));
        }
        if (!string.IsNullOrWhiteSpace(localApplicationData))
        {
            AddIfDirectory(candidates, Path.Combine(localApplicationData, "NetEase", "CloudMusic"));
            AddIfDirectory(candidates, Path.Combine(localApplicationData, "Programs", "NetEase", "CloudMusic"));
        }
    }

    private static void AddRegistryCandidates(List<string> candidates)
    {
        var views = new[]
        {
            (Hive: RegistryHive.LocalMachine, View: RegistryView.Registry64),
            (Hive: RegistryHive.LocalMachine, View: RegistryView.Registry32),
            (Hive: RegistryHive.CurrentUser, View: RegistryView.Registry64),
            (Hive: RegistryHive.CurrentUser, View: RegistryView.Registry32)
        };
        foreach (var (hive, view) in views)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var subKeyName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var key = uninstall.OpenSubKey(subKeyName);
                        if (key is null) continue;
                        var displayName = key.GetValue("DisplayName") as string;
                        if (string.IsNullOrEmpty(displayName) ||
                            (displayName.IndexOf("网易云音乐", StringComparison.Ordinal) < 0 &&
                             displayName.IndexOf("NetEase Cloud Music", StringComparison.OrdinalIgnoreCase) < 0))
                        {
                            continue;
                        }
                        AddIfDirectory(candidates, key.GetValue("InstallLocation") as string);
                        AddIfDirectory(candidates, DirectoryFromCommand(key.GetValue("UninstallString") as string));
                        AddIfDirectory(candidates, DirectoryFromCommand(key.GetValue("DisplayIcon") as string));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or PlatformNotSupportedException) { }
        }
    }

    private static string? DirectoryFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = command.Trim();
        if (text[0] == '"')
        {
            var closing = text.IndexOf('"', 1);
            if (closing <= 1) return null;
            text = text[1..closing];
        }
        else
        {
            var executableEnd = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (executableEnd >= 0) text = text[..(executableEnd + 4)];
        }
        var comma = text.IndexOf(',');
        if (comma > 0) text = text[..comma];
        try { return Path.GetDirectoryName(text.Trim()); }
        catch (ArgumentException) { return null; }
    }

    private static void AddIfDirectory(List<string> candidates, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            var fullPath = Path.GetFullPath(directory.Trim());
            if (!candidates.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) candidates.Add(fullPath);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
    }
}
