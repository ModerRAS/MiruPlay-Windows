using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class NeteaseBridgeInstallerTests
{
    private sealed class Sandbox : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "miruplay-netease-tests", Guid.NewGuid().ToString("N"));
        public string NeteaseDirectory => Path.Combine(Root, "NetEase", "CloudMusic");
        public string ProfileDirectory => Path.Combine(Root, "betterncm");
        public string PayloadPath => Path.Combine(Root, "payload", "MiruPlayBridge.plugin");
        public string PluginPath => Path.Combine(ProfileDirectory, "plugins", "MiruPlayBridge.plugin");
        public string LoaderPath => Path.Combine(NeteaseDirectory, "msimg32.dll");

        public Sandbox(bool withNetease = true)
        {
            Directory.CreateDirectory(Root);
            if (!withNetease) return;
            Directory.CreateDirectory(NeteaseDirectory);
            File.WriteAllText(Path.Combine(NeteaseDirectory, "cloudmusic.exe"), string.Empty);
        }

        public void WriteLoader(string content = "fake-loader:BETTERNCM_PROFILE:marker")
        {
            Directory.CreateDirectory(NeteaseDirectory);
            File.WriteAllText(LoaderPath, content);
        }

        public string WritePayload(string version = "0.3.0", string mainJs = "module.exports = {};")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PayloadPath)!);
            WritePluginArchive(PayloadPath, version, mainJs);
            return Sha256(PayloadPath);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void WritePluginArchive(string path, string version, string mainJs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, text) in new[]
        {
            ("manifest.json", "{\"manifest_version\":1,\"name\":\"MiruPlay Bridge\",\"slug\":\"miruplay-bridge\",\"version\":\"" + version + "\",\"type\":\"plugin\"}"),
            ("main.js", mainJs)
        })
        {
            var entry = archive.CreateEntry(name);
            using var entryStream = entry.Open();
            var bytes = Encoding.UTF8.GetBytes(text);
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    private static NeteaseBridgeReleaseInfo ReleaseFor(
        Sandbox sandbox, string version = "0.3.0", string? sha = null, string loaderSha = "0000")
    {
        return new NeteaseBridgeReleaseInfo(
            version, sandbox.PayloadPath, sha ?? Sha256(sandbox.PayloadPath), "1.3.4",
            new Uri("https://example.test/BetterNCMII.dll"), loaderSha);
    }

    private static NeteaseBridgeInstaller InstallerFor(
        Sandbox sandbox,
        NeteaseBridgeReleaseInfo release,
        HttpClient? httpClient = null,
        Func<bool>? running = null,
        Func<NeteaseBridgeApplyRequest, CancellationToken, Task<int>>? elevated = null)
    {
        return new NeteaseBridgeInstaller(
            release,
            httpClient,
            applicationPath: null,
            neteaseDirectoryCandidates: () => [sandbox.NeteaseDirectory],
            profileDirectoryOverride: () => sandbox.ProfileDirectory,
            isNeteaseRunning: running ?? (() => false),
            elevatedApply: elevated ?? ((_, _) => throw new InvalidOperationException("elevation is not expected in this test")));
    }

    private sealed class StubHandler(byte[] body, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = new ByteArrayContent(body) });
        }
    }

    private sealed class SyncProgress(List<NeteaseBridgeInstallPhase> phases) : IProgress<NeteaseBridgeInstallPhase>
    {
        public void Report(NeteaseBridgeInstallPhase value) => phases.Add(value);
    }

    [Fact]
    public void InspectReportsMissingNetEaseWhenNoCandidateContainsTheClient()
    {
        using var sandbox = new Sandbox(withNetease: false);
        sandbox.WritePayload();
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox));

        var snapshot = installer.Inspect();

        Assert.Equal(NeteaseBridgeInstallStage.NeteaseMissing, snapshot.Stage);
        Assert.Null(snapshot.NeteaseDirectory);
        Assert.Equal("0.3.0", snapshot.PayloadVersion);
        Assert.Equal("1.3.4", snapshot.LoaderVersion);
    }

    [Fact]
    public void InspectTracksBetterNcmLoaderAndPluginVersions()
    {
        using var sandbox = new Sandbox();
        sandbox.WritePayload();
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox));

        var snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.NeedsBetterNcm, snapshot.Stage);
        Assert.Equal(Path.GetFullPath(sandbox.NeteaseDirectory), snapshot.NeteaseDirectory);
        Assert.Equal(Path.GetFullPath(sandbox.ProfileDirectory), snapshot.ProfileDirectory);
        Assert.False(snapshot.NeteaseRunning);

        sandbox.WriteLoader();
        snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.NeedsPlugin, snapshot.Stage);

        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.PluginPath)!);
        WritePluginArchive(sandbox.PluginPath, "0.2.0", "old");
        snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.UpdateAvailable, snapshot.Stage);
        Assert.Equal("0.2.0", snapshot.InstalledPluginVersion);

        WritePluginArchive(sandbox.PluginPath, "0.3.0", "new");
        snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.Installed, snapshot.Stage);
        Assert.Equal("0.3.0", snapshot.InstalledPluginVersion);

        File.WriteAllText(sandbox.LoaderPath, "some other injector");
        snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.LoaderConflict, snapshot.Stage);
    }

    [Fact]
    public void InspectDoesNotOfferADowngradeWhenTheInstalledPluginIsNewerThanThePayload()
    {
        using var sandbox = new Sandbox();
        sandbox.WritePayload("0.3.0");
        sandbox.WriteLoader();
        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.PluginPath)!);
        WritePluginArchive(sandbox.PluginPath, "0.3.1", "newer");
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox));

        var snapshot = installer.Inspect();

        Assert.Equal(NeteaseBridgeInstallStage.Installed, snapshot.Stage);
        Assert.Equal("0.3.1", snapshot.InstalledPluginVersion);
    }

    [Fact]
    public void InspectUsesTheBetterNcmProfileEnvironmentOverride()
    {
        using var sandbox = new Sandbox(withNetease: false);
        sandbox.WritePayload();
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox));

        var snapshot = installer.Inspect();

        Assert.Equal(Path.GetFullPath(sandbox.ProfileDirectory), snapshot.ProfileDirectory);
        Assert.Equal(Path.Combine(sandbox.ProfileDirectory, "plugins", "MiruPlayBridge.plugin"), snapshot.PluginPath);
    }

    [Fact]
    public async Task InstallPluginAsyncCopiesTheVerifiedArchiveAndPreservesOtherPlugins()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        var payloadSha = sandbox.WritePayload("0.3.0", "console.log('bridge');");
        var pluginsDirectory = Path.GetDirectoryName(sandbox.PluginPath)!;
        Directory.CreateDirectory(pluginsDirectory);
        File.WriteAllText(Path.Combine(pluginsDirectory, "Other.plugin"), "other");
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, sha: payloadSha));

        var snapshot = await installer.InstallPluginAsync();

        Assert.Equal(NeteaseBridgeInstallStage.Installed, snapshot.Stage);
        Assert.Equal("0.3.0", snapshot.InstalledPluginVersion);
        Assert.Equal(File.ReadAllBytes(sandbox.PayloadPath), File.ReadAllBytes(sandbox.PluginPath));
        Assert.Equal("other", File.ReadAllText(Path.Combine(pluginsDirectory, "Other.plugin")));
        Assert.Empty(Directory.GetFiles(pluginsDirectory, "*.tmp"));
    }

    [Fact]
    public async Task InstallPluginAsyncReplacesAnOlderPlugin()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        var payloadSha = sandbox.WritePayload("0.3.0", "new");
        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.PluginPath)!);
        WritePluginArchive(sandbox.PluginPath, "0.2.0", "old");
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, sha: payloadSha));
        Assert.Equal(NeteaseBridgeInstallStage.UpdateAvailable, installer.Inspect().Stage);

        var snapshot = await installer.InstallPluginAsync();

        Assert.Equal(NeteaseBridgeInstallStage.Installed, snapshot.Stage);
        Assert.Equal("0.3.0", snapshot.InstalledPluginVersion);
        Assert.Equal(File.ReadAllBytes(sandbox.PayloadPath), File.ReadAllBytes(sandbox.PluginPath));
    }

    [Fact]
    public async Task InstallPluginAsyncRejectsAPayloadWhoseBytesDoNotMatchTheArchive()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        Directory.CreateDirectory(Path.GetDirectoryName(sandbox.PluginPath)!);
        WritePluginArchive(sandbox.PluginPath, "0.2.0", "keep");
        var before = File.ReadAllBytes(sandbox.PluginPath);
        sandbox.WritePayload();
        await File.WriteAllBytesAsync(sandbox.PayloadPath, Encoding.UTF8.GetBytes("this is not a zip archive"));
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, sha: Sha256(sandbox.PayloadPath)));

        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.PayloadCorrupt, error.Reason);
        Assert.Equal(before, File.ReadAllBytes(sandbox.PluginPath));
    }

    [Fact]
    public async Task InstallPluginAsyncRejectsAPayloadWithADifferentSha256()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        sandbox.WritePayload();
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, sha: new string('a', 64)));

        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.PayloadCorrupt, error.Reason);
        Assert.False(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public async Task InstallBetterNcmAndPluginAsyncDownloadsThePinnedLoaderAndInstallsBothParts()
    {
        using var sandbox = new Sandbox();
        var loaderBytes = Encoding.ASCII.GetBytes("MZ fake loader containing BETTERNCM_PROFILE marker");
        var handler = new StubHandler(loaderBytes);
        sandbox.WritePayload("0.3.0", "main");
        var release = ReleaseFor(sandbox, loaderSha: Sha256(loaderBytes));
        var phases = new List<NeteaseBridgeInstallPhase>();
        var installer = InstallerFor(sandbox, release, new HttpClient(handler));

        var snapshot = await installer.InstallBetterNcmAndPluginAsync(new SyncProgress(phases));

        Assert.Equal(NeteaseBridgeInstallStage.Installed, snapshot.Stage);
        Assert.Equal(loaderBytes, File.ReadAllBytes(sandbox.LoaderPath));
        Assert.Equal(File.ReadAllBytes(sandbox.PayloadPath), File.ReadAllBytes(sandbox.PluginPath));
        Assert.Equal([NeteaseBridgeInstallPhase.DownloadingLoader, NeteaseBridgeInstallPhase.Installing], phases);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task InstallBetterNcmAndPluginAsyncRefusesToOverwriteAForeignMsimg32()
    {
        using var sandbox = new Sandbox();
        var handler = new StubHandler(Encoding.ASCII.GetBytes("x"));
        sandbox.WritePayload();
        File.WriteAllText(sandbox.LoaderPath, "other proxy");
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, loaderSha: Sha256(Encoding.ASCII.GetBytes("x"))), new HttpClient(handler));

        Assert.Equal(NeteaseBridgeInstallStage.LoaderConflict, installer.Inspect().Stage);
        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallBetterNcmAndPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.LoaderConflict, error.Reason);
        Assert.Equal("other proxy", File.ReadAllText(sandbox.LoaderPath));
        Assert.Equal(0, handler.Requests);
        Assert.False(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public async Task InstallBetterNcmAndPluginAsyncRequiresNetEaseToBeClosedBeforeInstallingTheLoader()
    {
        using var sandbox = new Sandbox();
        var handler = new StubHandler(Encoding.ASCII.GetBytes("x"));
        sandbox.WritePayload();
        var release = ReleaseFor(sandbox, loaderSha: Sha256(Encoding.ASCII.GetBytes("x")));
        var installer = InstallerFor(sandbox, release, new HttpClient(handler), running: () => true);

        var snapshot = installer.Inspect();
        Assert.Equal(NeteaseBridgeInstallStage.NeedsBetterNcm, snapshot.Stage);
        Assert.True(snapshot.NeteaseRunning);

        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallBetterNcmAndPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.NeteaseRunning, error.Reason);
        Assert.Equal(0, handler.Requests);
        Assert.False(File.Exists(sandbox.LoaderPath));
    }

    [Fact]
    public async Task InstallBetterNcmAndPluginAsyncDiscardsALoaderWithAWrongHash()
    {
        using var sandbox = new Sandbox();
        var handler = new StubHandler(Encoding.ASCII.GetBytes("tampered"));
        sandbox.WritePayload();
        var installer = InstallerFor(
            sandbox, ReleaseFor(sandbox, loaderSha: Sha256(Encoding.ASCII.GetBytes("expected"))), new HttpClient(handler));

        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallBetterNcmAndPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.DownloadHashMismatch, error.Reason);
        Assert.False(File.Exists(sandbox.LoaderPath));
        Assert.False(File.Exists(sandbox.PluginPath));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task InstallBetterNcmAndPluginAsyncReportsAnHttpFailureAsDownloadFailed()
    {
        using var sandbox = new Sandbox();
        var handler = new StubHandler(Encoding.ASCII.GetBytes("missing"), HttpStatusCode.NotFound);
        sandbox.WritePayload();
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, loaderSha: Sha256(Encoding.ASCII.GetBytes("missing"))), new HttpClient(handler));

        var error = await Assert.ThrowsAsync<NeteaseBridgeInstallException>(() => installer.InstallBetterNcmAndPluginAsync());

        Assert.Equal(NeteaseBridgeInstallError.DownloadFailed, error.Reason);
        Assert.False(File.Exists(sandbox.LoaderPath));
        Assert.False(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public async Task UninstallPluginRemovesOnlyTheBridgePlugin()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        var sha = sandbox.WritePayload();
        var pluginsDirectory = Path.Combine(sandbox.ProfileDirectory, "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        File.WriteAllText(Path.Combine(pluginsDirectory, "Other.plugin"), "other");
        var installer = InstallerFor(sandbox, ReleaseFor(sandbox, sha: sha));
        await installer.InstallPluginAsync();

        var snapshot = installer.UninstallPlugin();

        Assert.Equal(NeteaseBridgeInstallStage.NeedsPlugin, snapshot.Stage);
        Assert.False(File.Exists(sandbox.PluginPath));
        Assert.Equal("other", File.ReadAllText(Path.Combine(pluginsDirectory, "Other.plugin")));
    }

    [Fact]
    public void ElevatedApplyTryParseRoundTripsValidRequestsAndRejectsMalformedArguments()
    {
        var loaderSha = new string('a', 64);
        var pluginSha = new string('b', 64);
        var args = new[]
        {
            "--apply-netease-bridge", @"C:\NetEase\CloudMusic", @"C:\Temp\BetterNCMII.dll", loaderSha,
            @"C:\betterncm", @"C:\Temp\MiruPlayBridge.plugin", pluginSha
        };
        Assert.True(NeteaseBridgeElevatedApply.TryParse(args, out var request));
        Assert.NotNull(request);
        Assert.Equal(@"C:\betterncm", request!.ProfileDirectory);
        Assert.Equal(pluginSha, request.PluginSha256);
        Assert.Equal(loaderSha, request.LoaderSha256);

        var pluginOnly = new[]
        {
            "--apply-netease-bridge", @"C:\NetEase\CloudMusic", "", "", @"C:\betterncm",
            @"C:\Temp\MiruPlayBridge.plugin", pluginSha
        };
        Assert.True(NeteaseBridgeElevatedApply.TryParse(pluginOnly, out var pluginRequest));
        Assert.Null(pluginRequest!.LoaderSourcePath);
        Assert.NotNull(pluginRequest.PluginSourcePath);

        Assert.False(NeteaseBridgeElevatedApply.TryParse(args[..6], out _));
        var badHash = (string[])args.Clone();
        badHash[3] = "not-a-hash";
        Assert.False(NeteaseBridgeElevatedApply.TryParse(badHash, out _));
        var relative = (string[])args.Clone();
        relative[1] = "relative";
        Assert.False(NeteaseBridgeElevatedApply.TryParse(relative, out _));
        var missingPairedHash = (string[])args.Clone();
        missingPairedHash[6] = "";
        Assert.False(NeteaseBridgeElevatedApply.TryParse(missingPairedHash, out _));
        var noWork = new[] { "--apply-netease-bridge", @"C:\NetEase", "", "", @"C:\betterncm", "", "" };
        Assert.False(NeteaseBridgeElevatedApply.TryParse(noWork, out _));
    }

    [Fact]
    public void ElevatedApplyAppliesLoaderAndPluginWhenTheFoldersAreWritable()
    {
        using var sandbox = new Sandbox();
        var loader = Encoding.ASCII.GetBytes("BETTERNCM_PROFILE loader");
        var loaderSource = Path.Combine(sandbox.Root, "download", "BetterNCMII.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(loaderSource)!);
        File.WriteAllBytes(loaderSource, loader);
        var pluginSha = sandbox.WritePayload();
        var request = new NeteaseBridgeApplyRequest(
            sandbox.NeteaseDirectory, loaderSource, Sha256(loader), sandbox.ProfileDirectory, sandbox.PayloadPath, pluginSha);

        NeteaseBridgeElevatedApply.Apply(request, () => false);

        Assert.Equal(loader, File.ReadAllBytes(sandbox.LoaderPath));
        Assert.Equal(File.ReadAllBytes(sandbox.PayloadPath), File.ReadAllBytes(sandbox.PluginPath));
        Assert.Empty(Directory.GetFiles(sandbox.NeteaseDirectory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(sandbox.PluginPath)!, "*.tmp"));
    }

    [Fact]
    public void ElevatedApplyRefusesToReplaceAForeignLoaderWithoutTouchingThePlugin()
    {
        using var sandbox = new Sandbox();
        File.WriteAllText(sandbox.LoaderPath, "foreign msimg32");
        var loaderBytes = Encoding.ASCII.GetBytes("BETTERNCM_PROFILE loader");
        var loaderSource = Path.Combine(sandbox.Root, "download", "BetterNCMII.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(loaderSource)!);
        File.WriteAllBytes(loaderSource, loaderBytes);
        var pluginSha = sandbox.WritePayload();
        var request = new NeteaseBridgeApplyRequest(
            sandbox.NeteaseDirectory, loaderSource, Sha256(loaderBytes), sandbox.ProfileDirectory, sandbox.PayloadPath, pluginSha);

        var error = Assert.Throws<NeteaseBridgeInstallException>(() => NeteaseBridgeElevatedApply.Apply(request, () => false));

        Assert.Equal(NeteaseBridgeInstallError.LoaderConflict, error.Reason);
        Assert.Equal("foreign msimg32", File.ReadAllText(sandbox.LoaderPath));
        Assert.False(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public void ElevatedApplyRunInstallsAPluginOnlyRequestAndReturnsZero()
    {
        using var sandbox = new Sandbox();
        sandbox.WriteLoader();
        var pluginSha = sandbox.WritePayload();
        var request = new NeteaseBridgeApplyRequest(
            sandbox.NeteaseDirectory, null, null, sandbox.ProfileDirectory, sandbox.PayloadPath, pluginSha);

        Assert.Equal(0, NeteaseBridgeElevatedApply.Run(request));
        Assert.True(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public void ElevatedApplyRunReturnsNonZeroForIntegrityFailures()
    {
        using var sandbox = new Sandbox();
        sandbox.WritePayload();
        var request = new NeteaseBridgeApplyRequest(
            sandbox.NeteaseDirectory, null, null, sandbox.ProfileDirectory, sandbox.PayloadPath, new string('f', 64));

        Assert.Equal(6, NeteaseBridgeElevatedApply.Run(request));
        Assert.False(File.Exists(sandbox.PluginPath));
    }

    [Fact]
    public void ReleaseInfoLoadsTheManifestNextToTheApplicationAndRejectsUnsafeOrMismatchedPayloads()
    {
        using var sandbox = new Sandbox(withNetease: false);
        var sha = sandbox.WritePayload();
        var app = Path.Combine(sandbox.Root, "app");
        var relativePayload = Path.Combine(app, "integrations", "netease-bridge", "MiruPlayBridge.plugin");
        Directory.CreateDirectory(Path.GetDirectoryName(relativePayload)!);
        File.Copy(sandbox.PayloadPath, relativePayload);
        WriteReleaseManifest(app, sha, "integrations/netease-bridge/MiruPlayBridge.plugin", "https://example.test/BetterNCMII.dll");

        var loaded = NeteaseBridgeReleaseInfo.TryLoad(app);

        Assert.NotNull(loaded);
        Assert.Equal(sha, loaded!.PluginSha256);
        Assert.Equal("0.3.0", loaded.PluginVersion);
        Assert.Equal("1.3.4", loaded.BetterNcmVersion);
        Assert.Equal(Path.GetFullPath(relativePayload), loaded.PluginPath);
        Assert.Equal(new string('c', 64), loaded.BetterNcmSha256);

        WriteReleaseManifest(app, new string('d', 64), "integrations/netease-bridge/MiruPlayBridge.plugin", "https://example.test/BetterNCMII.dll");
        Assert.Null(NeteaseBridgeReleaseInfo.TryLoad(app));
        WriteReleaseManifest(app, sha, "../outside.plugin", "https://example.test/BetterNCMII.dll");
        Assert.Null(NeteaseBridgeReleaseInfo.TryLoad(app));
        WriteReleaseManifest(app, sha, "integrations/netease-bridge/MiruPlayBridge.plugin", "http://example.test/BetterNCMII.dll");
        Assert.Null(NeteaseBridgeReleaseInfo.TryLoad(app));
        WriteReleaseManifest(app, sha, "integrations/netease-bridge/MiruPlayBridge.plugin", "https://user:pass@example.test/BetterNCMII.dll");
        Assert.Null(NeteaseBridgeReleaseInfo.TryLoad(app));
    }

    private static void WriteReleaseManifest(string appDirectory, string pluginSha, string pluginPath, string loaderUrl)
    {
        var manifest = new
        {
            schemaVersion = 1,
            appVersion = "0.2.0",
            neteaseBridge = new
            {
                name = "MiruPlay Bridge",
                version = "0.3.0",
                plugin = pluginPath,
                sha256 = pluginSha,
                manualAsset = "MiruPlayBridge-0.3.0.plugin",
                betterNcm = new
                {
                    version = "1.3.4",
                    loader = "msimg32.dll",
                    downloadUrl = loaderUrl,
                    sha256 = new string('c', 64)
                }
            }
        };
        Directory.CreateDirectory(appDirectory);
        File.WriteAllText(Path.Combine(appDirectory, "release-manifest.json"), JsonSerializer.Serialize(manifest));
    }
}
