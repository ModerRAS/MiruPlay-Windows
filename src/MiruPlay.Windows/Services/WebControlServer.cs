using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using MiruPlay.Windows.Models;

namespace MiruPlay.Windows.Services;

public sealed record PlaybackControlCommand(
    string Command,
    long? PositionMs = null,
    long? DeltaMs = null,
    float? Speed = null,
    int? SubtitleTrackId = null,
    int? AudioTrackId = null,
    double? VolumePercent = null,
    bool? IsMuted = null,
    string? VersionEpisodeId = null);

public sealed record PlaybackVersionChoice(string EpisodeId, string VersionLabel);
public sealed record AppUpdateConfigRequest(string ManifestUrl);
public sealed record AppUpdateInstallRequest(bool Confirm);

public sealed record MediaSourceActions(
    Func<IReadOnlyList<MediaSourceInfoDto>> List,
    Func<MediaSourceRequest, Task<SourceTestResponse>> Test,
    Func<MediaSourceRequest, Task<MediaSourceInfoDto>> Add,
    Func<long, MediaSourceRequest, Task<MediaSourceInfoDto>> Update,
    Func<long, Task> Remove,
    Func<long, CancellationToken, Task<SourceScanResponse>> Scan);

public sealed record PlaybackSubtitleTrack(
    int Id,
    string Language,
    string Title,
    string Codec,
    bool IsExternal,
    string? ExternalFileName,
    bool IsSelected)
{
    public string DisplayLabel
    {
        get
        {
            var label = string.IsNullOrWhiteSpace(Title)
                ? (string.IsNullOrWhiteSpace(Language) || Language == "und" ? AppStrings.Get("api.subTrack", Id) : Language)
                : Title;
            return IsExternal ? AppStrings.Get("api.subExternal", label) : label;
        }
    }
}

public sealed record PlaybackRuntimeStatus(
    string State = "IDLE",
    string? Uri = null,
    string? EpisodeId = null,
    string? Title = null,
    long PositionMs = 0,
    long DurationMs = 0,
    bool IsPlaying = false,
    string? Error = null,
    IReadOnlyList<PlaybackSubtitleTrack>? SubtitleTracks = null,
    int? SelectedSubtitleTrackId = null,
    IReadOnlyList<MpvAudioTrack>? AudioTracks = null,
    int? SelectedAudioTrackId = null,
    double Speed = 1,
    double VolumePercent = 100,
    bool IsMuted = false,
    bool CanPlayPrevious = false,
    bool CanPlayNext = false,
    IReadOnlyList<PlaybackVersionChoice>? NextEpisodeVersions = null,
    MpvQualityEnhancementStatus? Quality = null);

public sealed class WebControlServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
    private static readonly JsonSerializerOptions AudioDspJsonOptions = new(JsonOptions)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly int _port;
    private readonly WebControlTokenStore _tokens;
    private readonly Func<IReadOnlyList<LibrarySeries>> _getSeries;
    private readonly Func<PlaybackRuntimeStatus> _getPlaybackStatus;
    private readonly Func<MpvNativeDiagnostics?> _getPlaybackDiagnostics;
    private readonly ToppingController? _topping;
    private readonly Func<string, AudioDspPreset?>? _findAudioPreset;
    private readonly MusicLibraryService? _musicLibrary;
    private readonly Func<MusicPlayRequest, Task<bool>>? _playMusic;
    private readonly Func<string, long?, Task<bool>> _playEpisode;
    private readonly Func<PlaybackControlCommand, Task<PlaybackRuntimeStatus>> _playbackCommand;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<Func<AppSettings, AppSettings>, Task<AppSettings>> _updateSettings;
    private readonly Func<AudioDspConfig, Task>? _applyAudioDsp;
    private readonly Func<AppSettings, Task>? _applyPlaybackSettings;
    private readonly SemaphoreSlim _settingsLock = new(1, 1);
    private readonly MediaSourceActions _mediaSources;
    private readonly MediaSourceRegistry? _metadataSources;
    private readonly Func<long, Task>? _refreshSource;
    private readonly BangumiMetadataClient _bangumiMetadata;
    private readonly BangumiArchiveStore _bangumiArchive;
    private readonly TmdbMetadataClient _tmdbMetadata;
    private readonly TvMazeMetadataClient _tvMazeMetadata;
    private readonly MetadataSearchService _metadataSearch;
    private readonly MetadataTokenStore _metadataTokens;
    private readonly IBangumiOAuthFlow? _bangumiOAuth;
    private readonly BangumiOAuthCredentialStore? _bangumiOAuthCredentials;
    private readonly BangumiWebConsoleLogin? _bangumiWebLogin;
    private readonly Func<CancellationToken, Task<string?>>? _getBangumiToken;
    private readonly RssSubscriptionStore _rssSubscriptions;
    private readonly CloudDriveAutomationStore _cloudDriveConfig;
    private readonly CloudDriveCredentialStore _cloudDriveCredentials;
    private readonly CloudDriveGrpcClient _cloudDriveClient;
    private readonly RssFeedClient _rssFeedClient;
    private readonly RssProcessedStore _rssProcessed;
    private readonly CloudDriveRssRunner _cloudDriveRunner;
    private readonly RotatingLocalLogStore _localLogs;
    private readonly OpenObserveLogService _openObserveLogs;
    private readonly WindowsAppUpdater _appUpdater;
    private readonly HeadlessTaskScheduler _tasks;
    private readonly Func<string, Task<bool>>? _appControl;
    private readonly Func<Task<bool>>? _installUpdate;
    private readonly Func<LibrarySeries, CancellationToken, Task<string?>> _resolvePosterPath;
    private readonly Func<MpvRuntimeCapabilities?>? _getRuntimeCapabilities;
    private readonly RifeEnhancementService? _rifeEnhancement;
    private readonly bool _listenOnAnyIp;
    private readonly long _startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private WebApplication? _app;

    public WebControlServer(
        int port,
        WebControlTokenStore tokens,
        Func<IReadOnlyList<LibrarySeries>> getSeries,
        Func<PlaybackRuntimeStatus> getPlaybackStatus,
        Func<string, long?, Task<bool>> playEpisode,
        Func<PlaybackControlCommand, Task<PlaybackRuntimeStatus>> playbackCommand,
        Func<AppSettings> getSettings,
        Func<Func<AppSettings, AppSettings>, Task<AppSettings>> updateSettings,
        MediaSourceActions mediaSources,
        bool listenOnAnyIp = true,
        BangumiMetadataClient? bangumiMetadata = null,
        TmdbMetadataClient? tmdbMetadata = null,
        MetadataTokenStore? metadataTokens = null,
        RssSubscriptionStore? rssSubscriptions = null,
        CloudDriveAutomationStore? cloudDriveConfig = null,
        CloudDriveCredentialStore? cloudDriveCredentials = null,
        CloudDriveGrpcClient? cloudDriveClient = null,
        RssFeedClient? rssFeedClient = null,
        RssProcessedStore? rssProcessed = null,
        CloudDriveRssRunner? cloudDriveRunner = null,
        Func<LibrarySeries, CancellationToken, Task<string?>>? resolvePosterPath = null,
        RotatingLocalLogStore? localLogs = null,
        OpenObserveLogService? openObserveLogs = null,
        WindowsAppUpdater? appUpdater = null,
        HeadlessTaskScheduler? tasks = null,
        Func<string, Task<bool>>? appControl = null,
        Func<Task<bool>>? installUpdate = null,
        Func<AudioDspConfig, Task>? applyAudioDsp = null,
        MediaSourceRegistry? metadataSources = null,
        Func<long, Task>? refreshSource = null,
        BangumiArchiveStore? bangumiArchive = null,
        TvMazeMetadataClient? tvMazeMetadata = null,
        MetadataSearchService? metadataSearch = null,
        Func<MpvNativeDiagnostics?>? getPlaybackDiagnostics = null,
        ToppingController? topping = null,
        Func<string, AudioDspPreset?>? findAudioPreset = null,
        MusicLibraryService? musicLibrary = null,
        Func<MusicPlayRequest, Task<bool>>? playMusic = null,
        Func<AppSettings, Task>? applyPlaybackSettings = null,
        IBangumiOAuthFlow? bangumiOAuth = null,
        BangumiOAuthCredentialStore? bangumiOAuthCredentials = null,
        BangumiWebConsoleLogin? bangumiWebLogin = null,
        Func<CancellationToken, Task<string?>>? getBangumiToken = null,
        Func<MpvRuntimeCapabilities?>? getRuntimeCapabilities = null,
        RifeEnhancementService? rifeEnhancement = null)
    {
        _port = port;
        _tokens = tokens;
        _getSeries = getSeries;
        _getPlaybackStatus = getPlaybackStatus;
        _getPlaybackDiagnostics = getPlaybackDiagnostics ?? (() => null);
        _getRuntimeCapabilities = getRuntimeCapabilities;
        _rifeEnhancement = rifeEnhancement;
        _topping = topping;
        _findAudioPreset = findAudioPreset;
        _musicLibrary = musicLibrary;
        _playMusic = playMusic;
        _playEpisode = playEpisode;
        _playbackCommand = playbackCommand;
        _getSettings = getSettings;
        _updateSettings = updateSettings;
        _applyAudioDsp = applyAudioDsp;
        _applyPlaybackSettings = applyPlaybackSettings;
        _mediaSources = mediaSources;
        _metadataSources = metadataSources;
        _refreshSource = refreshSource;
        _bangumiMetadata = bangumiMetadata ?? new BangumiMetadataClient();
        _bangumiArchive = bangumiArchive ?? new BangumiArchiveStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiruPlay", "bangumi-archive"));
        _tmdbMetadata = tmdbMetadata ?? new TmdbMetadataClient();
        _tvMazeMetadata = tvMazeMetadata ?? new TvMazeMetadataClient();
        _metadataSearch = metadataSearch ?? new MetadataSearchService(_bangumiMetadata, _tmdbMetadata, _tvMazeMetadata);
        _metadataTokens = metadataTokens ?? new MetadataTokenStore();
        _bangumiOAuth = bangumiOAuth;
        _bangumiOAuthCredentials = bangumiOAuthCredentials;
        _bangumiWebLogin = bangumiWebLogin;
        _getBangumiToken = getBangumiToken;
        _rssSubscriptions = rssSubscriptions ?? new RssSubscriptionStore();
        _cloudDriveConfig = cloudDriveConfig ?? new CloudDriveAutomationStore();
        _cloudDriveCredentials = cloudDriveCredentials ?? new CloudDriveCredentialStore();
        _cloudDriveClient = cloudDriveClient ?? new CloudDriveGrpcClient();
        _rssFeedClient = rssFeedClient ?? new RssFeedClient();
        _rssProcessed = rssProcessed ?? new RssProcessedStore();
        _cloudDriveRunner = cloudDriveRunner ?? new CloudDriveRssRunner(
            _cloudDriveConfig,
            _cloudDriveCredentials,
            _rssSubscriptions,
            _rssFeedClient,
            _rssProcessed,
            _cloudDriveClient);
        _localLogs = localLogs ?? new RotatingLocalLogStore();
        _openObserveLogs = openObserveLogs ?? new OpenObserveLogService(_localLogs, new OpenObserveTokenStore());
        _appUpdater = appUpdater ?? new WindowsAppUpdater();
        _tasks = tasks ?? new HeadlessTaskScheduler();
        _appControl = appControl;
        _installUpdate = installUpdate;
        _resolvePosterPath = resolvePosterPath ?? ((series, _) => Task.FromResult(
            series.PosterUri?.IsFile == true ? series.PosterPath : null));
        _listenOnAnyIp = listenOnAnyIp;
    }

    public IReadOnlyList<string> Urls => _listenOnAnyIp
        ? LocalAddresses(_port)
        : [$"http://{IPAddress.Loopback}:{_port}"];

    public string PreferredAccessUrl => _listenOnAnyIp && Urls.Count > 1 ? Urls[1] : Urls[0];

    public bool IsRunning => _app is not null;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null) return;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = BangumiArchiveStore.MaxArchiveBytes + 1_048_576);
        builder.WebHost.ConfigureKestrel(options =>
        {
            if (_listenOnAnyIp) options.ListenAnyIP(_port);
            else options.ListenLocalhost(_port);
        });
        var app = builder.Build();
        ConfigureMiddleware(app);
        ConfigureRoutes(app);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _app = app;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _app = null;
    }

    private void ConfigureMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var elapsed = Stopwatch.StartNew();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            _localLogs.Write("info", $"HTTP {context.Request.Method} {context.Request.Path}");
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            if (context.Request.Path.StartsWithSegments("/api") && !IsAuthorized(context.Request))
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status401Unauthorized, null, AppStrings.Get("api.errUnauthorized")).ConfigureAwait(false);
                return;
            }

            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (BadHttpRequestException error)
            {
                await WriteEnvelopeAsync(context, error.StatusCode, null, error.Message).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException)
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status400BadRequest, null, error.Message).ConfigureAwait(false);
            }
            catch (HttpRequestException error)
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status502BadGateway, null, error.Message).ConfigureAwait(false);
            }
            catch (KeyNotFoundException error)
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status404NotFound, null, error.Message).ConfigureAwait(false);
            }
            catch (NotSupportedException error)
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status501NotImplemented, null, error.Message).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException or TimeoutException)
            {
                await WriteEnvelopeAsync(context, StatusCodes.Status409Conflict, null, error.Message).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _localLogs.Write("ERROR", "Unhandled WebControl request failure", error,
                    new Dictionary<string, string> { ["path"] = context.Request.Path.Value ?? string.Empty });
                await WriteEnvelopeAsync(context, StatusCodes.Status500InternalServerError, null, AppStrings.Get("api.errInternal")).ConfigureAwait(false);
            }
            finally
            {
                _localLogs.Write(context.Response.StatusCode >= 500 ? "ERROR" : "INFO", "WebControl request completed",
                    attributes: new Dictionary<string, string>
                    {
                        ["method"] = context.Request.Method,
                        ["path"] = context.Request.Path.Value ?? string.Empty,
                        ["status"] = context.Response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["elapsedMs"] = elapsed.ElapsedMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }
        });
    }

    private void ConfigureRoutes(WebApplication app)
    {
        app.MapGet("/api/info", () => Success(new
        {
            appName = "MiruPlay",
            deviceName = Environment.MachineName,
            port = _port,
            localIps = LocalIpAddresses(),
            startedAt = _startedAt,
            versionName = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "",
            versionCode = 0,
            packageName = "MiruPlay.Windows",
            capabilities = new
            {
                logUpload = true,
                localLogs = true,
                appUpdate = _appUpdater.IsSupported,
                appUpdateInstall = _installUpdate is not null,
                appControl = _appControl is not null,
                formatAwareToneMapping = false,
                backgroundTasks = _tasks.IsPersistent,
            },
        }));

        app.MapGet("/api/tasks", () => Success(_tasks.List()));
        app.MapGet("/api/tasks/{id}", (string id) =>
        {
            var task = _tasks.Get(id) ?? throw new KeyNotFoundException(AppStrings.Get("api.errTaskMissing"));
            return Success(task);
        });
        app.MapPost("/api/tasks/{id}/cancel", (string id) =>
            Success(new { accepted = _tasks.Cancel(id), task = _tasks.Get(id) }));

        app.MapGet("/api/logs", (HttpRequest request) =>
        {
            var limit = ParseOptionalInt(request.Query["limit"].ToString(), "limit") ?? 200;
            return Success(_localLogs.ReadRecent(limit));
        });
        app.MapGet("/api/logs/download", (HttpRequest request) =>
        {
            var since = ParseOptionalLong(request.Query["sinceMs"].ToString(), "sinceMs");
            var content = _localLogs.ExportJsonLines(since);
            return Results.Text(content, "application/x-ndjson; charset=utf-8");
        });
        app.MapGet("/api/log-upload", () => Success(ToLogUploadDto(_getSettings())));
        app.MapPut("/api/log-upload/config", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<LogUploadConfigRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var endpoint = body.Endpoint.Trim();
            if (body.Enabled) _ = OpenObserveLogService.NormalizeEndpoint(endpoint, body.StreamName);
            var updated = await UpdateSettingsAsync(current => current with
            {
                LogUploadEnabled = body.Enabled,
                LogUploadEndpoint = endpoint,
                LogUploadStreamName = body.StreamName.Trim().Length == 0 ? "miruplay" : body.StreamName.Trim(),
            }).ConfigureAwait(false);
            return Success(ToLogUploadDto(updated));
        });
        app.MapPost("/api/log-upload/token", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<LogUploadTokenRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            _openObserveLogs.SaveToken(body.Token);
            return Success(ToLogUploadDto(_getSettings()));
        });
        app.MapDelete("/api/log-upload/token", () =>
        {
            _openObserveLogs.ClearToken();
            return Success(ToLogUploadDto(_getSettings()));
        });
        app.MapPost("/api/log-upload/run", async (HttpRequest request) =>
        {
            var result = await _openObserveLogs.UploadAsync(_getSettings(), request.HttpContext.RequestAborted).ConfigureAwait(false);
            var updated = await UpdateSettingsAsync(current => current with
            {
                LastLogUploadAt = result.CompletedAt,
                LastLogUploadStatus = result.Message,
            }).ConfigureAwait(false);
            return Success(new { config = ToLogUploadDto(updated), result });
        });

        app.MapGet("/api/app-update", () => Success(_appUpdater.Status));
        app.MapPut("/api/app-update/config", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<AppUpdateConfigRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var manifestUrl = WindowsAppUpdater.NormalizeManifestUrl(body.ManifestUrl);
            var settings = await _updateSettings(current => current with { AppUpdateManifestUrl = manifestUrl }).ConfigureAwait(false);
            _appUpdater.ConfigureManifest(settings.AppUpdateManifestUrl);
            return Success(_appUpdater.Status);
        });
        app.MapPost("/api/app-update/check", async (HttpRequest request) =>
            Success(await _appUpdater.CheckAsync(request.HttpContext.RequestAborted).ConfigureAwait(false)));
        app.MapPost("/api/app-update/download", async (HttpRequest request) =>
            Success(await _appUpdater.DownloadAsync(request.HttpContext.RequestAborted).ConfigureAwait(false)));
        app.MapPost("/api/app-update/install", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<AppUpdateInstallRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            if (!body.Confirm) throw new BadHttpRequestException(AppStrings.Get("api.errInstallConfirm"));
            return Success(new { accepted = _installUpdate is not null && await _installUpdate().ConfigureAwait(false) });
        });
        app.MapPost("/api/app-update/install-permission", () => UnsupportedOnWindows());
        app.MapPost("/api/app-control", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<AppControlRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var action = body.Action.Trim().ToLowerInvariant();
            if (action is not ("restart" or "exit")) return Success(new { action, accepted = false, message = AppStrings.Get("api.errAppAction") });
            var accepted = _appControl is not null && await _appControl(action).ConfigureAwait(false);
            return Success(new { action, accepted, message = accepted ? AppStrings.Get("api.errAppAccepted") : AppStrings.Get("api.errNoAppHandler") });
        });

        app.MapGet("/api/sources", () => Success(_mediaSources.List()));
        app.MapGet("/api/local-directories", (HttpRequest request) => Success(BrowseLocalDirectories(request.Query["path"].ToString())));
        app.MapPost("/api/sources/test", async (HttpRequest request) =>
        {
            var body = await ReadSourceRequestAsync(request).ConfigureAwait(false);
            return Success(await _mediaSources.Test(body).ConfigureAwait(false));
        });
        app.MapPost("/api/sources", async (HttpRequest request) =>
        {
            var body = await ReadSourceRequestAsync(request).ConfigureAwait(false);
            return Success(await _mediaSources.Add(body).ConfigureAwait(false));
        });
        app.MapPut("/api/sources/{id}", async (string id, HttpRequest request) =>
        {
            if (!long.TryParse(id, out var sourceId)) throw new BadHttpRequestException(AppStrings.Get("api.errSrcId"));
            var body = await ReadSourceRequestAsync(request).ConfigureAwait(false);
            return Success(await _mediaSources.Update(sourceId, body).ConfigureAwait(false));
        });
        app.MapDelete("/api/sources/{id}", async (string id) =>
        {
            if (!long.TryParse(id, out var sourceId)) throw new BadHttpRequestException(AppStrings.Get("api.errSrcId"));
            await _mediaSources.Remove(sourceId).ConfigureAwait(false);
            return Success(new { });
        });
        app.MapPost("/api/sources/scan-all", async (HttpRequest request) =>
        {
            List<SourceScanResponse>? results = null;
            _ = await _tasks.RunTrackedAsync("media-source-scan-all", AppStrings.Get("api.errScanAll"), async token =>
            {
                var sources = _mediaSources.List();
                results = [];
                for (var index = 0; index < sources.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    results.Add(await _mediaSources.Scan(sources[index].Id, token).ConfigureAwait(false));
                    _tasks.Update("media-source-scan-all", AppStrings.Get("api.errScanProgress", index + 1, sources.Count),
                        (int)(100d * (index + 1) / Math.Max(1, sources.Count)));
                }
                if (results.Any(result => result.Error is not null))
                    throw new InvalidOperationException(AppStrings.Get("api.errScanFailed"));
            }, request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { accepted = results is not null, results = results ?? [], task = _tasks.Get("media-source-scan-all") });
        });
        app.MapPost("/api/sources/{id}/scan", async (string id, HttpRequest request) =>
        {
            if (!long.TryParse(id, out var sourceId)) throw new BadHttpRequestException(AppStrings.Get("api.errSrcId"));
            SourceScanResponse? result = null;
            _ = await _tasks.RunTrackedAsync($"media-source-scan-{sourceId}", AppStrings.Get("wpf.status.taskName", sourceId), async token =>
            {
                result = await _mediaSources.Scan(sourceId, token).ConfigureAwait(false);
                if (result.Error is not null) throw new InvalidOperationException(result.Error);
            }, request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { accepted = result is not null, result, task = _tasks.Get($"media-source-scan-{sourceId}") });
        });

        app.MapGet("/api/settings/scan", () => Success(ToScanSettings(_getSettings(), _mediaSources.List())));
        app.MapPut("/api/settings/scan", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ScanSettingsRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? new ScanSettingsRequest();
            if (body.PosterWallArrangement is not null && !LibraryOrganization.ArrangementOptions.Contains(body.PosterWallArrangement))
                throw new BadHttpRequestException(AppStrings.Get("api.errArrangement"));
            if (body.EpisodeVersionSelectionPolicy is not null && body.EpisodeVersionSelectionPolicy is not ("auto_nearest" or "manual"))
                throw new BadHttpRequestException(AppStrings.Get("api.errVersionPolicy"));
            if (body.AutoScanIntervalHours is int intervalHours &&
                !MediaSourceAutoScanScheduler.IntervalOptionsHours.Contains(intervalHours))
                throw new BadHttpRequestException(AppStrings.Get("api.errScanInterval"));
            var requestedMode = body.CurrentAppMode;
            if (requestedMode is not (null or "anime" or "drama")) throw new BadHttpRequestException(AppStrings.Get("api.errAppMode"));
            var updated = await UpdateSettingsAsync(current => current with
            {
                AutoScanEnabled = body.AutoScanEnabled ?? current.AutoScanEnabled,
                AutoScanIntervalHours = body.AutoScanIntervalHours ?? current.AutoScanIntervalHours,
                MergeSameAnimeEnabled = body.MergeSameAnimeEnabled ?? current.MergeSameAnimeEnabled,
                PosterWallArrangement = body.PosterWallArrangement ?? current.PosterWallArrangement,
                EpisodeVersionSelectionPolicy = body.EpisodeVersionSelectionPolicy ?? current.EpisodeVersionSelectionPolicy,
                CurrentAppMode = requestedMode ?? current.CurrentAppMode,
            }).ConfigureAwait(false);
            return Success(ToScanSettings(updated, _mediaSources.List()));
        });

        app.MapGet("/api/cloud-drive", () => Success(GetCloudDriveAutomationDto()));
        app.MapGet("/api/cloud-drive/directories", async (HttpRequest request) =>
        {
            var configuredEndpoint = _cloudDriveConfig.Load().EndpointUrl;
            var endpoint = request.Query["endpointUrl"].ToString().Trim();
            if (endpoint.Length == 0) endpoint = configuredEndpoint;
            var token = _cloudDriveCredentials.LoadForEndpoint(endpoint).Token;
            if (string.IsNullOrEmpty(token)) throw new ArgumentException(AppStrings.Get("api.errCdLogin"));
            var tokenInfo = await _cloudDriveClient.GetApiTokenInfoAsync(endpoint, token, request.HttpContext.RequestAborted).ConfigureAwait(false);
            var root = NormalizeCloudDrivePath(tokenInfo.RootDir);
            var requested = NormalizeCloudDrivePath(request.Query["path"].ToString());
            var path = IsWithinCloudDriveRoot(requested, root) ? requested : root;
            var files = await _cloudDriveClient.ListFolderAsync(endpoint, token, path, cancellationToken: request.HttpContext.RequestAborted).ConfigureAwait(false);
            var entries = files
                .Where(file => file.IsDirectory && TryNormalizeCloudDrivePath(file.Path, out _))
                .Select(file => new { File = file, Path = NormalizeCloudDrivePath(file.Path) })
                .Where(item => IsWithinCloudDriveRoot(item.Path, root))
                .Select(item => new
                {
                    name = string.IsNullOrWhiteSpace(item.File.Name) ? item.Path[(item.Path.LastIndexOf('/') + 1)..] : item.File.Name.Trim(),
                    path = item.Path,
                    canRead = true,
                })
                .Where(item => item.name.Length > 0 && !item.name.StartsWith('.'))
                .OrderBy(item => item.name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Success(new
            {
                path,
                displayPath = path == "/" ? AppStrings.Get("api.errCdRoot") : path,
                parentPath = CloudDriveParentPath(path, root),
                entries,
            });
        });
        app.MapPut("/api/cloud-drive/config", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<CloudDriveConfigRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var current = _cloudDriveConfig.Load();
            _cloudDriveConfig.Save(new CloudDriveAutomationConfig(
                body.EndpointUrl,
                body.Username,
                body.WebDavSourceId,
                body.InboxPath,
                body.LibraryPath,
                body.LibraryMode,
                body.IntervalMinutes,
                body.Enabled,
                current.LastRunAt,
                body.RssProxyEnabled,
                body.RssProxyHost,
                body.RssProxyPort));
            return Success(GetCloudDriveAutomationDto());
        });
        app.MapPost("/api/cloud-drive/login", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<CloudDriveLoginRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var login = await _cloudDriveClient.LoginAsync(
                body.EndpointUrl,
                body.Username,
                body.Password,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            _ = await _cloudDriveClient.GetApiTokenInfoAsync(
                body.EndpointUrl,
                login.Token,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            _cloudDriveCredentials.SavePassword(body.EndpointUrl, body.Password);
            _cloudDriveCredentials.SaveToken(body.EndpointUrl, login.Token);
            return Success(GetCloudDriveAutomationDto());
        });
        app.MapPost("/api/cloud-drive/token", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<CloudDriveTokenRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var info = await _cloudDriveClient.GetApiTokenInfoAsync(
                body.EndpointUrl,
                body.Token,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            _cloudDriveCredentials.SaveToken(body.EndpointUrl, body.Token);
            return Success(info);
        });
        app.MapDelete("/api/settings/cloud-drive/credentials", () =>
        {
            _cloudDriveCredentials.Clear();
            return Success(new { tokenConfigured = false, passwordConfigured = false });
        });
        app.MapGet("/api/cloud-drive/run", () => Success(_cloudDriveRunner.Status));
        app.MapPost("/api/cloud-drive/run", async (HttpRequest request) =>
        {
            _ = await _tasks.RunTrackedAsync("cloud-drive-rss", AppStrings.Get("api.errCdSync"),
                async token => { await _cloudDriveRunner.RunAsync(token).ConfigureAwait(false); },
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(_cloudDriveRunner.Status);
        });

        app.MapPost("/api/cloud-drive/offline", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<CloudDriveOfflineRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var config = _cloudDriveConfig.Load();
            var token = _cloudDriveCredentials.LoadForEndpoint(config.EndpointUrl).Token;
            if (string.IsNullOrEmpty(token)) throw new ArgumentException(AppStrings.Get("api.errCdLogin"));
            var tokenInfo = await _cloudDriveClient.GetApiTokenInfoAsync(config.EndpointUrl, token, request.HttpContext.RequestAborted).ConfigureAwait(false);
            if (!tokenInfo.AllowAddOfflineDownload) throw new InvalidOperationException(AppStrings.Get("api.errCdNoOffline"));
            var root = NormalizeCloudDrivePath(tokenInfo.RootDir);
            var target = NormalizeCloudDrivePath(body.TargetFolder);
            if (!IsWithinCloudDriveRoot(target, root)) throw new ArgumentException(AppStrings.Get("api.errInboxOutside"));
            await _cloudDriveClient.AddOfflineFilesAsync(
                config.EndpointUrl,
                token,
                body.Urls,
                target,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { submitted = body.Urls.Count, targetFolder = target });
        });

        app.MapPost("/api/cloud-drive/rss/{id:long}/preview", async (long id, HttpRequest request) =>
        {
            var subscription = _rssSubscriptions.List().FirstOrDefault(item => item.Id == id)
                ?? throw new KeyNotFoundException(AppStrings.Get("api.errRssMissing"));
            var config = _cloudDriveConfig.Load();
            var items = await _rssFeedClient.FetchAsync(
                subscription.Url,
                config.RssProxyEnabled,
                config.RssProxyHost,
                config.RssProxyPort,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            var decisions = RssSubmissionPlanner.Plan(items, subscription.FilterRegex);
            var preview = decisions.Take(200).Select(decision => new
            {
                title = decision.Item.Title,
                submissionUrl = decision.SubmissionUrl,
                itemKey = decision.ItemKey,
                status = decision.Status switch
                {
                    RssSubmissionStatus.WouldSubmit => "WOULD_SUBMIT",
                    RssSubmissionStatus.SkippedFilter => "SKIPPED_FILTER",
                    _ => "MISSING_SUBMISSION",
                },
                processed = decision.ItemKey is not null && _rssProcessed.IsProcessed(id, decision.ItemKey),
            }).ToList();
            return Success(new
            {
                subscriptionId = id,
                total = decisions.Count,
                wouldSubmit = decisions.Count(decision => decision.Status == RssSubmissionStatus.WouldSubmit),
                skipped = decisions.Count(decision => decision.Status == RssSubmissionStatus.SkippedFilter),
                missing = decisions.Count(decision => decision.Status == RssSubmissionStatus.MissingSubmission),
                truncated = decisions.Count > preview.Count,
                items = preview,
            });
        });

        app.MapPost("/api/cloud-drive/rss", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<RssSubscriptionRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            return Success(_rssSubscriptions.Add(body));
        });
        app.MapPut("/api/cloud-drive/rss/{id:long}", async (long id, HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<RssSubscriptionRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            return Success(_rssSubscriptions.Update(id, body));
        });
        app.MapDelete("/api/cloud-drive/rss/{id:long}", (long id) =>
        {
            _rssSubscriptions.Remove(id);
            return Success(new { });
        });

        app.MapGet("/api/library", (HttpRequest request) =>
        {
            var query = request.Query["query"].ToString().Trim();
            var series = _getSeries();
            if (query.Length > 0)
            {
                series = series.Where(item =>
                    item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    (item.OriginalTitle?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                    item.ApiId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return Success(ToLibraryDto(series, _getSettings()));
        });

        app.MapGet("/api/metadata/archive", () => Success(_bangumiArchive.Snapshot()));
        app.MapPost("/api/metadata/archive/download", async (HttpRequest request) =>
            Success(await _bangumiArchive.DownloadLatestAsync(cancellationToken: request.HttpContext.RequestAborted).ConfigureAwait(false)));
        app.MapPost("/api/metadata/archive/import", async (HttpRequest request) =>
        {
            const long maximumRequestBytes = BangumiArchiveStore.MaxArchiveBytes + 1_048_576;
            var requestLimit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (requestLimit is { IsReadOnly: false }) requestLimit.MaxRequestBodySize = maximumRequestBytes;
            if (request.ContentLength is > maximumRequestBytes)
                throw new BadHttpRequestException(AppStrings.Get("api.errArchiveLimit"), StatusCodes.Status413PayloadTooLarge);
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted).ConfigureAwait(false);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length is <= 0 or > BangumiArchiveStore.MaxArchiveBytes)
                throw new BadHttpRequestException(AppStrings.Get("api.errArchiveSize"), StatusCodes.Status413PayloadTooLarge);
            await using var input = file.OpenReadStream();
            return Success(await _bangumiArchive.ImportAsync(input, file.FileName, file.Length,
                cancellationToken: request.HttpContext.RequestAborted).ConfigureAwait(false));
        });
        app.MapGet("/api/metadata/archive/search", async (HttpRequest request) =>
        {
            var cancellationToken = request.HttpContext.RequestAborted;
            var query = request.Query["query"].ToString();
            var limit = ParseOptionalInt(request.Query["limit"].ToString(), "limit") ?? 20;
            return Success(await Task.Run(
                () => _bangumiArchive.Search(query, limit, cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/sources", () => Success((_getSettings().MediaSources ?? [])
            .Where(source => source.RecognitionMode == "DIRECTORY")
            .Select(source => new { source.Id, source.Name, source.ContentMode, source.Location })));
        app.MapGet("/api/metadata/sources/{id:long}/library", (long id) =>
        {
            var catalog = MetadataSources().LoadCatalog(id);
            return Success(catalog.Series.Select(ToAnimeDto).ToList());
        });
        app.MapGet("/api/metadata/sources/{id:long}/history", (long id) =>
            Success(MetadataSources().MetadataHistory(id)));
        app.MapPost("/api/metadata/sources/{id:long}/preview", async (long id, HttpRequest request) =>
        {
            var edits = await JsonSerializer.DeserializeAsync<List<SeriesMetadataEdit>>(request.Body, JsonOptions,
                request.HttpContext.RequestAborted).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errPreviewEmpty"));
            return Success(MetadataSources().PreviewMetadata(id, edits));
        });
        app.MapPost("/api/metadata/sources/{id:long}/batches/{batchId}/apply", async (long id, string batchId) =>
        {
            var result = MetadataSources().ApplyMetadata(id, batchId);
            if (_refreshSource is not null) await _refreshSource(id).ConfigureAwait(false);
            return Success(result);
        });
        app.MapPost("/api/metadata/sources/{id:long}/batches/{batchId}/undo", async (long id, string batchId) =>
        {
            var result = MetadataSources().UndoMetadata(id, batchId);
            if (_refreshSource is not null) await _refreshSource(id).ConfigureAwait(false);
            return Success(result);
        });

        app.MapGet("/api/metadata/search", async (HttpRequest request) =>
        {
            var mode = request.Query["mode"].ToString().Trim().ToLowerInvariant();
            if (mode.Length == 0) mode = "anime";
            var year = ParseOptionalInt(request.Query["year"].ToString(), "year");
            var season = ParseOptionalInt(request.Query["season"].ToString(), "season");
            var search = new MetadataSearchRequest(
                request.Query["query"].ToString(), mode,
                request.Query["title"].ToString(), request.Query["localizedTitle"].ToString(),
                request.Query["originalTitle"].ToString(), request.Query["alias"].Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray(),
                request.Query["path"].Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray(),
                request.Query["metadataTitle"].ToString(), year, season);
            return Success(await _metadataSearch.SearchAsync(
                search,
                _metadataTokens.Load().Tmdb,
                request.HttpContext.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/bangumi/search", async (HttpRequest request) =>
        {
            var query = request.Query["query"].ToString();
            var limitText = request.Query["limit"].ToString();
            var limit = limitText.Length == 0
                ? 10
                : int.TryParse(limitText, out var parsed)
                    ? parsed
                    : throw new BadHttpRequestException(AppStrings.Get("api.errLimitInt"));
            return Success(await _bangumiMetadata.SearchAsync(
                query,
                limit,
                request.HttpContext.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/bangumi/me", async (HttpRequest request) =>
        {
            var token = await ResolveBangumiTokenAsync(request.HttpContext.RequestAborted).ConfigureAwait(false) ?? string.Empty;
            return Success(await _bangumiMetadata.GetCurrentUserAsync(
                token,
                request.HttpContext.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/bangumi/subjects/{id:int}/collection", async (int id, HttpRequest request) =>
        {
            var token = await ResolveBangumiTokenAsync(request.HttpContext.RequestAborted).ConfigureAwait(false) ?? string.Empty;
            var collection = await _bangumiMetadata.GetSubjectCollectionAsync(
                id,
                token,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { collected = collection is not null, collection });
        });

        app.MapPut("/api/metadata/bangumi/subjects/{id:int}/collection", async (int id, HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<BangumiCollectionRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var token = await ResolveBangumiTokenAsync(request.HttpContext.RequestAborted).ConfigureAwait(false) ?? string.Empty;
            await _bangumiMetadata.UpsertSubjectCollectionAsync(
                id,
                body.Type,
                token,
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { subjectId = id, type = body.Type });
        });

        app.MapPut("/api/metadata/bangumi/episodes/{id:int}/collection", async (int id, HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<BangumiCollectionRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            var token = await ResolveBangumiTokenAsync(request.HttpContext.RequestAborted).ConfigureAwait(false) ?? string.Empty;
            await _bangumiMetadata.UpdateEpisodeCollectionAsync(id, body.Type, token, request.HttpContext.RequestAborted).ConfigureAwait(false);
            return Success(new { episodeId = id, type = body.Type });
        });

        app.MapGet("/api/metadata/bangumi/subjects/{id:int}/episodes", async (int id, HttpRequest request) =>
        {
            var token = await ResolveBangumiTokenAsync(request.HttpContext.RequestAborted).ConfigureAwait(false) ?? string.Empty;
            return Success(await _bangumiMetadata.GetEpisodeCollectionsAsync(id, token, request.HttpContext.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/bangumi/oauth", () => Success(ToBangumiOAuthStatus()));
        app.MapPost("/api/metadata/bangumi/oauth/start", () =>
        {
            var oauth = RequireBangumiOAuth();
            string? url;
            try
            {
                url = oauth.StartAuthorize();
            }
            catch (InvalidOperationException error)
            {
                throw new BadHttpRequestException(error.Message, StatusCodes.Status409Conflict);
            }
            return Success(new
            {
                configured = oauth.IsConfigured,
                state = oauth.State.StatusValue,
                authorizeUrl = url,
                message = oauth.State.Message,
            });
        });
        app.MapPost("/api/metadata/bangumi/oauth/cancel", () =>
        {
            RequireBangumiOAuth().Cancel();
            return Success(ToBangumiOAuthStatus());
        });
        app.MapPost("/api/metadata/bangumi/oauth/logout", () =>
        {
            RequireBangumiOAuth().Logout();
            return Success(ToBangumiOAuthStatus());
        });
        app.MapGet("/api/settings/metadata/oauth", () =>
        {
            var credentials = _bangumiOAuthCredentials is null
                ? null
                : BangumiOAuthCredentialsProvider.Resolve(_bangumiOAuthCredentials);
            return Success(new { configured = credentials is not null, source = credentials?.Source });
        });
        app.MapPut("/api/settings/metadata/oauth", async (HttpRequest request) =>
        {
            var store = RequireBangumiOAuthCredentials();
            var body = await JsonSerializer.DeserializeAsync<BangumiOAuthCredentialsRequest>(
                request.Body, JsonOptions, request.HttpContext.RequestAborted).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            store.Save(body.ClientId ?? string.Empty, body.ClientSecret ?? string.Empty);
            var credentials = BangumiOAuthCredentialsProvider.Resolve(store);
            return Success(new { configured = credentials is not null, source = credentials?.Source });
        });
        app.MapDelete("/api/settings/metadata/oauth", () =>
        {
            var store = RequireBangumiOAuthCredentials();
            store.Clear();
            return Success(new { configured = BangumiOAuthCredentialsProvider.Resolve(store) is not null });
        });
        app.MapPost("/api/metadata/bangumi/login/start", async (HttpRequest request) =>
            Success(await RequireBangumiWebLogin().StartAsync(request.HttpContext.RequestAborted).ConfigureAwait(false)));
        app.MapPost("/api/metadata/bangumi/login/captcha", async (HttpRequest request) =>
            Success(await RequireBangumiWebLogin().RefreshCaptchaAsync(request.HttpContext.RequestAborted).ConfigureAwait(false)));
        app.MapPost("/api/metadata/bangumi/login", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<BangumiLoginRequest>(
                request.Body, JsonOptions, request.HttpContext.RequestAborted).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmptyBare"));
            return Success(await RequireBangumiWebLogin().SubmitAsync(
                body.Email ?? string.Empty,
                body.Password ?? string.Empty,
                body.Captcha ?? string.Empty,
                request.HttpContext.RequestAborted).ConfigureAwait(false));
        });
        app.MapPost("/api/metadata/bangumi/login/cancel", async (HttpRequest request) =>
            Success(await RequireBangumiWebLogin().CancelAsync(request.HttpContext.RequestAborted).ConfigureAwait(false)));

        app.MapGet("/api/metadata/tmdb/search", async (HttpRequest request) =>
        {
            var query = request.Query["query"].ToString();
            var limit = ParseOptionalInt(request.Query["limit"].ToString(), "limit") ?? 10;
            var year = ParseOptionalInt(request.Query["year"].ToString(), "year");
            var token = _metadataTokens.Load().Tmdb ?? string.Empty;
            return Success(await _tmdbMetadata.SearchAsync(
                query,
                token,
                year,
                limit,
                request.HttpContext.RequestAborted).ConfigureAwait(false));
        });

        app.MapGet("/api/metadata/tvmaze/search", async (HttpRequest request) =>
            Success(await _tvMazeMetadata.SearchAsync(
                request.Query["query"].ToString(),
                ParseOptionalInt(request.Query["limit"].ToString(), "limit") ?? 10,
                request.HttpContext.RequestAborted).ConfigureAwait(false)));

        app.MapGet("/api/settings/metadata", () =>
        {
            var tokens = _metadataTokens.Load();
            return Success(new
            {
                bangumiTokenConfigured = !string.IsNullOrEmpty(tokens.Bangumi),
                tmdbTokenConfigured = !string.IsNullOrEmpty(tokens.Tmdb),
                bangumiOAuthConfigured = _bangumiOAuth?.IsConfigured ?? false,
                bangumiTokenExpiresAtMillis = tokens.BangumiExpiresAtMillis,
            });
        });
        app.MapPut("/api/settings/metadata/bangumi-token", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<MetadataTokenRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            _metadataTokens.SaveBangumi(body.Token);
            return Success(new { bangumiTokenConfigured = true });
        });
        app.MapDelete("/api/settings/metadata/bangumi-token", () =>
        {
            _metadataTokens.ClearBangumi();
            return Success(new { bangumiTokenConfigured = false });
        });
        app.MapPut("/api/settings/metadata/tmdb-token", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<MetadataTokenRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            _metadataTokens.SaveTmdb(body.Token);
            return Success(new { tmdbTokenConfigured = true });
        });
        app.MapDelete("/api/settings/metadata/tmdb-token", () =>
        {
            _metadataTokens.ClearTmdb();
            return Success(new { tmdbTokenConfigured = false });
        });

        app.MapGet("/api/anime/{id}/poster", async (string id, HttpRequest request) =>
        {
            var series = _getSeries().FirstOrDefault(item => item.ApiId == id || item.AlternateApiIds.Contains(id, StringComparer.Ordinal))
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errAnimeMissing"), StatusCodes.Status404NotFound);
            var path = await _resolvePosterPath(series, request.HttpContext.RequestAborted).ConfigureAwait(false);
            if (path is not null && File.Exists(path)) return Results.File(path, PosterContentType(path));
            throw new BadHttpRequestException(AppStrings.Get("api.errPosterMissing"), StatusCodes.Status404NotFound);
        });

        app.MapGet("/api/anime/{id}", (string id) =>
        {
            var series = _getSeries().FirstOrDefault(item => item.ApiId == id || item.AlternateApiIds.Contains(id, StringComparer.Ordinal))
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errAnimeMissing"), StatusCodes.Status404NotFound);
            return Success(new
            {
                anime = ToAnimeDto(series),
                episodes = series.Episodes.Select(episode => new
                {
                    episode = ToEpisodeDto(series, episode),
                    progressMs = episode.WatchedPositionMs,
                    lastWatched = episode.LastWatchedEpochMs,
                    playCount = episode.PlayCount,
                }),
            });
        });

        app.MapPost("/api/playback/play", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<PlayEpisodeRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmptyBare"));
            if (!await _playEpisode(body.EpisodeId, body.StartPositionMs).ConfigureAwait(false))
            {
                throw new BadHttpRequestException(AppStrings.Get("api.errEpisodeMissing"), StatusCodes.Status404NotFound);
            }
            return Success(_getPlaybackStatus());
        });

        app.MapGet("/api/playback/status", () => Success(_getPlaybackStatus()));
        app.MapGet("/api/playback/diagnostics", () =>
        {
            var diagnostics = _getPlaybackDiagnostics();
            return Success(new
            {
                available = diagnostics is not null,
                diagnostics,
                capabilities = _getRuntimeCapabilities?.Invoke(),
            });
        });

        app.MapPost("/api/playback/command", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<PlaybackCommandRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmptyBare"));
            if (string.IsNullOrWhiteSpace(body.Command)) throw new BadHttpRequestException(AppStrings.Get("api.errCommandEmpty"));
            var status = await _playbackCommand(new PlaybackControlCommand(
                body.Command,
                body.PositionMs,
                body.DeltaMs,
                body.Speed,
                body.SubtitleTrackId,
                body.AudioTrackId,
                body.VolumePercent,
                body.IsMuted,
                body.VersionEpisodeId)).ConfigureAwait(false);
            return Success(status);
        });

        app.MapGet("/api/settings/playback", () =>
            Success(ToPlaybackSettings(_getSettings(), _getRuntimeCapabilities?.Invoke())));
        app.MapPut("/api/settings/playback", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<PlaybackSettingsRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? new PlaybackSettingsRequest();
            if (body.EndAction is not (null or "return_to_detail" or "play_next_episode")) throw new BadHttpRequestException(AppStrings.Get("api.errEndAction"));
            if (body.PreferredSubtitleLanguage is not (null or "auto" or "zh_hans" or "zh_hant" or "zh" or "en" or "ja")) throw new BadHttpRequestException(AppStrings.Get("api.errSubLang"));
            if (body.ScheduleDataSourceUrl is not null)
            {
                var trimmedScheduleUrl = body.ScheduleDataSourceUrl.Trim();
                if (trimmedScheduleUrl.Length > 0 &&
                    AppSettingsStore.NormalizeScheduleDataSourceUrl(trimmedScheduleUrl).Length == 0)
                    throw new BadHttpRequestException(AppStrings.Get("api.errScheduleUrl"));
            }
            if (body.AudioBalance is not null && !AudioBalanceLevels.StorageValues.Contains(body.AudioBalance.Trim().ToLowerInvariant()))
                throw new BadHttpRequestException(AppStrings.Get("api.errAudioBalance"));
            if (body.HdrMode is not null &&
                !MpvPlaybackModeSettings.HdrModeValues.Contains(body.HdrMode.Trim().ToLowerInvariant()))
                throw new BadHttpRequestException(AppStrings.Get("api.errHdrMode"));
            if (body.AudioPassthroughMode is not null &&
                body.AudioPassthroughMode.Trim().ToLowerInvariant() is not ("off" or "auto" or "force"))
                throw new BadHttpRequestException(AppStrings.Get("api.errAudioPassthroughMode"));
            if (body.AudioPassthroughCodecs is not null)
            {
                var requestedCodecs = body.AudioPassthroughCodecs
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(item => item.ToLowerInvariant())
                    .ToArray();
                if (requestedCodecs.Length == 0 ||
                    requestedCodecs.Any(codec => !MpvAudioPassthroughOptionMapper.SupportedCodecs.Contains(codec)))
                    throw new BadHttpRequestException(AppStrings.Get("api.errAudioPassthroughCodecs"));
            }
            if (body.AudioPassthroughDevice is not null)
            {
                var device = body.AudioPassthroughDevice.Trim();
                if (device.Length > 0 && !string.Equals(device, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !device.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase))
                    throw new BadHttpRequestException(AppStrings.Get("api.errAudioPassthroughDevice"));
            }
            if (body.UpscalePreset is not null &&
                !MpvQualityPresetSettings.UpscaleValues.Contains(body.UpscalePreset.Trim().ToLowerInvariant()))
                throw new BadHttpRequestException(AppStrings.Get("api.errQualityPreset"));
            if (body.Anime4KPreset is not null &&
                !MpvQualityPresetSettings.Anime4KValues.Contains(body.Anime4KPreset.Trim().ToLowerInvariant()))
                throw new BadHttpRequestException(AppStrings.Get("api.errQualityPreset"));
            // Extension point: when the RIFE enhancement pack lands, append
            // MpvFrameInterpolationModes.Rife to SupportedValues and this check accepts it.
            if (body.FrameInterpolationMode is not null &&
                !MpvFrameInterpolationModes.SupportedValues.Contains(body.FrameInterpolationMode.Trim().ToLowerInvariant()))
                throw new BadHttpRequestException(AppStrings.Get("api.errFrameInterpolationMode"));
            if (body.RifeEnhancement is { } rife)
            {
                if (!RifeEnhancementSettings.FactorValues.Contains(rife.Factor) ||
                    rife.Model is null ||
                    !RifeEnhancementSettings.ModelValues.Contains(rife.Model.Trim(), StringComparer.OrdinalIgnoreCase) ||
                    !RifeEnhancementSettings.GpuThreadValues.Contains(rife.GpuThread) ||
                    rife.ProcessingHeight is null ||
                    !RifeEnhancementSettings.ProcessingHeightValues.Contains(rife.ProcessingHeight.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    throw new BadHttpRequestException(AppStrings.Get("api.errRifeSettings"));
                }
            }
            if (body.FormatAwareToneMapping is not null)
            {
                throw new BadHttpRequestException(AppStrings.Get("api.errToneMap"), StatusCodes.Status501NotImplemented);
            }
            var updated = await UpdateSettingsAsync(current => current with
            {
                PlaybackEndAction = body.EndAction ?? current.PlaybackEndAction,
                PreferredSubtitleLanguage = body.PreferredSubtitleLanguage ?? current.PreferredSubtitleLanguage,
                AudioBalance = body.AudioBalance is null
                    ? current.AudioBalance
                    : AppSettingsStore.NormalizeAudioBalance(body.AudioBalance),
                HdrMode = body.HdrMode is null
                    ? current.HdrMode
                    : AppSettingsStore.NormalizeHdrMode(body.HdrMode),
                AudioPassthroughMode = body.AudioPassthroughMode is null
                    ? current.AudioPassthroughMode
                    : AppSettingsStore.NormalizeAudioPassthroughMode(body.AudioPassthroughMode),
                AudioPassthroughCodecs = body.AudioPassthroughCodecs is null
                    ? current.AudioPassthroughCodecs
                    : AppSettingsStore.NormalizeAudioPassthroughCodecs(body.AudioPassthroughCodecs),
                AudioPassthroughDevice = body.AudioPassthroughDevice is null
                    ? current.AudioPassthroughDevice
                    : AppSettingsStore.NormalizeAudioPassthroughDevice(body.AudioPassthroughDevice),
                MpvUpscalePreset = body.UpscalePreset is null
                    ? current.MpvUpscalePreset
                    : AppSettingsStore.NormalizeMpvUpscalePreset(body.UpscalePreset),
                MpvAnime4KPreset = body.Anime4KPreset is null
                    ? current.MpvAnime4KPreset
                    : AppSettingsStore.NormalizeMpvAnime4KPreset(body.Anime4KPreset),
                FrameInterpolationMode = body.FrameInterpolationMode is null
                    ? current.FrameInterpolationMode
                    : AppSettingsStore.NormalizeFrameInterpolationMode(body.FrameInterpolationMode),
                RifeEnhancement = body.RifeEnhancement is null
                    ? current.RifeEnhancement
                    : RifeEnhancementSettings.Normalize(body.RifeEnhancement),
                ScheduleDataSourceUrl = body.ScheduleDataSourceUrl is null
                    ? current.ScheduleDataSourceUrl
                    : AppSettingsStore.NormalizeScheduleDataSourceUrl(body.ScheduleDataSourceUrl),
                PlaybackUseSystemProxy = body.PlaybackUseSystemProxy ?? current.PlaybackUseSystemProxy,
            }).ConfigureAwait(false);
            if (_applyPlaybackSettings is not null) await _applyPlaybackSettings(updated).ConfigureAwait(false);
            return Success(ToPlaybackSettings(updated, _getRuntimeCapabilities?.Invoke()));
        });

        app.MapGet("/api/enhance/rife/status", () => Success(RequireRifeEnhancement().GetStatus()));
        app.MapPost("/api/enhance/rife/install", async (HttpRequest request) =>
        {
            var status = await RequireRifeEnhancement()
                .InstallAsync(null, request.HttpContext.RequestAborted)
                .ConfigureAwait(false);
            return Success(status);
        });
        app.MapPost("/api/enhance/rife/selftest", async (HttpRequest request) =>
        {
            var result = await RequireRifeEnhancement()
                .RunSelfTestAsync(request.HttpContext.RequestAborted)
                .ConfigureAwait(false);
            return Success(result);
        });
        app.MapPost("/api/enhance/rife/uninstall", async (HttpRequest request) =>
        {
            var status = await RequireRifeEnhancement()
                .UninstallAsync(request.HttpContext.RequestAborted)
                .ConfigureAwait(false);
            return Success(status);
        });

        app.MapGet("/api/settings/locale", () => Success(new
        {
            language = AppLocale.Normalize(_getSettings().AppLanguage),
            supported = AppLocale.Supported,
        }));
        app.MapPut("/api/settings/locale", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<LocaleSettingsRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? new LocaleSettingsRequest();
            var language = AppLocale.Normalize(body.Language);
            var updated = await UpdateSettingsAsync(current => current with { AppLanguage = language }).ConfigureAwait(false);
            AppLocale.Apply(updated.AppLanguage);
            return Success(new
            {
                language = AppLocale.Normalize(updated.AppLanguage),
                supported = AppLocale.Supported,
            });
        });

        app.MapGet("/api/audio-dsp", () =>
            Success(ToAudioDspDto(_getSettings().AudioDsp ?? AudioDspConfig.Neutral())));
        app.MapPut("/api/audio-dsp", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<AudioDspPutRequest>(
                request.Body, AudioDspJsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errDspEmpty"));
            var requestedConfig = body.Config;
            var config = requestedConfig is null ? AudioDspConfig.Neutral() : requestedConfig.Normalize();
            var errors = requestedConfig?.Validate() ?? [];
            if (errors.Count > 0)
                throw new BadHttpRequestException(string.Join("; ", errors));
            _ = AudioDspFilterGraphCompiler.Compile(config, AudioDspLayout(config), 48_000);
            if (_applyAudioDsp is not null)
                await _applyAudioDsp(config).ConfigureAwait(false);
            var updated = await UpdateSettingsAsync(current => current with { AudioDsp = config }).ConfigureAwait(false);
            return Success(ToAudioDspDto(updated.AudioDsp ?? config));
        });
        app.MapPost("/api/audio-dsp/preview", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<AudioDspPreviewRequest>(
                request.Body, AudioDspJsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errDspPreviewEmpty"));
            var config = (body.Config ?? AudioDspConfig.Neutral()).Normalize();
            var errors = config.Validate();
            if (errors.Count > 0) throw new BadHttpRequestException(string.Join("; ", errors));
            var sampleRateHz = body.SampleRateHz ?? 48_000;
            var preset = config.Presets!.First(item =>
                item.Id.Equals(config.SelectedPresetId, StringComparison.OrdinalIgnoreCase));
            var responses = AudioDspSignalMath.SampleChannels(
                preset, AudioDspLayout(config), sampleRateHz);
            return Success(new
            {
                sampleRateHz,
                channels = responses.Select(response => new
                {
                    channel = response.ChannelName,
                    frequenciesHz = response.Samples.Select(point => point.FrequencyHz).ToArray(),
                    magnitudeDb = response.Samples.Select(point => point.MagnitudeDb).ToArray(),
                }).ToArray(),
            });
        });
        app.MapPost("/api/audio-dsp/import-rew", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<RewImportRequest>(
                request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errRewEmpty"));
            var target = ParseAudioDspTarget(body.Target);
            var result = RewEqFileParser.Parse(body.Content ?? string.Empty);
            return Success(new
            {
                target = target.ToStorageValue(),
                bands = result.Bands.Select(item => new
                {
                    type = item.Band.Type.ToStorageValue(),
                    frequencyHz = item.Band.FrequencyHz,
                    gainDb = item.Band.GainDb,
                    q = item.Band.Q,
                    enabled = item.Band.Enabled,
                    lineNumber = item.LineNumber,
                    control = item.Control,
                    bandwidthHz = item.BandwidthHz,
                }).ToArray(),
                errors = result.Errors,
                warnings = result.Warnings,
            });
        });

        app.MapGet("/api/topping/status", () => Success(RequireTopping().GetStatus()));
        app.MapPost("/api/topping/volume", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ToppingVolumeRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            try
            {
                return Success(await RequireTopping().SetVolumeAsync(
                    body.Db, body.Confirm, body.StepDb ?? 0.5, request.HttpContext.RequestAborted).ConfigureAwait(false));
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });
        app.MapPost("/api/topping/gain", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ToppingGainRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            try
            {
                return Success(await RequireTopping().SetGainAsync(body.On, request.HttpContext.RequestAborted).ConfigureAwait(false));
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });
        app.MapPost("/api/topping/power", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ToppingPowerRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            try
            {
                return Success(await RequireTopping().SetPowerAsync(body.On, request.HttpContext.RequestAborted).ConfigureAwait(false));
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });
        app.MapPost("/api/topping/preamp", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ToppingPreampRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            try
            {
                return Success(await RequireTopping().SetPreampAsync(body.Db, request.HttpContext.RequestAborted).ConfigureAwait(false));
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });
        app.MapPost("/api/topping/flat", async (HttpRequest request) =>
        {
            try
            {
                return Success(await RequireTopping().FlatAsync(request.HttpContext.RequestAborted).ConfigureAwait(false));
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });
        app.MapPost("/api/topping/preset", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ToppingPresetRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            if (string.IsNullOrWhiteSpace(body.PresetId)) throw new BadHttpRequestException(AppStrings.Get("api.errPresetId"));
            var preset = _findAudioPreset?.Invoke(body.PresetId.Trim());
            if (preset is null) throw new BadHttpRequestException(AppStrings.Get("api.errPresetMissing"), StatusCodes.Status404NotFound);
            try
            {
                var mapping = await RequireTopping().ApplyPresetAsync(preset, request.HttpContext.RequestAborted).ConfigureAwait(false);
                return Success(new
                {
                    warnings = mapping.Warnings,
                    bands = mapping.Bands,
                    preampDb = mapping.PreampDb,
                    status = RequireTopping().GetStatus(),
                });
            }
            catch (ToppingController.ToppingCommandException error)
            {
                throw new BadHttpRequestException(error.Message);
            }
        });

        app.MapGet("/api/music/albums", async (long sourceId, HttpRequest request) =>
        {
            var root = RequireLocalSourceRoot(sourceId);
            var library = _musicLibrary ?? throw new BadHttpRequestException(AppStrings.Get("api.errNoMusic"), StatusCodes.Status501NotImplemented);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                request.HttpContext.RequestAborted, timeout.Token);
            try
            {
                return Success(await Task.Run(() => library.Scan(root, linked.Token), linked.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new InvalidOperationException(AppStrings.Get("wpf.music.scanTimeout"));
            }
        });
        app.MapPost("/api/music/play", async (HttpRequest request) =>
        {
            var body = await JsonSerializer.DeserializeAsync<MusicPlayRequest>(request.Body, JsonOptions).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmpty"));
            if (_playMusic is null)
                throw new BadHttpRequestException(AppStrings.Get("api.errNoMusic"), StatusCodes.Status501NotImplemented);
            if (!await _playMusic(body).ConfigureAwait(false))
                throw new BadHttpRequestException(AppStrings.Get("api.errTrackMissing"), StatusCodes.Status404NotFound);
            return Success(_getPlaybackStatus());
        });

        app.MapGet("/api/web-control/access", () => Success(new
        {
            enabled = _getSettings().WebControlEnabled,
            accessToken = _tokens.AccessToken,
            urls = Urls,
        }));
        app.MapPost("/api/web-control/access/rotate-token", () =>
        {
            _tokens.Rotate();
            return Success(new
            {
                enabled = _getSettings().WebControlEnabled,
                accessToken = _tokens.AccessToken,
                urls = Urls,
            });
        });

        foreach (var (method, path) in new (string Method, string Path)[]
        {
            ("GET", "/api/playback/clock-samples"),
            ("GET", "/api/playback/native-diagnostics"),
            ("POST", "/api/playback/native-profile"),
            ("GET", "/api/playback/native-profile/download"),
            ("POST", "/api/playback/profile"),
            ("GET", "/api/playback/debug-config"),
            ("PUT", "/api/playback/debug-config"),
        })
        {
            app.MapMethods(path, [method], () => UnsupportedOnWindows());
        }

        app.MapFallback("/api/{**path}", () =>
            Results.Json(Failure(AppStrings.Get("api.errNoRoute")), JsonOptions, statusCode: StatusCodes.Status404NotFound));
        app.MapGet("/", () => EmbeddedWebResource("index.html", "text/html; charset=utf-8"));
        app.MapGet("/web/app.css", () => EmbeddedWebResource("app.css", "text/css; charset=utf-8"));
        app.MapGet("/web/app.js", () => EmbeddedWebResource("app.js", "text/javascript; charset=utf-8"));
        app.MapGet("/web/i18n.js", () => EmbeddedWebResource("i18n.js", "text/javascript; charset=utf-8"));
        app.MapGet("/web/bangumi-login.js", () => EmbeddedWebResource("bangumi-login.js", "text/javascript; charset=utf-8"));
    }

    private static IResult EmbeddedWebResource(string fileName, string contentType)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"MiruPlay.Windows.Web.{fileName}")
            ?? throw new InvalidOperationException(AppStrings.Get("api.errNoWebResource", fileName));
        return Results.Stream(stream, contentType);
    }

    private static string PosterContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    private static async Task<MediaSourceRequest> ReadSourceRequestAsync(HttpRequest request)
    {
        var body = await JsonSerializer.DeserializeAsync<MediaSourceRequest>(request.Body, JsonOptions).ConfigureAwait(false)
            ?? throw new BadHttpRequestException(AppStrings.Get("api.errEmptyBare"));
        if (string.IsNullOrWhiteSpace(body.Name)) throw new BadHttpRequestException(AppStrings.Get("api.errFieldEmpty", "name"));
        if (string.IsNullOrWhiteSpace(body.Type)) throw new BadHttpRequestException(AppStrings.Get("api.errFieldEmpty", "type"));
        if (string.IsNullOrWhiteSpace(body.Location)) throw new BadHttpRequestException(AppStrings.Get("api.errFieldEmpty", "location"));
        return body;
    }

    private static object BrowseLocalDirectories(string requestedPath)
    {
        var path = requestedPath.Trim();
        if (path.Length == 0)
        {
            var drives = Directory.GetLogicalDrives()
                .Select(drive => new { name = drive, path = drive, canRead = CanReadDirectory(drive) })
                .ToList();
            return new { path = "", displayPath = AppStrings.Get("api.errThisPc"), parentPath = (string?)null, entries = drives };
        }

        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath)) throw new InvalidDataException(AppStrings.Get("api.errDirMissing"));
        try
        {
            var entries = Directory.EnumerateDirectories(fullPath)
                .Select(directory => new
                {
                    name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    path = directory,
                    canRead = true,
                })
                .OrderBy(entry => entry.name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return new
            {
                path = fullPath,
                displayPath = fullPath,
                parentPath = Directory.GetParent(fullPath)?.FullName,
                entries,
            };
        }
        catch (UnauthorizedAccessException error)
        {
            throw new InvalidDataException(AppStrings.Get("api.errDirDenied"), error);
        }
    }

    private MediaSourceRegistry MetadataSources() => _metadataSources
        ?? throw new NotSupportedException(AppStrings.Get("api.errNoWritable"));

    private IBangumiOAuthFlow RequireBangumiOAuth() => _bangumiOAuth
        ?? throw new NotSupportedException(AppStrings.Get("api.errNoBangumiOAuth"));

    private BangumiOAuthCredentialStore RequireBangumiOAuthCredentials() => _bangumiOAuthCredentials
        ?? throw new NotSupportedException(AppStrings.Get("api.errNoBangumiOAuth"));

    private BangumiWebConsoleLogin RequireBangumiWebLogin() => _bangumiWebLogin
        ?? throw new NotSupportedException(AppStrings.Get("api.errNoBangumiOAuth"));

    private async Task<string?> ResolveBangumiTokenAsync(CancellationToken cancellationToken) =>
        _getBangumiToken is null
            ? _metadataTokens.Load().Bangumi
            : await _getBangumiToken(cancellationToken).ConfigureAwait(false);

    private object ToBangumiOAuthStatus()
    {
        var tokens = _metadataTokens.Load();
        return new
        {
            configured = _bangumiOAuth?.IsConfigured ?? false,
            state = _bangumiOAuth?.State.StatusValue ?? "idle",
            authorizeUrl = _bangumiOAuth?.State.AuthorizeUrl,
            message = _bangumiOAuth?.State.Message,
            loggedIn = !string.IsNullOrEmpty(tokens.Bangumi),
            expiresAtMillis = tokens.BangumiExpiresAtMillis,
            tokenConfigured = !string.IsNullOrEmpty(tokens.Bangumi),
        };
    }

    private static bool CanReadDirectory(string path)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(path).FirstOrDefault();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var token = request.Headers["X-MiruPlay-Token"].FirstOrDefault();
        if (_tokens.Matches(token)) return true;

        var authorization = request.Headers.Authorization.FirstOrDefault();
        if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true &&
            _tokens.Matches(authorization[7..].Trim())) return true;

        if (_tokens.Matches(request.Query["token"].FirstOrDefault())) return true;
        return request.Cookies.TryGetValue("miruplay_web_token", out var cookie) && _tokens.Matches(cookie);
    }

    private static object ToLibraryDto(IReadOnlyList<LibrarySeries> series, AppSettings settings)
    {
        var continueWatching = series
            .SelectMany(item => item.Episodes
                .Where(episode => episode.IsInProgress)
                .Select(episode => new
                {
                    progressEpisodeId = episode.ApiId,
                    positionMs = episode.WatchedPositionMs,
                    lastWatched = episode.LastWatchedEpochMs,
                    playCount = episode.PlayCount,
                    episode = ToEpisodeDto(item, episode),
                    anime = ToAnimeDto(item),
                }))
            .OrderByDescending(item => item.lastWatched)
            .Take(30)
            .ToList();
        var anime = series.Select(ToAnimeDto).ToList();
        var sections = settings.PosterWallArrangement == "RELEASE_SEASON"
            ? series.GroupBy(LibraryOrganization.ReleaseSeasonTitle)
                .Select(group => new { title = (string?)group.Key, anime = group.Select(ToAnimeDto).ToList() }).ToList()
            : [new { title = (string?)null, anime }];
        return new { continueWatching, recentlyAdded = anime.Take(30).ToList(), allAnime = anime, sections, posterWallArrangement = settings.PosterWallArrangement };
    }

    private static object ToAnimeDto(LibrarySeries series) => new
    {
        id = series.ApiId,
        title = series.OriginalTitle ?? series.Title,
        titleCn = series.OriginalTitle is null ? null : series.Title,
        summary = series.Summary,
        genres = series.Genres,
        studio = (string?)null,
        director = (string?)null,
        episodeCount = series.Episodes.Count,
        airDate = series.AirDate ?? series.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        rating = 0,
        bangumiId = series.ExternalId("Bangumi")?.NumericValue,
        anilistId = (int?)null,
        tmdbId = series.ExternalId("TMDB")?.NumericValue,
        externalIds = series.ExternalIds.Select(item => new { provider = item.Provider, value = item.Value }).ToList(),
        metadataLinks = series.ExternalIds.Where(item => item.Link is not null).Select(item => new
        {
            provider = item.Provider,
            url = item.Link!.AbsoluteUri,
        }).ToList(),
        posterUrl = series.PosterUri is null
            ? null
            : $"/api/anime/{Uri.EscapeDataString(series.ApiId)}/poster",
        posterLocalPath = (string?)null,
        fanartUrl = (string?)null,
        bangumiCollectionType = (int?)null,
        bangumiEpStatus = 0,
    };

    private static object ToEpisodeDto(LibrarySeries series, LibraryEpisode episode) => new
    {
        id = episode.ApiId,
        animeId = series.ApiId,
        seasonNumber = episode.Season,
        episodeNumber = Convert.ToInt32(episode.Number),
        title = MediaDisplayText.DecodeText(episode.Title),
        filePath = episode.MediaPath,
        fileName = episode.FileName,
        duration = episode.Duration > TimeSpan.Zero ? Convert.ToInt64(episode.Duration.TotalMilliseconds) : episode.WatchedDurationMs,
        watchedPosition = episode.WatchedPositionMs,
        lastWatchedTimestamp = episode.LastWatchedEpochMs,
        playCount = episode.PlayCount,
        thumbnailPath = (string?)null,
        bangumiEpisodeId = episode.ExternalId("Bangumi")?.NumericValue,
        externalIds = episode.ExternalIds.Select(item => new { provider = item.Provider, value = item.Value }).ToList(),
        bangumiCollectionType = (int?)null,
    };

    private static int? ParseOptionalInt(string value, string name)
    {
        if (value.Length == 0) return null;
        return int.TryParse(value, out var parsed)
            ? parsed
            : throw new BadHttpRequestException(AppStrings.Get("api.errMustInt", name));
    }

    private static long? ParseOptionalLong(string value, string name)
    {
        if (value.Length == 0) return null;
        return long.TryParse(value, out var parsed) && parsed > 0
            ? parsed
            : throw new BadHttpRequestException(AppStrings.Get("api.errMustPositive", name));
    }

    private sealed record MetadataTokenRequest(string Token);
    private sealed record BangumiCollectionRequest(int Type);
    private sealed record CloudDriveLoginRequest(string EndpointUrl, string Username, string Password);
    private sealed record CloudDriveTokenRequest(string EndpointUrl, string Token);
    private sealed record CloudDriveOfflineRequest(IReadOnlyList<string> Urls, string TargetFolder);

    private sealed record LogUploadConfigRequest(bool Enabled = false, string Endpoint = "", string StreamName = "miruplay");
    private sealed record LogUploadTokenRequest(string Token);
    private sealed record AppControlRequest(string Action);
    private sealed record AudioDspPutRequest(AudioDspConfig? Config = null);
    private sealed record AudioDspPreviewRequest(AudioDspConfig? Config = null, int? SampleRateHz = null);
    private sealed record RewImportRequest(string? Target = null, string? Content = null);

    private static object ToAudioDspDto(AudioDspConfig config)
    {
        var normalized = config.Normalize();
        var graph = AudioDspFilterGraphCompiler.Compile(
            normalized, AudioDspLayout(normalized), 48_000);
        return new
        {
            config = normalized,
            layouts = new[]
            {
                AudioDspChannelLayout.Mono,
                AudioDspChannelLayout.Stereo,
                AudioDspChannelLayout.Surround51,
                AudioDspChannelLayout.Surround71,
            }.Select(layout => new { id = layout.Id, channels = layout.Channels }).ToArray(),
            sampleRatesHz = new[] { 44_100, 48_000, 96_000 },
            effectiveRoute = graph.EffectiveRoute,
            warnings = graph.Warnings,
        };
    }

    private static AudioDspChannelTarget ParseAudioDspTarget(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "all" => AudioDspChannelTarget.All,
            "front" => AudioDspChannelTarget.Front,
            "center_lfe" => AudioDspChannelTarget.CenterLfe,
            "surround" => AudioDspChannelTarget.Surround,
            "surround_5_1" or "surround51" => AudioDspChannelTarget.Surround51,
            "surround_7_1" or "surround71" => AudioDspChannelTarget.Surround71,
            "left" => AudioDspChannelTarget.Left,
            "right" => AudioDspChannelTarget.Right,
            "center" => AudioDspChannelTarget.Center,
            "lfe" => AudioDspChannelTarget.Lfe,
            "left_surround" => AudioDspChannelTarget.LeftSurround,
            "right_surround" => AudioDspChannelTarget.RightSurround,
            _ => throw new BadHttpRequestException(AppStrings.Get("api.errRewTarget")),
        };

    private static AudioDspChannelLayout AudioDspLayout(AudioDspConfig config)
    {
        var preset = config.Presets!.First(item =>
            item.Id.Equals(config.SelectedPresetId, StringComparison.OrdinalIgnoreCase));
        return AudioDspChannelLayout.ForId(preset.ChannelLayoutId);
    }

    private object ToLogUploadDto(AppSettings settings) => new
    {
        config = new
        {
            enabled = settings.LogUploadEnabled,
            endpoint = settings.LogUploadEndpoint,
            streamName = settings.LogUploadStreamName,
            lastUploadAt = settings.LastLogUploadAt,
            lastUploadStatus = settings.LastLogUploadStatus,
        },
        status = new
        {
            pendingCount = _localLogs.PendingCount(),
            isUploading = false,
            lastUploadAt = settings.LastLogUploadAt,
            lastUploadStatus = settings.LastLogUploadStatus,
            tokenConfigured = _openObserveLogs.TokenConfigured,
        },
        tokenConfigured = _openObserveLogs.TokenConfigured,
    };

    private static object ToScanSettings(AppSettings settings, IReadOnlyList<MediaSourceInfoDto> sources) => new
    {
        autoScanEnabled = settings.AutoScanEnabled,
        autoScanIntervalHours = settings.AutoScanIntervalHours,
        lastScanAt = sources.Count == 0 ? 0 : sources.Max(source => source.LastScanned),
        mergeSameAnimeEnabled = settings.MergeSameAnimeEnabled,
        posterWallArrangement = settings.PosterWallArrangement,
        episodeVersionSelectionPolicy = settings.EpisodeVersionSelectionPolicy,
        episodeVersionSelectionPolicyOptions = new[] { "auto_nearest", "manual" },
        currentAppMode = settings.CurrentAppMode,
        appModeOptions = new[] { "anime", "drama" },
        posterWallArrangementOptions = LibraryOrganization.ArrangementOptions,
        autoScanIntervalOptionsHours = MediaSourceAutoScanScheduler.IntervalOptionsHours,
    };

    private object ToPlaybackSettings(AppSettings settings, MpvRuntimeCapabilities? capabilities = null) => new
    {
        endAction = settings.PlaybackEndAction,
        preferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
        scheduleDataSourceUrl = AppSettingsStore.NormalizeScheduleDataSourceUrl(settings.ScheduleDataSourceUrl),
        playbackUseSystemProxy = settings.PlaybackUseSystemProxy,
        formatAwareToneMapping = new
        {
            supported = false,
            defaultBackend = (string?)null,
            rules = new Dictionary<string, object>(),
        },
        endActionOptions = new[] { "return_to_detail", "play_next_episode" },
        preferredSubtitleLanguageOptions = new[] { "auto", "zh_hans", "zh_hant", "zh", "en", "ja" },
        audioBalance = AppSettingsStore.NormalizeAudioBalance(settings.AudioBalance),
        audioBalanceOptions = AudioBalanceLevels.StorageValues,
        hdrMode = AppSettingsStore.NormalizeHdrMode(settings.HdrMode),
        hdrModeOptions = MpvPlaybackModeSettings.HdrModeValues,
        audioPassthroughMode = AppSettingsStore.NormalizeAudioPassthroughMode(settings.AudioPassthroughMode),
        audioPassthroughModeOptions = new[] { "off", "auto", "force" },
        audioPassthroughCodecs = AppSettingsStore.NormalizeAudioPassthroughCodecs(settings.AudioPassthroughCodecs),
        audioPassthroughCodecOptions = MpvAudioPassthroughOptionMapper.SupportedCodecs,
        audioPassthroughDevice = AppSettingsStore.NormalizeAudioPassthroughDevice(settings.AudioPassthroughDevice),
        audioDevices = (capabilities?.AudioDevices ?? [])
            .Where(device => device.Name.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase))
            .ToArray(),
        upscalePreset = AppSettingsStore.NormalizeMpvUpscalePreset(settings.MpvUpscalePreset),
        upscalePresetOptions = MpvQualityPresetSettings.UpscaleValues,
        anime4kPreset = AppSettingsStore.NormalizeMpvAnime4KPreset(settings.MpvAnime4KPreset),
        anime4kPresetOptions = MpvQualityPresetSettings.Anime4KValues,
        frameInterpolationMode = AppSettingsStore.NormalizeFrameInterpolationMode(settings.FrameInterpolationMode),
        frameInterpolationModeOptions = MpvFrameInterpolationModes.SupportedValues,
        rifeEnhancement = RifeEnhancementSettings.Normalize(settings.RifeEnhancement),
        rifeEnhancementStatus = _rifeEnhancement?.GetStatus() ?? new RifeEnhancementStatus(
            false, false, null, null, null, RifeEnhancementReasons.NotInstalled, null, []),
        rifeFactorOptions = RifeEnhancementSettings.FactorValues,
        rifeModelOptions = RifeEnhancementSettings.ModelValues,
        rifeGpuThreadOptions = RifeEnhancementSettings.GpuThreadValues,
        rifeProcessingHeightOptions = RifeEnhancementSettings.ProcessingHeightValues,
    };

    private RifeEnhancementService RequireRifeEnhancement() =>
        _rifeEnhancement ?? throw new BadHttpRequestException(
            AppStrings.Get("api.errRifeUnavailable"),
            StatusCodes.Status503ServiceUnavailable);

    private static string NormalizeCloudDrivePath(string path)
    {
        var value = path.Trim().Replace('\\', '/');
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or "..")) throw new ArgumentException(AppStrings.Get("api.errTraversal"), nameof(path));
        return segments.Length == 0 ? "/" : $"/{string.Join('/', segments)}";
    }

    private static bool TryNormalizeCloudDrivePath(string path, out string normalized)
    {
        try
        {
            normalized = NormalizeCloudDrivePath(path);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static bool IsWithinCloudDriveRoot(string path, string root) =>
        root == "/" || path == root || path.StartsWith($"{root}/", StringComparison.Ordinal);

    private static string? CloudDriveParentPath(string path, string root)
    {
        if (path == "/" || path == root) return null;
        var separator = path.LastIndexOf('/');
        var parent = separator <= 0 ? "/" : path[..separator];
        return IsWithinCloudDriveRoot(parent, root) ? parent : root;
    }

    private object GetCloudDriveAutomationDto()
    {
        var config = _cloudDriveConfig.Load();
        var credentials = _cloudDriveCredentials.Load();
        var normalizedEndpoint = CloudDriveGrpcClient.ValidateEndpoint(config.EndpointUrl).AbsoluteUri.TrimEnd('/');
        var credentialsMatchEndpoint = string.Equals(
            credentials.EndpointUrl,
            normalizedEndpoint,
            StringComparison.OrdinalIgnoreCase);
        return new
        {
            config,
            subscriptions = _rssSubscriptions.List(),
            tokenConfigured = credentialsMatchEndpoint && !string.IsNullOrEmpty(credentials.Token),
            passwordConfigured = credentialsMatchEndpoint && !string.IsNullOrEmpty(credentials.Password),
        };
    }

    private async Task<AppSettings> UpdateSettingsAsync(Func<AppSettings, AppSettings> update)
    {
        await _settingsLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await _updateSettings(update).ConfigureAwait(false);
        }
        finally
        {
            _settingsLock.Release();
        }
    }

    private ToppingController RequireTopping() => _topping
        ?? throw new BadHttpRequestException(AppStrings.Get("api.errNoTopping"), StatusCodes.Status501NotImplemented);

    private string RequireLocalSourceRoot(long sourceId)
    {
        var source = _mediaSources.List().FirstOrDefault(item => item.Id == sourceId);
        if (source is null || source.Type != "LOCAL" ||
            !source.ConnectionInfo.TryGetValue("path", out var root) || string.IsNullOrWhiteSpace(root))
            throw new BadHttpRequestException(AppStrings.Get("api.errMusicLocal"), StatusCodes.Status404NotFound);
        return root;
    }

    private static IResult Success(object data) => Results.Json(new ApiEnvelope<object>(true, data, null), JsonOptions);
    private static IResult UnsupportedOnWindows() => Results.Json(
        Failure(AppStrings.Get("api.errAndroidOnly")),
        JsonOptions,
        statusCode: StatusCodes.Status501NotImplemented);
    private static ApiEnvelope<object> Failure(string error) => new(false, null, error);

    private static async Task WriteEnvelopeAsync(HttpContext context, int statusCode, object? data, string? error)
    {
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, new ApiEnvelope<object>(false, data, error), JsonOptions).ConfigureAwait(false);
    }

    private static List<string> LocalAddresses(int port) =>
        new[] { IPAddress.Loopback.ToString() }
            .Concat(LocalIpAddresses())
            .Distinct(StringComparer.Ordinal)
            .Select(ip => $"http://{ip}:{port}")
            .ToList();

    private static List<string> LocalIpAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(network => network.OperationalStatus == OperationalStatus.Up)
        .SelectMany(network => network.GetIPProperties().UnicastAddresses)
        .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
        .Select(address => address.Address.ToString())
        .Distinct(StringComparer.Ordinal)
        .ToList();

    private sealed record ApiEnvelope<T>(bool Ok, T? Data, string? Error);
    private sealed record PlayEpisodeRequest(string EpisodeId, long? StartPositionMs = null);
    public sealed record MusicPlayRequest(
        long SourceId,
        string File,
        int Number,
        string Title,
        long StartMs,
        long EndMs,
        IReadOnlyList<MusicPlayRequest>? Tracks = null);
    private sealed record LocaleSettingsRequest(string? Language = null);
    private sealed record ToppingVolumeRequest(double Db, bool Confirm = false, double? StepDb = null);
    private sealed record ToppingGainRequest(bool On);
    private sealed record ToppingPowerRequest(bool On);
    private sealed record ToppingPreampRequest(double Db);
    private sealed record ToppingPresetRequest(string? PresetId);
    private sealed record PlaybackCommandRequest(
        string? Command,
        long? PositionMs = null,
        long? DeltaMs = null,
        float? Speed = null,
        int? SubtitleTrackId = null,
        int? AudioTrackId = null,
        double? VolumePercent = null,
        bool? IsMuted = null,
        string? VersionEpisodeId = null);
    private sealed record BangumiOAuthCredentialsRequest(string? ClientId = null, string? ClientSecret = null);
    private sealed record BangumiLoginRequest(string? Email = null, string? Password = null, string? Captcha = null);
    private sealed record PlaybackSettingsRequest(
        string? EndAction = null,
        string? PreferredSubtitleLanguage = null,
        JsonElement? FormatAwareToneMapping = null,
        string? AudioBalance = null,
        string? HdrMode = null,
        string? AudioPassthroughMode = null,
        string? AudioPassthroughCodecs = null,
        string? AudioPassthroughDevice = null,
        string? UpscalePreset = null,
        string? Anime4KPreset = null,
        string? FrameInterpolationMode = null,
        RifeEnhancementSettings? RifeEnhancement = null,
        string? ScheduleDataSourceUrl = null,
        bool? PlaybackUseSystemProxy = null);
    private sealed record ScanSettingsRequest(
        bool? AutoScanEnabled = null,
        int? AutoScanIntervalHours = null,
        bool? MergeSameAnimeEnabled = null,
        string? PosterWallArrangement = null,
        string? EpisodeVersionSelectionPolicy = null,
        string? CurrentAppMode = null);
}
