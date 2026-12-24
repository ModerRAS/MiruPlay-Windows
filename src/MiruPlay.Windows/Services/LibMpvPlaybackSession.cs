using System.Diagnostics;
using System.Globalization;
using System.Security;
using MiruPlay.Windows.Models;

namespace MiruPlay.Windows.Services;

internal sealed class LibMpvPlaybackSession : IPlaybackSession
{
    private static readonly TimeSpan ProgressSaveInterval = TimeSpan.FromSeconds(15);
    private const int MpvEventShutdown = 1;
    private const int MpvEventLogMessage = 2;
    private const int MpvEventEndFile = 7;
    private const int MpvEventFileLoaded = 8;
    private const int NativeLogLimit = 80;
    private const uint MpvFormatNode = 6;
    private static readonly string[] DiagnosticPropertyNames =
    [
        "vo",
        "ao",
        "hwdec-current",
        "video-codec",
        "audio-codec-name",
        "video-params/pixelformat",
        "video-params/hw-pixelformat",
        "video-params/primaries",
        "video-params/gamma",
        "video-params/sig-peak",
        "container-fps",
        "estimated-vf-fps",
        "display-sync-active",
        "decoder-frame-drop-count",
        "frame-drop-count",
        "cache-speed",
        "cache-buffering-state",
        "audio-out-params/format",
        "audio-out-params/channels",
        "audio-out-params/samplerate",
        "libplacebo-version",
        "mpv-version",
        "ffmpeg-version",
        "glsl-shaders",
        "scale",
        "cscale",
        "dscale",
        "interpolation",
        "video-sync",
        "tscale",
        "vf",
        "avsync",
    ];
    private readonly ILibMpvClient _client;
    private readonly LibraryEpisode _episode;
    private readonly string _versionKey;
    private readonly string? _httpProxy;
    private readonly IPlaybackProgressStore _progressStore;
    private IAsyncDisposable? _transportLease;
    private readonly TaskCompletionSource<object?> _completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateSync = new();
    private readonly object _disposeSync = new();
    private readonly object _nativeLogSync = new();
    private readonly Queue<MpvNativeLogMessage> _nativeLogs = new();
    private readonly bool _surfaceAttached;
    private IReadOnlyList<MpvAudioTrack> _audioTracks = [];
    private IReadOnlyList<PlaybackSubtitleTrack> _subtitleTracks = [];
    private int? _selectedAudioTrackId;
    private int? _selectedSubtitleTrackId;
    private long _positionMs;
    private long _durationMs;
    private double _speed = 1;
    private double _volumePercent = 100;
    private bool _paused;
    private bool _muted;
    private string? _fileName;
    private string? _mediaTitle;
    private string? _containerFormat;
    private string? _audioCodec;
    private MpvVideoTrackInfo? _video;
    private string? _audioOutputFormat;
    private string? _audioOutputChannels;
    private bool _audioPassthroughActive;
    private int _enhancementLayerDegraded;
    private MpvQualityEnhancementOptions? _qualityOptions;
    private MpvDisplayPipeline _qualityDisplayPipeline;
    private MpvQualityEnhancementStatus? _qualityStatus;
    private int _qualityApplied;
    private RifePlaybackRequest? _rifeRequest;
    private string _rifeState = RifeEnhancementStates.NotRequested;
    private string? _rifeReason;
    private int _rifeDegradeRequested;
    private int _rifeDropBaseline = -1;
    private int _rifeDropTicks;
    private AudioDspFilterGraph? _appliedAudioDsp;
    private AudioDspChannelLayout? _appliedAudioDspChannelLayout;
    private Task? _monitorTask;
    private int _ending;
    private int _explicitStop;
    private int _naturalEnd;
    private int _disposed;
    private int _completed;
    private long _lastPersistedPositionMs = -1;
    private long _lastPersistedDurationMs = -1;
    private Task? _disposeTask;

    internal LibMpvPlaybackSession(
        ILibMpvClient client,
        LibraryEpisode episode,
        IPlaybackProgressStore progressStore,
        IAsyncDisposable? transportLease,
        bool surfaceAttached = false,
        string? httpProxy = null,
        string? versionKey = null)
    {
        _client = client;
        _episode = episode;
        _versionKey = string.IsNullOrEmpty(versionKey) ? episode.MediaPath : versionKey;
        _progressStore = progressStore;
        _transportLease = transportLease;
        _surfaceAttached = surfaceAttached;
        _httpProxy = httpProxy;
        _durationMs = Convert.ToInt64(episode.Duration.TotalMilliseconds, CultureInfo.InvariantCulture);
    }

    internal static async Task<LibMpvPlaybackSession> StartAsync(
        ILibMpvClient client,
        LibraryEpisode episode,
        AppSettings settings,
        IPlaybackProgressStore progressStore,
        bool headless,
        IntPtr? windowHandle,
        IAsyncDisposable? transportLease,
        MpvWindowsVideoOptions? videoOptions,
        long? startPositionMs = null,
        long? endPositionMs = null,
        bool forceStartPosition = false,
        string? httpProxy = null,
        string? versionKey = null)
    {
        var session = new LibMpvPlaybackSession(
            client,
            episode,
            progressStore,
            null,
            surfaceAttached: !headless && windowHandle is { } handle && handle != IntPtr.Zero,
            httpProxy: httpProxy,
            versionKey: versionKey);
        try
        {
            session.Configure(settings, headless, windowHandle, videoOptions, startPositionMs, endPositionMs, forceStartPosition);
            client.RequestLogMessages("warn");
            EnsureNativeSuccess(client.Initialize(), AppStrings.Get("mpv.initFailed"));
            session.TryApplyRife();
            EnsureNativeSuccess(client.Command(["loadfile", episode.MediaPath, "replace"]), AppStrings.Get("mpv.loadFailed"));
            await session.WaitForFileLoadedAsync().ConfigureAwait(false);
            session.LoadExternalSubtitles(episode.SubtitlePaths, settings.PreferredSubtitleLanguage);
            session.LoadExternalAudio(episode.ExternalAudioPaths);
            // Optional Anime4K shaders depend on the detected video color space; try once
            // after file-loaded and let the monitor retry until video-params is available.
            session.TryApplyQualityEnhancement();
            session._transportLease = transportLease;
            session.StartMonitoring();
            return session;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static Task<LibMpvPlaybackSession> StartAsync(
        string libraryPath,
        LibraryEpisode episode,
        AppSettings settings,
        IPlaybackProgressStore progressStore,
        bool headless,
        IntPtr? windowHandle,
        IAsyncDisposable? transportLease,
        MpvWindowsVideoOptions? videoOptions,
        long? startPositionMs = null,
        long? endPositionMs = null,
        bool forceStartPosition = false,
        string? httpProxy = null,
        string? versionKey = null)
    {
        var client = LibMpvClient.Create(libraryPath);
        try
        {
            return StartAsync(
                client,
                episode,
                settings,
                progressStore,
                headless,
                windowHandle,
                transportLease,
                videoOptions,
                startPositionMs,
                endPositionMs,
                forceStartPosition,
                httpProxy,
                versionKey);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task Completion => _completionSource.Task;
    public LibraryEpisode Episode => _episode;
    public bool WasCompleted { get; private set; }
    public long PositionMs => Interlocked.Read(ref _positionMs);
    public long DurationMs => Interlocked.Read(ref _durationMs);
    public bool IsPaused => Volatile.Read(ref _paused);
    public string? LastError { get; private set; }
    public IReadOnlyList<PlaybackSubtitleTrack> SubtitleTracks
    {
        get { lock (_stateSync) return _subtitleTracks.ToArray(); }
    }
    public int? SelectedSubtitleTrackId
    {
        get { lock (_stateSync) return _selectedSubtitleTrackId; }
    }
    public IReadOnlyList<MpvAudioTrack> AudioTracks
    {
        get { lock (_stateSync) return _audioTracks.ToArray(); }
    }
    public int? SelectedAudioTrackId
    {
        get { lock (_stateSync) return _selectedAudioTrackId; }
    }
    public double Speed => Volatile.Read(ref _speed);
    public double VolumePercent => Volatile.Read(ref _volumePercent);
    public bool IsMuted => Volatile.Read(ref _muted);
    public MpvPlaybackInfo PlaybackInfo => BuildPlaybackInfo();
    public AudioDspFilterGraph? AppliedAudioDsp => _appliedAudioDsp;
    public AudioDspChannelLayout? AppliedAudioDspChannelLayout => _appliedAudioDspChannelLayout;
    public MpvQualityEnhancementStatus? QualityEnhancement => Volatile.Read(ref _qualityStatus);
    public bool IsActive => !Completion.IsCompleted && Volatile.Read(ref _ending) == 0;
    public bool IsPlaying => IsActive && !IsPaused;
    public MpvNativeDiagnostics GetNativeDiagnostics()
    {
        var properties = new List<MpvNativePropertySample>(DiagnosticPropertyNames.Length);
        if (Volatile.Read(ref _disposed) == 0)
        {
            foreach (var name in DiagnosticPropertyNames)
            {
                try
                {
                    var value = _client.GetPropertyString(name);
                    if (!string.IsNullOrWhiteSpace(value))
                        properties.Add(new(name, value.Length <= 256 ? value : value[..256]));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        MpvNativeLogMessage[] logs;
        lock (_nativeLogSync) logs = _nativeLogs.ToArray();
        return new(Environment.TickCount64, _surfaceAttached, properties, logs);
    }
    public event EventHandler? SubtitleTracksChanged;
    public event EventHandler? AudioTracksChanged;
    public event EventHandler? PlaybackInfoChanged;

    internal void StartMonitoring() => _monitorTask ??= MonitorAsync();

    public Task SetSubtitleTrackAsync(int? trackId) => ExecuteCommandAsync(new MpvPlaybackCommand("subtitle", SubtitleTrackId: trackId));

    public Task SetAudioTrackAsync(int? trackId) => ExecuteCommandAsync(new MpvPlaybackCommand("audio", AudioTrackId: trackId));

    public Task SeekAsync(long positionMs) => ExecuteCommandAsync(new MpvPlaybackCommand("seek", PositionMs: positionMs));

    public Task SeekRelativeAsync(long deltaMs) => ExecuteCommandAsync(new MpvPlaybackCommand("seek_relative", DeltaMs: deltaMs));

    public Task SetSpeedAsync(float speed) => ExecuteCommandAsync(new MpvPlaybackCommand("speed", Speed: speed));

    public Task SetVolumeAsync(double volumePercent) =>
        ExecuteCommandAsync(new MpvPlaybackCommand("set_volume", VolumePercent: volumePercent));

    public Task SetMutedAsync(bool muted) =>
        ExecuteCommandAsync(new MpvPlaybackCommand("set_mute", IsMuted: muted));

    public Task TogglePauseAsync() => ExecuteCommandAsync(new MpvPlaybackCommand("toggle"));

    public Task ApplyAudioDspAsync(AudioDspFilterGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        EnsureActive();
        var value = string.IsNullOrWhiteSpace(graph.AfValue) ? string.Empty : $"lavfi=[{graph.AfValue}]";
        EnsureNativeSuccess(_client.SetPropertyString("af", value), AppStrings.Get("mpv.afFailed"));
        _appliedAudioDsp = graph;
        return Task.CompletedTask;
    }

    public Task<string?> GetAudioFilterGraphAsync()
    {
        if (!IsActive) return Task.FromResult<string?>(null);
        return Task.FromResult(_client.GetPropertyString("af"));
    }

    public Task<MpvPlaybackInfo> GetPlaybackInfoAsync()
    {
        if (IsActive) SampleRuntimeState();
        return Task.FromResult(PlaybackInfo);
    }

    public Task ExecuteCommandAsync(PlaybackControlCommand request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ExecuteCommandAsync(new MpvPlaybackCommand(
            request.Command,
            request.PositionMs,
            request.DeltaMs,
            request.Speed,
            request.SubtitleTrackId,
            request.AudioTrackId,
            request.VolumePercent,
            request.IsMuted));
    }

    public Task ExecuteCommandAsync(MpvPlaybackCommand request)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureActive();
        switch (request.Command.Trim().ToLowerInvariant())
        {
            case "pause":
                SetProperty("pause", "yes");
                _paused = true;
                break;
            case "resume":
            case "play":
                SetProperty("pause", "no");
                _paused = false;
                break;
            case "toggle":
                EnsureNativeSuccess(_client.Command(["cycle", "pause"]), AppStrings.Get("mpv.toggleFailed"));
                _paused = !_paused;
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "cycle_mute":
                EnsureNativeSuccess(_client.Command(["cycle", "mute"]), "libmpv mute toggle failed");
                _muted = TryReadBoolean("mute") ?? !_muted;
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "volume":
                var volumeDelta = request.DeltaMs ?? 0;
                EnsureNativeSuccess(
                    _client.Command(["add", "volume", volumeDelta.ToString(CultureInfo.InvariantCulture)]),
                    "libmpv volume adjustment failed");
                Volatile.Write(ref _volumePercent, Math.Clamp(
                    TryReadDouble("volume") ?? VolumePercent + volumeDelta,
                    0,
                    100));
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "set_volume":
                var volumePercent = request.VolumePercent ?? throw new ArgumentException(AppStrings.Get("mpv.noVolume"), nameof(request));
                if (!double.IsFinite(volumePercent)) throw new ArgumentOutOfRangeException(nameof(request));
                volumePercent = Math.Clamp(volumePercent, 0, 100);
                SetProperty("volume", volumePercent.ToString("0.###", CultureInfo.InvariantCulture));
                Volatile.Write(ref _volumePercent, volumePercent);
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "set_mute":
                var muted = request.IsMuted ?? throw new ArgumentException(AppStrings.Get("mpv.noMute"), nameof(request));
                SetProperty("mute", muted ? "yes" : "no");
                _muted = muted;
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "seek":
                SeekAbsolute(request.PositionMs ?? 0);
                break;
            case "seek_relative":
                SeekAbsolute(PositionMs + (request.DeltaMs ?? 0));
                break;
            case "skip_forward":
                SeekAbsolute(PositionMs + (request.DeltaMs ?? 30_000));
                break;
            case "skip_backward":
                SeekAbsolute(PositionMs - (request.DeltaMs ?? 10_000));
                break;
            case "speed":
                var speed = request.Speed ?? 1;
                if (!float.IsFinite(speed) || speed <= 0) throw new ArgumentOutOfRangeException(nameof(request));
                SetProperty("speed", speed.ToString(CultureInfo.InvariantCulture));
                Volatile.Write(ref _speed, speed);
                PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "subtitle":
                SetProperty("sid", request.SubtitleTrackId?.ToString(CultureInfo.InvariantCulture) ?? "no");
                UpdateSelectedSubtitle(request.SubtitleTrackId);
                break;
            case "audio":
                SetProperty("aid", request.AudioTrackId?.ToString(CultureInfo.InvariantCulture) ?? "no");
                UpdateSelectedAudio(request.AudioTrackId);
                break;
            case "stop":
                Interlocked.Exchange(ref _explicitStop, 1);
                Interlocked.Exchange(ref _ending, 1);
                _client.Command(["quit"]);
                if (_monitorTask is null) Complete(false);
                break;
            default:
                throw new ArgumentException(AppStrings.Get("mpv.unknownCommand", request.Command), nameof(request));
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            if (_disposeTask is null)
            {
                Interlocked.Exchange(ref _disposed, 1);
                // native terminate_destroy blocks until the player has shut down and
                // also runs inline when Completion is already finished. Never let that
                // synchronous teardown execute on a UI thread.
                _disposeTask = Task.Run(DisposeCoreAsync);
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            if (IsActive)
            {
                try
                {
                    await ExecuteCommandAsync(new MpvPlaybackCommand("stop")).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    RecordError(error);
                    Complete(false);
                }
            }

            if (_monitorTask is not null)
            {
                try
                {
                    await Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Complete(false);
                }
            }
            else
            {
                Complete(false);
            }
        }
        finally
        {
            try
            {
                // A naturally ended file stays loaded because keep-open is on.
                // Destroying libmpv in that state after spatial video playback was
                // observed to crash the process on EOF.  Unload the kept-open file
                // the same way an explicit stop does, then give the native output
                // thread time to drain before terminating the client.
                if (Completion.IsCompletedSuccessfully && Volatile.Read(ref _naturalEnd) != 0)
                {
                    _client.Command(["stop"]);
                    await Task.Delay(200).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                RecordError(error);
            }

            try
            {
                _client.Dispose();
            }
            catch (Exception error)
            {
                RecordError(error);
            }

            var transportLease = Interlocked.Exchange(ref _transportLease, null);
            if (transportLease is not null)
            {
                try
                {
                    await transportLease.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    RecordError(error);
                }
            }
        }
    }

    private Task MonitorAsync() => Task.Run(MonitorLoop);

    private async Task WaitForFileLoadedAsync()
    {
        await Task.Run(() =>
        {
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 30;
            while (Stopwatch.GetTimestamp() < deadline)
            {
                var nativeEvent = _client.WaitEvent(0.2);
                if (nativeEvent.EventId == MpvEventFileLoaded) return;
                if (nativeEvent.EventId == MpvEventLogMessage && nativeEvent.LogMessage is { } loadLog)
                {
                    CaptureNativeLog(loadLog);
                    continue;
                }
                if (nativeEvent.EventId == MpvEventShutdown)
                    throw new InvalidOperationException(AppStrings.Get("mpv.closedEarly"));
                if (nativeEvent.EventId == MpvEventEndFile)
                {
                    var error = nativeEvent.EndFile?.Error ?? nativeEvent.Error;
                    var nativeTail = MpvProxyResolver.RedactUrlsToHosts(FormatNativeLogTail());
                    var detail = nativeTail.Length == 0 ? string.Empty : $" Native log: {nativeTail}";
                    throw new InvalidOperationException(
                        $"libmpv media load ended before file-loaded (error code {error}).{detail}");
                }
            }
            throw new TimeoutException(AppStrings.Get("mpv.loadTimeout"));
        }).ConfigureAwait(false);
    }

    private void MonitorLoop()
    {
        var sampleInterval = Stopwatch.StartNew();
        var progressInterval = Stopwatch.StartNew();
        try
        {
            while (IsActive)
            {
                var nativeEvent = _client.WaitEvent(0.2);
                if (nativeEvent.EventId == MpvEventShutdown) break;
                if (nativeEvent.EventId == MpvEventLogMessage && nativeEvent.LogMessage is { } logMessage)
                    CaptureNativeLog(logMessage);
                if (nativeEvent.EventId == MpvEventEndFile)
                {
                    HandleEndFile(nativeEvent);
                    break;
                }
                if (sampleInterval.Elapsed >= TimeSpan.FromMilliseconds(500))
                {
                    SampleRuntimeState();
                    TryApplyQualityEnhancement();
                    sampleInterval.Restart();
                }
                if (progressInterval.Elapsed >= TimeSpan.FromSeconds(15))
                {
                    PersistProgressIfDue(progressInterval.Elapsed);
                    progressInterval.Restart();
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
        {
            RecordError(error);
        }
        finally
        {
            Complete(Volatile.Read(ref _explicitStop) == 0 && Volatile.Read(ref _naturalEnd) != 0);
        }
    }

    private string FormatNativeLogTail()
    {
        lock (_nativeLogSync)
        {
            return string.Join(" | ", _nativeLogs.TakeLast(8).Select(message => message.Text));
        }
    }

    private void CaptureNativeLog(LibMpvLogMessage message)
    {
        if (_rifeRequest?.Plan is not null && Volatile.Read(ref _rifeDegradeRequested) == 0 &&
            IsRifeInitFailure(message.Text))
        {
            DegradeRife(RifeEnhancementReasons.InitFailed, fallbackInterpolation: true);
        }

        // User shaders are optional. If libmpv reports a shader compilation problem
        // after we applied the Anime4K chain, clear the shaders and degrade gracefully
        // instead of leaving the session in a half-applied state.
        if (Volatile.Read(ref _qualityApplied) != 0 &&
            _qualityStatus is { ShaderState: MpvQualityShaderStates.Applied } appliedStatus &&
            IsShaderCompilationFailure(message.Text))
        {
            _ = _client.SetPropertyString("glsl-shaders", string.Empty);
            Volatile.Write(ref _qualityStatus, appliedStatus with
            {
                ShaderState = MpvQualityShaderStates.Failed,
                DegradedReasonKey = MpvQualityDegradedReasons.ShaderFailed,
                AppliedShaderFiles = [],
            });
            RecordQualityLog(1, $"Anime4K shader compilation failed; user shaders cleared: {message.Text}");
        }

        // libmpv warns (not fails) when the Dolby Vision enhancement layer cannot be
        // decoded or composed and it falls back to base-layer-only rendering.
        if (!string.IsNullOrEmpty(message.Text) &&
            (message.Text.Contains("enhancement-layer", StringComparison.OrdinalIgnoreCase) ||
             message.Text.Contains("enhancement layer", StringComparison.OrdinalIgnoreCase) ||
             message.Text.Contains("dovi_split", StringComparison.OrdinalIgnoreCase) ||
             message.Text.Contains("rendering base layer only", StringComparison.OrdinalIgnoreCase)))
        {
            Interlocked.Exchange(ref _enhancementLayerDegraded, 1);
        }

        var log = new MpvNativeLogMessage(
            Environment.TickCount64,
            message.Prefix,
            message.Level,
            RotatingLocalLogStore.Redact(message.Text));
        lock (_nativeLogSync)
        {
            if (_nativeLogs.Count == NativeLogLimit) _nativeLogs.Dequeue();
            _nativeLogs.Enqueue(log);
        }
    }

    private void Configure(
        AppSettings settings,
        bool headless,
        IntPtr? windowHandle,
        MpvWindowsVideoOptions? videoOptions,
        long? startPositionMs,
        long? endPositionMs,
        bool forceStartPosition)
    {
        SetOption("idle", "yes");
        SetOption("force-window", headless ? "no" : "yes");
        SetOption("keep-open", "yes");
        SetOption("resume-playback", "no");
        SetOption("sub-ass-override", "no");
        SetOption("audio-file-auto", _episode.ExternalAudioPaths.Count == 0 ? "fuzzy" : "no");
        SetOption("sub-auto", "fuzzy");
        if (!string.IsNullOrWhiteSpace(_httpProxy)) SetOption("http-proxy", _httpProxy);
        if (headless)
        {
            SetOption("vo", "null");
            SetOption("ao", "null");
        }
        else
        {
            foreach (var argument in MpvWindowsVideoOptionMapper.BuildArguments(videoOptions)) SetOptionArgument(argument);
            _qualityOptions = videoOptions?.Quality;
            _qualityDisplayPipeline = videoOptions?.DisplayPipeline ?? MpvDisplayPipeline.Auto;
            _rifeRequest = videoOptions?.Rife;
            if (_rifeRequest?.Plan is { } rifePlan)
            {
                try
                {
                    Environment.SetEnvironmentVariable("VSSCRIPT_PATH", rifePlan.VSScriptPath);
                    EnsureRifeDependencyDirectory(Path.GetDirectoryName(rifePlan.VSScriptPath));
                }
                catch (Exception error) when (error is ArgumentException or SecurityException or InvalidOperationException)
                {
                    RecordQualityLog(2, $"Could not configure the RIFE enhancement pack runtime: {error.Message}");
                }
            }
            foreach (var argument in MpvQualityEnhancementPlanner.BuildInitialArguments(_qualityOptions))
                TrySetOptionArgument(argument);
            ConfigureQualityShaderCache();
            SetOption("osc", "no");
            SetOption("input-default-bindings", "no");
            SetOption("input-vo-keyboard", "no");
            if (windowHandle is { } handle && handle != IntPtr.Zero)
                SetOption("wid", handle.ToInt64().ToString(CultureInfo.InvariantCulture));
        }

        if (startPositionMs is > 0)
        {
            SetOption("start", (startPositionMs.Value / 1_000d).ToString(CultureInfo.InvariantCulture));
        }
        else if (forceStartPosition)
        {
            // Explicit "play from the beginning": startPositionMs = 0 normally means
            // "not supplied", which would silently resume the stored position.
            SetOption("start", "0");
        }
        else
        {
            var progress = _progressStore.Get(_episode.ProgressKey);
            if (progress is { IsCompleted: false, PositionMs: > 0 })
                SetOption("start", (progress.PositionMs / 1_000d).ToString(CultureInfo.InvariantCulture));
        }

        if (endPositionMs is > 0)
            SetOption("end", (endPositionMs.Value / 1_000d).ToString(CultureInfo.InvariantCulture));

        var languages = settings.PreferredSubtitleLanguage switch
        {
            "zh_hans" => "zh-Hans,zh-CN,chs,sc,chi,zho",
            "zh_hant" => "zh-Hant,zh-TW,cht,tc,chi,zho",
            "zh" => "zh-Hans,zh-Hant,zh-CN,zh-TW,chi,zho",
            "en" => "eng,en",
            "ja" => "jpn,ja",
            _ => null,
        };
        if (languages is not null) SetOption("slang", languages);

        // AES67 is an explicit PCM-only network path: it ignores WASAPI exclusive,
        // direct sample-rate bypass and compressed passthrough. The AO still runs
        // after mpv's DSP/loudness filters and never falls back to a local device.
        if (settings.AudioAes67Enabled)
        {
            foreach (var argument in MpvAes67OutputOptions.BuildArguments(settings)) SetOptionArgument(argument);
        }

        var spatialAudioEnabled = settings.AudioSpatialEnabled;
        var audioPassthroughMode = settings.AudioAes67Enabled || spatialAudioEnabled
            ? MpvAudioPassthroughMode.Off
            : MpvAudioPassthroughOptionMapper.ParseMode(settings.AudioPassthroughMode);
        if (MpvAudioPassthroughOptionMapper.IsEnabled(audioPassthroughMode))
        {
            // Bitstream passthrough needs an exclusive WASAPI stream and cannot be
            // combined with the PCM audio filter chain (PEQ/DSP/loudness). Filters are
            // skipped entirely while passthrough is selected; mpv falls back to PCM
            // decoding on its own when the device/AVR rejects the passthrough format.
            foreach (var argument in MpvAudioPassthroughOptionMapper.BuildArguments(
                         audioPassthroughMode,
                         settings.AudioPassthroughCodecs,
                         settings.AudioPassthroughDevice))
                SetOptionArgument(argument);
        }
        else
        {
            if (!settings.AudioAes67Enabled && !MpvSpatialAudioOptions.UsesAsio(settings))
                ApplyAudioSrcBypass(settings);

            if (spatialAudioEnabled)
            {
                foreach (var argument in MpvSpatialAudioOptions.BuildArguments(
                             settings, MpvSpatialAudioOptions.ResolveRuntimeDirectory()))
                    SetOptionArgument(argument);
            }

            var audioDsp = (settings.AudioDsp ?? AudioDspConfig.Neutral()).Normalize();
            var preset = audioDsp.Presets!.First(item => item.Id.Equals(audioDsp.SelectedPresetId, StringComparison.OrdinalIgnoreCase));
            var layout = AudioDspChannelLayout.ForId(preset.ChannelLayoutId);
            var graph = AudioDspFilterGraphCompiler.Compile(
                audioDsp,
                layout,
                48_000,
                AudioBalanceLevels.FromStorageValue(settings.AudioBalance));
            // The DSP graph's channelsplit only handles stereo/5.1/7.1; object
            // rendering already produces the final N-channel mix, so skip the
            // whole graph while spatial audio is on.
            if (!spatialAudioEnabled && graph.MpvArguments.Count > 0)
            {
                foreach (var argument in graph.MpvArguments) SetOptionArgument(argument);
                _appliedAudioDsp = graph;
                _appliedAudioDspChannelLayout = layout;
            }
        }
    }

    /// <summary>Sample-rate-converter output policy: system lets the device decide,
    /// software resamples to a fixed rate, direct requests exclusive WASAPI.
    /// Direct falls back to software mapping while DSP is enabled.</summary>
    private void ApplyAudioSrcBypass(AppSettings settings)
    {
        var dspEnabled = settings.AudioDsp?.Enabled == true;
        var mode = AppSettingsStore.NormalizeAudioSrcBypass(settings.AudioSrcBypass);
        if (mode == "direct" && !dspEnabled)
        {
            SetOption("ao", "wasapi");
            // mpv 0.41 removed the old --ao-wasapi-exclusive alias; exclusive WASAPI
            // output is requested through --audio-exclusive.
            SetOption("audio-exclusive", "yes");
            return;
        }
        if (mode == "software" || (mode == "direct" && dspEnabled))
            SetOption("audio-samplerate", AppSettingsStore.NormalizeAudioOutputSampleRate(settings.AudioOutputSampleRate)
                .ToString(CultureInfo.InvariantCulture));
    }

    private void LoadExternalAudio(IEnumerable<string> audioPaths)
    {
        foreach (var path in audioPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path) && !IsRemotePath(path)) continue;
            var result = _client.Command(["audio-add", path, "auto"]);
            if (result < 0) LastError = AppStrings.Get("mpv.sidecarFailed", MediaDisplayText.FileName(path));
        }
    }

    private void LoadExternalSubtitles(IEnumerable<string> subtitlePaths, string preference)
    {
        var paths = subtitlePaths.Where(path => File.Exists(path) || IsRemotePath(path)).ToArray();
        if (paths.Length == 0) return;
        var ordered = MpvPlayerLauncher.PrioritizeSubtitlePaths(paths, preference);
        foreach (var path in ordered) EnsureNativeSuccess(_client.Command(["sub-add", path, "auto"]), AppStrings.Get("mpv.subAddFailed"));
        var preferredTrackId = FindExternalSubtitleTrackId(ordered[0]);
        if (preferredTrackId is not null)
            SetProperty("sid", preferredTrackId.Value.ToString(CultureInfo.InvariantCulture));
    }

    private void SetOptionArgument(string argument)
    {
        if (!argument.StartsWith("--", StringComparison.Ordinal)) return;
        var option = argument[2..];
        var separator = option.IndexOf('=');
        SetOption(
            separator < 0 ? option : option[..separator],
            separator < 0 ? "yes" : option[(separator + 1)..]);
    }

    private void SetOption(string name, string value) =>
        EnsureNativeSuccess(_client.SetOptionString(name, value), AppStrings.Get("mpv.optionFailed", name));

    /// <summary>Quality enhancement is optional: a missing/unsupported option must
    /// degrade the feature instead of failing the whole playback session.</summary>
    private void TrySetOptionArgument(string argument)
    {
        if (!argument.StartsWith("--", StringComparison.Ordinal)) return;
        var option = argument[2..];
        var separator = option.IndexOf('=');
        var name = separator < 0 ? option : option[..separator];
        var value = separator < 0 ? "yes" : option[(separator + 1)..];
        if (_client.SetOptionString(name, value) < 0)
            RecordQualityLog(2, $"Optional quality option '--{name}' is not supported by this libmpv build; skipped.");
    }

    /// <summary>VSScript.dll imports the portable Python and support DLLs that sit beside it.
    /// libmpv loads it by absolute path while the host executable lives in another directory;
    /// adding the pack directory to the process DLL search path makes those imports resolvable.</summary>
    private static void EnsureRifeDependencyDirectory(string? directory)
    {
        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var updated = PrependDependencyDirectory(current, directory);
        if (!string.Equals(updated, current, StringComparison.Ordinal))
            Environment.SetEnvironmentVariable("PATH", updated);
    }

    /// <summary>Prepends a native dependency directory to a PATH-style search value,
    /// ignoring an existing entry regardless of quotes, trailing separators or case.</summary>
    internal static string PrependDependencyDirectory(string searchPath, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return searchPath;
        var normalized = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var entry in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = entry.Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(candidate) && string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                return searchPath;
        }
        return normalized + Path.PathSeparator + searchPath;
    }

    private void ConfigureQualityShaderCache()
    {
        if (_qualityOptions is not { IsEnabled: true }) return;
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MiruPlay",
                "cache",
                "shader");
            Directory.CreateDirectory(directory);
            TrySetOptionArgument("--gpu-shader-cache=yes");
            TrySetOptionArgument($"--gpu-shader-cache-dir={directory.Replace('\\', '/')}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            RecordQualityLog(2, $"Could not prepare the libmpv shader cache directory: {error.Message}");
        }
    }

    /// <summary>Adds the RIFE vapoursynth filter before loadfile so the first frame is
    /// already interpolated. Skipped plans keep a status reason so the UI can explain the
    /// degradation instead of silently pretending RIFE is running.</summary>
    private void TryApplyRife()
    {
        var request = _rifeRequest;
        if (request is null)
        {
            _rifeState = RifeEnhancementStates.NotRequested;
            return;
        }
        var plan = request.Plan;
        if (plan is null)
        {
            _rifeState = RifeEnhancementStates.Skipped;
            _rifeReason = request.DegradedReasonKey ?? RifeEnhancementReasons.NotInstalled;
            UpdateRifeQualityStatus();
            return;
        }
        var argument = "@rife:" + RifePlaybackScriptBuilder.BuildFilterArgument(plan.ScriptPath);
        var result = _client.Command(["vf", "add", argument]);
        if (result < 0)
        {
            DegradeRife(RifeEnhancementReasons.InitFailed, fallbackInterpolation: true);
            return;
        }
        _rifeState = RifeEnhancementStates.Applied;
        _rifeReason = null;
        _rifeDropBaseline = -1;
        RecordQualityLog(
            1,
            $"RIFE frame interpolation enabled (model={plan.Model}, factor={plan.Factor}x, " +
            $"processingHeight={plan.ProcessingHeight}, gpuThread={plan.GpuThread}).");
        UpdateRifeQualityStatus();
    }

    private void DegradeRife(string reasonKey, bool fallbackInterpolation)
    {
        if (Interlocked.Exchange(ref _rifeDegradeRequested, 1) != 0) return;
        _rifeState = RifeEnhancementStates.Failed;
        _rifeReason = reasonKey;
        try
        {
            _client.Command(["vf", "remove", "@rife"]);
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
        }
        if (fallbackInterpolation)
        {
            TrySetOptionalProperty("video-sync", "display-resample");
            TrySetOptionalProperty("interpolation", "yes");
            TrySetOptionalProperty("tscale", "oversample");
        }
        RecordQualityLog(2, $"RIFE frame interpolation disabled ({reasonKey}); falling back to standard mpv playback.");
        UpdateRifeQualityStatus();
    }

    private void TrySetOptionalProperty(string name, string value)
    {
        try
        {
            _client.SetPropertyString(name, value);
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void UpdateRifeQualityStatus()
    {
        var options = _qualityOptions;
        if (options is null) return;
        var rifePlan = _rifeRequest?.Plan;
        var current = Volatile.Read(ref _qualityStatus);
        if (current is not null)
        {
            Volatile.Write(ref _qualityStatus, current with
            {
                RifeState = _rifeState,
                RifeDegradedReasonKey = _rifeReason,
                RifeFactor = rifePlan?.Factor,
                RifeProcessingHeight = rifePlan?.ProcessingHeight,
            });
            return;
        }
        Volatile.Write(ref _qualityStatus, MpvQualityEnhancementPlanner.BuildStatus(
            options,
            new MpvQualityShaderPlan(MpvQualityShaderDecision.NotRequested, []),
            rifeState: _rifeState,
            rifeDegradedReasonKey: _rifeReason,
            rifeFactor: rifePlan?.Factor,
            rifeProcessingHeight: rifePlan?.ProcessingHeight));
    }

    /// <summary>Detects HDR content and sustained A/V desync while RIFE is running and
    /// degrades to plain mpv without interrupting playback.</summary>
    private void MonitorRifeRuntime()
    {
        if (_rifeRequest?.Plan is null) return;
        if (Volatile.Read(ref _rifeDegradeRequested) != 0) return;
        if (!string.Equals(_rifeState, RifeEnhancementStates.Applied, StringComparison.Ordinal)) return;
        if (_video is { IsHdr: true })
        {
            DegradeRife(RifeEnhancementReasons.HdrContent, fallbackInterpolation: false);
            return;
        }
        var now = Environment.TickCount64;
        if (_rifeDropBaseline < 0)
        {
            _rifeDropBaseline = TryReadInt("frame-drop-count") ?? 0;
            _rifeDropTicks = (int)Math.Min(int.MaxValue, now);
            return;
        }
        if (now - _rifeDropTicks < 2_000) return;
        var drops = TryReadInt("frame-drop-count") ?? _rifeDropBaseline;
        var avsync = TryReadDouble("avsync") ?? 0;
        if (drops - _rifeDropBaseline >= 8 || Math.Abs(avsync) > 0.2)
        {
            DegradeRife(RifeEnhancementReasons.Performance, fallbackInterpolation: true);
            return;
        }
        _rifeDropBaseline = drops;
        _rifeDropTicks = (int)Math.Min(int.MaxValue, now);
    }

    /// <summary>Applies the requested Anime4K chain once the video color space is
    /// known. HDR content and HDR passthrough deliberately skip the SDR-tuned shaders
    /// while keeping the built-in scaler/interpolation options.</summary>
    private void TryApplyQualityEnhancement()
    {
        var options = _qualityOptions;
        if (options is null || !options.IsEnabled) return;
        if (Volatile.Read(ref _qualityApplied) != 0) return;

        var transfer = _client.GetPropertyString("video-params/gamma");
        var primaries = _client.GetPropertyString("video-params/primaries");
        var width = TryReadInt("video-params/w");
        var height = TryReadInt("video-params/h");
        var signalPeak = TryReadDouble("video-params/sig-peak");
        var contentKnown = !string.IsNullOrWhiteSpace(transfer) ||
            !string.IsNullOrWhiteSpace(primaries) ||
            width is not null ||
            signalPeak is not null;
        var video = contentKnown
            ? new MpvVideoTrackInfo(null, null, primaries, transfer, width, height)
            : null;
        var plan = MpvQualityEnhancementPlanner.PlanShaders(
            options,
            _qualityDisplayPipeline,
            video,
            signalPeak,
            options.ShaderDirectory);

        switch (plan.Decision)
        {
            case MpvQualityShaderDecision.NotReady:
                return;
            case MpvQualityShaderDecision.NotRequested:
                SetQualityStatus(options, plan);
                return;
            case MpvQualityShaderDecision.Apply:
                var shaderList = MpvAnime4KShaderCatalog.BuildShaderListValue(plan.ShaderPaths);
                if (_client.SetPropertyString("glsl-shaders", shaderList) < 0)
                {
                    RecordQualityLog(2, "libmpv rejected the Anime4K shader list; falling back to built-in scaling.");
                    SetQualityStatus(options, plan, MpvQualityShaderStates.Failed, MpvQualityDegradedReasons.ShaderFailed);
                    return;
                }
                RecordQualityLog(
                    3,
                    $"Anime4K preset '{MpvQualityPresetSettings.ToStorageValue(options.Anime4K)}' applied with {plan.ShaderPaths.Count} shader file(s).");
                SetQualityStatus(options, plan);
                return;
            default:
                var missing = plan.MissingFiles is { Count: > 0 } files ? string.Join(", ", files) : string.Empty;
                RecordQualityLog(
                    2,
                    $"Anime4K skipped ({plan.DegradedReasonKey}); missing: {(missing.Length == 0 ? "none" : missing)}.");
                SetQualityStatus(options, plan);
                return;
        }
    }

    private void SetQualityStatus(
        MpvQualityEnhancementOptions options,
        MpvQualityShaderPlan plan,
        string? shaderStateOverride = null,
        string? degradedReasonOverride = null)
    {
        var rifePlan = _rifeRequest?.Plan;
        Volatile.Write(
            ref _qualityStatus,
            MpvQualityEnhancementPlanner.BuildStatus(
                options,
                plan,
                shaderStateOverride,
                degradedReasonOverride,
                _rifeState,
                _rifeReason,
                rifePlan?.Factor,
                rifePlan?.ProcessingHeight));
        Interlocked.Exchange(ref _qualityApplied, 1);
    }

    private void RecordQualityLog(int level, string text)
    {
        var log = new MpvNativeLogMessage(Environment.TickCount64, "miruplay/quality", level, text);
        lock (_nativeLogSync)
        {
            if (_nativeLogs.Count == NativeLogLimit) _nativeLogs.Dequeue();
            _nativeLogs.Enqueue(log);
        }
    }

    private static bool IsRemotePath(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static bool IsRifeInitFailure(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.IndexOf("vapoursynth", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("could not init vs", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }
        return text.Contains("could not init", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("script evaluation failed", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("failed to load", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("creating filter", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("disabling filter", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("failed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShaderCompilationFailure(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf("shader", StringComparison.OrdinalIgnoreCase) < 0) return false;
        return text.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("error", StringComparison.OrdinalIgnoreCase);
    }

    private void SampleRuntimeState()
    {
        if (!IsActive) return;
        if (TryReadDouble("time-pos") is { } position) Interlocked.Exchange(ref _positionMs, ToMilliseconds(position));
        if (TryReadDouble("duration") is { } duration) Interlocked.Exchange(ref _durationMs, ToMilliseconds(duration));
        if (TryReadBoolean("pause") is { } paused) _paused = paused;
        if (TryReadDouble("speed") is { } speed && double.IsFinite(speed)) Volatile.Write(ref _speed, speed);
        if (TryReadDouble("volume") is { } volume && double.IsFinite(volume))
            Volatile.Write(ref _volumePercent, Math.Clamp(volume, 0, 100));
        if (TryReadBoolean("mute") is { } muted) _muted = muted;
        _fileName = _client.GetPropertyString("filename");
        _mediaTitle = _client.GetPropertyString("media-title");
        _containerFormat = _client.GetPropertyString("file-format");
        _audioCodec = _client.GetPropertyString("audio-codec-name");
        var audioOutputFormat = _client.GetPropertyString("audio-out-params/format");
        _audioOutputFormat = string.IsNullOrWhiteSpace(audioOutputFormat) ? null : audioOutputFormat;
        var audioOutputChannels = _client.GetPropertyString("audio-out-params/channels");
        _audioOutputChannels = string.IsNullOrWhiteSpace(audioOutputChannels) ? null : audioOutputChannels;
        _audioPassthroughActive = MpvAudioPassthroughOptionMapper.IsPassthroughFormat(_audioOutputFormat);
        var videoCodec = _client.GetPropertyString("video-codec");
        var pixelFormat = _client.GetPropertyString("video-params/pixelformat");
        var primaries = _client.GetPropertyString("video-params/primaries");
        var transfer = _client.GetPropertyString("video-params/gamma");
        var width = TryReadInt("video-params/w");
        var height = TryReadInt("video-params/h");
        _video = videoCodec is null && pixelFormat is null && primaries is null && transfer is null && width is null && height is null
            ? null
            : new(videoCodec, pixelFormat, primaries, transfer, width, height);
        MonitorRifeRuntime();
        UpdateTracks();
        PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);
        if (TryReadBoolean("eof-reached") == true)
        {
            Interlocked.Exchange(ref _naturalEnd, 1);
            Interlocked.Exchange(ref _ending, 1);
        }
    }

    private void UpdateTracks()
    {
        var node = _client.GetPropertyNode("track-list", MpvFormatNode);
        if (node?.Kind is not (LibMpvNodeKind.Array or LibMpvNodeKind.Map)) return;
        var values = node.ArrayValue ?? node.MapValue?.Values ?? [];
        var subtitles = new List<PlaybackSubtitleTrack>();
        var audio = new List<MpvAudioTrack>();
        int? dolbyVisionProfile = null;
        int? dolbyVisionLevel = null;
        foreach (var item in values)
        {
            if (item.MapValue is null || GetInt(item, "id") is not { } id) continue;
            var type = GetString(item, "type");
            var language = GetString(item, "lang") ?? "und";
            var title = GetString(item, "title") ?? string.Empty;
            var codec = GetString(item, "codec") ?? string.Empty;
            var externalFileName = GetString(item, "external-filename");
            var external = GetBool(item, "external") || !string.IsNullOrWhiteSpace(externalFileName);
            var selected = GetBool(item, "selected");
            if (type == "sub") subtitles.Add(new(id, language, title, codec, external, externalFileName, selected));
            if (type == "audio") audio.Add(new(id, language, title, codec, external, selected));
            if (type == "video" && selected)
            {
                dolbyVisionProfile = GetInt(item, "dolby-vision-profile");
                dolbyVisionLevel = GetInt(item, "dolby-vision-level");
            }
        }

        if (dolbyVisionProfile is not null || dolbyVisionLevel is not null)
        {
            _video = (_video ?? new MpvVideoTrackInfo(null, null, null, null, null, null)) with
            {
                DolbyVisionProfile = dolbyVisionProfile,
                DolbyVisionLevel = dolbyVisionLevel,
            };
        }

        var subtitleChanged = false;
        var audioChanged = false;
        lock (_stateSync)
        {
            var selectedSubtitleTrackId = ParseTrackId(_client.GetPropertyString("sid"));
            var selectedAudioTrackId = ParseTrackId(_client.GetPropertyString("aid"));
            subtitleChanged = !_subtitleTracks.SequenceEqual(subtitles) || _selectedSubtitleTrackId != selectedSubtitleTrackId;
            audioChanged = !_audioTracks.SequenceEqual(audio) || _selectedAudioTrackId != selectedAudioTrackId;
            _subtitleTracks = subtitles;
            _audioTracks = audio;
            _selectedSubtitleTrackId = selectedSubtitleTrackId;
            _selectedAudioTrackId = selectedAudioTrackId;
        }
        if (subtitleChanged) SubtitleTracksChanged?.Invoke(this, EventArgs.Empty);
        if (audioChanged) AudioTracksChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SeekAbsolute(long positionMs)
    {
        var seconds = Math.Max(0, positionMs) / 1_000d;
        EnsureNativeSuccess(_client.Command([
            "seek",
            seconds.ToString(CultureInfo.InvariantCulture),
            "absolute+exact",
        ]), AppStrings.Get("mpv.seekFailed"));
        Interlocked.Exchange(ref _positionMs, Math.Max(0, positionMs));
    }

    private void SetProperty(string name, string value) =>
        EnsureNativeSuccess(_client.SetPropertyString(name, value), AppStrings.Get("mpv.propFailed", name));

    private void UpdateSelectedSubtitle(int? trackId)
    {
        var changed = false;
        lock (_stateSync)
        {
            changed = _selectedSubtitleTrackId != trackId;
            _selectedSubtitleTrackId = trackId;
        }
        if (changed) SubtitleTracksChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSelectedAudio(int? trackId)
    {
        var changed = false;
        lock (_stateSync)
        {
            changed = _selectedAudioTrackId != trackId;
            _selectedAudioTrackId = trackId;
        }
        if (changed) AudioTracksChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Complete(bool completed)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        Interlocked.Exchange(ref _ending, 1);
        WasCompleted = completed;
        try
        {
            TrySaveCurrent(completed);
        }
        finally
        {
            _completionSource.TrySetResult(null);
        }
    }

    internal bool PersistProgressIfDue(TimeSpan elapsed)
    {
        if (elapsed < ProgressSaveInterval) return false;
        return TrySaveCurrent(completed: false);
    }

    private bool TrySaveCurrent(bool completed)
    {
        var positionMs = PositionMs;
        var durationMs = DurationMs;
        if (!completed && (durationMs <= 0 || positionMs == _lastPersistedPositionMs && durationMs == _lastPersistedDurationMs)) return false;
        try
        {
            _progressStore.Save(_episode.ProgressKey, positionMs, durationMs, completed);
            _progressStore.RecordPlayedVersion(_episode.ProgressKey, _versionKey);
            _lastPersistedPositionMs = positionMs;
            _lastPersistedDurationMs = durationMs;
            return true;
        }
        catch (Exception error)
        {
            LastError = AppStrings.Get("mpv.progressFailed", error.Message);
            return false;
        }
    }

    private void HandleEndFile(LibMpvEvent nativeEvent)
    {
        var endFile = nativeEvent.EndFile;
        if (endFile?.Reason == LibMpvEndFileReason.Eof)
        {
            Interlocked.Exchange(ref _naturalEnd, 1);
            return;
        }

        var error = endFile?.Error ?? nativeEvent.Error;
        var reason = endFile?.Reason.ToString() ?? "unknown";
        if (error < 0 || endFile?.Reason == LibMpvEndFileReason.Error)
            LastError = $"libmpv playback ended with {reason} (error code {error}).";
    }

    private int? FindExternalSubtitleTrackId(string path)
    {
        var node = _client.GetPropertyNode("track-list", MpvFormatNode);
        var values = node?.ArrayValue ?? node?.MapValue?.Values ?? [];
        foreach (var item in values)
        {
            if (GetString(item, "type") != "sub") continue;
            var externalPath = GetString(item, "external-filename");
            if (externalPath is not null && string.Equals(externalPath, path, StringComparison.OrdinalIgnoreCase))
                return GetInt(item, "id");
        }
        return null;
    }

    private void RecordError(Exception error) => LastError = $"libmpv: {error.Message}";

    private void EnsureActive()
    {
        if (!IsActive) throw new InvalidOperationException(AppStrings.Get("mpv.noSession"));
    }

    private static void EnsureNativeSuccess(int error, string message)
    {
        if (error < 0) throw new InvalidOperationException(AppStrings.Get("mpv.endFile", message, error));
    }

    private double? TryReadDouble(string property)
    {
        var value = _client.GetPropertyString(property);
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
            ? result
            : null;
    }

    private bool? TryReadBoolean(string property)
    {
        var value = _client.GetPropertyString(property);
        return value?.Trim().ToLowerInvariant() switch
        {
            "yes" or "true" or "1" => true,
            "no" or "false" or "0" => false,
            _ => null,
        };
    }

    private int? TryReadInt(string property) =>
        int.TryParse(_client.GetPropertyString(property), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string? GetString(LibMpvNodeValue item, string key) =>
        item.MapValue?.GetValueOrDefault(key)?.StringValue;

    private static int? GetInt(LibMpvNodeValue item, string key)
    {
        var value = item.MapValue?.GetValueOrDefault(key);
        return value?.Int64Value is { } result && result is >= int.MinValue and <= int.MaxValue ? (int)result : null;
    }

    private static bool GetBool(LibMpvNodeValue item, string key) => item.MapValue?.GetValueOrDefault(key)?.FlagValue == true;

    private static int? ParseTrackId(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static long ToMilliseconds(double seconds) =>
        double.IsFinite(seconds) ? Convert.ToInt64(Math.Max(0, seconds) * 1_000, CultureInfo.InvariantCulture) : 0;

    private MpvPlaybackInfo BuildPlaybackInfo()
    {
        lock (_stateSync)
        {
            return new(
                PositionMs,
                DurationMs,
                IsPaused,
                Speed,
                _fileName,
                _mediaTitle,
                _containerFormat,
                _audioCodec,
                _video,
                _audioTracks.ToArray(),
                _subtitleTracks.ToArray(),
                _selectedAudioTrackId,
                _selectedSubtitleTrackId,
                VolumePercent,
                IsMuted,
                _audioOutputFormat,
                _audioOutputChannels,
                _audioPassthroughActive,
                Volatile.Read(ref _enhancementLayerDegraded) != 0);
        }
    }
}
