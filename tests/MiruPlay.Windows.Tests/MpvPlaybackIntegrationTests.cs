using System.Diagnostics;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

[Collection("MpvIntegration")]
public sealed class MpvPlaybackIntegrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"miruplay-mpv-ipc-{Guid.NewGuid():N}");

    public MpvPlaybackIntegrationTests() => Directory.CreateDirectory(_directory);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealLibMpvPlaysWithoutStartingAnExternalMpvProcess()
    {
        var libMpvPath = Environment.GetEnvironmentVariable("MIRUPLAY_LIBMPV_PATH");
        var mediaPath = Environment.GetEnvironmentVariable("MIRUPLAY_PLAYBACK_SMOKE_MEDIA");
        var required = Environment.GetEnvironmentVariable("MIRUPLAY_REQUIRE_LIBMPV_SMOKE") == "1";
        if (libMpvPath is null || mediaPath is null ||
            !File.Exists(libMpvPath) || !File.Exists(mediaPath))
        {
            Assert.False(required, "The required libmpv smoke paths are missing.");
            return;
        }

        var existingMpvProcesses = Process.GetProcessesByName("mpv")
            .Select(process => process.Id)
            .ToHashSet();
        var subtitlePath = Path.Combine(_directory, "libmpv-smoke.en.srt");
        await File.WriteAllTextAsync(subtitlePath, "1\n00:00:00,000 --> 00:00:10,000\nlibmpv subtitle smoke\n");
        var localMediaPath = Path.Combine(_directory, "libmpv-smoke.mp4");
        File.Copy(mediaPath, localMediaPath);
        var localAudioPath = Path.Combine(_directory, "libmpv-smoke.en.m4a");
        File.Copy(mediaPath, localAudioPath);
        var episode = Episode(5, "libmpv-smoke-episode", "libmpv-smoke-progress", "libmpv smoke", localMediaPath, subtitlePath) with
        {
            ExternalAudioPaths = [localAudioPath],
        };
        var store = new PlaybackProgressStore(Path.Combine(_directory, "libmpv-state.db"));
        MpvPlaybackLaunchResult? launch = null;
        try
        {
            launch = await MpvPlayerLauncher.PlayDetailedAsync(
                episode,
                new AppSettings(LibMpvPath: libMpvPath),
                store,
                headless: true);

            Assert.Equal(MpvFallbackMode.LibMpvEmbedded, launch.Mode);
            var session = Assert.IsAssignableFrom<IPlaybackSession>(launch.Session);
            Assert.DoesNotContain(Process.GetProcessesByName("mpv"), process => !existingMpvProcesses.Contains(process.Id));
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.Contains(session.SubtitleTracks, track => track.IsExternal && Path.GetFileName(track.ExternalFileName) == Path.GetFileName(subtitlePath));
            var externalAudio = Assert.Single(session.AudioTracks, track => track.IsExternal);
            await session.SetAudioTrackAsync(externalAudio.Id);
            Assert.Equal(externalAudio.Id, (await session.GetPlaybackInfoAsync()).SelectedAudioTrackId);
            await session.ExecuteCommandAsync(new PlaybackControlCommand("set_volume", VolumePercent: 37));
            await session.ExecuteCommandAsync(new PlaybackControlCommand("set_mute", IsMuted: true));
            Assert.Equal(37, session.VolumePercent);
            Assert.True(session.IsMuted);
            var graph = new AudioDspFilterGraph("volume=3dB", [], "stereo", []);
            await session.ApplyAudioDspAsync(graph);
            var actualAudioFilter = await session.GetAudioFilterGraphAsync();
            Assert.Contains("lavfi=graph=", actualAudioFilter, StringComparison.Ordinal);
            Assert.Contains("volume=3dB", actualAudioFilter, StringComparison.Ordinal);
            await session.ExecuteCommandAsync(new PlaybackControlCommand("speed", Speed: 8f));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(session.WasCompleted, session.LastError);
            Assert.DoesNotContain(Process.GetProcessesByName("mpv"), process => !existingMpvProcesses.Contains(process.Id));
        }
        finally
        {
            if (launch?.Session is not null) await launch.Session.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealLibMpvSupportsCommandsProgressNaturalEofAndImmediateStop()
    {
        var libMpvPath = Environment.GetEnvironmentVariable("MIRUPLAY_LIBMPV_PATH");
        var mediaPath = Environment.GetEnvironmentVariable("MIRUPLAY_PLAYBACK_SMOKE_MEDIA");
        if (libMpvPath is null || mediaPath is null || !File.Exists(libMpvPath) || !File.Exists(mediaPath))
        {
            Assert.False(
                Environment.GetEnvironmentVariable("MIRUPLAY_REQUIRE_LIBMPV_SMOKE") == "1",
                "The required libmpv smoke paths are missing.");
            return;
        }

        await using (var remoteServer = new AuthenticatedMediaServer(
            await File.ReadAllBytesAsync(mediaPath),
            "alice",
            "p@ss"))
        {
            var remoteStore = new PlaybackProgressStore(Path.Combine(_directory, "remote-state.db"));
            var remoteEpisode = Episode(3, "remote-episode", "remote-progress", "Remote IPC smoke", remoteServer.MediaUrl) with
            {
                SourceId = 3,
                ExternalAudioPaths = [remoteServer.AudioUrl],
            };
            using var webDav = new WebDavMlipClient(
                cacheRoot: Path.Combine(_directory, "webdav-cache"),
                minimumRequestInterval: TimeSpan.Zero);
            var credential = new MediaSourceCredential("alice", "p@ss");
            var playbackProxy = new WebDavPlaybackProxy(
                webDav,
                new Uri(new Uri(remoteServer.MediaUrl), "/").AbsoluteUri,
                credential,
                remoteEpisode);
            var remoteSession = await MpvPlayerLauncher.PlayAsync(
                remoteEpisode,
                new AppSettings(LibMpvPath: libMpvPath),
                remoteStore,
                headless: true,
                playbackProxy: playbackProxy);

            Assert.NotNull(remoteSession);
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.True(remoteSession.IsActive);
            Assert.Contains(remoteSession.AudioTracks, track => track.IsExternal);
            await remoteSession.ExecuteCommandAsync(new PlaybackControlCommand("speed", Speed: 4f));
            await remoteSession.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(remoteSession.WasCompleted);
            Assert.True(remoteServer.AuthorizedRequests > 0);
            Assert.True(remoteServer.AuthorizedAudioRequests > 0);
            Assert.IsType<PlaybackProgress>(remoteStore.Get(remoteEpisode.ProgressKey));
            var secretsDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MiruPlay",
                "runtime-secrets");
            Assert.Empty(Directory.Exists(secretsDirectory)
                ? Directory.EnumerateFiles(secretsDirectory, "mpv-auth-*.conf")
                : []);
        }
        await Task.Delay(TimeSpan.FromSeconds(3));

        var naturalStore = new PlaybackProgressStore(Path.Combine(_directory, "state.db"));
        var subtitlePath = Path.Combine(_directory, "ipc-smoke.zh-CN.srt");
        await File.WriteAllTextAsync(subtitlePath, "1\n00:00:00,000 --> 00:00:10,000\nMiruPlay subtitle smoke\n");
        var naturalEpisode = Episode(1, "smoke-episode", "smoke-progress", "IPC smoke", mediaPath, subtitlePath);
        var naturalSession = await MpvPlayerLauncher.PlayAsync(
            naturalEpisode,
            new AppSettings(LibMpvPath: libMpvPath),
            naturalStore,
            headless: true);

        Assert.NotNull(naturalSession);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.True(
            naturalSession.IsActive,
            naturalSession.Completion.Exception?.ToString() ?? $"Session ended at {naturalSession.PositionMs}/{naturalSession.DurationMs}ms.");
        var externalSubtitle = Assert.Single(naturalSession.SubtitleTracks, track => track.IsExternal);
        Assert.Equal("ipc-smoke.zh-CN.srt", Path.GetFileName(externalSubtitle.ExternalFileName));
        if (Environment.GetEnvironmentVariable("MIRUPLAY_EXPECT_EMBEDDED_SUBTITLE") == "1")
        {
            Assert.Contains(naturalSession.SubtitleTracks, track => !track.IsExternal && track.Language == "jpn");
        }
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("subtitle", SubtitleTrackId: externalSubtitle.Id));
        Assert.Equal(externalSubtitle.Id, naturalSession.SelectedSubtitleTrackId);
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("subtitle"));
        Assert.Null(naturalSession.SelectedSubtitleTrackId);
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("pause"));
        Assert.True(naturalSession.IsPaused);
        Assert.False(naturalSession.IsPlaying);
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("seek", PositionMs: 5_000));
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("seek_relative", DeltaMs: -2_000));
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("speed", Speed: 1.5f));
        await naturalSession.ExecuteCommandAsync(new PlaybackControlCommand("resume"));
        Assert.False(naturalSession.IsPaused);
        Assert.True(naturalSession.IsPlaying);
        await naturalSession.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        var naturalProgress = Assert.IsType<PlaybackProgress>(naturalStore.Get(naturalEpisode.ProgressKey));
        Assert.True(naturalSession.WasCompleted);
        Assert.True(naturalProgress.PositionMs >= 10_000, $"Expected IPC position >= 10s, got {naturalProgress.PositionMs}ms.");
        Assert.True(naturalProgress.DurationMs >= 17_000, $"Expected duration >= 17s, got {naturalProgress.DurationMs}ms.");
        await Task.Delay(TimeSpan.FromSeconds(3));

        var stopStore = new PlaybackProgressStore(Path.Combine(_directory, "stop-state.db"));
        var stopEpisode = Episode(2, "stop-episode", "stop-progress", "IPC stop smoke", mediaPath);
        var stopSession = await MpvPlayerLauncher.PlayAsync(
            stopEpisode,
            new AppSettings(LibMpvPath: libMpvPath),
            stopStore,
            headless: true);

        Assert.NotNull(stopSession);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.True(
            stopSession.IsActive,
            stopSession.Completion.Exception?.ToString() ?? $"Session ended at {stopSession.PositionMs}/{stopSession.DurationMs}ms.");
        await stopSession.ExecuteCommandAsync(new PlaybackControlCommand("seek", PositionMs: 17_000));
        await stopSession.ExecuteCommandAsync(new PlaybackControlCommand("stop"));
        await stopSession.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        var stopProgress = Assert.IsType<PlaybackProgress>(stopStore.Get(stopEpisode.ProgressKey));
        Assert.False(stopSession.IsActive);
        Assert.False(stopSession.WasCompleted);
        Assert.Equal(17_000, stopProgress.PositionMs);
        await stopSession.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealLibMpvLeavePlaybackReturnsWithoutWaitingForEmbeddedTeardown()
    {
        var libMpvPath = Environment.GetEnvironmentVariable("MIRUPLAY_LIBMPV_PATH");
        var mediaPath = Environment.GetEnvironmentVariable("MIRUPLAY_PLAYBACK_SMOKE_MEDIA");
        if (libMpvPath is null || mediaPath is null || !File.Exists(libMpvPath) || !File.Exists(mediaPath))
        {
            Assert.False(
                Environment.GetEnvironmentVariable("MIRUPLAY_REQUIRE_LIBMPV_SMOKE") == "1",
                "The required libmpv smoke paths are missing.");
            return;
        }
        var settings = new AppSettings(LibMpvPath: libMpvPath);

        // 1) Back while still playing: the caller must be able to hide the playback
        // page immediately, before libmpv finishes stopping.
        var leavingStore = new PlaybackProgressStore(Path.Combine(_directory, "leaving-state.db"));
        var leavingEpisode = Episode(10, "leaving-episode", "leaving-progress", "Leaving IPC smoke", mediaPath);
        var leavingSession = await MpvPlayerLauncher.PlayAsync(
            leavingEpisode, settings, leavingStore, headless: true);
        Assert.NotNull(leavingSession);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.True(leavingSession.IsActive, leavingSession.LastError);
        var leavingWatch = System.Diagnostics.Stopwatch.StartNew();
        var leavingDispose = leavingSession.DisposeAsync().AsTask();
        var leavingCallMs = leavingWatch.ElapsedMilliseconds;
        Assert.True(leavingCallMs < 500, $"DisposeAsync blocked its caller for {leavingCallMs} ms.");
        await leavingDispose.WaitAsync(TimeSpan.FromSeconds(15));

        // 2) Natural EOF: Completion is already finished when playback returns to the
        // library. Native terminate_destroy must still run off the calling thread.
        var endedStore = new PlaybackProgressStore(Path.Combine(_directory, "ended-state.db"));
        var endedEpisode = Episode(11, "ended-episode", "ended-progress", "Ended IPC smoke", mediaPath);
        var endedSession = await MpvPlayerLauncher.PlayAsync(
            endedEpisode, settings, endedStore, headless: true);
        Assert.NotNull(endedSession);
        await endedSession.ExecuteCommandAsync(new PlaybackControlCommand("speed", Speed: 4f));
        await endedSession.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(endedSession.WasCompleted, endedSession.LastError);
        var endedWatch = System.Diagnostics.Stopwatch.StartNew();
        var endedDispose = endedSession.DisposeAsync().AsTask();
        var endedCallMs = endedWatch.ElapsedMilliseconds;
        Assert.True(endedCallMs < 500, $"DisposeAsync blocked its caller for {endedCallMs} ms after natural completion.");
        await endedDispose.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealLibMpvAcceptsPerChannelLinearPhaseDspThroughItsOwnSession()
    {
        var libMpvPath = Environment.GetEnvironmentVariable("MIRUPLAY_LIBMPV_PATH");
        var mediaPath = Environment.GetEnvironmentVariable("MIRUPLAY_PLAYBACK_SMOKE_MEDIA");
        if (libMpvPath is null || mediaPath is null || !File.Exists(libMpvPath) || !File.Exists(mediaPath))
        {
            Assert.False(
                Environment.GetEnvironmentVariable("MIRUPLAY_REQUIRE_MPV_DSP_SMOKE") == "1",
                "The required real-mpv DSP smoke paths are missing.");
            return;
        }

        var episode = Episode(4, "dsp-smoke-episode", "dsp-smoke-progress", "DSP IPC smoke", mediaPath);
        var settings = new AppSettings(
            LibMpvPath: libMpvPath,
            AudioDsp: new AudioDspConfig(
                true,
                "linear-stereo",
                [new AudioDspPreset(
                    "linear-stereo",
                    "Linear stereo",
                    PhaseMode: AudioDspPhaseMode.Linear,
                    FirQuality: AudioDspFirQuality.Low,
                    Rules:
                    [
                        new(AudioDspChannelTarget.Left, [new(GainDb: 3, FrequencyHz: 1_000, Q: 1)]),
                        new(AudioDspChannelTarget.Right, [new(GainDb: -3, FrequencyHz: 1_000, Q: 1)]),
                    ])]));
        var store = new PlaybackProgressStore(Path.Combine(_directory, "dsp-state.db"));
        await using var session = await MpvPlayerLauncher.PlayAsync(
            episode,
            settings,
            store,
            headless: true) ?? throw new InvalidOperationException("Real mpv DSP smoke did not create a session.");

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.True(session.IsActive, session.LastError);
        var graph = AudioDspFilterGraphCompiler.Compile(
            settings.AudioDsp!,
            AudioDspChannelLayout.Stereo,
            48_000);
        await session.ApplyAudioDspAsync(graph);
        var actualAf = await session.GetAudioFilterGraphAsync();

        Assert.NotNull(actualAf);
        Assert.Contains("channelsplit", actualAf, StringComparison.Ordinal);
        Assert.Equal(2, actualAf.Split("firequalizer", StringSplitOptions.None).Length - 1);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Count(actualAf, "delay="));
        Assert.Equal(graph.AfValue, session.AppliedAudioDsp?.AfValue);
    }

    private static LibraryEpisode Episode(
        long id,
        string uuid,
        string progressKey,
        string title,
        string mediaPath,
        params string[] subtitlePaths) => new(
        id,
        uuid,
        progressKey,
        1,
        1,
        1,
        title,
        mediaPath,
        TimeSpan.FromSeconds(18),
        subtitlePaths);

    private sealed class AuthenticatedMediaServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
        private readonly byte[] _media;
        private readonly string _authorization;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _serverTask;
        private int _authorizedRequests;
        private int _authorizedAudioRequests;

        public AuthenticatedMediaServer(byte[] media, string username, string password)
        {
            _media = media;
            _authorization = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{username}:{password}"));
            _listener.Start();
            var port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
            MediaUrl = $"http://127.0.0.1:{port}/ipc-smoke.mp4";
            AudioUrl = $"http://127.0.0.1:{port}/ipc-smoke.en.m4a";
            _serverTask = ServeAsync();
        }

        public string MediaUrl { get; }
        public string AudioUrl { get; }
        public int AuthorizedRequests => Volatile.Read(ref _authorizedRequests);
        public int AuthorizedAudioRequests => Volatile.Read(ref _authorizedAudioRequests);

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            _listener.Stop();
            try
            {
                await _serverTask;
            }
            catch (Exception error) when (
                _cancellation.IsCancellationRequested &&
                error is OperationCanceledException or System.Net.Sockets.SocketException)
            {
                // Cancellation or TcpListener.Stop interrupts the pending accept.
            }
            _cancellation.Dispose();
        }

        private async Task ServeAsync()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_cancellation.Token);
                string? authorization = null;
                string? range = null;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_cancellation.Token)))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        authorization = line["Authorization:".Length..].Trim();
                    }
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    {
                        range = line["Range:".Length..].Trim();
                    }
                }
                if (authorization != _authorization)
                {
                    await WriteHeaderAsync(stream, "401 Unauthorized", 0, null);
                    continue;
                }
                Interlocked.Increment(ref _authorizedRequests);
                if (requestLine?.Contains("/ipc-smoke.en.m4a", StringComparison.OrdinalIgnoreCase) == true)
                    Interlocked.Increment(ref _authorizedAudioRequests);
                var start = ParseRangeStart(range);
                var length = _media.Length - start;
                var status = start > 0 ? "206 Partial Content" : "200 OK";
                var contentRange = start > 0 ? $"bytes {start}-{_media.Length - 1}/{_media.Length}" : null;
                await WriteHeaderAsync(stream, status, length, contentRange);
                if (requestLine?.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase) != true)
                {
                    await stream.WriteAsync(_media.AsMemory(start, length), _cancellation.Token);
                }
            }
        }

        private static int ParseRangeStart(string? range)
        {
            if (range is null || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return 0;
            var value = range["bytes=".Length..].Split('-', 2)[0];
            return int.TryParse(value, out var start) ? start : 0;
        }

        private static async Task WriteHeaderAsync(
            Stream stream,
            string status,
            int length,
            string? contentRange)
        {
            var header = $"HTTP/1.1 {status}\r\n" +
                "Content-Type: video/mp4\r\n" +
                "Accept-Ranges: bytes\r\n" +
                $"Content-Length: {length}\r\n" +
                (contentRange is null ? "" : $"Content-Range: {contentRange}\r\n") +
                "Connection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header));
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
