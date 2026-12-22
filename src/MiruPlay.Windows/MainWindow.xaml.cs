using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using MiruPlay.Windows.Controls;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows;

internal enum MainPage
{
    Library,
    Settings,
    Season,
}

public partial class MainWindow : Window, IAsyncDisposable
{
    private readonly AppSettingsStore _settingsStore = new();
    private readonly PlaybackProgressStore _progressStore = new();
    private readonly WebControlTokenStore _webControlTokens = new();
    private readonly MetadataTokenStore _metadataTokens = new();
    private readonly BangumiOAuthCredentialStore _bangumiOAuthCredentials = new();
    private readonly BangumiOAuthCoordinator _bangumiOAuth;
    private readonly BangumiOAuthRefreshScheduler _bangumiOAuthRefreshScheduler;
    private readonly BangumiWebConsoleLogin _bangumiWebLogin;
    private readonly CloudDriveAutomationStore _cloudDriveConfig = new();
    private readonly BangumiMetadataClient _bangumiMetadata;
    private readonly BangumiArchiveStore _bangumiArchive;
    private readonly TmdbMetadataClient _tmdbMetadata;
    private readonly TvMazeMetadataClient _tvMazeMetadata;
    private readonly MetadataSearchService _metadataSearch;
    private readonly BangumiPlaybackSyncService _bangumiPlaybackSync;
    private readonly RssSubscriptionStore _rssSubscriptions = new();
    private readonly CloudDriveCredentialStore _cloudDriveCredentials = new();
    private readonly CloudDriveGrpcClient _cloudDriveClient = new();
    private readonly RssFeedClient _rssFeedClient = new();
    private readonly RssProcessedStore _rssProcessed = new();
    private readonly CloudDriveRssRunner _cloudDriveRunner;
    private readonly CloudDriveRssScheduler _cloudDriveScheduler;
    private readonly MediaSourceAutoScanScheduler _mediaSourceAutoScanScheduler;
    private readonly MediaSourceRegistry _mediaSourceRegistry;
    private readonly RotatingLocalLogStore _localLogs = new();
    private readonly OpenObserveLogService _openObserveLogs;
    private readonly OpenObserveLogScheduler _openObserveLogScheduler;
    private readonly WindowsAppUpdater _appUpdater;
    private AutoUpdateScheduler? _autoUpdateScheduler;
    private bool _suppressAutoUpdateUi;
    private bool _autoInstallPromptShown;
    private readonly ToppingController _topping = new();
    private readonly MusicLibraryService _musicLibrary = new();
    private readonly HeadlessTaskScheduler _tasks = new();
    private readonly WebControlServer _webControlServer;
    private const int SeriesPageSize = 40;
    private AppSettings _settings = new();
    private List<LibrarySeries> _catalogSeries = [];
    private List<LibrarySeries> _allSeries = [];
    private List<LibrarySeries> _filteredSeries = [];
    private readonly HashSet<string> _requestedPosterUrls = new(StringComparer.Ordinal);
    private readonly HashSet<IPlaybackSession> _supersededSessions = [];
    private readonly SemaphoreSlim _playbackStartLock = new(1, 1);
    private long _playbackGeneration;
    private int _visibleSeriesCount;
    private int _libraryGeneration;
    private long? _loadedSourceId;
    private CancellationTokenSource? _posterCacheCancellation;
    private string? _activeGenreFilter;
    private bool _suppressGenreFilterSelection;
    private bool _loadingSettings;
    private readonly bool _backgroundMode;
    private bool _shutdownStarted;
    private bool _shutdownComplete;
    private long? _editingRssId;
    private IPlaybackSession? _activeSession;
    private MpvPlaybackQueue? _activePlaybackQueue;
    private MusicPlaybackQueue? _activeMusicQueue;
    private CancellationTokenSource? _scanCancellation;
    private readonly PlaybackNavigationState _playbackNavigation = new(PlaybackPageMode.Library, false);
    private MainPage _currentPage = MainPage.Library;
    private MainPage _detailOrigin = MainPage.Library;
    private LibrarySeries? _activePlaybackSeries;
    private LibraryEpisode? _activePlaybackEpisode;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private GridLength _savedNavigationWidth;
    private bool _savedPlaybackSidebarVisible;
    private bool _isFullscreen;
    private MpvRuntimeCapabilities? _playbackCapabilities;
    private readonly RifeEnhancementService _rifeEnhancement = new();

    public MainWindow() : this(false) { }

    internal MainWindow(bool backgroundMode)
    {
        _backgroundMode = backgroundMode;
        InitializeComponent();
        PlaybackPageView.ActionRequested += PlaybackPage_ActionRequested;
        SeriesDetailPageView.BackRequested += SeriesDetailPage_BackRequested;
        SeriesDetailPageView.PlayRequested += SeriesDetailPage_PlayRequested;
        SeriesDetailPageView.MetadataRequested += SeriesDetailPage_MetadataRequested;
        SeriesDetailPageView.EditMetadataRequested += SeriesDetailPage_EditMetadataRequested;
        NewSeasonPageView.Configure(() => _settings.ScheduleDataSourceUrl);
        NewSeasonPageView.SeriesRequested += NewSeasonPage_SeriesRequested;
        NewSeasonPageView.LibraryRequested += NewSeasonPage_LibraryRequested;
        _settings = _settingsStore.Load();
        _playbackCapabilities = MpvRuntimeCapabilityProbe.Probe(MpvPlayerLauncher.FindLibMpv(_settings.LibMpvPath));
        _bangumiMetadata = new BangumiMetadataClient(OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
        _tmdbMetadata = new TmdbMetadataClient(OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
        _tvMazeMetadata = new TvMazeMetadataClient(OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
        var archiveClient = new BangumiArchiveClient(handler: OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
        _bangumiArchive = new BangumiArchiveStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiruPlay", "bangumi-archive"), archiveClient);
        _appUpdater = new WindowsAppUpdater(manifestUrl: _settings.AppUpdateManifestUrl);
        _metadataSearch = new MetadataSearchService(_bangumiMetadata, _tmdbMetadata, _tvMazeMetadata);
        _bangumiOAuth = new BangumiOAuthCoordinator(
            _metadataTokens,
            () => BangumiOAuthCredentialsProvider.Resolve(_bangumiOAuthCredentials),
            () => OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
        _bangumiWebLogin = new BangumiWebConsoleLogin(
            _bangumiOAuth,
            () => new BangumiPasswordLoginClient(handler: OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load())),
            () => !string.IsNullOrEmpty(_metadataTokens.Load().Bangumi),
            () => _metadataTokens.Load().BangumiExpiresAtMillis);
        _bangumiOAuthRefreshScheduler = new BangumiOAuthRefreshScheduler(_bangumiOAuth);
        _bangumiPlaybackSync = new BangumiPlaybackSyncService(
            _metadataTokens,
            _bangumiMetadata.UpdateEpisodeCollectionAsync);
        _mediaSourceRegistry = new MediaSourceRegistry(
            () => _settings,
            UpdateSettingsFromMediaSource,
            rssMediaCatalogReader: new RssMediaCatalogReader(_rssFeedClient, () => _cloudDriveConfig.Load()));
        _mediaSourceAutoScanScheduler = new MediaSourceAutoScanScheduler(
            () => _settings,
            _mediaSourceRegistry.List,
            ScanSourceAutomaticallyAsync);
        _openObserveLogs = new OpenObserveLogService(_localLogs, new OpenObserveTokenStore());
        _openObserveLogScheduler = new OpenObserveLogScheduler(
            () => _settings,
            UpdateSettingsFromMediaSource,
            _openObserveLogs,
            _tasks,
            localLogs: _localLogs);
        _cloudDriveRunner = new CloudDriveRssRunner(
            _cloudDriveConfig,
            _cloudDriveCredentials,
            _rssSubscriptions,
            _rssFeedClient,
            _rssProcessed,
            _cloudDriveClient,
            rescanWebDav: RescanLinkedWebDavAsync,
            localLogs: _localLogs);
        _cloudDriveScheduler = new CloudDriveRssScheduler(_cloudDriveConfig, _cloudDriveRunner, _tasks);
        _webControlServer = new WebControlServer(
            _settings.WebControlPort,
            _webControlTokens,
            () => _allSeries,
            GetPlaybackRuntimeStatus,
            PlayEpisodeFromWebAsync,
            ExecutePlaybackCommandFromWebAsync,
            () => _settings,
            UpdateSettingsFromWebControlAsync,
            new MediaSourceActions(
                _mediaSourceRegistry.List,
                _mediaSourceRegistry.TestAsync,
                AddSourceFromWebAsync,
                UpdateSourceFromWebAsync,
                RemoveSourceFromWebAsync,
                ScanSourceFromWebAsync),
            bangumiMetadata: _bangumiMetadata,
            tmdbMetadata: _tmdbMetadata,
            metadataTokens: _metadataTokens,
            rssSubscriptions: _rssSubscriptions,
            cloudDriveConfig: _cloudDriveConfig,
            cloudDriveCredentials: _cloudDriveCredentials,
            cloudDriveClient: _cloudDriveClient,
            rssFeedClient: _rssFeedClient,
            rssProcessed: _rssProcessed,
            cloudDriveRunner: _cloudDriveRunner,
            localLogs: _localLogs,
            openObserveLogs: _openObserveLogs,
            appUpdater: _appUpdater,
            tasks: _tasks,
            resolvePosterPath: ResolvePosterForWebAsync,
            applyAudioDsp: ApplyAudioDspFromWebAsync,
            applyPlaybackSettings: ApplyPlaybackAudioFromWebAsync,
            bangumiOAuth: _bangumiOAuth,
            bangumiOAuthCredentials: _bangumiOAuthCredentials,
            bangumiWebLogin: _bangumiWebLogin,
            getBangumiToken: cancellationToken => _bangumiOAuth.EnsureValidTokenAsync(cancellationToken),
            metadataSources: _mediaSourceRegistry,
            refreshSource: RefreshSourceAfterMetadataAsync,
            bangumiArchive: _bangumiArchive,
            tvMazeMetadata: _tvMazeMetadata,
            metadataSearch: _metadataSearch,
            appControl: HandleAppControlAsync,
            installUpdate: HandleAppUpdateInstallAsync,
            getPlaybackDiagnostics: GetPlaybackNativeDiagnostics,
            topping: _topping,
            findAudioPreset: FindAudioPreset,
            musicLibrary: _musicLibrary,
            playMusic: PlayMusicFromWebAsync,
            getRuntimeCapabilities: () => _playbackCapabilities,
            rifeEnhancement: _rifeEnhancement);
        ApplySettingsToView();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    internal WindowsAppUpdater AppUpdater => _appUpdater;

    internal void AttachAutoUpdateScheduler(AutoUpdateScheduler scheduler)
    {
        _autoUpdateScheduler = scheduler;
        _suppressAutoUpdateUi = true;
        AutoUpdateModeCombo.SelectedItem = AutoUpdateModeCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, _settings.AutoUpdateMode));
        _suppressAutoUpdateUi = false;
        UpdateAutoUpdateUi(scheduler.State);
    }

    internal void UpdateAutoUpdateUi(AutoUpdateState state)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateAutoUpdateUi(state)));
            return;
        }
        var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";
        AutoUpdateCurrentVersionText.Text = AppStrings.Get("wpf.update.currentVersion", version);
        AutoUpdateStatusText.Text = AppStrings.Get(state.Kind switch
        {
            AutoUpdateStateKind.Checking => "wpf.update.checking",
            AutoUpdateStateKind.Downloading => "wpf.update.downloading",
            AutoUpdateStateKind.Available => "wpf.update.available",
            AutoUpdateStateKind.Ready => "wpf.update.ready",
            AutoUpdateStateKind.Failed => "wpf.update.failed",
            _ => "wpf.update.idle",
        }, state.VersionName ?? state.Status?.Latest?.VersionName ?? string.Empty, state.Error ?? string.Empty);
        AutoUpdateLastCheckedText.Text = state.Status is { LastCheckedAt: > 0 } status
            ? AppStrings.Get("wpf.update.lastChecked", DateTimeOffset.FromUnixTimeMilliseconds(status.LastCheckedAt).LocalDateTime.ToString("g", CultureInfo.CurrentCulture))
            : AppStrings.Get("wpf.update.neverChecked");
        AutoUpdateInstallButton.IsEnabled = _appUpdater.Status.StagedInstallerPath is not null;
    }

    private void AutoUpdateMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAutoUpdateUi || _loadingSettings || AutoUpdateModeCombo.SelectedItem is not ComboBoxItem item) return;
        var mode = AutoUpdateScheduler.NormalizeMode(item.Tag as string);
        if (mode == _settings.AutoUpdateMode) return;
        _settings = _settings with { AutoUpdateMode = mode };
        _settingsStore.Save(_settings);
        _localLogs.Write("INFO", $"Auto update mode changed to {mode}");
        _autoUpdateScheduler?.Start();
    }

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        AutoUpdateCheckButton.IsEnabled = false;
        try
        {
            var state = _autoUpdateScheduler is not null
                ? await _autoUpdateScheduler.CheckNowAsync()
                : new AutoUpdateState(AutoUpdateStateKind.Idle);
            if (_autoUpdateScheduler is null)
            {
                var status = await _appUpdater.CheckAsync();
                if (status.UpdateAvailable && status.StagedInstallerPath is null)
                {
                    AutoUpdateStatusText.Text = AppStrings.Get("wpf.update.downloading");
                    status = await _appUpdater.DownloadAsync();
                }
                state = new AutoUpdateState(
                    status.StagedInstallerPath is not null ? AutoUpdateStateKind.Ready : status.UpdateAvailable ? AutoUpdateStateKind.Available : AutoUpdateStateKind.Idle,
                    status, VersionName: status.Latest?.VersionName);
            }
            UpdateAutoUpdateUi(state);
        }
        finally
        {
            AutoUpdateCheckButton.IsEnabled = true;
        }
    }

    private async void InstallAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdater.Status.StagedInstallerPath is null) return;
        var confirm = MessageBox.Show(this, AppStrings.Get("wpf.update.installConfirm"), AppStrings.Get("wpf.main.installUpdate"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        await HandleAppUpdateInstallAsync();
    }

    private void PresentSeriesDetails(LibrarySeries series)
    {
        SeriesDetailPageView.SetSeries(series);
        SeriesDetailPageView.SetMetadataEditAvailable(FindWritableMetadataSource(series) is not null);
    }

    private MediaSourceDefinition? FindWritableMetadataSource(LibrarySeries series) => series.Episodes
        .Select(episode => _settings.MediaSources?.FirstOrDefault(item => item.Id == episode.SourceId))
        .FirstOrDefault(source => source?.RecognitionMode == "DIRECTORY");

    private void SeriesDetailPage_EditMetadataRequested(object? sender, EventArgs e)
    {
        if (SeriesDetailPageView.CurrentSeries is not { } series) return;
        var source = FindWritableMetadataSource(series);
        var episode = source is null ? null : series.Episodes.FirstOrDefault(item => item.SourceId == source.Id);
        if (source is null || episode is null) return;
        var dialog = new MetadataEditorWindow(series, source.Id, _mediaSourceRegistry, _metadataTokens,
            _bangumiMetadata, _tmdbMetadata, _tvMazeMetadata, _bangumiArchive, _metadataSearch,
            source.ContentMode, RefreshSourceAfterMetadataAsync) { Owner = this };
        dialog.ShowDialog();
    }

    private Task RefreshSourceAfterMetadataAsync(long sourceId) =>
        Dispatcher.InvokeAsync(async () =>
        {
            var source = _mediaSourceRegistry.Get(sourceId);
            if (source is not null && _loadedSourceId == sourceId) await LoadSourceAsync(source);
        }).Task.Unwrap();

    private Task ApplyAudioDspFromWebAsync(AudioDspConfig config) =>
        Dispatcher.InvokeAsync(() => ApplyAudioDspConfigAsync(config)).Task.Unwrap();

    private Task ApplyPlaybackAudioFromWebAsync(AppSettings settings) =>
        Dispatcher.InvokeAsync(() => ApplyPlaybackAudioSettingsAsync(settings)).Task.Unwrap();

    private Task ApplyAudioDspConfigAsync(AudioDspConfig config) =>
        ApplyPlaybackAudioSettingsAsync(_settings with { AudioDsp = config });

    /// <summary>Compiles the shared DSP + loudness-balance graph and applies it to the
    /// running session (next playback uses it too via LibMpvPlaybackSession.Configure).</summary>
    private async Task ApplyPlaybackAudioSettingsAsync(AppSettings settings)
    {
        // Bitstream passthrough cannot run through the PCM filter chain. Do not push
        // a DSP graph while passthrough is selected; it takes effect on next playback.
        if (MpvAudioPassthroughOptionMapper.IsEnabled(MpvAudioPassthroughOptionMapper.ParseMode(settings.AudioPassthroughMode)))
            return;

        var audioDsp = (settings.AudioDsp ?? AudioDspConfig.Neutral()).Normalize();
        var preset = audioDsp.Presets!.First(item => item.Id.Equals(audioDsp.SelectedPresetId, StringComparison.OrdinalIgnoreCase));
        var layout = AudioDspChannelLayout.ForId(preset.ChannelLayoutId);
        var graph = AudioDspFilterGraphCompiler.Compile(
            audioDsp,
            layout,
            48_000,
            AudioBalanceLevels.FromStorageValue(settings.AudioBalance));
        if (_activeSession is { IsActive: true } session)
            await session.ApplyAudioDspAsync(graph).ConfigureAwait(true);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _bangumiOAuthRefreshScheduler.Start();
        _localLogs.Write("INFO", _backgroundMode ? "MiruPlay background mode started" : "MiruPlay started", attributes: new Dictionary<string, string>
        {
            ["mode"] = CurrentContentMode,
            ["sourceCount"] = (_settings.MediaSources?.Count ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        if (_settings.WebControlEnabled)
        {
            try
            {
                await _webControlServer.StartAsync();
                _localLogs.Write("INFO", "WebControl started", attributes: new Dictionary<string, string>
                {
                    ["port"] = _settings.WebControlPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
                StatusText.Text = AppStrings.Get("wpf.status.webStarted", _webControlServer.PreferredAccessUrl);
            }
            catch (IOException error)
            {
                _localLogs.Write("ERROR", "WebControl failed to start", error);
                StatusText.Text = AppStrings.Get("wpf.status.webFailed", error.Message);
            }
        }
        UpdateWebControlView();
        if (_backgroundMode && _settings.WebControlEnabled && _webControlServer.IsRunning) Hide();
        else if (_backgroundMode) StatusText.Text = AppStrings.Get("wpf.status.bgWebFailed");
        _openObserveLogScheduler.Start();
        _cloudDriveScheduler.Start();
        _mediaSourceAutoScanScheduler.Start();

        var contentMode = CurrentContentMode;
        var activeSource = _settings.ActiveSourceId is long sourceId
            ? _mediaSourceRegistry.Get(sourceId)
            : null;
        if (activeSource?.ContentMode != contentMode)
        {
            activeSource = (_settings.MediaSources ?? []).FirstOrDefault(source => source.ContentMode == contentMode);
        }
        if (activeSource is not null) await LoadSourceAsync(activeSource);
    }

    private async void OpenLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new LocalSourceDialog(
            sourceLocation: Directory.Exists(_settings.LibraryRoot) ? _settings.LibraryRoot : null)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true) return;
        await AddOrActivateLocalSourceAsync(dialog.SourceName, dialog.SourceLocation, dialog.RecognitionMode);
    }

    private async void AddWebDavSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WebDavSourceDialog { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var password = dialog.TakePassword();
        BusyOverlay.Visibility = Visibility.Visible;
        StatusText.Text = AppStrings.Get("wpf.status.connectingDav", dialog.RecognitionMode == "DIRECTORY" ? AppStrings.Get("wpf.status.dirKind") : AppStrings.Get("wpf.status.mlipKind"));
        try
        {
            var source = await _mediaSourceRegistry.AddAsync(new MediaSourceRequest(
                dialog.SourceName,
                "WEBDAV",
                dialog.SourceLocation,
                Username: dialog.Username,
                Password: password,
                ContentMode: CurrentContentMode,
                RecognitionMode: dialog.RecognitionMode));
            await LoadSourceAsync(_mediaSourceRegistry.Get(source.Id)!);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.addDavTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = error.Message;
        }
        finally
        {
            password = string.Empty;
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void AddRssMediaSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RssMediaSourceDialog { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var source = await _mediaSourceRegistry.AddAsync(new MediaSourceRequest(
                dialog.SourceName,
                "RSS",
                dialog.SourceLocation,
                ContentMode: CurrentContentMode,
                RecognitionMode: "RSS"));
            await LoadSourceAsync(_mediaSourceRegistry.Get(source.Id)!);
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or IOException or InvalidDataException or InvalidOperationException or NotSupportedException or TaskCanceledException)
        {
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.addRssTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = error.Message;
        }
    }

    private async void AddSmbSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SmbSourceDialog { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var password = dialog.TakePassword();
        BusyOverlay.Visibility = Visibility.Visible;
        StatusText.Text = AppStrings.Get("wpf.status.connectingSmb", dialog.RecognitionMode == "DIRECTORY" ? AppStrings.Get("wpf.status.dirKind") : AppStrings.Get("wpf.status.mlipKind"));
        try
        {
            var source = await _mediaSourceRegistry.AddAsync(new MediaSourceRequest(
                dialog.SourceName,
                "SMB",
                dialog.SourceLocation,
                Username: dialog.Username,
                Password: password,
                Domain: dialog.Domain,
                ContentMode: CurrentContentMode,
                RecognitionMode: dialog.RecognitionMode));
            await LoadSourceAsync(_mediaSourceRegistry.Get(source.Id)!);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.addSmbTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = error.Message;
        }
        finally
        {
            password = string.Empty;
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async Task AddOrActivateLocalSourceAsync(string sourceName, string rootPath, string recognitionMode)
    {
        try
        {
            var fullPath = Path.GetFullPath(rootPath);
            var existing = (_settings.MediaSources ?? []).FirstOrDefault(source => SamePath(source.Location, fullPath));
            if (existing is null)
            {
                var name = string.IsNullOrWhiteSpace(sourceName)
                    ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    : sourceName;
                await _mediaSourceRegistry.AddAsync(new MediaSourceRequest(
                    name,
                    "LOCAL",
                    fullPath,
                    ContentMode: CurrentContentMode,
                    RecognitionMode: recognitionMode));
            }
            else if (!existing.RecognitionMode.Equals(recognitionMode, StringComparison.OrdinalIgnoreCase))
            {
                await _mediaSourceRegistry.UpdateAsync(existing.Id, new MediaSourceRequest(
                    sourceName,
                    "LOCAL",
                    fullPath,
                    ContentMode: CurrentContentMode,
                    RecognitionMode: recognitionMode));
            }
            else
            {
                _settings = _settings with { LibraryRoot = existing.Location, ActiveSourceId = existing.Id };
                _settingsStore.Save(_settings);
                ApplySettingsToView();
            }
            await LoadSourceAsync((_settings.MediaSources ?? []).First(source => SamePath(source.Location, fullPath)));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.addSrcTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task LoadLibraryAsync(string rootPath)
    {
        var source = (_settings.MediaSources ?? []).FirstOrDefault(item => item.Type == "LOCAL" && SamePath(item.Location, rootPath))
            ?? throw new InvalidOperationException(AppStrings.Get("wpf.status.localSrcMissing"));
        await LoadSourceAsync(source);
    }

    private async Task LoadSourceAsync(MediaSourceDefinition source)
    {
        if (_loadedSourceId != source.Id)
        {
            if (_activePlaybackEpisode is not null) await LeavePlaybackAsync();
            ShowPage(_currentPage);
        }
        var generation = ++_libraryGeneration;
        _posterCacheCancellation?.Cancel();
        _posterCacheCancellation?.Dispose();
        _posterCacheCancellation = new CancellationTokenSource();
        _loadedSourceId = null;
        _requestedPosterUrls.Clear();
        BusyOverlay.Visibility = Visibility.Visible;
        StatusText.Text = AppStrings.Get("wpf.main.loadingLib");
        try
        {
            var catalog = await Task.Run(() => _mediaSourceRegistry.LoadCatalog(source.Id));
            if (generation != _libraryGeneration) return;
            _activeGenreFilter = null;
            var series = catalog.Series.Select(item => item with
            {
                Episodes = item.Episodes.Select(episode => episode with { SourceId = source.Id }).ToList(),
            }).ToList();
            _catalogSeries = ApplyProgress(series);
            _allSeries = LibraryOrganization.Apply(_catalogSeries, _settings);
            NewSeasonPageView.SetSeries(_allSeries);
            _loadedSourceId = source.Id;
            UpdateContinueWatching();
            _settings = _settings with
            {
                ActiveSourceId = source.Id,
                LibraryRoot = source.Type == "LOCAL" ? source.Location : null,
                CurrentAppMode = source.ContentMode.ToLowerInvariant(),
            };
            _settingsStore.Save(_settings);
            LibraryRootValue.Text = source.Location;
            LibrarySchemaText.Text = source.Type == "RSS" ? AppStrings.Get("sources.rss") : $"MLIP v{catalog.SchemaVersion}";
            LibrarySummaryText.Text = AppStrings.Get("wpf.status.libSummary", _allSeries.Count, _allSeries.Sum(item => item.EpisodeCount));
            SearchBox.Text = string.Empty;
            ShowSeries(_allSeries);
            ApplySettingsToView();
            StatusText.Text = AppStrings.Get("wpf.status.libLoaded", _allSeries.Count);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or NotSupportedException or TaskCanceledException or ArgumentException)
        {
            ClearLibraryView();
            StatusText.Text = error.Message;
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.openLibTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowSeries(List<LibrarySeries> series)
    {
        _filteredSeries = series;
        _visibleSeriesCount = Math.Min(SeriesPageSize, series.Count);
        UpdateGenreFilters();
        RenderSeriesPage();
        UpdateBrowseSections();
        EmptyState.Visibility = series.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_allSeries.Count > 0 && series.Count == 0)
        {
            EmptyStateTitle.Text = AppStrings.Get("wpf.status.noMatch");
            EmptyStateDescription.Text = AppStrings.Get("wpf.status.noMatchHint");
        }
        else
        {
            EmptyStateTitle.Text = AppStrings.Get("wpf.main.noLibrary");
            EmptyStateDescription.Text = AppStrings.Get("wpf.main.noLibraryHint");
        }
    }

    private void LoadMore_Click(object sender, RoutedEventArgs e)
    {
        _visibleSeriesCount = Math.Min(_visibleSeriesCount + SeriesPageSize, _filteredSeries.Count);
        RenderSeriesPage();
    }

    private void RenderSeriesPage()
    {
        // ponytail: WPF WrapPanel is not virtualized; page cards until a proven virtualizing panel is needed.
        SeriesList.ItemsSource = _filteredSeries.Take(_visibleSeriesCount).ToList();
        LoadMoreButton.Visibility = _visibleSeriesCount < _filteredSeries.Count
            ? Visibility.Visible
            : Visibility.Collapsed;
        _ = CacheVisiblePostersAsync(_libraryGeneration);
    }

    private async Task<string?> ResolvePosterForWebAsync(LibrarySeries series, CancellationToken cancellationToken)
    {
        if (series.PosterUri?.IsFile == true) return series.PosterPath;
        if (_loadedSourceId is not long sourceId ||
            _mediaSourceRegistry.Get(sourceId)?.Type != "WEBDAV" ||
            series.PosterUri?.Scheme is not ("http" or "https")) return null;
        return await _mediaSourceRegistry.CacheArtworkAsync(sourceId, series.PosterPath!, cancellationToken);
    }

    private async Task CacheVisiblePostersAsync(int generation)
    {
        if (_loadedSourceId is not long sourceId ||
            _mediaSourceRegistry.Get(sourceId)?.Type != "WEBDAV") return;
        var pending = _filteredSeries
            .Take(_visibleSeriesCount)
            .Where(series => series.PosterUri?.Scheme is "http" or "https")
            .Where(series => _requestedPosterUrls.Add(series.PosterPath!))
            .ToList();
        if (pending.Count == 0) return;

        var cached = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        try
        {
            await Parallel.ForEachAsync(
                pending,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = _posterCacheCancellation?.Token ?? CancellationToken.None,
                },
                async (series, cancellationToken) =>
                {
                    try
                    {
                        cached[series.Uuid] = await _mediaSourceRegistry.CacheArtworkAsync(
                            sourceId,
                            series.PosterPath!,
                            cancellationToken);
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        Debug.WriteLine($"WebDAV poster cache failed: {error.Message}");
                    }
                });
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (cached.IsEmpty || generation != _libraryGeneration || _loadedSourceId != sourceId) return;

        _catalogSeries = _catalogSeries.Select(series =>
            cached.TryGetValue(series.Uuid, out var posterPath) ? series with { PosterPath = posterPath } : series).ToList();
        _allSeries = LibraryOrganization.Apply(_catalogSeries, _settings);
        NewSeasonPageView.SetSeries(_allSeries);
        var replacements = _allSeries.ToDictionary(series => series.Uuid, StringComparer.Ordinal);
        _filteredSeries = _filteredSeries.Select(series => replacements.GetValueOrDefault(series.Uuid, series)).ToList();
        if (DetailPanel.DataContext is LibrarySeries detail && replacements.TryGetValue(detail.Uuid, out var replacement))
        {
            DetailPanel.DataContext = replacement;
        }
        RenderSeriesPage();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplySearchFilter();

    private void ApplySearchFilter()
    {
        var query = SearchBox.Text.Trim();
        IEnumerable<LibrarySeries> matching = _allSeries;
        if (_activeGenreFilter is { Length: > 0 } genre)
        {
            if (!_allSeries.Any(series => series.Genres.Contains(genre, StringComparer.CurrentCultureIgnoreCase)))
                _activeGenreFilter = null;
            else
                matching = matching.Where(series => series.Genres.Contains(genre, StringComparer.CurrentCultureIgnoreCase));
        }
        if (query.Length > 0)
        {
            matching = matching.Where(series =>
                series.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                (series.OriginalTitle?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                series.Genres.Any(value => value.Contains(query, StringComparison.CurrentCultureIgnoreCase)));
        }
        ShowSeries(query.Length == 0 && _activeGenreFilter is null ? _allSeries : matching.ToList());
    }

    private void GenreFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGenreFilterSelection || sender is not ComboBox { SelectedItem: LibraryGenreFilter filter }) return;
        var key = string.IsNullOrEmpty(filter.Key) ? null : filter.Key;
        if (string.Equals(_activeGenreFilter, key, StringComparison.Ordinal)) return;
        _activeGenreFilter = key;
        ApplySearchFilter();
    }

    private void UpdateGenreFilters()
    {
        var filters = new List<LibraryGenreFilter>
        {
            new(string.Empty, AppStrings.Get("tv.library.filter.allGenres"), _allSeries.Count, _activeGenreFilter is null),
        };
        filters.AddRange(_allSeries
            .SelectMany(series => series.Genres.DefaultIfEmpty(AppStrings.Get("wpf.status.uncategorized")))
            .GroupBy(genre => genre, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new LibraryGenreFilter(
                group.Key,
                group.Key,
                group.Count(),
                StringComparer.CurrentCultureIgnoreCase.Equals(_activeGenreFilter, group.Key))));
        var selected = filters.FirstOrDefault(filter => filter.IsActive) ?? filters[0];
        _suppressGenreFilterSelection = true;
        try
        {
            GenreFilterBox.ItemsSource = filters;
            GenreFilterBox.SelectedItem = selected;
        }
        finally
        {
            _suppressGenreFilterSelection = false;
        }
        GenreFilterSection.Visibility = _allSeries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SeriesCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibrarySeries series }) return;
        OpenSeriesDetail(series, MainPage.Library);
    }

    private void OpenSeriesDetail(LibrarySeries series, MainPage origin)
    {
        _detailOrigin = origin;
        DetailPanel.Visibility = Visibility.Collapsed;
        DetailColumn.Width = new GridLength(0);
        PresentSeriesDetails(series);
        SeriesDetailPageView.Visibility = Visibility.Visible;
        LibraryPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        NewSeasonPageView.Visibility = Visibility.Collapsed;
        _playbackNavigation.SetMode(PlaybackPageMode.Detail);
    }

    private void NewSeasonPage_SeriesRequested(object? sender, NewSeasonSeriesRequestedEventArgs e) =>
        OpenSeriesDetail(e.Series, MainPage.Season);

    private void NewSeasonPage_LibraryRequested(object? sender, EventArgs e) => ShowPage(MainPage.Library);

    private void SeriesDetailPage_BackRequested(object? sender, EventArgs e)
    {
        SeriesDetailPageView.ClearSeries();
        SeriesDetailPageView.Visibility = Visibility.Collapsed;
        ShowPage(_detailOrigin);
    }

    private async void SeriesDetailPage_PlayRequested(object? sender, LibraryEpisodeEventArgs e) =>
        await PlayEpisodeAsync(e.Episode);

    private void SeriesDetailPage_MetadataRequested(object? sender, UriEventArgs e) => OpenExternalUri(e.Uri);

    private void CloseDetail_Click(object sender, RoutedEventArgs e)
    {
        DetailPanel.Visibility = Visibility.Collapsed;
        DetailColumn.Width = new GridLength(0);
        DetailPanel.DataContext = null;
    }

    private void OpenMetadataLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Uri uri }) return;
        OpenExternalUri(uri);
    }

    private void OpenExternalUri(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            StatusText.Text = AppStrings.Get("wpf.status.openMetaFailed", error.Message);
        }
    }

    private void ShowPlaybackPage(LibrarySeries? series, MpvPlaybackQueue? queue, LibraryEpisode episode)
    {
        SeriesDetailPageView.Visibility = Visibility.Collapsed;
        LibraryPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        NewSeasonPageView.Visibility = Visibility.Collapsed;
        PlaybackPageView.SetEpisodeSidebarVisible(!_isFullscreen);
        PlaybackPageView.Prepare(series, queue, episode);
        PlaybackPageView.Visibility = Visibility.Visible;
        _playbackNavigation.SetMode(PlaybackPageMode.Playback);
    }

    private void HidePlaybackPage(bool showDetail)
    {
        if (_isFullscreen) SetFullscreen(false);
        var series = _activePlaybackSeries;
        PlaybackPageView.ClearSession();
        PlaybackPageView.Visibility = Visibility.Collapsed;
        if (showDetail && series is not null)
        {
            PresentSeriesDetails(series);
            SeriesDetailPageView.Visibility = Visibility.Visible;
            LibraryPage.Visibility = Visibility.Collapsed;
            SettingsPage.Visibility = Visibility.Collapsed;
            NewSeasonPageView.Visibility = Visibility.Collapsed;
            _playbackNavigation.SetMode(PlaybackPageMode.Detail);
        }
        else
        {
            ShowPage(MainPage.Library);
        }
        _activePlaybackSeries = null;
        _activePlaybackEpisode = null;
    }

    private async void PlayEpisode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LibraryEpisode episode }) await PlayEpisodeAsync(episode);
    }

    private async Task<bool> PlayEpisodeAsync(
        LibraryEpisode episode,
        long? startPositionMs = null,
        bool showErrorDialog = true,
        long? endPositionMs = null)
    {
        var launchGeneration = Interlocked.Increment(ref _playbackGeneration);
        await _playbackStartLock.WaitAsync();
        try
        {
            if (launchGeneration != Interlocked.Read(ref _playbackGeneration)) return false;
            if (_activeSession is { } previous)
            {
                _supersededSessions.Add(previous);
                previous.SubtitleTracksChanged -= ActiveSession_SubtitleTracksChanged;
                previous.AudioTracksChanged -= ActiveSession_AudioTracksChanged;
                previous.PlaybackInfoChanged -= ActiveSession_PlaybackInfoChanged;
                await previous.DisposeAsync();
                if (ReferenceEquals(_activeSession, previous)) _activeSession = null;
            }

            var source = episode.SourceId > 0 ? _mediaSourceRegistry.Get(episode.SourceId) : null;
            if (episode.ExternalAudioPaths.Count == 0)
            {
                var localSidecars = ExternalAudioPathMatcher.FindLocalSiblings(episode.MediaPath);
                if (localSidecars.Count > 0) episode = episode with { ExternalAudioPaths = localSidecars };
            }
            if (episode.ExternalAudioPaths.Count == 0 && source?.Type == "WEBDAV")
            {
                using var sidecarTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var remoteSidecars = await _mediaSourceRegistry.DiscoverWebDavSidecarsAsync(
                    source.Id,
                    episode.MediaPath,
                    sidecarTimeout.Token);
                if (remoteSidecars.Count > 0) episode = episode with { ExternalAudioPaths = remoteSidecars };
            }
            if (episode.ExternalAudioPaths.Count == 0 && source?.Type == "SMB")
            {
                using var smbSidecarTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var smbSidecars = await _mediaSourceRegistry.DiscoverSmbSidecarsAsync(
                    source.Id,
                    episode.MediaPath,
                    smbSidecarTimeout.Token);
                if (smbSidecars.Count > 0) episode = episode with { ExternalAudioPaths = smbSidecars };
            }
            var playbackProxy = source?.Type == "WEBDAV"
                ? _mediaSourceRegistry.CreatePlaybackProxy(source.Id, episode)
                : null;
            var series = _allSeries.FirstOrDefault(item => item.Episodes.Any(candidate => candidate.ProgressKey == episode.ProgressKey));
            _activePlaybackQueue = series is null ? null : new MpvPlaybackQueue(series.Episodes, episode.MediaPath);
            if (!episode.ProgressKey.StartsWith("music:", StringComparison.Ordinal)) _activeMusicQueue = null;
            _activePlaybackSeries = series;
            _activePlaybackEpisode = episode;
            IntPtr? windowHandle = null;
            if (MpvPlayerLauncher.FindLibMpv(_settings.LibMpvPath) is not null)
            {
                ShowPlaybackPage(series, _activePlaybackQueue, episode);
                UpdateLayout();
                // Focus moves off the collapsed page that owned the Play button.
                // Put it on the playback transport so Space/K/J/L work immediately.
                PlaybackPageView.FocusInitial();
                PlaybackPageView.VideoHost.ValidateForMpv();
                windowHandle = PlaybackPageView.VideoHost.Handle;
            }
            var launch = await MpvPlayerLauncher.PlayDetailedAsync(
                episode,
                _settings,
                _progressStore,
                startPositionMs,
                playbackProxy: playbackProxy,
                windowHandle: windowHandle,
                videoOptions: MpvWindowsVideoOptionMapper.FromSettings(
                    _settings,
                    rife: _rifeEnhancement.ResolvePlaybackRequest(
                        _settings,
                        MpvPlaybackModeSettings.ToDisplayPipeline(_settings.HdrMode))),
                allowDirectHttp: source?.Type == "RSS",
                endPositionMs: endPositionMs);
            var session = launch.Session;
            if (launchGeneration != Interlocked.Read(ref _playbackGeneration))
            {
                if (session is not null) await session.DisposeAsync();
                return false;
            }
            if (launch.UsedSystemPlayerFallback)
            {
                HidePlaybackPage(showDetail: series is not null);
                _activePlaybackQueue = null;
                _activePlaybackSeries = null;
                _activePlaybackEpisode = null;
            }
            _activeSession = session;
            _localLogs.Write("INFO", "Playback started", attributes: new Dictionary<string, string>
            {
                ["episodeId"] = episode.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sourceId"] = episode.SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["backend"] = launch.UsedSystemPlayerFallback ? "system" : "libmpv",
                ["host"] = MpvProxyResolver.HostOf(episode.MediaPath) ?? "local",
            });
            StatusText.Text = launch.UsedSystemPlayerFallback
                ? AppStrings.Get("wpf.status.sysPlayer", episode.DisplayTitle)
                : AppStrings.Get("wpf.status.playingProgress", episode.DisplayNumber, episode.DisplayTitle);
            if (session is not null)
            {
                session.SubtitleTracksChanged += ActiveSession_SubtitleTracksChanged;
                session.AudioTracksChanged += ActiveSession_AudioTracksChanged;
                session.PlaybackInfoChanged += ActiveSession_PlaybackInfoChanged;
                PlaybackPageView.UpdateSession(session);
                // libmpv may take native focus while its child HWND is created.
                // Hand it back after the session has attached and controls are open.
                if (IsActive) PlaybackPageView.FocusInitial();
                _ = RefreshAfterPlaybackAsync(session, episode, launchGeneration);
            }
            return true;
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            _localLogs.Write("ERROR", "Playback failed", error, new Dictionary<string, string>
            {
                ["episodeId"] = episode.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sourceId"] = episode.SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["host"] = MpvProxyResolver.HostOf(episode.MediaPath) ?? "local",
            });
            if (_activePlaybackEpisode?.ProgressKey == episode.ProgressKey)
                HidePlaybackPage(showDetail: _activePlaybackSeries is not null);
            StatusText.Text = AppStrings.Get("wpf.status.playFailed", error.Message);
            if (showErrorDialog)
            {
                MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.playFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return false;
        }
        finally
        {
            _playbackStartLock.Release();
        }
    }

    private async Task RefreshAfterPlaybackAsync(IPlaybackSession session, LibraryEpisode playedEpisode, long launchGeneration)
    {
        await session.Completion;
        await session.DisposeAsync();
        session.SubtitleTracksChanged -= ActiveSession_SubtitleTracksChanged;
        session.AudioTracksChanged -= ActiveSession_AudioTracksChanged;
        session.PlaybackInfoChanged -= ActiveSession_PlaybackInfoChanged;
        _localLogs.Write(session.WasCompleted ? "INFO" : "WARN", "Playback session ended", attributes: new Dictionary<string, string>
        {
            ["episodeId"] = playedEpisode.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["durationMs"] = session.DurationMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["completed"] = session.WasCompleted.ToString(),
        });
        var wasSuperseded = _supersededSessions.Remove(session);
        LibrarySeries? completedPlaybackSeries = null;
        if (ReferenceEquals(_activeSession, session))
        {
            if (!wasSuperseded) completedPlaybackSeries = _activePlaybackSeries;
            _activeSession = null;
            _activePlaybackQueue = null;
        }
        LibraryEpisode? nextEpisode = null;
        if (!wasSuperseded && session.WasCompleted && _settings.PlaybackEndAction == "play_next_episode")
        {
            var series = _allSeries.FirstOrDefault(item => item.Episodes.Any(episode => episode.ProgressKey == playedEpisode.ProgressKey));
            if (series is not null)
            {
                var queue = new MpvPlaybackQueue(series.Episodes, playedEpisode.MediaPath);
                if (_settings.EpisodeVersionSelectionPolicy == "manual" && queue.NextEntry is { Versions.Count: > 1 } entry)
                {
                    var dialog = new EpisodeVersionSelectionWindow(entry.Versions) { Owner = this };
                    if (dialog.ShowDialog() == true && dialog.Version is { } selected && queue.Next() is not null)
                        nextEpisode = queue.SelectVersion(selected.MediaPath);
                }
                else
                {
                    nextEpisode = queue.Next();
                }
            }
            if (nextEpisode is null &&
                playedEpisode.ProgressKey.StartsWith("music:", StringComparison.Ordinal) &&
                _activeMusicQueue?.Next() is { } nextMusic)
            {
                nextEpisode = nextMusic;
            }
        }

        string? syncStatus = null;
        if (!wasSuperseded)
        {
            try
            {
                if (await _bangumiPlaybackSync.MarkCompletedAsync(playedEpisode, session.WasCompleted) == BangumiPlaybackSyncResult.Updated)
                    syncStatus = AppStrings.Get("wpf.status.progressSynced");
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException)
            {
                syncStatus = AppStrings.Get("wpf.status.syncFailed", error.Message);
            }
        }

        var selectedSeriesId = SeriesDetailPageView.CurrentSeries?.Id ?? (DetailPanel.DataContext as LibrarySeries)?.Id;
        _catalogSeries = ApplyProgress(_catalogSeries);
        _allSeries = LibraryOrganization.Apply(_catalogSeries, _settings);
        NewSeasonPageView.SetSeries(_allSeries);
        if (completedPlaybackSeries is not null)
            completedPlaybackSeries = _allSeries.FirstOrDefault(series => series.Id == completedPlaybackSeries.Id) ?? completedPlaybackSeries;
        UpdateContinueWatching();
        ApplySearchFilter();
        if (selectedSeriesId is not null)
        {
            var refreshedSeries = _allSeries.FirstOrDefault(series => series.Id == selectedSeriesId);
            DetailPanel.DataContext = refreshedSeries;
            if (refreshedSeries is not null && SeriesDetailPageView.CurrentSeries is not null)
                PresentSeriesDetails(refreshedSeries);
            if (completedPlaybackSeries?.Id == refreshedSeries?.Id)
                completedPlaybackSeries = refreshedSeries;
        }
        if (!wasSuperseded) StatusText.Text = session.LastError is { } playbackError ? AppStrings.Get("wpf.status.playbackError", playbackError) : syncStatus ?? AppStrings.Get("wpf.status.progressSaved");
        if (nextEpisode is not null && launchGeneration == Interlocked.Read(ref _playbackGeneration))
        {
            var isMusic = nextEpisode.ProgressKey.StartsWith("music:", StringComparison.Ordinal);
            await PlayEpisodeAsync(
                nextEpisode,
                nextEpisode.CueStartMs,
                showErrorDialog: !isMusic,
                endPositionMs: nextEpisode.CueEndMs);
        }
        else if (completedPlaybackSeries is not null && _activeSession is null)
        {
            _activePlaybackSeries = completedPlaybackSeries;
            HidePlaybackPage(showDetail: true);
        }
    }

    private List<LibrarySeries> ApplyProgress(IReadOnlyList<LibrarySeries> series)
    {
        var progressByEpisode = _progressStore.GetAll();
        return PlaybackProgressProjection.Apply(series, progressByEpisode, _progressStore.GetLastPlayedVersions()).ToList();
    }

    private void UpdateBrowseSections()
    {
        var recent = _filteredSeries
            .Where(series => series.LastWatchedEpochMs > 0)
            .OrderByDescending(series => series.LastWatchedEpochMs)
            .Take(8)
            .ToList();
        RecentList.ItemsSource = recent;
        RecentSection.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var featured = _filteredSeries
            .OrderByDescending(series => series.EpisodeCount)
            .ThenByDescending(series => series.Year ?? 0)
            .ThenBy(series => series.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(6)
            .ToList();
        FeaturedList.ItemsSource = featured;
        FeaturedSection.Visibility = featured.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateContinueWatching()
    {
        var items = _allSeries
            .SelectMany(series => series.Episodes
                .Where(episode => episode.IsInProgress)
                .Select(episode => new ContinueWatchingItem(series.Title, episode)))
            .OrderByDescending(item => item.Episode.LastWatchedEpochMs)
            .Take(4)
            .ToList();
        ContinueList.ItemsSource = items;
        ContinueSection.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AllSeriesTitle.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public async ValueTask DisposeAsync()
    {
        _localLogs.Write("INFO", "MiruPlay shutdown started");
        _posterCacheCancellation?.Cancel();
        _posterCacheCancellation?.Dispose();
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        var session = _activeSession;
        _activeSession = null;
        if (session is not null)
        {
            _supersededSessions.Add(session);
            session.SubtitleTracksChanged -= ActiveSession_SubtitleTracksChanged;
            session.AudioTracksChanged -= ActiveSession_AudioTracksChanged;
            session.PlaybackInfoChanged -= ActiveSession_PlaybackInfoChanged;
            await session.DisposeAsync();
        }
        await _bangumiOAuthRefreshScheduler.DisposeAsync();
        _bangumiWebLogin.Dispose();
        _bangumiOAuth.Dispose();
        await _mediaSourceAutoScanScheduler.DisposeAsync();
        await _cloudDriveScheduler.DisposeAsync();
        await _openObserveLogScheduler.DisposeAsync();
        await _tasks.DisposeAsync();
        await _webControlServer.DisposeAsync();
        _bangumiArchive.Dispose();
        _bangumiMetadata.Dispose();
        _tmdbMetadata.Dispose();
        _tvMazeMetadata.Dispose();
        _appUpdater.Dispose();
        _mediaSourceRegistry.Dispose();
        NewSeasonPageView.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<bool> HandleAppUpdateInstallAsync()
    {
        if (_shutdownStarted) return Task.FromResult(false);
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException(AppStrings.Get("wpf.status.noExePath"));
        _ = _appUpdater.StartInstallerHandoff(executable, Environment.ProcessId, _backgroundMode);
        _localLogs.Write("WARN", "Staged Windows installer handoff accepted");
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            await Task.Delay(750);
            RequestShutdown("exit");
        }), System.Windows.Threading.DispatcherPriority.Background);
        return Task.FromResult(true);
    }

    private Task<bool> HandleAppControlAsync(string action)
    {
        if (action is not ("restart" or "exit") || _shutdownStarted) return Task.FromResult(false);
        RequestShutdown(action);
        return Task.FromResult(true);
    }

    private void RequestShutdown(string action)
    {
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        var restart = action == "restart";
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException(AppStrings.Get("wpf.status.noExePath"));
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                _localLogs.Write("WARN", restart ? "Remote restart requested" : "Remote exit requested");
                await DisposeAsync();
                _shutdownComplete = true;
                ((App)Application.Current).ReleaseInstanceMutex();
                Close();
                if (restart)
                {
                    var start = new ProcessStartInfo(executable) { UseShellExecute = true };
                    if (_backgroundMode) start.ArgumentList.Add("--background");
                    Process.Start(start);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _localLogs.Write("ERROR", "Remote application control failed", error);
            }
        });
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_shutdownComplete) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        if (!_autoInstallPromptShown && _settings.AutoUpdateMode == AutoUpdateScheduler.ModeInstall &&
            _appUpdater.Status.StagedInstallerPath is not null)
        {
            _autoInstallPromptShown = true;
            if (_backgroundMode)
            {
                _ = HandleAppUpdateInstallAsync();
                return;
            }
            if (await PromptAutoUpdateInstallAsync())
            {
                await HandleAppUpdateInstallAsync();
                return;
            }
            Close();
            return;
        }
        _shutdownStarted = true;
        try
        {
            await DisposeAsync();
        }
        finally
        {
            _shutdownComplete = true;
            Close();
        }
    }

    private Task<bool> PromptAutoUpdateInstallAsync()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new Window
        {
            Title = AppStrings.Get("wpf.update.installPromptTitle"),
            Owner = this,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        var message = new TextBlock
        {
            Text = AppStrings.Get("wpf.update.installPrompt"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        };
        var countdown = new TextBlock
        {
            Text = AppStrings.Get("wpf.update.installCountdown", 10),
            Margin = new Thickness(0, 0, 0, 18),
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var install = new Button { Content = AppStrings.Get("wpf.main.installUpdate"), MinWidth = 110 };
        var cancel = new Button { Content = AppStrings.Get("wpf.update.installCancel"), MinWidth = 90, Margin = new Thickness(10, 0, 0, 0) };
        install.Click += (_, _) => { completion.TrySetResult(true); dialog.Close(); };
        cancel.Click += (_, _) => { completion.TrySetResult(false); dialog.Close(); };
        buttons.Children.Add(install);
        buttons.Children.Add(cancel);
        panel.Children.Add(message);
        panel.Children.Add(countdown);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        var remaining = 10;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining <= 0)
            {
                completion.TrySetResult(true);
                dialog.Close();
                return;
            }
            countdown.Text = AppStrings.Get("wpf.update.installCountdown", remaining);
        };
        timer.Start();
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            timer.Stop();
        }
        return completion.Task;
    }

    private AudioDspPreset? FindAudioPreset(string id) =>
        _settings.AudioDsp?.Presets?.FirstOrDefault(preset => preset.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private MpvNativeDiagnostics? GetPlaybackNativeDiagnostics()
    {
        var session = _activeSession;
        if (session is null || !session.IsActive) return null;
        try
        {
            return session.GetNativeDiagnostics();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private PlaybackRuntimeStatus GetPlaybackRuntimeStatus()
    {
        var session = _activeSession;
        if (session is null)
        {
            return new PlaybackRuntimeStatus();
        }
        return new PlaybackRuntimeStatus(
            State: session.IsActive ? (session.IsPaused ? "PAUSED" : "PLAYING") : "ENDED",
            Uri: session.Episode.MediaPath,
            EpisodeId: session.Episode.ApiId,
            Title: $"{session.Episode.DisplayNumber} · {session.Episode.DisplayTitle}",
            PositionMs: session.PositionMs,
            DurationMs: session.DurationMs,
            IsPlaying: session.IsPlaying,
            Error: session.LastError,
            SubtitleTracks: session.SubtitleTracks,
            SelectedSubtitleTrackId: session.SelectedSubtitleTrackId,
            AudioTracks: session.AudioTracks,
            SelectedAudioTrackId: session.SelectedAudioTrackId,
            Speed: session.Speed,
            VolumePercent: session.VolumePercent,
            IsMuted: session.IsMuted,
            CanPlayPrevious: _activePlaybackQueue?.CanPlayPrevious ?? false,
            CanPlayNext: _activePlaybackQueue?.CanPlayNext ?? false,
            NextEpisodeVersions: _settings.EpisodeVersionSelectionPolicy == "manual" && _activePlaybackQueue?.NextEntry is { Versions.Count: > 1 } entry
                ? entry.Versions.Select(version => new PlaybackVersionChoice(version.ApiId, version.VersionLabel)).ToArray()
                : [],
            Quality: session.QualityEnhancement);
    }

    private async Task<bool> PlayQueueNextAsync(bool allowManualPrompt)
    {
        var queue = _activePlaybackQueue;
        var entry = queue?.NextEntry;
        if (queue is null || entry is null) return false;
        string? selectedPath = null;
        if (allowManualPrompt && _settings.EpisodeVersionSelectionPolicy == "manual" && entry.Versions.Count > 1)
        {
            var dialog = new EpisodeVersionSelectionWindow(entry.Versions) { Owner = this };
            if (dialog.ShowDialog() != true) return false;
            selectedPath = dialog.Version?.MediaPath;
        }
        var next = queue.Next();
        if (selectedPath is not null) next = queue.SelectVersion(selectedPath);
        return next is not null && await PlayEpisodeAsync(next, showErrorDialog: false);
    }

    private LibraryEpisode? TryBuildMusicEpisode(
        long sourceId,
        string file,
        int number,
        string title,
        long startMs,
        long endMs)
    {
        var source = _mediaSourceRegistry.Get(sourceId);
        if (source is null || source.Type != "LOCAL") return null;
        var root = Path.GetFullPath(source.Location);
        string full;
        try
        {
            full = Path.GetFullPath(file);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(full) ||
            !MusicLibraryService.IsAudioFile(full))
            return null;
        var relative = Path.GetRelativePath(root, full);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{sourceId}:{relative}:{startMs}")))[..16];
        var display = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(full) ?? full : title;
        return new LibraryEpisode(
            0,
            $"music-{hash}",
            $"music:{sourceId}:{relative}:{startMs}",
            1,
            Math.Max(1, number),
            Math.Max(1, number),
            display,
            full,
            endMs > startMs
                ? TimeSpan.FromMilliseconds(endMs - startMs)
                : TimeSpan.Zero,
            []) with
        {
            SourceId = sourceId,
            CueStartMs = startMs > 0 ? startMs : null,
            CueEndMs = endMs > startMs ? endMs : null,
        };
    }

    private async Task<bool> PlayMusicQueueAsync(
        IReadOnlyList<WebControlServer.MusicPlayRequest> tracks,
        int startIndex)
    {
        if (tracks.Count == 0) return false;
        var pairs = new List<(WebControlServer.MusicPlayRequest Request, LibraryEpisode Episode)>();
        foreach (var track in tracks)
        {
            if (TryBuildMusicEpisode(track.SourceId, track.File, track.Number, track.Title, track.StartMs, track.EndMs) is { } episode)
                pairs.Add((track, episode));
        }
        if (pairs.Count == 0) return false;
        var index = Math.Clamp(startIndex, 0, pairs.Count - 1);
        var (cue, current) = pairs[index];
        _activeMusicQueue = new MusicPlaybackQueue(
            pairs.Select(pair => pair.Episode).ToList(),
            current.ProgressKey);
        return await PlayEpisodeAsync(
            current,
            cue.StartMs > 0 ? cue.StartMs : null,
            showErrorDialog: true,
            endPositionMs: cue.EndMs > cue.StartMs ? cue.EndMs : null);
    }

    private async Task<bool> PlayMusicFromWebAsync(WebControlServer.MusicPlayRequest request)
    {
        var tracks = request.Tracks is { Count: > 0 } album ? album : new[] { request };
        var startIndex = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].File == request.File && tracks[i].StartMs == request.StartMs)
            {
                startIndex = i;
                break;
            }
        }
        return await Dispatcher.InvokeAsync(() => PlayMusicQueueAsync(tracks, startIndex)).Task.Unwrap();
    }

    private async Task<bool> PlayEpisodeFromWebAsync(string episodeId, long? startPositionMs)
    {
        var episode = _allSeries.SelectMany(series => series.Episodes).FirstOrDefault(item => item.ApiId == episodeId);
        if (episode is null) return false;
        var started = await Dispatcher
            .InvokeAsync(() => PlayEpisodeAsync(episode, startPositionMs, showErrorDialog: false))
            .Task
            .Unwrap();
        if (!started) throw new InvalidOperationException(AppStrings.Get("wpf.status.launchFailed"));
        return true;
    }

    private Task<PlaybackRuntimeStatus> ExecutePlaybackCommandFromWebAsync(PlaybackControlCommand command) =>
        Dispatcher.InvokeAsync(async () =>
        {
            var session = _activeSession ?? throw new InvalidOperationException(AppStrings.Get("wpf.status.noSession"));
            var kind = command.Command.Trim().ToLowerInvariant();
            if (kind is "previous" or "next")
            {
                if (kind == "next")
                {
                    var queue = _activePlaybackQueue;
                    if (_settings.EpisodeVersionSelectionPolicy == "manual" && queue?.NextEntry is { Versions.Count: > 1 } entry)
                    {
                        if (command.VersionEpisodeId is null) return GetPlaybackRuntimeStatus();
                        var selected = entry.Versions.FirstOrDefault(version => version.ApiId == command.VersionEpisodeId)
                            ?? throw new InvalidOperationException(AppStrings.Get("wpf.status.versionGone"));
                        if (queue.Next() is null || queue.SelectVersion(selected.MediaPath) is not { } next ||
                            !await PlayEpisodeAsync(next, showErrorDialog: false))
                            throw new InvalidOperationException(AppStrings.Get("wpf.status.versionLaunchFailed"));
                    }
                    else
                    {
                        if (command.VersionEpisodeId is not null) throw new InvalidOperationException(AppStrings.Get("wpf.status.noVersionNeeded"));
                        if (!await PlayQueueNextAsync(allowManualPrompt: false)) throw new InvalidOperationException(AppStrings.Get("wpf.status.noNext"));
                    }
                }
                else
                {
                    var previous = _activePlaybackQueue?.Previous();
                    if (previous is null) throw new InvalidOperationException(AppStrings.Get("wpf.status.noPrev"));
                    if (!await PlayEpisodeAsync(previous, showErrorDialog: false)) throw new InvalidOperationException(StatusText.Text);
                }
            }
            else if (kind == "stop") await LeavePlaybackAsync();
            else
            {
                await session.ExecuteCommandAsync(command);
                if (ReferenceEquals(_activeSession, session)) PlaybackPageView.UpdateSession(session);
            }
            return GetPlaybackRuntimeStatus();
        }).Task.Unwrap();

    private void ActiveSession_SubtitleTracksChanged(object? sender, EventArgs e)
    {
        if (sender is not IPlaybackSession session) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(_activeSession, session)) PlaybackPageView.UpdateSession(session);
        });
    }

    private void ActiveSession_AudioTracksChanged(object? sender, EventArgs e)
    {
        if (sender is not IPlaybackSession session) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(_activeSession, session)) PlaybackPageView.UpdateSession(session);
        });
    }

    private void ActiveSession_PlaybackInfoChanged(object? sender, EventArgs e)
    {
        if (sender is not IPlaybackSession session) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_activeSession, session)) return;
            PlaybackPageView.UpdateSession(session);
        });
    }

    private async void PlayExtra_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryExtra extra }) return;
        var sourceId = (DetailPanel.DataContext as LibrarySeries)?.Episodes is { Count: > 0 } episodes ? episodes[0].SourceId : 0;
        var episode = new LibraryEpisode(
            extra.Id,
            $"extra-{extra.Id}",
            $"extra:{sourceId}:{extra.Id}",
            1,
            extra.Ordinal,
            extra.SortOrder,
            extra.Title,
            extra.MediaPath,
            extra.Duration,
            [])
        {
            SourceId = sourceId,
        };
        await PlayEpisodeAsync(episode);
    }

    private async void PlaybackPage_ActionRequested(object? sender, PlaybackPageActionEventArgs e)
    {
        try
        {
            switch (e.Action)
            {
                case PlaybackBackAction or PlaybackStopAction:
                    await LeavePlaybackAsync();
                    break;
                case PlaybackToggleFullscreenAction:
                    SetFullscreen(!_isFullscreen);
                    break;
                case PlaybackExitFullscreenAction:
                    if (_isFullscreen) SetFullscreen(false);
                    break;
                case PlaybackPreviousAction:
                    if (_activePlaybackQueue?.Previous() is { } previous) await PlayEpisodeAsync(previous, showErrorDialog: false);
                    break;
                case PlaybackNextAction:
                    await PlayQueueNextAsync(allowManualPrompt: true);
                    break;
                case PlaybackSelectEpisodeAction select:
                    await PlayEpisodeAsync(select.Episode, showErrorDialog: false);
                    break;
                case PlaybackRetryAction:
                    if (_activePlaybackEpisode is { } episode) await PlayEpisodeAsync(episode, showErrorDialog: false);
                    break;
                default:
                    if (_activeSession is not { } session) return;
                    switch (e.Action)
                    {
                        case PlaybackToggleAction: await session.TogglePauseAsync(); break;
                        case PlaybackSeekAction seek when seek.IsAbsolute: await session.SeekAsync(seek.ValueMs); break;
                        case PlaybackSeekAction seek: await session.SeekRelativeAsync(seek.ValueMs); break;
                        case PlaybackSelectAudioTrackAction audio: await session.SetAudioTrackAsync(audio.TrackId); break;
                        case PlaybackSelectSubtitleTrackAction subtitle: await session.SetSubtitleTrackAsync(subtitle.TrackId); break;
                        case PlaybackSetSpeedAction speed: await session.SetSpeedAsync(speed.Speed); break;
                        case PlaybackSetVolumeAction volume: await session.SetVolumeAsync(volume.VolumePercent); break;
                        case PlaybackSetMutedAction mute: await session.SetMutedAsync(mute.IsMuted); break;
                    }
                    if (ReferenceEquals(_activeSession, session)) PlaybackPageView.UpdateSession(session);
                    break;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            PlaybackPageView.ShowCommandError(error.Message);
            StatusText.Text = AppStrings.Get("wpf.status.controlFailed", error.Message);
        }
    }

    private async Task ExecutePlaybackInputAsync(PlaybackInputCommand command)
    {
        if (command.Action == PlaybackInputAction.ToggleFullscreen)
        {
            SetFullscreen(!_isFullscreen);
            return;
        }

        if (command.Action == PlaybackInputAction.ExitFullscreen)
        {
            if (_isFullscreen) SetFullscreen(false);
            return;
        }

        if (_activeSession is not { } session) return;
        try
        {
            switch (command.Action)
            {
                case PlaybackInputAction.TogglePlayback:
                    await session.TogglePauseAsync();
                    break;
                case PlaybackInputAction.SeekRelative:
                    await session.SeekRelativeAsync(command.DeltaMs);
                    break;
                case PlaybackInputAction.ToggleMute:
                    await session.ExecuteCommandAsync(new MpvPlaybackCommand("cycle_mute"));
                    break;
                case PlaybackInputAction.VolumeUp:
                    await session.ExecuteCommandAsync(new MpvPlaybackCommand("volume", DeltaMs: 5));
                    break;
                case PlaybackInputAction.VolumeDown:
                    await session.ExecuteCommandAsync(new MpvPlaybackCommand("volume", DeltaMs: -5));
                    break;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentOutOfRangeException or TimeoutException)
        {
            StatusText.Text = AppStrings.Get("wpf.status.controlFailed", error.Message);
        }
    }

    private async Task LeavePlaybackAsync()
    {
        Interlocked.Increment(ref _playbackGeneration);
        var session = _activeSession;
        var hadPlayback = session is not null || _activePlaybackEpisode is not null;
        if (session is not null)
        {
            _supersededSessions.Add(session);
            session.SubtitleTracksChanged -= ActiveSession_SubtitleTracksChanged;
            session.AudioTracksChanged -= ActiveSession_AudioTracksChanged;
            session.PlaybackInfoChanged -= ActiveSession_PlaybackInfoChanged;
        }
        if (ReferenceEquals(_activeSession, session))
        {
            _activeSession = null;
            _activePlaybackQueue = null;
        }
        // Navigating back must not wait for native player teardown. Hide first,
        // then let progress persistence and libmpv shutdown finish off the UI thread.
        if (hadPlayback) HidePlaybackPage(showDetail: _activePlaybackSeries is not null);
        if (session is not null) await session.DisposeAsync();
    }

    private void SetFullscreen(bool enabled)
    {
        if (_isFullscreen == enabled) return;
        if (enabled)
        {
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedResizeMode = ResizeMode;
            _savedNavigationWidth = NavigationColumn.Width;
            _savedPlaybackSidebarVisible = true;
            _isFullscreen = true;
            _playbackNavigation.SetFullscreen(true);
            NavigationColumn.Width = new GridLength(0);
            PlaybackPageView.SetFullscreen(true);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            PlaybackPageView.SetFullscreen(false);
            WindowState = WindowState.Normal;
            WindowStyle = _savedWindowStyle;
            ResizeMode = _savedResizeMode;
            NavigationColumn.Width = _savedNavigationWidth;
            PlaybackPageView.SetEpisodeSidebarVisible(_savedPlaybackSidebarVisible);
            WindowState = _savedWindowState;
            _isFullscreen = false;
            _playbackNavigation.SetFullscreen(false);
        }
    }

    private async Task<MediaSourceInfoDto> AddSourceFromWebAsync(MediaSourceRequest request)
    {
        var source = await _mediaSourceRegistry.AddAsync(request);
        await Dispatcher.InvokeAsync(() => LoadSourceAsync(_mediaSourceRegistry.Get(source.Id)!)).Task.Unwrap();
        return source;
    }

    private async Task<MediaSourceInfoDto> UpdateSourceFromWebAsync(long sourceId, MediaSourceRequest request)
    {
        var source = await _mediaSourceRegistry.UpdateAsync(sourceId, request);
        if (_settings.ActiveSourceId == sourceId)
        {
            await Dispatcher.InvokeAsync(() => LoadSourceAsync(_mediaSourceRegistry.Get(sourceId)!)).Task.Unwrap();
        }
        return source;
    }

    private async Task RemoveSourceFromWebAsync(long sourceId)
    {
        var removedLoadedSource = _loadedSourceId == sourceId;
        if (removedLoadedSource) _posterCacheCancellation?.Cancel();
        _mediaSourceRegistry.Remove(sourceId);
        if (!removedLoadedSource) return;
        await Dispatcher.InvokeAsync(async () =>
        {
            if (_activePlaybackEpisode?.SourceId == sourceId) await LeavePlaybackAsync();
            ShowPage(_currentPage);
            var active = _settings.ActiveSourceId is long activeId ? _mediaSourceRegistry.Get(activeId) : null;
            if (active is null) ClearLibraryView();
            else await LoadSourceAsync(active);
        }).Task.Unwrap();
    }

    private async Task<CloudDriveIngestionSummary> RescanLinkedWebDavAsync(long sourceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = _mediaSourceRegistry.Get(sourceId);
        if (source?.Type != "WEBDAV") throw new InvalidOperationException(AppStrings.Get("wpf.status.rescanSrc"));
        var result = await ScanSourceFromWebAsync(sourceId, cancellationToken);
        return ToCloudDriveIngestionSummary(result);
    }

    internal static CloudDriveIngestionSummary ToCloudDriveIngestionSummary(SourceScanResponse result)
    {
        if (result.Error is not null) throw new InvalidDataException(AppStrings.Get("wpf.status.rescanFailed", result.Error));
        return new CloudDriveIngestionSummary(Indexed: result.EpisodesFound);
    }

    private async Task<SourceScanResponse> ScanSourceFromWebAsync(long sourceId, CancellationToken cancellationToken = default)
    {
        var result = await _mediaSourceRegistry.ScanAsync(sourceId, cancellationToken).ConfigureAwait(false);
        _localLogs.Write(result.Error is null ? "INFO" : "ERROR",
            result.Error is null ? "WebControl media source scan completed" : "WebControl media source scan failed",
            attributes: new Dictionary<string, string>
            {
                ["sourceId"] = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["episodes"] = result.EpisodesFound.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["newEpisodes"] = result.NewEpisodes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["error"] = result.Error is null ? string.Empty : RotatingLocalLogStore.Redact(result.Error),
            });
        var source = _mediaSourceRegistry.Get(sourceId);
        if (result.Error is null && source is not null && _settings.ActiveSourceId == sourceId)
        {
            await Dispatcher.InvokeAsync(() => LoadSourceAsync(source)).Task.Unwrap();
        }
        return result;
    }

    private async void ActivateSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaSourceDefinition source }) return;
        await LoadSourceAsync(source);
    }

    private async void ScanSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaSourceDefinition source }) return;
        try
        {
            var result = await ScanSourceForUiAsync(source.Id);
            StatusText.Text = result.Error is null
                ? AppStrings.Get("wpf.status.scanned", source.Name, result.EpisodesFound, result.NewEpisodes, result.DeletedEpisodes)
                : result.Error;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = AppStrings.Get("wpf.status.scanCancelled");
        }
    }

    private async Task<SourceScanResponse> ScanSourceForUiAsync(long sourceId)
    {
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        var scanCancellation = new CancellationTokenSource();
        _scanCancellation = scanCancellation;
        var cancellationToken = scanCancellation.Token;
        var progress = new Progress<DirectoryScanProgress>(value =>
        {
            BusyProgressBar.IsIndeterminate = false;
            BusyProgressText.Text = value.FilesDiscovered > 0
                ? AppStrings.Get("wpf.status.scanFiles", value.FilesProcessed, value.FilesDiscovered, value.EpisodesFound)
                : AppStrings.Get("wpf.status.discovering");
        });
        BusyOverlay.Visibility = Visibility.Visible;
        BusyOperationText.Text = AppStrings.Get("wpf.status.scanningSrc");
        BusyProgressText.Text = AppStrings.Get("wpf.status.discovering");
        BusyProgressBar.IsIndeterminate = true;
        CancelScanButton.Visibility = Visibility.Visible;
        try
        {
            SourceScanResponse? result = null;
            var started = await _tasks.RunTrackedAsync($"media-source-scan-{sourceId}", AppStrings.Get("wpf.status.taskName", sourceId), async token =>
            {
                result = await _mediaSourceRegistry.ScanAsync(sourceId, progress, token).ConfigureAwait(true);
                if (result.Error is not null) throw new InvalidOperationException(result.Error);
            }, cancellationToken);
            if (result is null) return new SourceScanResponse(sourceId, string.Empty, 0, 0, 0, AppStrings.Get("wpf.status.taskRunning", $"media-source-scan-{sourceId}"));
            _localLogs.Write(started ? "INFO" : "ERROR", started ? "Media source scan completed" : "Media source scan failed",
                attributes: new Dictionary<string, string>
                {
                    ["sourceId"] = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["episodes"] = result.EpisodesFound.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["newEpisodes"] = result.NewEpisodes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            var source = _mediaSourceRegistry.Get(sourceId);
            if (result.Error is null && source is not null && _settings.ActiveSourceId == sourceId)
                await LoadSourceAsync(source);
            return result;
        }
        finally
        {
            CancelScanButton.Visibility = Visibility.Collapsed;
            BusyProgressBar.IsIndeterminate = true;
            BusyProgressText.Text = string.Empty;
            if (ReferenceEquals(_scanCancellation, scanCancellation))
            {
                _scanCancellation = null;
            }
            scanCancellation.Dispose();
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e) => _scanCancellation?.Cancel();

    private async void EditSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaSourceDefinition source }) return;
        MediaSourceRequest? request = null;
        if (source.Type == "LOCAL")
        {
            var dialog = new LocalSourceDialog(source.Name, source.Location, source.RecognitionMode) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            request = new MediaSourceRequest(
                dialog.SourceName,
                "LOCAL",
                dialog.SourceLocation,
                ContentMode: source.ContentMode,
                RecognitionMode: dialog.RecognitionMode);
        }
        else if (source.Type == "RSS")
        {
            var dialog = new RssMediaSourceDialog(source.Name, source.Location) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            request = new MediaSourceRequest(dialog.SourceName, "RSS", dialog.SourceLocation, ContentMode: source.ContentMode, RecognitionMode: "RSS");
        }
        else if (source.Type == "WEBDAV")
        {
            var dialog = new WebDavSourceDialog(source.Name, source.Location, recognitionMode: source.RecognitionMode) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            var password = dialog.TakePassword();
            request = new MediaSourceRequest(
                dialog.SourceName,
                "WEBDAV",
                dialog.SourceLocation,
                Username: dialog.Username,
                Password: password,
                ContentMode: source.ContentMode,
                RecognitionMode: dialog.RecognitionMode);
        }
        else if (source.Type == "SMB")
        {
            var dialog = new SmbSourceDialog(source.Name, source.Location, recognitionMode: source.RecognitionMode) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            var password = dialog.TakePassword();
            request = new MediaSourceRequest(
                dialog.SourceName,
                "SMB",
                dialog.SourceLocation,
                Username: dialog.Username,
                Password: password,
                Domain: dialog.Domain,
                ContentMode: source.ContentMode,
                RecognitionMode: dialog.RecognitionMode);
        }
        if (request is null) return;

        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await _mediaSourceRegistry.UpdateAsync(source.Id, request);
            var updated = _mediaSourceRegistry.Get(source.Id)!;
            ApplySettingsToView();
            if (_settings.ActiveSourceId == source.Id) await LoadSourceAsync(updated);
            StatusText.Text = AppStrings.Get("wpf.status.srcUpdated", updated.Name);
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or IOException or InvalidDataException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, AppStrings.Get("wpf.status.updateSrcTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = error.Message;
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MediaSourceDefinition source }) return;
        var confirmation = MessageBox.Show(
            this,
            AppStrings.Get("wpf.status.confirmDeleteSrc", source.Name),
            AppStrings.Get("wpf.main.deleteSrc"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        await RemoveSourceFromWebAsync(source.Id);
        StatusText.Text = AppStrings.Get("wpf.status.srcDeleted", source.Name);
    }

    private void ClearLibraryView()
    {
        ShowPage(_currentPage);
        _libraryGeneration++;
        _posterCacheCancellation?.Cancel();
        _posterCacheCancellation?.Dispose();
        _posterCacheCancellation = null;
        _loadedSourceId = null;
        _requestedPosterUrls.Clear();
        _catalogSeries = [];
        _allSeries = [];
        NewSeasonPageView.SetSeries(_allSeries);
        UpdateContinueWatching();
        ShowSeries(_allSeries);
        LibraryRootValue.Text = AppStrings.Get("wpf.main.notSet");
        LibrarySchemaText.Text = "MLIP v1-v4";
        LibrarySummaryText.Text = AppStrings.Get("wpf.status.selectSrc");
        StatusText.Text = AppStrings.Get("wpf.status.noSrcSelected");
    }

    private static bool SamePath(string? first, string? second) =>
        first is not null && second is not null &&
        Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Equals(
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

    private string CurrentContentMode => _settings.CurrentAppMode == "drama" ? "DRAMA" : "ANIME";

    private async Task ApplyAppModeAsync(string mode)
    {
        var normalized = mode.Equals("drama", StringComparison.OrdinalIgnoreCase) ? "drama" : "anime";
        _settings = _settings with { CurrentAppMode = normalized };
        _settingsStore.Save(_settings);
        ApplySettingsToView();
        var contentMode = normalized == "drama" ? "DRAMA" : "ANIME";
        var source = (_settings.MediaSources ?? []).FirstOrDefault(item =>
            item.ContentMode.Equals(contentMode, StringComparison.Ordinal) && item.Id == _settings.ActiveSourceId)
            ?? (_settings.MediaSources ?? []).FirstOrDefault(item => item.ContentMode.Equals(contentMode, StringComparison.Ordinal));
        if (source is null)
        {
            ClearLibraryView();
            StatusText.Text = normalized == "drama" ? AppStrings.Get("wpf.status.dramaNoSrc") : AppStrings.Get("wpf.status.animeNoSrc");
            return;
        }
        if (_loadedSourceId != source.Id) await LoadSourceAsync(source);
    }

    private async void AppMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string mode } }) return;
        await ApplyAppModeAsync(mode);
    }

    private AppSettings UpdateSettingsFromMediaSource(Func<AppSettings, AppSettings> update) =>
        Dispatcher.Invoke(() =>
        {
            _settings = update(_settings);
            _settingsStore.Save(_settings);
            ApplySettingsToView();
            return _settings;
        });

    private Task<AppSettings> UpdateSettingsFromWebControlAsync(Func<AppSettings, AppSettings> update) =>
        Dispatcher.InvokeAsync(async () =>
        {
            var previous = _settings;
            _settings = update(_settings);
            _settingsStore.Save(_settings);
            ApplySettingsToView();
            if (previous.AppUpdateManifestUrl != _settings.AppUpdateManifestUrl)
                _appUpdater.ConfigureManifest(_settings.AppUpdateManifestUrl);
            if (previous.CurrentAppMode != _settings.CurrentAppMode) await ApplyAppModeAsync(_settings.CurrentAppMode);
            else if (previous.MergeSameAnimeEnabled != _settings.MergeSameAnimeEnabled ||
                previous.PosterWallArrangement != _settings.PosterWallArrangement)
                RefreshLibraryOrganization();
            return _settings;
        }).Task.Unwrap();

    private async void LibraryNav_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaybackEpisode is not null) await LeavePlaybackAsync();
        ShowPage(MainPage.Library);
    }

    private async void SeasonNav_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaybackEpisode is not null) await LeavePlaybackAsync();
        ShowPage(MainPage.Season);
    }

    private async void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlaybackEpisode is not null) await LeavePlaybackAsync();
        ShowPage(MainPage.Settings);
    }

    private void OpenMusicLibrary_Click(object sender, RoutedEventArgs e)
    {
        var localSources = (_settings.MediaSources ?? []).Where(source => source.Type == "LOCAL").ToList();
        var dialog = new MusicLibraryWindow(
            localSources,
            _musicLibrary,
            sourceId => _mediaSourceRegistry.Get(sourceId)?.Location,
            (sourceId, tracks, index) => PlayMusicQueueAsync(tracks, index))
        {
            Owner = this,
        };
        dialog.ShowDialog();
    }

    private async void OpenAudioDsp_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AudioDspDialog(_settings.AudioDsp ?? AudioDspConfig.Neutral(), _topping, ApplyMeasuredPresetAsync)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true || dialog.Result is not { } config) return;

        try
        {
            await ApplyAudioDspConfigAsync(config);
            _settings = _settings with { AudioDsp = config };
            _settingsStore.Save(_settings);
            ApplySettingsToView();
            StatusText.Text = AppStrings.Get("wpf.status.dspApplied");
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or TimeoutException)
        {
            StatusText.Text = AppStrings.Get("wpf.status.dspApplyFailed", error.Message);
        }
    }

    private async Task ApplyMeasuredPresetAsync(AudioDspConfig config)
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            await ApplyAudioDspConfigAsync(config);
            _settings = _settings with { AudioDsp = config };
            _settingsStore.Save(_settings);
            ApplySettingsToView();
            StatusText.Text = AppStrings.Get("wpf.status.measuredApplied");
        }).Task.Unwrap();
    }

    private void ShowPage(MainPage page)
    {
        if (_isFullscreen) SetFullscreen(false);
        SeriesDetailPageView.ClearSeries();
        SeriesDetailPageView.Visibility = Visibility.Collapsed;
        PlaybackPageView.Visibility = Visibility.Collapsed;
        CloseDetail_Click(this, new RoutedEventArgs());
        _currentPage = page;
        _playbackNavigation.SetMode(page switch
        {
            MainPage.Settings => PlaybackPageMode.Settings,
            MainPage.Season => PlaybackPageMode.Season,
            _ => PlaybackPageMode.Library,
        });
        LibraryPage.Visibility = page == MainPage.Library ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == MainPage.Settings ? Visibility.Visible : Visibility.Collapsed;
        NewSeasonPageView.Visibility = page == MainPage.Season ? Visibility.Visible : Visibility.Collapsed;
        LibraryNavButton.Tag = page == MainPage.Library ? "Selected" : null;
        SeasonNavButton.Tag = page == MainPage.Season ? "Selected" : null;
        SettingsNavButton.Tag = page == MainPage.Settings ? "Selected" : null;
        if (page == MainPage.Season) NewSeasonPageView.OnActivated();
    }

    private async void WebControlEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var previous = _settings.WebControlEnabled;
        var enabled = WebControlEnabledCheckBox.IsChecked == true;
        try
        {
            if (enabled) await _webControlServer.StartAsync();
            else await _webControlServer.DisposeAsync();
            _settings = _settings with { WebControlEnabled = enabled };
            _settingsStore.Save(_settings);
            StatusText.Text = enabled ? AppStrings.Get("wpf.status.webOn") : AppStrings.Get("wpf.status.webOff");
        }
        catch (IOException error)
        {
            _settings = _settings with { WebControlEnabled = previous };
            WebControlEnabledCheckBox.IsChecked = previous;
            StatusText.Text = AppStrings.Get("wpf.status.webFailed", error.Message);
        }
        UpdateWebControlView();
    }

    private void SaveBangumiToken_Click(object sender, RoutedEventArgs e)
    {
        var token = BangumiTokenBox.Password;
        BangumiTokenBox.Clear();
        try
        {
            _metadataTokens.SaveBangumi(token);
            BangumiTokenStatusText.Text = AppStrings.Get("wpf.status.bangumiSaved");
        }
        catch (ArgumentException error)
        {
            BangumiTokenStatusText.Text = error.Message;
        }
        finally
        {
            token = string.Empty;
        }
    }

    private void ClearBangumiToken_Click(object sender, RoutedEventArgs e)
    {
        BangumiTokenBox.Clear();
        _metadataTokens.ClearBangumi();
        BangumiTokenStatusText.Text = AppStrings.Get("wpf.main.noBangumi");
    }

    private async void StartBangumiOAuth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = _bangumiOAuth.StartAuthorize();
            if (url is null)
            {
                UpdateBangumiOAuthView();
                StatusText.Text = AppStrings.Get("oauth.notConfigured");
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                StatusText.Text = error.Message;
            }
            BangumiOAuthStatusText.Text = AppStrings.Get("oauth.waiting");
            var result = await _bangumiOAuth.WaitForResultAsync();
            UpdateBangumiOAuthView();
            StatusText.Text = result.Succeeded
                ? AppStrings.Get("oauth.success")
                : result.Error ?? AppStrings.Get("oauth.failed");
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException or InvalidDataException)
        {
            UpdateBangumiOAuthView();
            StatusText.Text = error.Message;
        }
    }

    private void BangumiOAuthLogout_Click(object sender, RoutedEventArgs e)
    {
        _bangumiOAuth.Logout();
        UpdateBangumiOAuthView();
        StatusText.Text = AppStrings.Get("oauth.loggedOut");
    }

    private void SaveBangumiOAuthCredentials_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _bangumiOAuthCredentials.Save(BangumiOAuthClientIdBox.Text, BangumiOAuthClientSecretBox.Password);
            BangumiOAuthClientSecretBox.Clear();
            UpdateBangumiOAuthView();
            StatusText.Text = AppStrings.Get("oauth.credentialsSaved");
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            StatusText.Text = error.Message;
        }
    }

    private void ClearBangumiOAuthCredentials_Click(object sender, RoutedEventArgs e)
    {
        _bangumiOAuthCredentials.Clear();
        UpdateBangumiOAuthView();
        StatusText.Text = AppStrings.Get("oauth.credentialsCleared");
    }

    private void UpdateBangumiOAuthView()
    {
        try
        {
            BangumiOAuthClientIdBox.Text = _bangumiOAuthCredentials.Load()?.ClientId ?? string.Empty;
        }
        catch (InvalidDataException)
        {
            BangumiOAuthClientIdBox.Clear();
        }
        BangumiOAuthClientSecretBox.Clear();
        var credentials = BangumiOAuthCredentialsProvider.Resolve(_bangumiOAuthCredentials);
        BangumiOAuthCredentialStatusText.Text = credentials is null
            ? AppStrings.Get("oauth.notConfigured")
            : AppStrings.Get("oauth.configured", credentials.Source == "environment"
                ? AppStrings.Get("oauth.sourceEnvironment")
                : AppStrings.Get("oauth.sourceSettings"));
        var tokens = _metadataTokens.Load();
        BangumiOAuthStatusText.Text = string.IsNullOrEmpty(tokens.Bangumi)
            ? AppStrings.Get("oauth.statusLoggedOut")
            : tokens.BangumiExpiresAtMillis > 0
                ? AppStrings.Get("oauth.statusExpires",
                    DateTimeOffset.FromUnixTimeMilliseconds(tokens.BangumiExpiresAtMillis).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture))
                : AppStrings.Get("oauth.statusLoggedIn");
    }

    private void SaveTmdbToken_Click(object sender, RoutedEventArgs e)
    {
        var token = TmdbTokenBox.Password;
        TmdbTokenBox.Clear();
        try
        {
            _metadataTokens.SaveTmdb(token);
            TmdbTokenStatusText.Text = AppStrings.Get("wpf.status.tmdbSaved");
        }
        catch (ArgumentException error)
        {
            TmdbTokenStatusText.Text = error.Message;
        }
        finally
        {
            token = string.Empty;
        }
    }

    private void ClearTmdbToken_Click(object sender, RoutedEventArgs e)
    {
        TmdbTokenBox.Clear();
        _metadataTokens.ClearTmdb();
        TmdbTokenStatusText.Text = AppStrings.Get("wpf.main.noTmdb");
    }

    private void SaveCloudDriveConfig_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = _cloudDriveConfig.Load();
            var mode = CloudDriveLibraryModeBox.SelectedItem is ComboBoxItem { Tag: "SINGLE_DIRECTORY" }
                ? CloudDriveLibraryMode.SingleDirectory
                : CloudDriveLibraryMode.OrganizedLibrary;
            var interval = int.TryParse(CloudDriveIntervalBox.Text.Trim(), out var parsed) ? parsed : 30;
            var saved = _cloudDriveConfig.Save(current with
            {
                EndpointUrl = CloudDriveEndpointBox.Text,
                Username = CloudDriveUsernameBox.Text,
                InboxPath = CloudDriveInboxBox.Text,
                LibraryPath = CloudDriveLibraryBox.Text,
                LibraryMode = mode,
                IntervalMinutes = interval,
                Enabled = CloudDriveEnabledCheckBox.IsChecked == true,
            });
            ApplyCloudDriveConfig(saved);
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdSaved");
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            CloudDriveStatusText.Text = error.Message;
        }
    }

    private async void RunCloudDriveNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdSyncing");
            var status = await _cloudDriveRunner.RunAsync();
            var summary = status.Summary!;
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdSyncDone", summary.Submitted, summary.Skipped, summary.Failed);
            RefreshRssSubscriptions();
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidOperationException or InvalidDataException)
        {
            CloudDriveStatusText.Text = error.Message;
        }
    }

    private async void LoginCloudDrive_Click(object sender, RoutedEventArgs e)
    {
        var password = CloudDrivePasswordBox.Password;
        try
        {
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdLoggingIn");
            var login = await _cloudDriveClient.LoginAsync(CloudDriveEndpointBox.Text, CloudDriveUsernameBox.Text, password);
            _ = await _cloudDriveClient.GetApiTokenInfoAsync(CloudDriveEndpointBox.Text, login.Token);
            _cloudDriveCredentials.SavePassword(CloudDriveEndpointBox.Text, password);
            _cloudDriveCredentials.SaveToken(CloudDriveEndpointBox.Text, login.Token);
            CloudDrivePasswordBox.Clear();
            UpdateCloudDriveCredentialStatus();
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidOperationException)
        {
            CloudDriveStatusText.Text = error.Message;
        }
        finally
        {
            password = string.Empty;
        }
    }

    private async void VerifyCloudDriveToken_Click(object sender, RoutedEventArgs e)
    {
        var token = CloudDriveTokenBox.Password;
        try
        {
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdVerifying");
            var info = await _cloudDriveClient.GetApiTokenInfoAsync(CloudDriveEndpointBox.Text, token);
            _cloudDriveCredentials.SaveToken(CloudDriveEndpointBox.Text, token);
            CloudDriveTokenBox.Clear();
            var label = string.IsNullOrWhiteSpace(info.FriendlyName) ? info.RootDir : info.FriendlyName;
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdTokenVerified", label);
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidOperationException)
        {
            CloudDriveStatusText.Text = error.Message;
        }
        finally
        {
            token = string.Empty;
        }
    }

    private void ClearCloudDriveCredentials_Click(object sender, RoutedEventArgs e)
    {
        CloudDrivePasswordBox.Clear();
        CloudDriveTokenBox.Clear();
        _cloudDriveCredentials.Clear();
        UpdateCloudDriveCredentialStatus();
    }

    private void UpdateCloudDriveCredentialStatus()
    {
        try
        {
            var credentials = _cloudDriveCredentials.LoadForEndpoint(CloudDriveEndpointBox.Text);
            CloudDriveStatusText.Text = (credentials.Token, credentials.Password) switch
            {
                (not null, not null) => AppStrings.Get("wpf.status.cdBothSaved"),
                (not null, null) => AppStrings.Get("wpf.status.cdTokenOnly"),
                (null, not null) => AppStrings.Get("wpf.status.cdPassOnly"),
                _ => AppStrings.Get("wpf.status.cdNoCreds"),
            };
        }
        catch (InvalidOperationException)
        {
            CloudDriveStatusText.Text = AppStrings.Get("wpf.status.cdNoVerified");
        }
    }

    private void ApplyCloudDriveConfig(CloudDriveAutomationConfig config)
    {
        CloudDriveEndpointBox.Text = config.EndpointUrl;
        CloudDriveUsernameBox.Text = config.Username;
        CloudDriveInboxBox.Text = config.InboxPath;
        CloudDriveLibraryBox.Text = config.LibraryPath;
        CloudDriveIntervalBox.Text = config.IntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CloudDriveEnabledCheckBox.IsChecked = config.Enabled;
        var modeTag = config.LibraryMode == CloudDriveLibraryMode.SingleDirectory ? "SINGLE_DIRECTORY" : "ORGANIZED_LIBRARY";
        CloudDriveLibraryModeBox.SelectedItem = CloudDriveLibraryModeBox.Items.OfType<ComboBoxItem>().First(item => Equals(item.Tag, modeTag));
    }

    private void SaveRssSubscription_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var request = new RssSubscriptionRequest(
                _editingRssId ?? 0,
                RssNameBox.Text,
                RssUrlBox.Text,
                RssFilterBox.Text,
                RssEnabledCheckBox.IsChecked == true);
            var saved = _editingRssId is long id
                ? _rssSubscriptions.Update(id, request)
                : _rssSubscriptions.Add(request);
            ClearRssForm();
            RefreshRssSubscriptions();
            RssStatusText.Text = AppStrings.Get("wpf.status.rssSaved", saved.Name);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or KeyNotFoundException)
        {
            RssStatusText.Text = error.Message;
        }
    }

    private async void PreviewRssSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RssSubscriptionInfo subscription }) return;
        try
        {
            RssStatusText.Text = AppStrings.Get("wpf.status.rssFetching", subscription.Name);
            var config = _cloudDriveConfig.Load();
            var items = await _rssFeedClient.FetchAsync(
                subscription.Url,
                config.RssProxyEnabled,
                config.RssProxyHost,
                config.RssProxyPort);
            var decisions = RssSubmissionPlanner.Plan(items, subscription.FilterRegex);
            var ready = decisions.Count(decision => decision.Status == RssSubmissionStatus.WouldSubmit);
            var processed = decisions.Count(decision => decision.ItemKey is not null && _rssProcessed.IsProcessed(subscription.Id, decision.ItemKey));
            RssStatusText.Text = AppStrings.Get("wpf.status.rssPreview", decisions.Count, ready, processed);
        }
        catch (Exception error) when (error is ArgumentException or HttpRequestException or InvalidDataException or System.Xml.XmlException or TimeoutException)
        {
            RssStatusText.Text = error.Message;
        }
    }

    private void EditRssSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RssSubscriptionInfo subscription }) return;
        _editingRssId = subscription.Id;
        RssNameBox.Text = subscription.Name;
        RssUrlBox.Text = subscription.Url;
        RssFilterBox.Text = subscription.FilterRegex ?? string.Empty;
        RssEnabledCheckBox.IsChecked = subscription.Enabled;
        RssStatusText.Text = AppStrings.Get("wpf.status.rssEditing", subscription.Name);
    }

    private void DeleteRssSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RssSubscriptionInfo subscription }) return;
        if (MessageBox.Show(this, AppStrings.Get("wpf.status.confirmDeleteRss", subscription.Name), AppStrings.Get("wpf.main.deleteRss"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _rssSubscriptions.Remove(subscription.Id);
            if (_editingRssId == subscription.Id) ClearRssForm();
            RefreshRssSubscriptions();
            RssStatusText.Text = AppStrings.Get("cloud.rssDeleted");
        }
        catch (KeyNotFoundException error)
        {
            RssStatusText.Text = error.Message;
        }
    }

    private void RefreshRssSubscriptions()
    {
        var values = _rssSubscriptions.List();
        RssSubscriptionList.ItemsSource = values;
        if (_editingRssId is null) RssStatusText.Text = values.Count == 0 ? AppStrings.Get("wpf.main.noRss") : AppStrings.Get("wpf.status.rssLoaded", values.Count);
    }

    private void ClearRssForm()
    {
        _editingRssId = null;
        RssNameBox.Clear();
        RssUrlBox.Clear();
        RssFilterBox.Clear();
        RssEnabledCheckBox.IsChecked = true;
    }

    private void RotateWebControlToken_Click(object sender, RoutedEventArgs e)
    {
        _webControlTokens.Rotate();
        UpdateWebControlView();
    }

    private void CopyWebControlUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = _webControlServer.PreferredAccessUrl;
        Clipboard.SetText($"{url}?token={Uri.EscapeDataString(_webControlTokens.AccessToken)}");
        StatusText.Text = AppStrings.Get("wpf.status.urlCopied");
    }

    private void UpdateWebControlView()
    {
        WebControlEnabledCheckBox.IsChecked = _settings.WebControlEnabled;
        WebControlUrlValue.Text = _webControlServer.PreferredAccessUrl;
        WebControlTokenValue.Text = _webControlTokens.AccessToken;
    }

    private async Task<SourceScanResponse> ScanSourceAutomaticallyAsync(long sourceId, CancellationToken cancellationToken)
    {
        var result = await ScanSourceTrackedAsync(sourceId, cancellationToken);
        if (result.Error is null && _loadedSourceId == sourceId)
        {
            await Dispatcher.InvokeAsync(async () =>
            {
                var source = _mediaSourceRegistry.Get(sourceId);
                if (source is not null) await LoadSourceAsync(source);
            }).Task.Unwrap();
        }
        return result;
    }

    private async Task<SourceScanResponse> ScanSourceTrackedAsync(long sourceId, CancellationToken cancellationToken)
    {
        SourceScanResponse? result = null;
        var id = $"media-source-scan-{sourceId}";
        try
        {
            var started = await _tasks.RunTrackedAsync(id, AppStrings.Get("wpf.status.taskName", sourceId), async token =>
            {
                result = await _mediaSourceRegistry.ScanAsync(sourceId, token).ConfigureAwait(false);
                if (result.Error is not null) throw new InvalidOperationException(result.Error);
            }, cancellationToken).ConfigureAwait(false);
            if (result is null)
                return new SourceScanResponse(sourceId, string.Empty, 0, 0, 0, AppStrings.Get("wpf.status.taskRunning", id));
            _localLogs.Write(started ? "INFO" : "ERROR", started ? "Media source scan completed" : "Media source scan failed",
                attributes: new Dictionary<string, string>
                {
                    ["sourceId"] = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["episodes"] = result.EpisodesFound.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["newEpisodes"] = result.NewEpisodes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
            return result;
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            _localLogs.Write(error is OperationCanceledException ? "WARN" : "ERROR", "Media source scan did not complete", error,
                new Dictionary<string, string> { ["sourceId"] = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            return result ?? new SourceScanResponse(sourceId, string.Empty, 0, 0, 0, error.Message);
        }
    }

    private async void AutoScanEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings = _settings with { AutoScanEnabled = AutoScanEnabledCheckBox.IsChecked == true };
        _settingsStore.Save(_settings);
        ApplySettingsToView();
        if (_settings.AutoScanEnabled)
            await _mediaSourceAutoScanScheduler.RunIfDueAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private async void AutoScanInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AutoScanIntervalBox.SelectedItem is not ComboBoxItem { Tag: string value } ||
            !int.TryParse(value, out var hours)) return;
        _settings = _settings with { AutoScanIntervalHours = hours };
        _settingsStore.Save(_settings);
        ApplySettingsToView();
        if (_settings.AutoScanEnabled)
            await _mediaSourceAutoScanScheduler.RunIfDueAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private void LibraryOrganization_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || PosterArrangementBox.SelectedItem is not ComboBoxItem { Tag: string arrangement }) return;
        _settings = _settings with
        {
            MergeSameAnimeEnabled = MergeSameAnimeCheckBox.IsChecked == true,
            PosterWallArrangement = arrangement,
        };
        _settingsStore.Save(_settings);
        RefreshLibraryOrganization();
    }

    private void RefreshLibraryOrganization()
    {
        _allSeries = LibraryOrganization.Apply(_catalogSeries, _settings);
        NewSeasonPageView.SetSeries(_allSeries);
        UpdateContinueWatching();
        ApplySearchFilter();
        LibrarySummaryText.Text = AppStrings.Get("wpf.status.libSummary", _allSeries.Count, _allSeries.Sum(item => item.EpisodeCount));
        if (SeriesDetailPageView.CurrentSeries is { } detail &&
            _allSeries.FirstOrDefault(item => item.ApiId == detail.ApiId || item.AlternateApiIds.Contains(detail.ApiId, StringComparer.Ordinal)) is { } refreshed)
            PresentSeriesDetails(refreshed);
        if (_activePlaybackEpisode is not { } episode) return;
        _activePlaybackSeries = _allSeries.FirstOrDefault(item => item.Episodes.Any(candidate => candidate.ProgressKey == episode.ProgressKey));
        _activePlaybackQueue = _activePlaybackSeries is null ? null : new MpvPlaybackQueue(_activePlaybackSeries.Episodes, episode.MediaPath);
        PlaybackPageView.Prepare(_activePlaybackSeries, _activePlaybackQueue, episode);
        PlaybackPageView.SetFullscreen(_isFullscreen);
        if (_activeSession is not null) PlaybackPageView.UpdateSession(_activeSession);
    }

    private void EpisodeVersionSelectionPolicy_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || EpisodeVersionSelectionPolicyBox.SelectedItem is not ComboBoxItem { Tag: string policy }) return;
        _settings = _settings with { EpisodeVersionSelectionPolicy = policy };
        _settingsStore.Save(_settings);
    }

    private void PlaybackEndAction_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || PlaybackEndAction.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { PlaybackEndAction = value };
        _settingsStore.Save(_settings);
    }

    private void SubtitlePreference_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || SubtitlePreference.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { PreferredSubtitleLanguage = value };
        _settingsStore.Save(_settings);
    }

    private async void AudioBalance_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioBalanceBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioBalance = AppSettingsStore.NormalizeAudioBalance(value) };
        _settingsStore.Save(_settings);
        try
        {
            await ApplyPlaybackAudioSettingsAsync(_settings);
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or TimeoutException)
        {
            StatusText.Text = AppStrings.Get("wpf.status.dspApplyFailed", error.Message);
        }
    }

    private void HdrMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || HdrModeBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { HdrMode = AppSettingsStore.NormalizeHdrMode(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void AudioPassthroughMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioPassthroughModeBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioPassthroughMode = AppSettingsStore.NormalizeAudioPassthroughMode(value) };
        _settingsStore.Save(_settings);
        UpdatePassthroughUiState();
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void AudioSpatialEnabled_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AudioSpatialEnabledCheckBox.IsChecked == true;
        _settings = _settings with
        {
            AudioSpatialEnabled = enabled,
            AudioPassthroughMode = enabled ? "off" : _settings.AudioPassthroughMode,
        };
        _settingsStore.Save(_settings);
        if (enabled)
        {
            AudioPassthroughModeBox.SelectedItem = AudioPassthroughModeBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, "off")) ?? AudioPassthroughModeBox.Items[0];
        }
        UpdatePassthroughUiState();
        UpdateSpatialUiState();
        StatusText.Text = AppStrings.Get(enabled ? "playback.spatialEnabledNext" : "playback.appliedNextPlayback");
    }

    private void AudioSpatialLayout_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioSpatialLayoutBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioSpatialLayout = MpvSpatialAudioOptions.NormalizeLayout(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void AudioSpatialOutput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioSpatialOutputBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioSpatialOutput = MpvSpatialAudioOptions.NormalizeOutput(value) };
        _settingsStore.Save(_settings);
        UpdateSpatialUiState();
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void AudioSpatialAsioDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioSpatialAsioDeviceBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioSpatialAsioDevice = MpvSpatialAudioOptions.NormalizeAsioDevice(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private static int ReadAes67Number(TextBox box, int fallback, Func<int, int> normalize) =>
        int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? normalize(value)
            : fallback;

    private int ReadAes67Port() => ReadAes67Number(AudioAes67PortBox, MpvAes67OutputOptions.DefaultPort, MpvAes67OutputOptions.NormalizePort);
    private int ReadAes67PayloadType() => ReadAes67Number(AudioAes67PayloadTypeBox, MpvAes67OutputOptions.DefaultPayloadType, MpvAes67OutputOptions.NormalizePayloadType);
    private int ReadAes67Ttl() => ReadAes67Number(AudioAes67TtlBox, MpvAes67OutputOptions.DefaultTtl, MpvAes67OutputOptions.NormalizeTtl);
    private int ReadAes67PtpDomain() => ReadAes67Number(AudioAes67PtpDomainBox, MpvAes67OutputOptions.DefaultPtpDomain, MpvAes67OutputOptions.NormalizePtpDomain);
    private int ReadAes67SapIntervalMs() => ReadAes67Number(AudioAes67SapIntervalBox, MpvAes67OutputOptions.DefaultSapIntervalMs, MpvAes67OutputOptions.NormalizeSapIntervalMs);
    private int ReadAes67LockTimeoutMs() => ReadAes67Number(AudioAes67LockTimeoutBox, MpvAes67OutputOptions.DefaultLockTimeoutMs, MpvAes67OutputOptions.NormalizeLockTimeoutMs);
    private int ReadAes67OutputDelayMs() => ReadAes67Number(AudioAes67OutputDelayBox, MpvAes67OutputOptions.DefaultOutputDelayMs, MpvAes67OutputOptions.NormalizeOutputDelayMs);

    private string ReadAes67Encoding() =>
        AudioAes67EncodingBox.SelectedItem is ComboBoxItem { Tag: string value }
            ? MpvAes67OutputOptions.NormalizeEncoding(value)
            : MpvAes67OutputOptions.DefaultEncoding;

    private int ReadAes67PacketTimeUs() =>
        AudioAes67PacketTimeBox.SelectedItem is ComboBoxItem { Tag: string value } && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? MpvAes67OutputOptions.NormalizePacketTimeUs(parsed)
            : MpvAes67OutputOptions.DefaultPacketTimeUs;

    private AppSettings CaptureAes67Fields(AppSettings settings) => settings with
    {
        AudioAes67Interface = SelectedAes67Interface(),
        AudioAes67Destination = MpvAes67OutputOptions.NormalizeDestination(AudioAes67DestinationBox.Text),
        AudioAes67Port = ReadAes67Port(),
        AudioAes67Sap = AudioAes67SapCheckBox.IsChecked == true,
        AudioAes67PayloadType = ReadAes67PayloadType(),
        AudioAes67Ttl = ReadAes67Ttl(),
        AudioAes67Encoding = ReadAes67Encoding(),
        AudioAes67PacketTimeUs = ReadAes67PacketTimeUs(),
        AudioAes67SapIntervalMs = ReadAes67SapIntervalMs(),
        AudioAes67LockTimeoutMs = ReadAes67LockTimeoutMs(),
        AudioAes67OutputDelayMs = ReadAes67OutputDelayMs(),
        AudioAes67PtpDomain = ReadAes67PtpDomain(),
    };

    private string SelectedAes67Interface() =>
        AudioAes67InterfaceBox.SelectedItem is ComboBoxItem { Tag: Aes67NetworkInterfaceOption { IsAvailable: true } option }
            ? option.Ipv4Address
            : string.Empty;

    private void PopulateAes67InterfaceOptions()
    {
        var options = Aes67NetworkInterfaceCatalog.GetAvailable();
        var wanted = MpvAes67OutputOptions.NormalizeInterface(_settings.AudioAes67Interface);
        AudioAes67InterfaceBox.Items.Clear();
        ComboBoxItem? selected = null;
        ComboBoxItem? firstAvailable = null;
        if (wanted.Length > 0 && options.All(option => !string.Equals(option.Ipv4Address, wanted, StringComparison.OrdinalIgnoreCase)))
        {
            var unavailable = new Aes67NetworkInterfaceOption(
                string.Empty,
                AppStrings.Get("playback.aes67InterfaceSavedUnavailable"),
                string.Empty,
                wanted,
                false);
            selected = new ComboBoxItem { Content = unavailable.DisplayName, Tag = unavailable, IsEnabled = false };
            AudioAes67InterfaceBox.Items.Add(selected);
        }
        foreach (var option in options)
        {
            var item = new ComboBoxItem { Content = option.DisplayName, Tag = option };
            AudioAes67InterfaceBox.Items.Add(item);
            firstAvailable ??= item;
            if (string.Equals(option.Ipv4Address, wanted, StringComparison.OrdinalIgnoreCase)) selected = item;
        }
        if (selected is null && firstAvailable is not null) selected = firstAvailable;
        if (selected is null && AudioAes67InterfaceBox.Items.Count == 0)
        {
            selected = new ComboBoxItem { Content = AppStrings.Get("playback.aes67InterfaceNone"), IsEnabled = false };
            AudioAes67InterfaceBox.Items.Add(selected);
        }
        AudioAes67InterfaceBox.SelectedItem = selected;
    }

    private void NormalizeAes67Fields()
    {
        AudioAes67DestinationBox.Text = MpvAes67OutputOptions.NormalizeDestination(AudioAes67DestinationBox.Text);
        AudioAes67PortBox.Text = ReadAes67Port().ToString(CultureInfo.InvariantCulture);
        AudioAes67PayloadTypeBox.Text = ReadAes67PayloadType().ToString(CultureInfo.InvariantCulture);
        AudioAes67TtlBox.Text = ReadAes67Ttl().ToString(CultureInfo.InvariantCulture);
        AudioAes67PtpDomainBox.Text = ReadAes67PtpDomain().ToString(CultureInfo.InvariantCulture);
        AudioAes67SapIntervalBox.Text = ReadAes67SapIntervalMs().ToString(CultureInfo.InvariantCulture);
        AudioAes67LockTimeoutBox.Text = ReadAes67LockTimeoutMs().ToString(CultureInfo.InvariantCulture);
        AudioAes67OutputDelayBox.Text = ReadAes67OutputDelayMs().ToString(CultureInfo.InvariantCulture);
    }

    private void AudioAes67InterfaceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        var selected = SelectedAes67Interface();
        if (selected.Length == 0) return;
        _settings = _settings with { AudioAes67Interface = selected };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get(_settings.AudioAes67Enabled ? "playback.aes67EnabledNext" : "playback.appliedNextPlayback");
    }

    private void AudioAes67Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        PopulateAes67InterfaceOptions();
        var selected = SelectedAes67Interface();
        var disabledForInvalidInterface = _settings.AudioAes67Enabled && selected.Length == 0;
        _settings = _settings with
        {
            AudioAes67Enabled = _settings.AudioAes67Enabled && !disabledForInvalidInterface,
            AudioAes67Interface = selected,
        };
        if (disabledForInvalidInterface) AudioAes67EnabledCheckBox.IsChecked = false;
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get(disabledForInvalidInterface ? "playback.aes67InterfaceInvalid" : "playback.aes67Refreshed");
    }

    private void AudioAes67Enabled_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        NormalizeAes67Fields();
        var enabled = AudioAes67EnabledCheckBox.IsChecked == true;
        var selected = SelectedAes67Interface();
        if (enabled && selected.Length == 0)
        {
            AudioAes67EnabledCheckBox.IsChecked = false;
            StatusText.Text = AppStrings.Get("playback.aes67InterfaceInvalid");
            return;
        }
        _settings = CaptureAes67Fields(_settings) with
        {
            AudioAes67Enabled = enabled,
            // Network output is PCM-only; compressed passthrough would bypass DSP.
            AudioPassthroughMode = enabled ? "off" : _settings.AudioPassthroughMode,
        };
        _settingsStore.Save(_settings);
        if (enabled)
        {
            _loadingSettings = true;
            AudioPassthroughModeBox.SelectedItem = AudioPassthroughModeBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, "off"));
            _loadingSettings = false;
            UpdatePassthroughUiState();
        }
        UpdateSpatialUiState();
        StatusText.Text = AppStrings.Get(enabled ? "playback.aes67EnabledNext" : "playback.appliedNextPlayback");
    }

    private void AudioAes67Field_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        NormalizeAes67Fields();
        var selected = SelectedAes67Interface();
        var disabledForInvalidInterface = _settings.AudioAes67Enabled && selected.Length == 0;
        _settings = CaptureAes67Fields(_settings) with
        {
            AudioAes67Enabled = _settings.AudioAes67Enabled && !disabledForInvalidInterface,
        };
        if (disabledForInvalidInterface)
        {
            AudioAes67EnabledCheckBox.IsChecked = false;
            StatusText.Text = AppStrings.Get("playback.aes67InterfaceInvalid");
        }
        _settingsStore.Save(_settings);
    }

    private void AudioAes67Sap_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings = CaptureAes67Fields(_settings);
        _settingsStore.Save(_settings);
    }

    private void AudioAes67Option_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings = CaptureAes67Fields(_settings);
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get(_settings.AudioAes67Enabled ? "playback.aes67EnabledNext" : "playback.appliedNextPlayback");
    }


    private void AudioPassthroughCodec_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        var codecs = new List<string>();
        if (PassthroughCodecTrueHd.IsChecked == true) codecs.Add("truehd");
        if (PassthroughCodecEac3.IsChecked == true) codecs.Add("eac3");
        if (PassthroughCodecAc3.IsChecked == true) codecs.Add("ac3");
        if (PassthroughCodecDts.IsChecked == true) codecs.Add("dts");
        if (PassthroughCodecDtsHd.IsChecked == true) codecs.Add("dts-hd");
        _settings = _settings with
        {
            AudioPassthroughCodecs = MpvAudioPassthroughOptionMapper.ToStorageCodecs(codecs),
        };
        _settingsStore.Save(_settings);
        UpdatePassthroughUiState();
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void AudioPassthroughDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AudioPassthroughDeviceBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AudioPassthroughDevice = AppSettingsStore.NormalizeAudioPassthroughDevice(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void UpdatePassthroughUiState()
    {
        var passthrough = MpvAudioPassthroughOptionMapper.IsEnabled(
            MpvAudioPassthroughOptionMapper.ParseMode(_settings.AudioPassthroughMode));
        AudioDspEnabledCheckBox.IsEnabled = !passthrough && !_settings.AudioSpatialEnabled;
        AudioPassthroughModeBox.IsEnabled = !_settings.AudioSpatialEnabled;
        PassthroughConflictText.Visibility = passthrough || _settings.AudioSpatialEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSpatialUiState()
    {
        var enabled = _settings.AudioSpatialEnabled;
        AudioSpatialLayoutBox.IsEnabled = enabled;
        AudioSpatialOutputBox.IsEnabled = enabled && !_settings.AudioAes67Enabled;
        AudioSpatialAsioDeviceBox.IsEnabled = enabled && MpvSpatialAudioOptions.UsesAsio(_settings);
        SpatialConflictText.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        AudioPassthroughModeBox.IsEnabled = !enabled;
        AudioDspEnabledCheckBox.IsEnabled = enabled ? false : AudioDspEnabledCheckBox.IsEnabled;
    }

    private void PopulateAudioDeviceOptions()
    {
        var current = AppSettingsStore.NormalizeAudioPassthroughDevice(_settings.AudioPassthroughDevice);
        var items = new List<ComboBoxItem>
        {
            new() { Tag = "auto", Content = AppStrings.Get("playback.passthroughDeviceAuto") },
        };
        var devices = _playbackCapabilities?.AudioDevices
            .Where(device => device.Name.StartsWith("wasapi/", StringComparison.OrdinalIgnoreCase)) ?? [];
        foreach (var device in devices)
            items.Add(new ComboBoxItem { Tag = device.Name, Content = device.Description });
        if (!items.Any(item => Equals(item.Tag, current)))
            items.Add(new ComboBoxItem { Tag = current, Content = current });
        AudioPassthroughDeviceBox.ItemsSource = items;
        AudioPassthroughDeviceBox.SelectedItem = items.FirstOrDefault(item => Equals(item.Tag, current)) ?? items[0];
        PopulateSpatialAsioDeviceOptions();
    }

    private void PopulateSpatialAsioDeviceOptions()
    {
        var current = MpvSpatialAudioOptions.NormalizeAsioDevice(_settings.AudioSpatialAsioDevice);
        var items = new List<ComboBoxItem>
        {
            new() { Tag = string.Empty, Content = AppStrings.Get("playback.spatialAsioDeviceAuto") },
        };
        var devices = _playbackCapabilities?.AudioDevices
            .Where(device => device.Name.StartsWith("asio/", StringComparison.OrdinalIgnoreCase)) ?? [];
        foreach (var device in devices)
            items.Add(new ComboBoxItem { Tag = device.Name["asio/".Length..], Content = device.Description });
        if (current.Length > 0 && !items.Any(item => Equals(item.Tag, current)))
            items.Add(new ComboBoxItem { Tag = current, Content = current });
        AudioSpatialAsioDeviceBox.ItemsSource = items;
        AudioSpatialAsioDeviceBox.SelectedItem = items.FirstOrDefault(item => Equals(item.Tag, current)) ?? items[0];
    }

    private void QualityUpscale_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || QualityUpscaleBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { MpvUpscalePreset = AppSettingsStore.NormalizeMpvUpscalePreset(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void QualityAnime4K_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || QualityAnime4KBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { MpvAnime4KPreset = AppSettingsStore.NormalizeMpvAnime4KPreset(value) };
        _settingsStore.Save(_settings);
        UpdateQualityShaderHint();
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
    }

    private void QualityInterpolation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || QualityInterpolationBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { FrameInterpolationMode = AppSettingsStore.NormalizeFrameInterpolationMode(value) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
        UpdateRifeSettingsUi();
    }

    private void RifeFactor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || RifeFactorBox.SelectedItem is not ComboBoxItem { Tag: string value } ||
            !int.TryParse(value, out var factor)) return;
        SaveRifeEnhancement(settings => settings with { Factor = factor });
    }

    private void RifeModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || RifeModelBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        SaveRifeEnhancement(settings => settings with { Model = value });
    }

    private void RifeHeight_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || RifeHeightBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        SaveRifeEnhancement(settings => settings with { ProcessingHeight = value });
    }

    private void RifeGpuThread_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || RifeGpuThreadBox.SelectedItem is not ComboBoxItem { Tag: string value } ||
            !int.TryParse(value, out var threads)) return;
        SaveRifeEnhancement(settings => settings with { GpuThread = threads });
    }

    private void SaveRifeEnhancement(Func<RifeEnhancementSettings, RifeEnhancementSettings> update)
    {
        var current = RifeEnhancementSettings.Normalize(_settings.RifeEnhancement);
        _settings = _settings with { RifeEnhancement = RifeEnhancementSettings.Normalize(update(current)) };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get("playback.appliedNextPlayback");
        UpdateRifeSettingsUi();
    }

    private async void RifeInstall_Click(object sender, RoutedEventArgs e) =>
        await RunRifeOperationAsync("quality.rifeInstalling", async cancellationToken =>
        {
            var status = await _rifeEnhancement.InstallAsync(null, cancellationToken);
            if (status.Ready) StatusText.Text = AppStrings.Get("quality.rifeReadyToast");
        });

    private async void RifeImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = AppStrings.Get("quality.rifeImportTitle"),
            Filter = "RIFE (*.7z;*.zip)|*.7z;*.zip|" + AppStrings.Get("wpf.common.allFiles") + " (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        await RunRifeOperationAsync("quality.rifeImporting", async cancellationToken =>
        {
            var status = await _rifeEnhancement.InstallFromArchiveAsync(dialog.FileName, cancellationToken);
            if (status.Ready) StatusText.Text = AppStrings.Get("quality.rifeReadyToast");
        });
    }

    private async void RifeSelftest_Click(object sender, RoutedEventArgs e) =>
        await RunRifeOperationAsync("quality.rifeSelftesting", async cancellationToken =>
        {
            var result = await _rifeEnhancement.RunSelfTestAsync(cancellationToken);
            StatusText.Text = result.Ok
                ? AppStrings.Get("quality.rifeReadyToast")
                : AppStrings.Get("quality.rifeOperationFailed", AppStrings.Get(result.ErrorKey ?? "rife.reason.selftestFailed"));
        });

    private async void RifeUninstall_Click(object sender, RoutedEventArgs e) =>
        await RunRifeOperationAsync("quality.rifeUninstalling", async cancellationToken =>
        {
            await _rifeEnhancement.UninstallAsync(cancellationToken);
            StatusText.Text = AppStrings.Get("quality.rifeUninstalledToast");
        });

    private async Task RunRifeOperationAsync(string busyKey, Func<CancellationToken, Task> operation)
    {
        BusyOperationText.Text = AppStrings.Get(busyKey);
        BusyProgressBar.IsIndeterminate = true;
        BusyOverlay.Visibility = Visibility.Visible;
        try
        {
            await operation(CancellationToken.None);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException or HttpRequestException or ArgumentException)
        {
            StatusText.Text = AppStrings.Get("quality.rifeOperationFailed", RifeEnhancementUx.ErrorText(error));
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            UpdateRifeSettingsUi();
        }
    }

    private void ApplyRifeSettingsToView()
    {
        var rife = RifeEnhancementSettings.Normalize(_settings.RifeEnhancement);
        RifeFactorBox.SelectedItem = RifeFactorBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, rife.Factor.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            ?? RifeFactorBox.Items[0];
        RifeModelBox.SelectedItem = RifeModelBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, rife.Model))
            ?? RifeModelBox.Items[0];
        RifeHeightBox.SelectedItem = RifeHeightBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, rife.ProcessingHeight))
            ?? RifeHeightBox.Items[0];
        RifeGpuThreadBox.SelectedItem = RifeGpuThreadBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, rife.GpuThread.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            ?? RifeGpuThreadBox.Items[1];
        UpdateRifeSettingsUi();
    }

    private void UpdateRifeSettingsUi()
    {
        RifeEnhancementStatus status;
        try
        {
            status = _rifeEnhancement.GetStatus(refresh: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RifeStatusText.Text = AppStrings.Get("quality.rifeOperationFailed", error.Message);
            return;
        }

        var installed = status.Installed;
        RifeInstallButton.IsEnabled = !installed;
        RifeImportButton.IsEnabled = !installed;
        RifeUninstallButton.IsEnabled = installed;
        RifeSelftestButton.IsEnabled = installed;
        RifeFactorBox.IsEnabled = installed;
        RifeModelBox.IsEnabled = installed;
        RifeHeightBox.IsEnabled = installed;
        RifeGpuThreadBox.IsEnabled = installed;

        if (!installed)
        {
            RifeStatusText.Text = AppStrings.Get("quality.rifeStatusNotInstalled");
        }
        else
        {
            var text = AppStrings.Get(
                "quality.rifeStatusInstalled",
                AppStrings.Get("quality.rifeSourceInstalled"),
                status.Version ?? "?");
            if (status.SelfTest is { Ok: true } passed)
            {
                text += " · " + AppStrings.Get(
                    "quality.rifeStatusSelftest",
                    (passed.OutputFps480p ?? 0).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture),
                    passed.Gpu ?? "?",
                    passed.RecommendedHeight ?? "480");
            }
            else if (status.SelfTest is { } failed)
            {
                text += " · " + AppStrings.Get(
                    "quality.rifeStatusSelftestFailed",
                    AppStrings.Get(failed.ErrorKey ?? "rife.reason.selftestFailed"));
            }
            RifeStatusText.Text = text;
        }

        string? reason = null;
        var requested = AppSettingsStore.NormalizeFrameInterpolationMode(_settings.FrameInterpolationMode) ==
            MpvFrameInterpolationModes.Rife;
        if (requested)
        {
            if (!installed)
            {
                reason = "rife.reason.notInstalled";
            }
            else if (status.SelfTest is not { Ok: true })
            {
                reason = status.SelfTest?.ErrorKey ?? "rife.reason.selftestRequired";
            }
            else if (MpvPlaybackModeSettings.ToDisplayPipeline(_settings.HdrMode) == MpvDisplayPipeline.HdrPassthrough)
            {
                reason = "rife.reason.hdrPassthrough";
            }
        }
        RifeHintText.Text = reason is null
            ? string.Empty
            : AppStrings.Get("quality.rifeHint", AppStrings.Get(reason));
        RifeHintText.Visibility = reason is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Warn on the settings page when the user selected Anime4K but this
    /// package does not contain the shader files (e.g. a broken/partial build).</summary>
    private void UpdateQualityShaderHint()
    {
        var requested = AppSettingsStore.NormalizeMpvAnime4KPreset(_settings.MpvAnime4KPreset) !=
            MpvQualityPresetSettings.Anime4KOff;
        var available = MpvAnime4KShaderCatalog.IsAvailable(MpvQualityEnhancementPaths.ResolveShaderDirectory());
        QualityShaderHintText.Text = AppStrings.Get("quality.reason.assetsMissing");
        QualityShaderHintText.Visibility = requested && !available ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePlaybackCapabilityText()
    {
        var capabilities = _playbackCapabilities;
        DvFelCapabilityText.Text = capabilities is null
            ? AppStrings.Get("wpf.main.capabilityUnavailable")
            : capabilities.DolbyVisionFelSupported
                ? AppStrings.Get("wpf.main.dvFelSupported", capabilities.LibPlaceboVersion ?? string.Empty)
                : AppStrings.Get("wpf.main.dvFelUnsupported");
        LibMpvVersionText.Text = capabilities?.MpvVersion ?? AppStrings.Get("wpf.main.capabilityUnavailable");
    }

    private void AppLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || AppLanguageBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _settings = _settings with { AppLanguage = AppLocale.Normalize(value) };
        _settingsStore.Save(_settings);
        AppLocale.Apply(_settings.AppLanguage);
    }

    private sealed record ContinueWatchingItem(string SeriesTitle, LibraryEpisode Episode)
    {
        public string AccessibleName => AppStrings.Get("wpf.status.continuePlay", SeriesTitle, Episode.DisplayNumber);
    }

    private void EnterTvMode_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.EnterTvMode(demo: false);
    }

    private void TvModeEnabled_Click(object sender, RoutedEventArgs e)
    {
        _settings = _settings with { TvModeEnabled = TvModeEnabledCheckBox.IsChecked == true };
        _settingsStore.Save(_settings);
        StatusText.Text = AppStrings.Get(_settings.TvModeEnabled ? "tv.settings.startWithTv" : "tv.settings.exitTv");
    }

    private void ScheduleDataSourceBox_LostFocus(object sender, RoutedEventArgs e) => SaveScheduleDataSourceUrl();

    private bool SaveScheduleDataSourceUrl()
    {
        var raw = ScheduleDataSourceBox.Text.Trim();
        var normalized = AppSettingsStore.NormalizeScheduleDataSourceUrl(raw);
        if (raw.Length > 0 && normalized.Length == 0)
        {
            ScheduleDataSourceStatusText.Text = AppStrings.Get("wpf.schedule.urlInvalid");
            return false;
        }
        if (!string.Equals(normalized, _settings.ScheduleDataSourceUrl, StringComparison.Ordinal))
        {
            _settings = _settings with { ScheduleDataSourceUrl = normalized };
            _settingsStore.Save(_settings);
        }
        ScheduleDataSourceStatusText.Text = normalized.Length == 0
            ? AppStrings.Get("wpf.schedule.notConfigured")
            : AppStrings.Get("wpf.schedule.saved");
        return true;
    }

    private async void TestScheduleDataSource_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveScheduleDataSourceUrl()) return;
        var url = _settings.ScheduleDataSourceUrl;
        if (url.Length == 0)
        {
            ScheduleDataSourceStatusText.Text = AppStrings.Get("wpf.schedule.notConfigured");
            return;
        }
        TestScheduleDataSourceButton.IsEnabled = false;
        ScheduleDataSourceStatusText.Text = AppStrings.Get("wpf.schedule.testing");
        try
        {
            using var service = new AirRadarScheduleService(
                () => url,
                handler: OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load()));
            var result = await service.LoadAsync(forceRefresh: true);
            ScheduleDataSourceStatusText.Text = result.Data is null
                ? AppStrings.Get("wpf.schedule.testFailed", result.Error ?? "unknown")
                : AppStrings.Get("wpf.schedule.testOk", result.Data.Items.Count);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ScheduleDataSourceStatusText.Text = AppStrings.Get("wpf.schedule.testFailed", error.Message);
        }
        finally
        {
            TestScheduleDataSourceButton.IsEnabled = true;
        }
    }

    private void PlaybackUseSystemProxy_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _settings.PlaybackUseSystemProxy == (PlaybackUseSystemProxyCheckBox.IsChecked == true)) return;
        _settings = _settings with { PlaybackUseSystemProxy = PlaybackUseSystemProxyCheckBox.IsChecked == true };
        _settingsStore.Save(_settings);
    }

    private void ApplySettingsToView()
    {
        _loadingSettings = true;
        try
        {
            LibraryRootValue.Text = _settings.LibraryRoot ?? AppStrings.Get("wpf.main.notSet");
            ScheduleDataSourceBox.Text = _settings.ScheduleDataSourceUrl;
            ScheduleDataSourceStatusText.Text = _settings.ScheduleDataSourceUrl.Length == 0
                ? AppStrings.Get("wpf.schedule.notConfigured")
                : AppStrings.Get("wpf.schedule.saved");
            SourceList.ItemsSource = _settings.MediaSources ?? [];
            AppModeSelector.SelectedItem = AppModeSelector.Items
                .OfType<ComboBoxItem>()
                .First(item => Equals(item.Tag, _settings.CurrentAppMode));
            SettingsAppMode.SelectedItem = SettingsAppMode.Items
                .OfType<ComboBoxItem>()
                .First(item => Equals(item.Tag, _settings.CurrentAppMode));
            UpdateBangumiOAuthView();
            var metadataTokens = _metadataTokens.Load();
            BangumiTokenStatusText.Text = string.IsNullOrEmpty(metadataTokens.Bangumi)
                ? AppStrings.Get("wpf.main.noBangumi")
                : AppStrings.Get("wpf.status.bangumiSaved");
            TmdbTokenStatusText.Text = string.IsNullOrEmpty(metadataTokens.Tmdb)
                ? AppStrings.Get("wpf.main.noTmdb")
                : AppStrings.Get("wpf.status.tmdbSaved");
            ApplyCloudDriveConfig(_cloudDriveConfig.Load());
            UpdateCloudDriveCredentialStatus();
            RefreshRssSubscriptions();
            UpdateWebControlView();
            var audioDsp = (_settings.AudioDsp ?? AudioDspConfig.Neutral()).Normalize();
            AudioDspEnabledCheckBox.IsChecked = audioDsp.Enabled;
            AudioDspSummaryText.Text = audioDsp.Enabled
                ? AppStrings.Get("wpf.status.dspOn", audioDsp.SelectedPresetId, audioDsp.Presets!.Count)
                : AppStrings.Get("wpf.main.dspOff");
            MergeSameAnimeCheckBox.IsChecked = _settings.MergeSameAnimeEnabled;
            PosterArrangementBox.SelectedItem = PosterArrangementBox.Items.OfType<ComboBoxItem>()
                .First(item => Equals(item.Tag, _settings.PosterWallArrangement));
            EpisodeVersionSelectionPolicyBox.SelectedItem = EpisodeVersionSelectionPolicyBox.Items.OfType<ComboBoxItem>()
                .First(item => Equals(item.Tag, _settings.EpisodeVersionSelectionPolicy));
            AppLanguageBox.SelectedItem = AppLanguageBox.Items.OfType<ComboBoxItem>()
                .First(item => Equals(item.Tag, AppLocale.Normalize(_settings.AppLanguage)));
            AutoScanEnabledCheckBox.IsChecked = _settings.AutoScanEnabled;
            AutoScanIntervalBox.IsEnabled = _settings.AutoScanEnabled;
            AutoScanIntervalBox.SelectedItem = AutoScanIntervalBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, _settings.AutoScanIntervalHours.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                ?? AutoScanIntervalBox.Items[1];
            AutoScanStatusText.Text = _settings.AutoScanEnabled
                ? AppStrings.Get("wpf.status.autoScanOn", _settings.AutoScanIntervalHours)
                : AppStrings.Get("wpf.main.autoScanOff");
            PlaybackEndAction.SelectedItem = PlaybackEndAction.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, _settings.PlaybackEndAction))
                ?? PlaybackEndAction.Items[0];
            SubtitlePreference.SelectedItem = SubtitlePreference.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, _settings.PreferredSubtitleLanguage))
                ?? SubtitlePreference.Items[0];
            PlaybackUseSystemProxyCheckBox.IsChecked = _settings.PlaybackUseSystemProxy;
            TvModeEnabledCheckBox.IsChecked = _settings.TvModeEnabled;
            AudioBalanceBox.SelectedItem = AudioBalanceBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeAudioBalance(_settings.AudioBalance)))
                ?? AudioBalanceBox.Items[0];
            HdrModeBox.SelectedItem = HdrModeBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeHdrMode(_settings.HdrMode)))
                ?? HdrModeBox.Items[0];
            AudioPassthroughModeBox.SelectedItem = AudioPassthroughModeBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeAudioPassthroughMode(_settings.AudioPassthroughMode)))
                ?? AudioPassthroughModeBox.Items[0];
            AudioAes67EnabledCheckBox.IsChecked = _settings.AudioAes67Enabled;
            PopulateAes67InterfaceOptions();
            AudioAes67DestinationBox.Text = _settings.AudioAes67Destination;
            AudioAes67PortBox.Text = _settings.AudioAes67Port.ToString(CultureInfo.InvariantCulture);
            AudioAes67SapCheckBox.IsChecked = _settings.AudioAes67Sap;
            AudioAes67PayloadTypeBox.Text = _settings.AudioAes67PayloadType.ToString(CultureInfo.InvariantCulture);
            AudioAes67TtlBox.Text = _settings.AudioAes67Ttl.ToString(CultureInfo.InvariantCulture);
            AudioAes67EncodingBox.SelectedItem = AudioAes67EncodingBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, _settings.AudioAes67Encoding)) ?? AudioAes67EncodingBox.Items[0];
            AudioAes67PacketTimeBox.SelectedItem = AudioAes67PacketTimeBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, _settings.AudioAes67PacketTimeUs.ToString(CultureInfo.InvariantCulture))) ?? AudioAes67PacketTimeBox.Items[0];
            AudioAes67PtpDomainBox.Text = _settings.AudioAes67PtpDomain.ToString(CultureInfo.InvariantCulture);
            AudioAes67SapIntervalBox.Text = _settings.AudioAes67SapIntervalMs.ToString(CultureInfo.InvariantCulture);
            AudioAes67LockTimeoutBox.Text = _settings.AudioAes67LockTimeoutMs.ToString(CultureInfo.InvariantCulture);
            AudioAes67OutputDelayBox.Text = _settings.AudioAes67OutputDelayMs.ToString(CultureInfo.InvariantCulture);
            var passthroughCodecs = MpvAudioPassthroughOptionMapper
                .ParseCodecs(_settings.AudioPassthroughCodecs)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            PassthroughCodecTrueHd.IsChecked = passthroughCodecs.Contains("truehd");
            PassthroughCodecEac3.IsChecked = passthroughCodecs.Contains("eac3");
            PassthroughCodecAc3.IsChecked = passthroughCodecs.Contains("ac3");
            PassthroughCodecDts.IsChecked = passthroughCodecs.Contains("dts");
            PassthroughCodecDtsHd.IsChecked = passthroughCodecs.Contains("dts-hd");
            AudioSpatialEnabledCheckBox.IsChecked = _settings.AudioSpatialEnabled;
            AudioSpatialLayoutBox.SelectedItem = AudioSpatialLayoutBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, MpvSpatialAudioOptions.NormalizeLayout(_settings.AudioSpatialLayout)))
                ?? AudioSpatialLayoutBox.Items[0];
            AudioSpatialOutputBox.SelectedItem = AudioSpatialOutputBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, MpvSpatialAudioOptions.NormalizeOutput(_settings.AudioSpatialOutput)))
                ?? AudioSpatialOutputBox.Items[0];
            PopulateAudioDeviceOptions();
            UpdatePassthroughUiState();
            UpdateSpatialUiState();
            QualityUpscaleBox.SelectedItem = QualityUpscaleBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeMpvUpscalePreset(_settings.MpvUpscalePreset)))
                ?? QualityUpscaleBox.Items[0];
            QualityAnime4KBox.SelectedItem = QualityAnime4KBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeMpvAnime4KPreset(_settings.MpvAnime4KPreset)))
                ?? QualityAnime4KBox.Items[0];
            QualityInterpolationBox.SelectedItem = QualityInterpolationBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag, AppSettingsStore.NormalizeFrameInterpolationMode(_settings.FrameInterpolationMode)))
                ?? QualityInterpolationBox.Items[0];
            UpdateQualityShaderHint();
            ApplyRifeSettingsToView();
            UpdatePlaybackCapabilityText();
        }
        finally
        {
            _loadingSettings = false;
        }
        NewSeasonPageView.OnSettingsChanged();
    }
}
