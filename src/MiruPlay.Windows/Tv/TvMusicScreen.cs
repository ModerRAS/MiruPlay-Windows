using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tv;

/// <summary>Ten-foot music experience. NetEase remains the playback engine; this screen only presents its authoritative state and sends user intent.</summary>
public sealed class TvMusicScreen : TvScreenBase, IDisposable
{
    internal enum MusicView { Hub, Daily, Liked, Playlists, PlaylistDetail, Search, SearchResults, NowPlaying, Loading, Error }
    private static readonly string[] KeyboardRows = ["1234567890", "qwertyuiop", "asdfghjkl", "zxcvbnm"];
    private int _playlistColumns = 4;
    private string _hubSignature = string.Empty;
    private string _listPlaybackSignature = string.Empty;
    private readonly NeteaseMusicBridge _bridge;
    private readonly TvShellWindow _shell;
    private readonly NeteaseBridgeInstaller? _bridgeInstaller;
    private bool _bridgeInstallBusy;
    private string? _bridgeInstallNotice;
    private readonly NeteaseArtworkCache _artwork = new();
    private readonly DispatcherTimer _progressTimer;
    private readonly List<Button> _searchKeys = [];
    private bool _disposed;
    private int _generation;
    private int _playlistFilter;
    private MusicView _view = MusicView.Hub;
    private MusicView _returnView = MusicView.Hub;
    private string? _returnFocusKey;
    private int _hubIndex;
    private const int HubPlaylistPageSize = 24;
    private string _hubFocusKey = "hub:0";
    private NeteaseHome? _home;
    private bool _homeLoading;
    private Exception? _homeError;
    private DateTime _homeAttemptAt = DateTime.MinValue;
    private bool _createdExpanded;
    private bool _subscribedExpanded;
    private int _createdVisible = HubPlaylistPageSize;
    private int _subscribedVisible = HubPlaylistPageSize;
    private List<NeteaseTrack> _likedTracks = [];
    private int _likedTotal;
    private int _likedNextOffset;
    private bool _likedHasMore;
    private bool _likedLoadingMore;
    private Button? _likedMoreButton;
    private bool _playlistFromHub;
    private string? _playlistReturnFocus;
    private int _playlistsIndex;
    private string _loadingText = string.Empty;
    private string _errorTitle = string.Empty;
    private string _errorMessage = string.Empty;
    private Action? _retry;
    private NeteaseBridgeConnectionState _lastBridgeState = NeteaseBridgeConnectionState.Stopped;

    private NeteaseDailyMusic? _daily;
    private List<NeteasePlaylist> _playlists = [];
    private NeteasePlaylist? _selectedPlaylist;
    private List<NeteaseTrack> _playlistTracks = [];
    private int _playlistTotal;
    private int _playlistNextOffset;
    private bool _playlistHasMore;
    private bool _playlistLoadingMore;
    private StackPanel? _playlistListPanel;
    private Button? _playlistMoreButton;
    private string _searchText = string.Empty;
    private TextBlock? _searchQueryText;
    private TvZone? _searchKeyZone;
    private TvZone? _searchActionZone;
    private string _lastQuery = string.Empty;
    private List<NeteaseTrack> _searchResults = [];
    private string _searchHandle = string.Empty;
    private int _searchTotal;
    private int _searchNextOffset;
    private bool _searchHasMore;
    private bool _searchLoadingMore;
    private Button? _searchMoreButton;
    private StackPanel? _searchResultPanel;

    private readonly Grid _nowPlayingRoot = new();
    private readonly Grid _npChrome = new();
    private Image _npArtwork = null!;
    private Image _npBackdrop = null!;
    private TextBlock _npArtGlyph = null!;
    private TextBlock _npTitle = null!;
    private TextBlock _npArtist = null!;
    private TextBlock _npAlbum = null!;
    private TextBlock _npStatus = null!;
    private TextBlock _npPosition = null!;
    private TextBlock _npDuration = null!;
    private ProgressBar _npProgress = null!;
    private Button _npPrevious = null!;
    private Button _npPlayPause = null!;
    private Button _npNext = null!;
    private Button _npQueue = null!;
    private Border _npDrawer = null!;
    private TextBlock _npDrawerTitle = null!;
    private bool _drawerOpen;
    private bool _queueBusy;
    private string? _artTrackId;
    private int _artTicket;
    private int _npControlIndex = 1;
    private readonly StackPanel _npDrawerList = new();
    private ScrollViewer _npDrawerScroll = null!;
    private TextBlock _npDrawerSubtitle = null!;
    private readonly List<NeteaseQueueTrack> _queueTracks = [];
    private int _queueOffset;
    private int _queueNextOffset;
    private int _queueTotal;
    private int _queueCurrentIndex;

    private TextBlock _npContext = null!;
    private TextBlock _npHint = null!;
    private Button _npSeek = null!;
    private Button _npMode = null!;
    private Button _npLike = null!;
    private Button _npVolumeDown = null!;
    private Button _npVolumeUp = null!;
    private TextBlock _npVolumeReadout = null!;
    private long? _seekPreviewMs;
    private bool _seekBusy;
    private bool _controlBusy;

    private Border _npLyricsPanel = null!;
    private StackPanel _npLyricsList = null!;
    private ScrollViewer _npLyricsScroll = null!;
    private const double LyricTopBreathingRoom = 340;
    private const double LyricViewportFocus = 320;
    private readonly List<(NeteaseLyricLine Line, Border Row, TextBlock Main, TextBlock? Translation)> _lyricViews = [];
    private readonly Dictionary<string, NeteaseLyrics> _lyricCache = [];
    private readonly HashSet<string> _lyricFailed = [];
    private bool _lyricLoading;
    private bool _lyricError;
    private string? _lyricTrackId;
    private int _lyricTicket;
    private int _activeLyricIndex = -1;
    private double _lyricScrollTarget;
    private NeteaseLyrics? _lyrics;
    private string _activeLyricTrack = string.Empty;
    private static readonly DependencyProperty LyricScrollOffsetProperty = DependencyProperty.Register("LyricScrollOffset", typeof(double), typeof(TvMusicScreen), new PropertyMetadata(0d, (dependencyObject, args) => { var screen = (TvMusicScreen)dependencyObject; if (screen._npLyricsScroll is not null) screen._npLyricsScroll.ScrollToVerticalOffset((double)args.NewValue); }));

    public TvMusicScreen(NeteaseMusicBridge bridge, TvShellWindow shell)
    {
        _bridge = bridge; _shell = shell; _lastBridgeState = bridge.State;
        _bridgeInstaller = NeteaseBridgeInstaller.TryCreateDefault();
        TvTheme.Apply(this);
        Background = (Brush)FindResource("TvBackgroundBrush");
        _progressTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) => UpdateNowPlayingDisplay();
        BuildNowPlayingUi();
        _bridge.ConnectionChanged += Bridge_ConnectionChanged;
        _bridge.PlaybackChanged += Bridge_PlaybackChanged;
        ShowView(MusicView.Hub);
    }

    public event Action? PresentationChanged;
    internal bool IsNowPlaying => _view == MusicView.NowPlaying;
    internal void OpenNowPlaying() => OpenNowPlayingFrom(MusicView.Hub, _hubFocusKey);

    public override TvScreenId Id => TvScreenId.Music;
    public override string HintText => _view switch
    {
        MusicView.Hub => AppStrings.Get("tv.hint.music.hub"),
        MusicView.NowPlaying => AppStrings.Get("tv.hint.music.nowPlaying"),
        MusicView.Search => AppStrings.Get("tv.hint.music.search"),
        MusicView.Loading or MusicView.Error => AppStrings.Get("tv.hint.music.back"),
        _ => AppStrings.Get("tv.hint.music.list"),
    };
    internal MusicView ViewForTest => _view;
    internal IReadOnlyList<Button> NowPlayingButtonsForTest => [_npPrevious, _npPlayPause, _npNext, _npQueue, _npMode, _npLike, _npVolumeDown, _npVolumeUp];
    internal bool IsEditingText => _view == MusicView.Search && _searchQueryText is not null;

    private Brush Res(string key) => (Brush)FindResource(key);
    private static TextBlock Label(string text, double size, Brush foreground, FontWeight? weight = null, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = foreground, FontWeight = weight ?? FontWeights.Normal,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
    };
    private static string FormatTime(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ((int)span.TotalMinutes).ToString("00", CultureInfo.InvariantCulture) + ":" + span.Seconds.ToString("00", CultureInfo.InvariantCulture);
    }
    private static string UserMessage(Exception error) => error is NeteaseBridgeException ? error.Message : AppStrings.Get("tv.music.error.generic");
    private static void SetName(UIElement element, string name) => AutomationProperties.SetName(element, name);

    private void Bridge_ConnectionChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_disposed) return; var now = _bridge.State; if (now == _lastBridgeState) return; _lastBridgeState = now;
        if (now != NeteaseBridgeConnectionState.Ready) { _home = null; _homeError = null; }
        if (_view == MusicView.Hub) ShowView(MusicView.Hub, _hubFocusKey);
        if (_view == MusicView.NowPlaying) UpdateNowPlayingDisplay();
    }));
    private void Bridge_PlaybackChanged(object? sender, NeteasePlaybackSnapshot snapshot) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_disposed) return;
        if (_view == MusicView.NowPlaying) UpdateNowPlayingDisplay();
        else if (_view == MusicView.Hub && HubSignature(snapshot) != _hubSignature) ShowView(MusicView.Hub, _hubFocusKey);
        else if (_view is MusicView.Daily or MusicView.Liked or MusicView.PlaylistDetail or MusicView.SearchResults && ListPlaybackSignature(snapshot) != _listPlaybackSignature)
        {
            var remembered = OnDeactivating();
            if (remembered is not null && RestoreFocus(remembered)) return;
            FocusInitial();
        }
    }));
    private static string HubSignature(NeteasePlaybackSnapshot? snapshot) => snapshot is null ? string.Empty : string.Join("|", snapshot.Track?.Id, snapshot.Track?.Name, snapshot.Track?.ArtistLine, snapshot.Track?.Album.Name, snapshot.Phase);
    private static string ListPlaybackSignature(NeteasePlaybackSnapshot? snapshot) => snapshot is null ? string.Empty : string.Join("|", snapshot.Track?.Id, snapshot.Phase, snapshot.Mode, snapshot.Context?.Title, snapshot.Queue?.Index, snapshot.Queue?.Total);


    private void ShowView(MusicView view, string? restoreFocus = null)
    {
        _view = view; ClearZones(); StopNowPlayingTimers(); _drawerOpen = false; _seekPreviewMs = null; _npChrome.Opacity = 1;
        if (_npDrawer is not null) _npDrawer.Visibility = Visibility.Collapsed;
        Content = view switch
        {
            MusicView.Hub => BuildHub(),
            MusicView.Daily => BuildTrackListView("daily", AppStrings.Get("tv.music.daily.title"), _daily is null ? string.Empty : AppStrings.Get("tv.music.daily.count", _daily.Total), _daily?.Tracks ?? [], HandleDailyClicked),
            MusicView.Liked => BuildLikedView(),
            MusicView.Playlists => BuildPlaylistsView(),
            MusicView.PlaylistDetail => BuildPlaylistDetailView(),
            MusicView.Search => BuildSearchView(),
            MusicView.SearchResults => BuildSearchResultsView(),
            MusicView.NowPlaying => BuildNowPlayingView(),
            MusicView.Loading => BuildLoadingView(),
            MusicView.Error => BuildErrorView(),
            _ => BuildHub(),
        };
        if (view == MusicView.NowPlaying) { StartNowPlayingTimers(); UpdateNowPlayingDisplay(); }
        if (view == MusicView.Hub) _ = EnsureHomeAsync();
        if (!string.IsNullOrEmpty(restoreFocus) && RestoreFocus(restoreFocus)) { PresentationChanged?.Invoke(); return; }
        FocusInitial();
        PresentationChanged?.Invoke();
    }
    public override bool FocusInitial()
    {
        if (_view == MusicView.NowPlaying && ActiveZone is null && Zones.FirstOrDefault(zone => zone.Id == "npControls") is { } controls) { FocusZone(controls, Math.Clamp(_npControlIndex, 0, controls.Items.Count - 1)); return true; }
        return base.FocusInitial();
    }
    public override void OnActivated(string? focusKey)
    {
        base.OnActivated(focusKey);
        if (_view == MusicView.NowPlaying) { StartNowPlayingTimers(); UpdateNowPlayingDisplay(); }
        else if (_view == MusicView.Hub && _lastBridgeState != _bridge.State) { _lastBridgeState = _bridge.State; ShowView(MusicView.Hub, _hubFocusKey); }
    }
    public override string? OnDeactivating() { StopNowPlayingTimers(); return base.OnDeactivating(); }
    private void StopNowPlayingTimers() { _progressTimer.Stop(); }
    private void StartNowPlayingTimers() { _progressTimer.Start(); }

    private Grid CreateFrame(string title, string subtitle, UIElement body, out TextBlock subtitleText)
    {
        var root = new Grid { Background = Res("TvBackgroundBrush") };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = new StackPanel { Margin = new Thickness(64, 28, 64, 14) };
        head.Children.Add(Label(title, 38, Res("TvTextBrush"), FontWeights.SemiBold));
        subtitleText = Label(subtitle, 18, Res("TvTextSecondaryBrush")); subtitleText.Margin = new Thickness(0, 6, 0, 0); head.Children.Add(subtitleText);
        root.Children.Add(head); Grid.SetRow(body, 1); root.Children.Add(body); return root;
    }
    private Grid CreateFrame(string title, string subtitle, UIElement body) => CreateFrame(title, subtitle, body, out _);
    private Button RowButton(UIElement content, string accessibleName, Action onClick, double height = 82)
    {
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = height, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = content, FocusVisualStyle = null };
        button.Click += (_, _) => onClick(); SetName(button, accessibleName); return button;
    }
    private StackPanel TextCell(string title, string artist, string? album = null, double titleSize = 21)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = title, FontSize = titleSize, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        var second = string.IsNullOrWhiteSpace(album) ? artist : artist + "  ·  " + album;
        var sub = new TextBlock { Text = second, FontSize = 15, Foreground = Res("TvTextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
        panel.Children.Add(sub); return panel;
    }
    private async Task LoadArtworkAsync(Image image, TextBlock? placeholder, string? url)
    {
        if (placeholder is not null) placeholder.Visibility = Visibility.Visible;
        if (string.IsNullOrWhiteSpace(url)) return;
        var source = await _artwork.LoadAsync(url); if (_disposed || source is null) return;
        image.Source = source; if (placeholder is not null) placeholder.Visibility = Visibility.Collapsed;
    }
    private void ShowLoading(string text, MusicView returnView, string? returnFocus)
    {
        _loadingText = text; _returnView = returnView; _returnFocusKey = returnFocus; ShowView(MusicView.Loading);
    }

    private static string SupportedMode(string? mode) => mode is "playCycle" or "playOneCycle" or "playRandom" or "playOrder" ? mode! : string.Empty;
    private static bool IsPrivateRoamMode(string? mode) => string.Equals(mode, "playFm", StringComparison.Ordinal);
    private static string NextMode(string mode) => mode switch { "playCycle" => "playOneCycle", "playOneCycle" => "playRandom", "playRandom" => "playOrder", "playOrder" => "playCycle", _ => "playCycle" };
    private static string ModeLabel(string? mode) => IsPrivateRoamMode(mode) ? AppStrings.Get("tv.music.mode.roam") : AppStrings.Get(SupportedMode(mode) switch { "playCycle" => "tv.music.mode.playCycle", "playOneCycle" => "tv.music.mode.playOneCycle", "playRandom" => "tv.music.mode.playRandom", "playOrder" => "tv.music.mode.playOrder", _ => "tv.music.mode.unsupported" });
    private static string FormatPercent(double value) => Math.Round(Math.Clamp(value, 0, 1) * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    private bool IsCurrentTrack(NeteaseTrack track) { var s = _bridge.Snapshot; return s?.Track?.Id == track.Id && s.Phase != "idle"; }

    /// <summary>Cover-led track row shared by daily, playlist, search and queue views.</summary>
    private Grid TrackRowContent(NeteaseTrack track, int number, string? leadingGlyph = null)
    {
        var active = IsCurrentTrack(track);
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new TextBlock { Text = leadingGlyph ?? number.ToString("00", CultureInfo.InvariantCulture), FontSize = 18, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal, Foreground = Res(active ? "TvAccentBrush" : "TvTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center }; grid.Children.Add(mark);
        var artHost = new Grid { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Left }; var image = new Image { Stretch = Stretch.UniformToFill }; RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality); var glyph = Label("♪", 28, Res("TvTextMutedBrush")); glyph.HorizontalAlignment = HorizontalAlignment.Center; glyph.VerticalAlignment = VerticalAlignment.Center; artHost.Children.Add(glyph); artHost.Children.Add(image); var art = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(8), Background = Res("TvSurfaceAltBrush"), ClipToBounds = true, Child = artHost, HorizontalAlignment = HorizontalAlignment.Left }; Grid.SetColumn(art, 1); grid.Children.Add(art); _ = LoadArtworkAsync(image, glyph, track.CoverUrl);
        var info = TextCell(track.Name, track.ArtistLine, track.Album.Name, 20); if (active) info.Children.OfType<TextBlock>().First().Foreground = Res("TvAccentBrush"); Grid.SetColumn(info, 2); grid.Children.Add(info);
        var trailing = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 0, 0, 0) };
        var duration = new TextBlock { Text = FormatTime(track.DurationMs), FontSize = 17, Foreground = Res("TvTextSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Right }; trailing.Children.Add(duration);
        if (active) trailing.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.track.playing"), FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Res("TvAccentBrush"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(trailing, 3); grid.Children.Add(trailing); return grid;
    }
    private Button PlayAllButton(string text, Action click)
    {
        var button = new Button { Content = text, Style = TvTheme.Style(this, "TvPrimaryButton"), Height = 48, MinWidth = 178, FontSize = 19, HorizontalAlignment = HorizontalAlignment.Left, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, text); return button;
    }
    private void ShowError(string title, Exception error, Action retry, MusicView returnView, string? returnFocus)
    {
        _errorTitle = title; _errorMessage = UserMessage(error); _retry = retry; _returnView = returnView; _returnFocusKey = returnFocus; ShowView(MusicView.Error);
    }
    private Grid BuildLoadingView()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 1000 };
        stack.Children.Add(new ProgressBar { Style = TvTheme.Style(this, "TvProgressBar"), IsIndeterminate = true, Width = 320, Height = 5, Margin = new Thickness(0, 0, 0, 28) });
        stack.Children.Add(Label(_loadingText, 30, Res("TvTextBrush"), FontWeights.SemiBold));
        var hint = Label(AppStrings.Get("tv.music.loading.hint"), 18, Res("TvTextMutedBrush")); hint.HorizontalAlignment = HorizontalAlignment.Center; hint.Margin = new Thickness(0, 12, 0, 0); stack.Children.Add(hint);
        var root = new Grid { Background = Res("TvBackgroundBrush") }; root.Children.Add(stack); return root;
    }
    private Grid BuildErrorView()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 980 };
        stack.Children.Add(Label(_errorTitle, 34, Res("TvTextBrush"), FontWeights.SemiBold));
        var message = Label(_errorMessage, 21, Res("TvTextSecondaryBrush"), wrap: true); message.Margin = new Thickness(0, 14, 0, 26); message.TextAlignment = TextAlignment.Center; message.HorizontalAlignment = HorizontalAlignment.Center; stack.Children.Add(message);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var retry = new Button { Content = AppStrings.Get("tv.music.action.retry"), Style = TvTheme.Style(this, "TvPrimaryButton"), Width = 170, Margin = new Thickness(0, 0, 14, 0), FocusVisualStyle = null }; retry.Click += (_, _) => _retry?.Invoke(); SetName(retry, AppStrings.Get("tv.music.action.retry"));
        var back = new Button { Content = AppStrings.Get("tv.music.action.back"), Style = TvTheme.Style(this, "TvChipButton"), Height = 54, Width = 170, Padding = new Thickness(24, 0, 24, 0), FocusVisualStyle = null }; back.Click += (_, _) => GoBackFromState(); SetName(back, AppStrings.Get("tv.music.action.back"));
        actions.Children.Add(retry); actions.Children.Add(back); stack.Children.Add(actions); RegisterZone(new TvZone("errorActions", TvZoneKind.Horizontal, [retry, back]));
        var root = new Grid { Background = Res("TvBackgroundBrush") }; root.Children.Add(stack); return root;
    }
    private void GoBackFromState() { _generation++; ShowView(_returnView, _returnFocusKey); }
    private void GoBackToHub() { _generation++; ShowView(MusicView.Hub, _hubFocusKey); }

    // ---------------- Music hub ----------------
    // ---------------- Music hub dashboard ----------------
    private async Task EnsureHomeAsync(bool force = false)
    {
        if (_disposed || _homeLoading || _bridge.State != NeteaseBridgeConnectionState.Ready) return;
        if (!force && _home is not null) return;
        if (!force && _homeError is not null && DateTime.UtcNow - _homeAttemptAt < TimeSpan.FromSeconds(5)) return;
        _homeLoading = true; if (force) _homeError = null; _homeAttemptAt = DateTime.UtcNow;
        try
        {
            var loaded = await _bridge.GetHomeAsync(); if (_disposed || _bridge.State != NeteaseBridgeConnectionState.Ready) return;
            _home = loaded; _homeError = null;
            if (_daily is null) { try { var daily = await _bridge.GetDailyAsync(); if (!_disposed && _bridge.State == NeteaseBridgeConnectionState.Ready) _daily = daily; } catch (Exception dailyError) when (dailyError is NeteaseBridgeException or InvalidOperationException) { } }
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (!_disposed) _homeError = error; }
        catch (OperationCanceledException) { }
        finally { _homeLoading = false; }
        if (!_disposed && _view == MusicView.Hub)
        {
            var key = _homeError is not null ? "hubRetry:0" : (ActiveZone is { } active ? $"{active.Id}:{ActiveIndex}" : _hubFocusKey);
            ShowView(MusicView.Hub, key);
        }
    }
    private void RetryHome() { _homeError = null; _homeAttemptAt = DateTime.MinValue; _ = EnsureHomeAsync(true); ShowView(MusicView.Hub, _hubFocusKey); }
    private static LinearGradientBrush HubGradient(Color from, Color to)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop(from, 0)); brush.GradientStops.Add(new GradientStop(to, 1)); brush.Freeze(); return brush;
    }
    private static TextBlock HubGlyph(string glyph, double size, Brush foreground)
    {
        var privateUse = glyph.Length > 0 && glyph[0] >= '\uE000' && glyph[0] <= '\uF8FF';
        return new TextBlock { Text = glyph, FontSize = size, Foreground = foreground, FontFamily = new FontFamily(privateUse ? "Segoe MDL2 Assets" : "Segoe UI Symbol"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }
    private TextBlock HubLabel(string key, double top = 16) => new() { Text = AppStrings.Get(key), FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush"), Margin = new Thickness(8, top, 0, 8) };
    private Button HubDiscoveryCard(string glyph, string title, string subtitle, Brush tile, string? artwork, string accessible, Action click)
    {
        var content = new Grid { VerticalAlignment = VerticalAlignment.Center };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) }); content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var artHost = new Grid { Width = 120, Height = 120 }; var glyphBlock = HubGlyph(glyph, 54, Brushes.White); artHost.Children.Add(glyphBlock);
        if (!string.IsNullOrWhiteSpace(artwork)) { var image = new Image { Stretch = Stretch.UniformToFill }; RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality); artHost.Children.Add(image); _ = LoadArtworkAsync(image, glyphBlock, artwork); }
        var art = new Border { Width = 120, Height = 120, CornerRadius = new CornerRadius(26), Background = tile, ClipToBounds = true, Child = artHost }; content.Children.Add(art);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) }; text.Children.Add(new TextBlock { Text = title, FontSize = 27, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis }); text.Children.Add(new TextBlock { Text = subtitle, FontSize = 17, Foreground = Res("TvTextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }); Grid.SetColumn(text, 1); content.Children.Add(text);
        var arrow = new TextBlock { Text = "\uE76C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22, Foreground = Res("TvTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(arrow, 2); content.Children.Add(arrow);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 164, Margin = new Thickness(6), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = content, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, accessible); return button;
    }
    private Button HubPlaylistCard(NeteasePlaylist playlist, bool subscribed, Action click)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var artHost = new Grid { Width = 144, Height = 144 }; var glyph = HubGlyph("\uE8D6", 44, Res("TvTextMutedBrush")); artHost.Children.Add(glyph);
        var image = new Image { Stretch = Stretch.UniformToFill }; RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality); artHost.Children.Add(image); var art = new Border { Width = 144, Height = 144, CornerRadius = new CornerRadius(18), Background = Res("TvSurfaceAltBrush"), ClipToBounds = true, Child = artHost, HorizontalAlignment = HorizontalAlignment.Center }; panel.Children.Add(art);
        var title = new TextBlock { Text = playlist.Name, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush"), TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 288, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) }; panel.Children.Add(title);
        var meta = subscribed && !string.IsNullOrWhiteSpace(playlist.Creator) ? AppStrings.Get("tv.music.hub.playlistMeta", playlist.Creator, playlist.TrackCount) : (playlist.TrackCount > 0 ? AppStrings.Get("tv.music.hub.trackCount", playlist.TrackCount) : string.Empty);
        var sub = new TextBlock { Text = meta, FontSize = 15, Foreground = Res("TvTextSecondaryBrush"), TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 288, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) }; panel.Children.Add(sub);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 236, Margin = new Thickness(6), HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center, Content = panel, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, AppStrings.Get("tv.music.playlist.accessible", playlist.Name, playlist.TrackCount)); _ = LoadArtworkAsync(image, glyph, playlist.CoverUrl); return button;
    }
    private Button HubSectionHeader(string glyph, string title, string subtitle, Brush tile, IReadOnlyList<NeteasePlaylist> previews, bool expanded, Action toggle, string accessible)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center }; grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        var icon = HubGlyph(glyph, 30, Brushes.White); var badge = new Border { Width = 60, Height = 60, CornerRadius = new CornerRadius(17), Background = tile, Child = icon }; grid.Children.Add(badge);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 12, 0) }; text.Children.Add(new TextBlock { Text = title, FontSize = 25, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush") }); text.Children.Add(new TextBlock { Text = subtitle, FontSize = 16, Foreground = Res("TvTextSecondaryBrush"), Margin = new Thickness(0, 5, 0, 0) }); Grid.SetColumn(text, 1); grid.Children.Add(text);
        var preview = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) }; foreach (var item in previews.Take(3)) { var host = new Grid { Width = 48, Height = 48 }; var note = HubGlyph("\uE8D6", 22, Res("TvTextMutedBrush")); host.Children.Add(note); var img = new Image { Stretch = Stretch.UniformToFill }; RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.LowQuality); host.Children.Add(img); _ = LoadArtworkAsync(img, note, item.CoverUrl); preview.Children.Add(new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(10), Background = Res("TvSurfaceAltBrush"), ClipToBounds = true, Child = host, Margin = new Thickness(0, 0, 6, 0) }); } Grid.SetColumn(preview, 2); grid.Children.Add(preview);
        var chevron = new TextBlock { Text = expanded ? "\uE70E" : "\uE70D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = Res("TvTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right }; Grid.SetColumn(chevron, 3); grid.Children.Add(chevron);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 88, Margin = new Thickness(6, 12, 6, 2), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = grid, FocusVisualStyle = null }; button.Click += (_, _) => toggle(); SetName(button, accessible); return button;
    }
    private Button HubLikedCard(NeteaseHome home, Action click)
    {
        var content = new Grid { VerticalAlignment = VerticalAlignment.Center }; content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(102) }); content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var glyph = HubGlyph("♥", 38, Brushes.White); var heart = new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(22), Background = HubGradient(Color.FromRgb(244, 85, 125), Color.FromRgb(214, 56, 92)), Child = glyph }; content.Children.Add(heart);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) }; text.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.hub.liked.title"), FontSize = 25, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush") }); text.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.hub.likedMeta", home.LikedCount), FontSize = 17, Foreground = Res("TvTextSecondaryBrush"), Margin = new Thickness(0, 5, 0, 0) }); Grid.SetColumn(text, 1); content.Children.Add(text);
        var arrow = new TextBlock { Text = "\uE76C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = Res("TvTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(arrow, 2); content.Children.Add(arrow);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 108, Margin = new Thickness(6), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = content, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, AppStrings.Get("tv.music.hub.likedAccessible", home.LikedCount)); return button;
    }
    private Button HubMoreButton(string label, string accessible, Action click)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; content.Children.Add(new TextBlock { Text = label, FontSize = 19, Foreground = Res("TvTextBrush"), VerticalAlignment = VerticalAlignment.Center }); content.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 17, Foreground = Res("TvAccentBrush"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 64, Margin = new Thickness(6, 10, 6, 4), HorizontalContentAlignment = HorizontalAlignment.Center, Content = content, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, accessible); return button;
    }
    private Button HubHomeRetry()
    {
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; content.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.hub.error.title"), FontSize = 23, FontWeight = FontWeights.SemiBold, Foreground = Res("TvTextBrush") }); content.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.hub.error.detail"), FontSize = 17, Foreground = Res("TvTextSecondaryBrush"), Margin = new Thickness(0, 5, 0, 0) });
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 92, Margin = new Thickness(6, 12, 6, 2), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = content, FocusVisualStyle = null }; button.Click += (_, _) => RetryHome(); SetName(button, AppStrings.Get("tv.music.hub.error.title") + " · " + AppStrings.Get("tv.music.action.retry")); return button;
    }
    private Grid BuildHub()
    {
        if (_bridge.State != NeteaseBridgeConnectionState.Ready) return BuildLegacyHub();
        var snapshot = _bridge.Snapshot; _hubSignature = HubSignature(snapshot);
        var body = new StackPanel { Margin = new Thickness(58, 2, 58, 42) };
        var hasActive = snapshot is { Track: not null, Phase: not ("idle" or "") };
        if (hasActive && snapshot!.Track is { } active)
        {
            var now = CreateHubNowPlaying(active, snapshot); var artParts = (Tuple<Image, TextBlock>)now.Tag; _ = LoadArtworkAsync(artParts.Item1, artParts.Item2, active.CoverUrl); now.Margin = new Thickness(6, 4, 6, 10);
            RegisterZone(new TvZone("hubNow", TvZoneKind.Horizontal, [now], onFocusChanged: _ => _hubFocusKey = "hubNow:0")); body.Children.Add(now);
        }
        body.Children.Add(HubLabel("tv.music.hub.discover", 8));
        var dailySubtitle = _daily is not null ? AppStrings.Get("tv.music.hub.dailyMeta", _daily.Total) : AppStrings.Get("tv.music.daily.subtitle");
        var dailyCard = HubDiscoveryCard("\uE787", AppStrings.Get("tv.music.daily.title"), dailySubtitle, HubGradient(Color.FromRgb(250, 113, 72), Color.FromRgb(236, 64, 104)), null, AppStrings.Get("tv.music.daily.title"), OpenDaily);
        var radarArtwork = PrimaryRadarPlaylist()?.CoverUrl;
        var radarCard = HubDiscoveryCard("◎", AppStrings.Get("tv.music.hub.radar.title"), AppStrings.Get("tv.music.hub.radar.subtitle"), HubGradient(Color.FromRgb(58, 130, 246), Color.FromRgb(124, 90, 246)), radarArtwork, AppStrings.Get("tv.music.hub.radar.title"), OpenRadar);
        var roamCard = HubDiscoveryCard("\uE8D6", AppStrings.Get("tv.music.hub.roam.title"), AppStrings.Get("tv.music.hub.roam.subtitle"), HubGradient(Color.FromRgb(109, 82, 229), Color.FromRgb(196, 85, 208)), null, AppStrings.Get("tv.music.hub.roam.title"), OpenPrivateRoam);
        var searchCard = HubDiscoveryCard("\uE721", AppStrings.Get("tv.music.search.title"), AppStrings.Get("tv.music.hub.search.subtitle"), HubGradient(Color.FromRgb(34, 153, 170), Color.FromRgb(46, 112, 220)), null, AppStrings.Get("tv.music.search.title"), OpenSearch);
        var discover = new Grid(); for (var column = 0; column < 4; column++) discover.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var discoveryCards = new List<FrameworkElement> { dailyCard, radarCard, roamCard, searchCard };
        for (var index = 0; index < discoveryCards.Count; index++) { Grid.SetColumn(discoveryCards[index], index); discover.Children.Add(discoveryCards[index]); }
        RegisterZone(new TvZone("hub", TvZoneKind.Horizontal, discoveryCards, onFocusChanged: i => { _hubIndex = i; _hubFocusKey = $"hub:{i}"; })); body.Children.Add(discover);
        if (_home is null)
        {
            if (_homeError is not null)
            {
                var retry = HubHomeRetry(); RegisterZone(new TvZone("hubRetry", TvZoneKind.Horizontal, [retry], onFocusChanged: _ => _hubFocusKey = "hubRetry:0")); body.Children.Add(retry);
            }
            else
            {
                var loading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 18, 0, 4) }; loading.Children.Add(new ProgressBar { Style = TvTheme.Style(this, "TvProgressBar"), IsIndeterminate = true, Width = 96, Height = 4, VerticalAlignment = VerticalAlignment.Center }); var note = Label(AppStrings.Get("tv.music.hub.loading"), 18, Res("TvTextSecondaryBrush")); note.Margin = new Thickness(14, 0, 0, 0); loading.Children.Add(note); body.Children.Add(loading);
            }
        }
        else
        {
            var home = _home;
            body.Children.Add(HubLabel("tv.music.hub.collections"));
            var liked = HubLikedCard(home, OpenLiked); RegisterZone(new TvZone("hubLiked", TvZoneKind.Horizontal, [liked], onFocusChanged: _ => _hubFocusKey = "hubLiked:0")); body.Children.Add(liked);
            AddHubPlaylistSection(body, home.CreatedPlaylists, created: true);
            AddHubPlaylistSection(body, home.SubscribedPlaylists, created: false);
        }
        var privacy = Label(AppStrings.Get("tv.music.hub.privacy"), 16, Res("TvTextMutedBrush"), wrap: true); privacy.Margin = new Thickness(8, 18, 0, 0); body.Children.Add(privacy);
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), Padding = new Thickness(6, 0, 6, 0), Content = body };
        return CreateFrame(AppStrings.Get("tv.music.nav"), AppStrings.Get("tv.music.hub.connected"), scroll);
    }
    private void AddHubPlaylistSection(StackPanel body, IReadOnlyList<NeteasePlaylist> playlists, bool created)
    {
        var expanded = created ? _createdExpanded : _subscribedExpanded; var prefix = created ? "hubCreated" : "hubSubscribed";
        var title = AppStrings.Get(created ? "tv.music.hub.created.title" : "tv.music.hub.subscribed.title");
        var state = expanded ? AppStrings.Get("tv.music.hub.expanded") : AppStrings.Get("tv.music.hub.collapsed");
        var subtitle = AppStrings.Get("tv.music.hub.sectionMeta", playlists.Count, state);
        var tile = created ? HubGradient(Color.FromRgb(32, 157, 151), Color.FromRgb(36, 116, 192)) : HubGradient(Color.FromRgb(230, 143, 48), Color.FromRgb(212, 92, 65));
        var header = HubSectionHeader(created ? "＋" : "★", title, subtitle, tile, playlists, expanded, () => ToggleHubSection(created), AppStrings.Get(created ? "tv.music.hub.createdAccessible" : "tv.music.hub.subscribedAccessible", playlists.Count, state));
        RegisterZone(new TvZone(prefix + "Header", TvZoneKind.Horizontal, [header], onFocusChanged: _ => _hubFocusKey = prefix + "Header:0")); body.Children.Add(header);
        if (!expanded) return;
        var visible = Math.Min(created ? _createdVisible : _subscribedVisible, playlists.Count);
        if (visible > 0)
        {
            var grid = new Grid(); for (var column = 0; column < 4; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); for (var row = 0; row < (visible + 3) / 4; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var items = new List<FrameworkElement>();
            for (var index = 0; index < visible; index++)
            {
                var playlist = playlists[index]; var card = HubPlaylistCard(playlist, !created, () => OpenPlaylist(playlist, fromHub: true)); Grid.SetRow(card, index / 4); Grid.SetColumn(card, index % 4); grid.Children.Add(card); items.Add(card);
            }
            RegisterZone(new TvZone(prefix + "Grid", TvZoneKind.Grid, items, columns: 4, onFocusChanged: i => _hubFocusKey = prefix + "Grid:" + i.ToString(CultureInfo.InvariantCulture))); body.Children.Add(grid);
        }
        if (visible < playlists.Count)
        {
            var key = created ? "tv.music.hub.createdMore" : "tv.music.hub.subscribedMore"; var label = AppStrings.Get(key, visible, playlists.Count); var more = HubMoreButton(label, label, () => RevealMoreHubPlaylists(created));
            RegisterZone(new TvZone(prefix + "More", TvZoneKind.Horizontal, [more], onFocusChanged: _ => _hubFocusKey = prefix + "More:0")); body.Children.Add(more);
        }
        else if (playlists.Count == 0) body.Children.Add(Label(AppStrings.Get(created ? "tv.music.hub.createdEmpty" : "tv.music.hub.subscribedEmpty"), 19, Res("TvTextMutedBrush")));
    }
    private void RefreshHub(string? focusKey = null) { if (_disposed || _view != MusicView.Hub) return; var key = focusKey ?? (ActiveZone is { } zone ? $"{zone.Id}:{ActiveIndex}" : _hubFocusKey); ShowView(MusicView.Hub, key); }
    private void ToggleHubSection(bool created)
    {
        if (created) _createdExpanded = !_createdExpanded; else _subscribedExpanded = !_subscribedExpanded;
        RefreshHub((created ? "hubCreatedHeader:0" : "hubSubscribedHeader:0"));
    }
    private void RevealMoreHubPlaylists(bool created)
    {
        if (_home is null) return; var total = created ? _home.CreatedPlaylists.Count : _home.SubscribedPlaylists.Count;
        var visible = created ? Math.Min(total, _createdVisible + HubPlaylistPageSize) : Math.Min(total, _subscribedVisible + HubPlaylistPageSize);
        if (created) _createdVisible = visible; else _subscribedVisible = visible;
        var prefix = created ? "hubCreated" : "hubSubscribed";
        RefreshHub(visible < total ? prefix + "More:0" : prefix + "Grid:" + Math.Max(0, visible - 1).ToString(CultureInfo.InvariantCulture));
    }
    private bool MoveHubOutOfZone(TvInputAction direction)
    {
        if (direction is not (TvInputAction.Up or TvInputAction.Down)) return false;
        if (ActiveZone is not { } current) return false; var index = -1; for (var i = 0; i < Zones.Count; i++) if (ReferenceEquals(Zones[i], current)) { index = i; break; } if (index < 0) return false;
        var nextIndex = direction == TvInputAction.Down ? index + 1 : index - 1;
        if (nextIndex < 0 || nextIndex >= Zones.Count) return false;
        var target = Zones[nextIndex]; if (target.Items.Count == 0) return false;
        var targetIndex = direction == TvInputAction.Up && target.Kind == TvZoneKind.Grid ? target.Items.Count - 1 : target.Id == "hub" ? Math.Clamp(_hubIndex, 0, target.Items.Count - 1) : 0;
        FocusZone(target, targetIndex); return true;
    }
    private void OpenRadar()
    {
        var radar = PrimaryRadarPlaylist();
        if (radar is null) { _shell.ShowToast(_homeError is not null ? AppStrings.Get("tv.music.hub.radarUnavailable") : AppStrings.Get("tv.music.hub.loading")); return; }
        OpenPlaylist(radar, fromHub: true);
    }
    private void OpenPrivateRoam()
    {
        if (!_bridge.IsReady) { _shell.ShowToast(AppStrings.Get("tv.music.notConnected")); return; }
        var focus = _hubFocusKey; var gen = ++_generation; ShowLoading(AppStrings.Get("tv.music.hub.roam.loading"), MusicView.Hub, focus); _ = FinishOpeningPrivateRoamAsync(gen, focus);
    }
    private NeteasePlaylist? PrimaryRadarPlaylist()
    {
        var home = _home; if (home is null || home.RadarPlaylists.Count == 0) return null;
        foreach (var playlist in home.RadarPlaylists) if (playlist.Id == home.PrimaryRadarId) return playlist;
        return home.RadarPlaylists[0];
    }
    private async Task FinishOpeningPrivateRoamAsync(int gen, string focus)
    {
        try { await _bridge.PlayPrivateRoamAsync(); if (gen != _generation || _disposed) return; _returnView = MusicView.Hub; _returnFocusKey = focus; ShowView(MusicView.NowPlaying); }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (gen == _generation && !_disposed) ShowError(AppStrings.Get("tv.music.hub.roam.failedTitle"), error, OpenPrivateRoam, MusicView.Hub, focus); }
    }

    private static string BridgeInstallStateText(NeteaseBridgeInstallSnapshot snapshot) => snapshot.Stage switch
    {
        NeteaseBridgeInstallStage.NeteaseMissing => AppStrings.Get("tv.music.install.state.neteaseMissing"),
        NeteaseBridgeInstallStage.NeedsBetterNcm =>
            AppStrings.Get("tv.music.install.state.needsBetterNcm", snapshot.LoaderVersion) +
            (snapshot.NeteaseRunning ? " " + AppStrings.Get("tv.music.install.state.exitNetease") : string.Empty),
        NeteaseBridgeInstallStage.LoaderConflict => AppStrings.Get("tv.music.install.state.loaderConflict"),
        NeteaseBridgeInstallStage.NeedsPlugin => AppStrings.Get("tv.music.install.state.needsPlugin"),
        NeteaseBridgeInstallStage.UpdateAvailable => AppStrings.Get("tv.music.install.state.updateAvailable", snapshot.InstalledPluginVersion ?? "?", snapshot.PayloadVersion),
        NeteaseBridgeInstallStage.Installed => AppStrings.Get("tv.music.install.state.installed", snapshot.InstalledPluginVersion ?? snapshot.PayloadVersion),
        _ => string.Empty
    };

    private StackPanel BuildBridgeInstallSection(List<FrameworkElement> buttons)
    {
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        section.Children.Add(Label(AppStrings.Get("tv.music.install.title"), 20, Res("TvTextBrush"), FontWeights.SemiBold));
        var installer = _bridgeInstaller;
        if (installer is null)
        {
            var unavailable = Label(AppStrings.Get("tv.music.install.unavailable"), 18, Res("TvTextSecondaryBrush"), wrap: true);
            unavailable.Margin = new Thickness(0, 6, 0, 0);
            section.Children.Add(unavailable);
            return section;
        }

        var snapshot = installer.Inspect();
        var status = Label(BridgeInstallStateText(snapshot), 19, Res("TvTextBrush"), wrap: true);
        status.Margin = new Thickness(0, 6, 0, 0);
        section.Children.Add(status);
        if (!string.IsNullOrEmpty(_bridgeInstallNotice))
        {
            var notice = Label(_bridgeInstallNotice, 18, Res("TvTextSecondaryBrush"), wrap: true);
            notice.Margin = new Thickness(0, 6, 0, 0);
            section.Children.Add(notice);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        void AddAction(string key, string styleKey, Func<IProgress<NeteaseBridgeInstallPhase>?, Task> operation, Func<string> busyText)
        {
            var button = new Button
            {
                Content = AppStrings.Get(key),
                Style = TvTheme.Style(this, styleKey),
                Margin = new Thickness(0, 0, 12, 0),
                FocusVisualStyle = null,
                IsEnabled = !_bridgeInstallBusy,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            SetName(button, AppStrings.Get(key));
            button.Click += async (_, _) =>
            {
                if (_bridgeInstallBusy) return;
                _bridgeInstallBusy = true;
                _bridgeInstallNotice = null;
                status.Text = busyText();
                foreach (var action in actions.Children.OfType<Button>()) action.IsEnabled = false;
                try
                {
                    var progress = new Progress<NeteaseBridgeInstallPhase>(phase => status.Text = phase == NeteaseBridgeInstallPhase.DownloadingLoader
                        ? AppStrings.Get("tv.music.install.busy.downloading", snapshot.LoaderVersion)
                        : AppStrings.Get("tv.music.install.busy.installing"));
                    await operation(progress);
                    _bridgeInstallNotice = AppStrings.Get("tv.music.install.done");
                }
                catch (NeteaseBridgeInstallException error)
                {
                    _bridgeInstallNotice = AppStrings.Get(error.ResourceKey);
                }
                catch (Exception)
                {
                    _bridgeInstallNotice = AppStrings.Get("tv.music.install.error.failed");
                }
                finally
                {
                    _bridgeInstallBusy = false;
                    if (!_disposed && _view == MusicView.Hub) ShowView(MusicView.Hub, $"hub:{_hubIndex}");
                }
            };
            actions.Children.Add(button);
            buttons.Add(button);
        }

        switch (snapshot.Stage)
        {
            case NeteaseBridgeInstallStage.NeedsBetterNcm:
                AddAction("tv.music.install.action.installBetterNcm", "TvPrimaryButton",
                    progress => installer.InstallBetterNcmAndPluginAsync(progress),
                    () => AppStrings.Get("tv.music.install.busy.downloading", snapshot.LoaderVersion));
                break;
            case NeteaseBridgeInstallStage.NeedsPlugin:
                AddAction("tv.music.install.action.installPlugin", "TvPrimaryButton",
                    _ => installer.InstallPluginAsync(),
                    () => AppStrings.Get("tv.music.install.busy.working"));
                break;
            case NeteaseBridgeInstallStage.UpdateAvailable:
                AddAction("tv.music.install.action.updatePlugin", "TvPrimaryButton",
                    _ => installer.InstallPluginAsync(),
                    () => AppStrings.Get("tv.music.install.busy.working"));
                break;
        }
        if (snapshot.Stage is NeteaseBridgeInstallStage.Installed or NeteaseBridgeInstallStage.UpdateAvailable)
        {
            AddAction("tv.music.install.action.uninstallPlugin", "TvSecondaryButton",
                _ => { installer.UninstallPlugin(); return Task.CompletedTask; },
                () => AppStrings.Get("tv.music.install.busy.working"));
        }
        if (actions.Children.Count > 0) section.Children.Add(actions);
        return section;
    }

    private Grid BuildLegacyHub()
    {
        var connected = _bridge.State == NeteaseBridgeConnectionState.Ready;
        var body = new StackPanel { Margin = new Thickness(64, 8, 64, 34) };
        var buttons = new List<FrameworkElement>();
        if (!connected)
        {
            var status = new Border { Background = Res("TvSurfaceBrush"), BorderBrush = Res("TvBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(38, 32, 38, 32), MaxWidth = 1320, HorizontalAlignment = HorizontalAlignment.Left };
            var stack = new StackPanel();
            stack.Children.Add(Label("\uE8D6", 48, Res("TvAccentBrush"))); // music note glyph
            stack.Children.Add(Label(AppStrings.Get("tv.music.offline.title"), 32, Res("TvTextBrush"), FontWeights.SemiBold));
            var desc = Label(AppStrings.Get("tv.music.offline.detail"), 21, Res("TvTextSecondaryBrush"), wrap: true); desc.Margin = new Thickness(0, 12, 0, 0); stack.Children.Add(desc);
            var steps = new StackPanel { Margin = new Thickness(0, 20, 0, 24) };
            foreach (var key in new[] { "tv.music.offline.step1", "tv.music.offline.step2", "tv.music.offline.step3" })
            { var step = Label(AppStrings.Get(key), 20, Res("TvTextBrush"), wrap: true); step.Margin = new Thickness(0, 6, 0, 6); steps.Children.Add(step); }
            stack.Children.Add(steps);
            stack.Children.Add(BuildBridgeInstallSection(buttons));
            var retry = new Button { Content = AppStrings.Get("tv.music.action.refresh"), Style = TvTheme.Style(this, "TvPrimaryButton"), Width = 220, HorizontalAlignment = HorizontalAlignment.Left, FocusVisualStyle = null }; retry.Click += (_, _) => { _lastBridgeState = _bridge.State; _shell.RetryMusicBridge(); ShowView(MusicView.Hub, $"hub:{_hubIndex}"); }; SetName(retry, AppStrings.Get("tv.music.action.refresh"));
            stack.Children.Add(retry); status.Child = stack; body.Children.Add(status); buttons.Add(retry);
            var troubleshooting = Label(AppStrings.Get("tv.music.offline.order"), 18, Res("TvTextMutedBrush"), wrap: true); troubleshooting.Margin = new Thickness(4, 22, 0, 0); body.Children.Add(troubleshooting);
        }
        else
        {
            var snapshot = _bridge.Snapshot; _hubSignature = HubSignature(snapshot);
            var hasActive = snapshot is { Track: not null, Phase: not ("idle" or "") };
            if (hasActive && snapshot!.Track is { } active)
            {
                var now = CreateHubNowPlaying(active, snapshot); var artParts = (Tuple<Image, TextBlock>)now.Tag; _ = LoadArtworkAsync(artParts.Item1, artParts.Item2, active.CoverUrl);
                buttons.Add(now); body.Children.Add(now);
            }
            var daily = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 148, HorizontalContentAlignment = HorizontalAlignment.Stretch, FocusVisualStyle = null, Margin = new Thickness(0, hasActive ? 12 : 0, 0, 12) };
            var dailyGrid = new Grid(); dailyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) }); dailyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); dailyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            dailyGrid.Children.Add(new Border { Background = Res("TvAccentBrush"), CornerRadius = new CornerRadius(2), Margin = new Thickness(-8, 0, 0, 0) });
            var dailyText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; dailyText.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.daily.eyebrow"), FontSize = 17, Foreground = Res("TvAccentBrush"), FontWeight = FontWeights.SemiBold }); dailyText.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.daily.title"), FontSize = 34, Foreground = Res("TvTextBrush"), FontWeight = FontWeights.Bold, Margin = new Thickness(0, 3, 0, 0) }); dailyText.Children.Add(new TextBlock { Text = AppStrings.Get("tv.music.daily.subtitle"), FontSize = 18, Foreground = Res("TvTextSecondaryBrush"), Margin = new Thickness(0, 3, 0, 0) }); Grid.SetColumn(dailyText, 1); dailyGrid.Children.Add(dailyText);
            var note = new TextBlock { Text = "\uE8D6", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 48, Foreground = Res("TvAccentBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(28, 0, 16, 0) }; Grid.SetColumn(note, 2); dailyGrid.Children.Add(note); daily.Content = dailyGrid; daily.Click += (_, _) => OpenDaily(); SetName(daily, AppStrings.Get("tv.music.daily.title")); buttons.Add(daily); body.Children.Add(daily);

            var playlistsAction = CreateHubAction("\uE8FD", AppStrings.Get("tv.music.playlists.title"), AppStrings.Get("tv.music.playlists.subtitle"), () => OpenPlaylists()); buttons.Add(playlistsAction); body.Children.Add(playlistsAction);
            var searchAction = CreateHubAction("\uE721", AppStrings.Get("tv.music.search.title"), AppStrings.Get("tv.music.search.subtitle"), () => OpenSearch()); buttons.Add(searchAction); body.Children.Add(searchAction);
            var privacy = Label(AppStrings.Get("tv.music.hub.privacy"), 16, Res("TvTextMutedBrush"), wrap: true); privacy.Margin = new Thickness(4, 20, 0, 0); body.Children.Add(privacy);
        }
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
        var root = CreateFrame(AppStrings.Get("tv.music.nav"), connected ? AppStrings.Get("tv.music.hub.connected") : ConnectionLine(), scroll);
        if (buttons.Count > 0) { var zone = new TvZone("hub", TvZoneKind.Vertical, buttons, onFocusChanged: i => _hubIndex = i); RegisterZone(zone); }
        return root;
    }
    private string ConnectionLine() => _bridge.State switch
    {
        NeteaseBridgeConnectionState.Ready => AppStrings.Get("tv.music.hub.connected"),
        NeteaseBridgeConnectionState.Connected => AppStrings.Get("tv.music.hub.handshake"),
        NeteaseBridgeConnectionState.Faulted or NeteaseBridgeConnectionState.Stopped => AppStrings.Get("tv.music.hub.faulted"),
        _ => AppStrings.Get("tv.music.hub.waiting"),
    };
    private Button CreateHubNowPlaying(NeteaseTrack track, NeteasePlaybackSnapshot snapshot)
    {
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var artHost = new Grid { Width = 88, Height = 88, HorizontalAlignment = HorizontalAlignment.Left }; var image = new Image { Stretch = Stretch.UniformToFill }; var glyph = Label("♪", 36, Res("TvTextMutedBrush")); glyph.HorizontalAlignment = HorizontalAlignment.Center; glyph.VerticalAlignment = VerticalAlignment.Center; artHost.Children.Add(glyph); artHost.Children.Add(image); var clip = new Border { Height = 88, Width = 88, CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = artHost, Background = Res("TvSurfaceAltBrush") }; grid.Children.Add(clip);
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; info.Children.Add(Label(AppStrings.Get(snapshot.Phase == "paused" ? "tv.music.now.paused" : "tv.music.now.playing") + "  ·  " + track.Name, 25, Res("TvTextBrush"), FontWeights.SemiBold)); var second = Label(track.ArtistLine + (string.IsNullOrWhiteSpace(track.Album.Name) ? string.Empty : "  ·  " + track.Album.Name), 18, Res("TvTextSecondaryBrush")); second.Margin = new Thickness(0, 7, 0, 0); info.Children.Add(second); Grid.SetColumn(info, 1); grid.Children.Add(info);
        var open = Label(AppStrings.Get("tv.music.now.open") + "  ›", 20, Res("TvAccentBrush"), FontWeights.SemiBold); open.VerticalAlignment = VerticalAlignment.Center; open.Margin = new Thickness(24, 0, 0, 0); Grid.SetColumn(open, 2); grid.Children.Add(open);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 112, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = grid, FocusVisualStyle = null }; button.Click += (_, _) => OpenNowPlayingFrom(MusicView.Hub, _hubFocusKey); SetName(button, AppStrings.Get("tv.music.now.accessible", track.Name)); button.Tag = Tuple.Create(image, glyph); return button;
    }
    private Button CreateHubAction(string glyph, string title, string subtitle, Action click)
    {
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 30, Foreground = Res("TvAccentBrush"), VerticalAlignment = VerticalAlignment.Center, Width = 48 }; grid.Children.Add(icon);
        var cell = TextCell(title, subtitle, titleSize: 23); Grid.SetColumn(cell, 1); grid.Children.Add(cell);
        var arrow = new TextBlock { Text = "›", FontSize = 34, Foreground = Res("TvTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) }; Grid.SetColumn(arrow, 2); grid.Children.Add(arrow);
        var button = new Button { Style = TvTheme.Style(this, "TvRowButton"), Height = 98, Margin = new Thickness(0, 0, 0, 12), HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = grid, FocusVisualStyle = null }; button.Click += (_, _) => click(); SetName(button, title); return button;
    }

    // ---------------- Daily / playlist tracks ----------------
    private void OpenDaily()
    {
        var gen = ++_generation; var back = _hubFocusKey; ShowLoading(AppStrings.Get("tv.music.daily.loading"), MusicView.Hub, back); _ = LoadDailyAsync(gen, back);
    }
    private async Task LoadDailyAsync(int gen, string back)
    {
        try { var daily = await _bridge.GetDailyAsync(); if (gen != _generation || _disposed) return; _daily = daily; ShowView(MusicView.Daily); }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (gen == _generation && !_disposed) ShowError(AppStrings.Get("tv.music.daily.title"), error, OpenDaily, MusicView.Hub, back); }
    }
    private void HandleDailyClicked(int index, NeteaseTrack track)
    {
        if (_daily is null) return; _ = PlayFromCollectionAsync(_daily.Handle, track, MusicView.Daily, $"daily:{index + 1}");
    }
    private Grid BuildTrackListView(string zoneId, string title, string subtitle, IReadOnlyList<NeteaseTrack> tracks, Action<int, NeteaseTrack> click)
    {
        _listPlaybackSignature = ListPlaybackSignature(_bridge.Snapshot);
        var list = new StackPanel { Margin = new Thickness(64, 2, 64, 36) }; var rows = new List<FrameworkElement>();
        if (tracks.Count > 0)
        {
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
            var playAll = PlayAllButton(AppStrings.Get("tv.music.action.playAll"), () => click(0, tracks[0])); top.Children.Add(playAll);
            list.Children.Add(top); rows.Add(playAll);
        }
        for (var i = 0; i < tracks.Count; i++)
        {
            var index = i; var track = tracks[i]; var content = TrackRowContent(track, i + 1);
            var button = RowButton(content, AppStrings.Get("tv.music.track.accessible", i + 1, track.Name, track.ArtistLine), () => click(index, track), 84); button.Margin = new Thickness(0, 0, 0, 8); rows.Add(button); list.Children.Add(button);
        }
        if (tracks.Count == 0) list.Children.Add(Label(AppStrings.Get("tv.music.empty"), 22, Res("TvTextMutedBrush")));
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
        if (rows.Count > 0) RegisterZone(new TvZone(zoneId, TvZoneKind.Vertical, rows));
        return CreateFrame(title, subtitle, scroll);
    }

    // ---------------- Playlists ----------------
    // ---------------- Liked songs ----------------
    private void OpenLiked()
    {
        if (!_bridge.IsReady) { _shell.ShowToast(AppStrings.Get("tv.music.notConnected")); return; }
        _likedTracks = []; _likedTotal = _home?.LikedCount ?? 0; _likedNextOffset = 0; _likedHasMore = true; _likedLoadingMore = false;
        var gen = ++_generation; var back = _hubFocusKey; ShowLoading(AppStrings.Get("tv.music.liked.loading"), MusicView.Hub, back); _ = LoadLikedPageAsync(gen, replace: true);
    }
    private async Task LoadLikedPageAsync(int gen, bool replace)
    {
        try
        {
            var page = await _bridge.GetLikedAsync(_likedNextOffset, 50); if (gen != _generation || _disposed) return;
            _likedTotal = page.Total; if (replace) _likedTracks = page.Tracks.ToList(); else _likedTracks.AddRange(page.Tracks);
            _likedNextOffset = page.NextOffset; _likedHasMore = page.HasMore; _likedLoadingMore = false;
            if (replace) ShowView(MusicView.Liked); else RefreshLikedList();
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException)
        {
            if (gen != _generation || _disposed) return;
            if (replace) ShowError(AppStrings.Get("tv.music.hub.liked.title"), error, OpenLiked, MusicView.Hub, _hubFocusKey);
            else { _likedLoadingMore = false; _shell.ShowToast(UserMessage(error)); RefreshLikedList(); }
        }
    }
    private Grid BuildLikedView()
    {
        _listPlaybackSignature = ListPlaybackSignature(_bridge.Snapshot);
        var list = new StackPanel { Margin = new Thickness(64, 2, 64, 36) }; var rows = new List<FrameworkElement>();
        if (_likedTracks.Count > 0)
        {
            var playAll = PlayAllButton(AppStrings.Get("tv.music.action.playAll"), () => PlayLiked(0)); rows.Add(playAll);
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) }; top.Children.Add(playAll); list.Children.Add(top);
        }
        for (var i = 0; i < _likedTracks.Count; i++)
        {
            var index = i; var track = _likedTracks[i]; var content = TrackRowContent(track, i + 1);
            var button = RowButton(content, AppStrings.Get("tv.music.track.accessible", i + 1, track.Name, track.ArtistLine), () => PlayLiked(index), 84); button.Margin = new Thickness(0, 0, 0, 8); rows.Add(button); list.Children.Add(button);
        }
        if (_likedTracks.Count == 0) list.Children.Add(Label(AppStrings.Get("tv.music.liked.empty"), 22, Res("TvTextMutedBrush"), wrap: true));
        if (_likedHasMore)
        {
            _likedMoreButton = new Button { Content = _likedLoadingMore ? AppStrings.Get("tv.music.action.loading") : AppStrings.Get("tv.music.action.loadMore"), Style = TvTheme.Style(this, "TvChipButton"), Height = 54, Padding = new Thickness(28, 0, 28, 0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), FocusVisualStyle = null }; SetName(_likedMoreButton, AppStrings.Get("tv.music.action.loadMore")); _likedMoreButton.Click += (_, _) => { if (_likedLoadingMore) return; _likedLoadingMore = true; var gen = _generation; RefreshLikedList(); _ = LoadLikedPageAsync(gen, replace: false); }; rows.Add(_likedMoreButton); list.Children.Add(_likedMoreButton);
        }
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = list };
        if (rows.Count > 0) RegisterZone(new TvZone("liked", TvZoneKind.Vertical, rows));
        return CreateFrame(AppStrings.Get("tv.music.hub.liked.title"), AppStrings.Get("tv.music.liked.count", _likedTracks.Count, _likedTotal), scroll);
    }
    private void RefreshLikedList()
    {
        var remembered = OnDeactivating(); if (_view != MusicView.Liked) return; ClearZones(); Content = BuildLikedView(); if (remembered is not null && RestoreFocus(remembered)) return; FocusInitial();
    }
    private void PlayLiked(int index) { if (index < 0 || index >= _likedTracks.Count) return; _ = PlayFromCollectionAsync("liked", _likedTracks[index], MusicView.Liked, $"liked:{index + 1}"); }

    private void OpenPlaylists()
    {
        _generation++; _playlistFilter = 0; var gen = _generation; var back = _hubFocusKey; ShowLoading(AppStrings.Get("tv.music.playlists.loading"), MusicView.Hub, back); _ = LoadPlaylistsAsync(gen, back);
    }
    private async Task LoadPlaylistsAsync(int gen, string back)
    {
        try
        {
            var all = new List<NeteasePlaylist>(); var offset = 0;
            for (var page = 0; page < 12; page++)
            {
                var result = await _bridge.GetPlaylistsAsync(offset, 100); if (gen != _generation || _disposed) return; all.AddRange(result.Items); if (!result.HasMore || result.NextOffset <= offset || result.Items.Count == 0) break; offset = result.NextOffset;
            }
            _playlists = all; _playlistsIndex = 0; ShowView(MusicView.Playlists);
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (gen == _generation && !_disposed) ShowError(AppStrings.Get("tv.music.playlists.title"), error, OpenPlaylists, MusicView.Hub, back); }
    }
    private Grid BuildPlaylistsView()
    {
        var shellWidth = _shell.ActualWidth > 0 ? _shell.ActualWidth : SystemParameters.PrimaryScreenWidth; _playlistColumns = Math.Clamp((int)((shellWidth - 200) / 244), 2, 7);
        var createdCount = _playlists.Count(item => !item.Subscribed); var savedCount = _playlists.Count - createdCount;
        var filters = new[] { AppStrings.Get("tv.music.playlist.filter.all", _playlists.Count), AppStrings.Get("tv.music.playlist.filter.created", createdCount), AppStrings.Get("tv.music.playlist.filter.subscribed", savedCount) };
        var filterButtons = new List<FrameworkElement>(); var filterBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(64, 8, 64, 18) };
        for (var i = 0; i < filters.Length; i++)
        {
            var index = i; var chip = new Button { Content = filters[i], Style = TvTheme.Style(this, "TvChipButton"), Height = 48, Padding = new Thickness(24, 0, 24, 0), FontSize = 18, Margin = new Thickness(0, 0, 10, 0), Tag = _playlistFilter == i ? "active" : null, FocusVisualStyle = null }; SetName(chip, filters[i]); chip.Click += (_, _) => { _playlistFilter = index; _playlistsIndex = 0; ShowView(MusicView.Playlists, $"playlistsFilter:{index}"); }; filterBar.Children.Add(chip); filterButtons.Add(chip);
        }
        var filtered = _playlists.Where((item, _) => _playlistFilter == 0 || (_playlistFilter == 1 ? !item.Subscribed : item.Subscribed)).ToList();
        var wrap = new WrapPanel { Margin = new Thickness(64, 0, 64, 32), Orientation = Orientation.Horizontal }; var cards = new List<FrameworkElement>();
        for (var i = 0; i < filtered.Count; i++)
        {
            var playlist = filtered[i]; var card = new TvPosterCard { Style = TvTheme.Style(this, "TvPosterCardStyle"), PosterWidth = 224, PosterHeight = 224, TitleFontSize = 19, TitleText = playlist.Name, SubtitleText = AppStrings.Get("tv.music.playlist.meta", playlist.TrackCount, playlist.Creator), BadgeText = playlist.Subscribed ? AppStrings.Get("tv.music.playlist.subscribed") : AppStrings.Get("tv.music.playlist.created"), Margin = new Thickness(0, 0, 20, 24), FocusVisualStyle = null }; SetName(card, AppStrings.Get("tv.music.playlist.accessible", playlist.Name, playlist.TrackCount)); var captured = playlist; var capturedIndex = i; card.Click += (_, _) => { _playlistsIndex = capturedIndex; OpenPlaylist(captured); }; _ = SetPosterArtworkAsync(card, playlist.CoverUrl); cards.Add(card); wrap.Children.Add(card);
        }
        if (filtered.Count == 0) wrap.Children.Add(Label(AppStrings.Get("tv.music.playlist.filter.empty"), 23, Res("TvTextMutedBrush")));
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = wrap };
        var body = new Grid(); body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); body.Children.Add(filterBar); Grid.SetRow(scroll, 1); body.Children.Add(scroll);
        RegisterZone(new TvZone("playlistsFilter", TvZoneKind.Horizontal, filterButtons, onFocusChanged: i => _playlistFilter = i));
        if (cards.Count > 0) RegisterZone(new TvZone("playlists", TvZoneKind.Grid, cards, _playlistColumns, onFocusChanged: i => _playlistsIndex = i));
        return CreateFrame(AppStrings.Get("tv.music.playlists.title"), AppStrings.Get("tv.music.playlists.count", filtered.Count), body);
    }
    private async Task SetPosterArtworkAsync(TvPosterCard card, string url) { var source = await _artwork.LoadAsync(url); if (!_disposed && source is not null) card.PosterSource = source; }
    private void OpenPlaylist(NeteasePlaylist playlist, bool fromHub = false)
    {
        var gen = ++_generation; _selectedPlaylist = playlist; _playlistTracks = []; _playlistTotal = playlist.TrackCount; _playlistNextOffset = 0; _playlistHasMore = false; _playlistFromHub = fromHub; if (fromHub) _playlistReturnFocus = _hubFocusKey;
        var back = fromHub ? (_playlistReturnFocus ?? _hubFocusKey) : $"playlists:{_playlistsIndex}"; ShowLoading(AppStrings.Get("tv.music.playlist.loading", playlist.Name), fromHub ? MusicView.Hub : MusicView.Playlists, back); _ = LoadPlaylistPageAsync(gen, playlist.Id, 0, true, back);
    }
    private async Task LoadPlaylistPageAsync(int gen, string playlistId, int offset, bool replace, string back)
    {
        try
        {
            var result = await _bridge.GetPlaylistTracksAsync(playlistId, offset, 50); if (gen != _generation || _disposed) return; if (replace) { _playlistTracks = result.Tracks.ToList(); _selectedPlaylist = result.Playlist; } else _playlistTracks.AddRange(result.Tracks); _playlistTotal = result.Total; _playlistNextOffset = result.NextOffset; _playlistHasMore = result.HasMore; if (replace) ShowView(MusicView.PlaylistDetail); else { _playlistLoadingMore = false; RefreshPlaylistDetailList(); }
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException)
        { if (gen != _generation || _disposed) return; if (replace) ShowError(_selectedPlaylist?.Name ?? AppStrings.Get("tv.music.playlist.fallback"), error, () => OpenPlaylist(_selectedPlaylist!, _playlistFromHub), _playlistFromHub ? MusicView.Hub : MusicView.Playlists, back); else { _playlistLoadingMore = false; _shell.ShowToast(UserMessage(error)); RefreshPlaylistDetailList(); } }
        finally { if (!replace) _playlistLoadingMore = false; }
    }
    private Grid BuildPlaylistDetailView()
    {
        _listPlaybackSignature = ListPlaybackSignature(_bridge.Snapshot);
        var title = _selectedPlaylist?.Name ?? AppStrings.Get("tv.music.playlist.fallback");
        var subtitle = _selectedPlaylist is null ? string.Empty : AppStrings.Get("tv.music.detail.subtitle", _selectedPlaylist.Creator, _playlistTracks.Count, _playlistTotal);
        _playlistListPanel = new StackPanel { Margin = new Thickness(64, 2, 64, 36) }; var rows = new List<FrameworkElement>();
        if (_playlistTracks.Count > 0)
        {
            var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) }; var playAll = PlayAllButton(AppStrings.Get("tv.music.action.playAll"), () => { var first = _playlistTracks[0]; _ = PlayFromCollectionAsync("playlist:" + _selectedPlaylist?.Id, first, MusicView.PlaylistDetail, "playlistTracks:1"); }); top.Children.Add(playAll); _playlistListPanel.Children.Add(top); rows.Add(playAll);
        }
        for (var i = 0; i < _playlistTracks.Count; i++)
        {
            var index = i; var track = _playlistTracks[i]; var content = TrackRowContent(track, i + 1);
            var button = RowButton(content, AppStrings.Get("tv.music.track.accessible", i + 1, track.Name, track.ArtistLine), () => { _ = PlayFromCollectionAsync("playlist:" + _selectedPlaylist?.Id, track, MusicView.PlaylistDetail, $"playlistTracks:{index + 1}"); }, 84); button.Margin = new Thickness(0, 0, 0, 8); rows.Add(button); _playlistListPanel.Children.Add(button);
        }
        if (_playlistHasMore)
        {
            _playlistMoreButton = new Button { Content = _playlistLoadingMore ? AppStrings.Get("tv.music.action.loading") : AppStrings.Get("tv.music.action.loadMore"), Style = TvTheme.Style(this, "TvChipButton"), Height = 54, Padding = new Thickness(28, 0, 28, 0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), FocusVisualStyle = null }; SetName(_playlistMoreButton, AppStrings.Get("tv.music.action.loadMore")); _playlistMoreButton.Click += async (_, _) => { if (_playlistLoadingMore || _selectedPlaylist is null) return; _playlistLoadingMore = true; var gen = _generation; var back = $"playlists:{_playlistsIndex}"; RefreshPlaylistDetailList(); await LoadPlaylistPageAsync(gen, _selectedPlaylist.Id, _playlistNextOffset, false, back); }; rows.Add(_playlistMoreButton); _playlistListPanel.Children.Add(_playlistMoreButton);
        }
        if (_playlistTracks.Count == 0) _playlistListPanel.Children.Add(Label(AppStrings.Get("tv.music.playlist.empty"), 21, Res("TvTextMutedBrush")));
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _playlistListPanel };
        if (rows.Count > 0) RegisterZone(new TvZone("playlistTracks", TvZoneKind.Vertical, rows)); return CreateFrame(title, subtitle, scroll);
    }
    private void RefreshPlaylistDetailList()
    {
        var remembered = OnDeactivating(); if (_view != MusicView.PlaylistDetail) return; ClearZones(); Content = BuildPlaylistDetailView(); if (remembered is not null && RestoreFocus(remembered)) return; FocusInitial();
    }

    // ---------------- Search ----------------
    private void OpenSearch() { _searchText = string.Empty; ShowView(MusicView.Search); }
    public bool HandleTextKey(Key key)
    {
        if (!IsEditingText) return false;
        if (key == Key.Back) { if (_searchText.Length > 0) { _searchText = _searchText[..^1]; SyncSearchQueryText(); } return true; }
        if (key == Key.Space) { if (_searchText.Length < 100) { _searchText += ' '; SyncSearchQueryText(); } return true; }
        char c = key switch { >= Key.A and <= Key.Z => (char)('a' + (key - Key.A)), >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)), _ => '\0' };
        if (c == '\0') return false; if (_searchText.Length >= 100) return true; _searchText += c; SyncSearchQueryText(); return true;
    }
    private void SyncSearchQueryText() { if (_searchQueryText is not null) _searchQueryText.Text = _searchText; }
    private Button SearchKey(string label, string accessible, Action click, double width = 62, double height = 58, string? style = "TvKeyButton")
    {
        var b = new Button { Content = label, Style = TvTheme.Style(this, style ?? "TvKeyButton"), Height = height, Width = width, FocusVisualStyle = null, Margin = new Thickness(0, 0, 6, 0) }; if (style is not null && style != "TvKeyButton") b.Width = double.NaN; b.Click += (_, _) => click(); SetName(b, accessible); return b;
    }
    private Grid BuildSearchView()
    {
        _searchKeys.Clear(); var body = new StackPanel { Margin = new Thickness(64, 8, 64, 28) };
        var box = new Border { Background = Res("TvSurfaceBrush"), BorderBrush = Res("TvAccentBrush"), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(12), Padding = new Thickness(24, 15, 24, 15), Margin = new Thickness(0, 0, 0, 18), MaxWidth = 1180, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 980 };
        _searchQueryText = new TextBlock { FontSize = 28, Foreground = Res("TvTextBrush"), Text = string.IsNullOrEmpty(_searchText) ? AppStrings.Get("tv.music.search.placeholder") : _searchText }; if (string.IsNullOrEmpty(_searchText)) _searchQueryText.Foreground = Res("TvTextMutedBrush"); box.Child = _searchQueryText; body.Children.Add(box);
        var keyboard = new StackPanel { Margin = new Thickness(0, 4, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var row in KeyboardRows)
        {
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
            foreach (var ch in row)
            {
                var key = ch.ToString(); var b = SearchKey(key, AppStrings.Get("tv.music.search.key", key), () => { if (_searchText.Length < 100) { _searchText += key; SyncSearchQueryText(); } }); _searchKeys.Add(b); rowPanel.Children.Add(b);
            }
            keyboard.Children.Add(rowPanel);
        }
        body.Children.Add(keyboard);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var space = SearchKey(AppStrings.Get("tv.music.search.space"), AppStrings.Get("tv.music.search.space"), () => { if (_searchText.Length < 100) { _searchText += " "; SyncSearchQueryText(); } }, 220, 54, "TvChipButton"); actions.Children.Add(space);
        var backspace = SearchKey(AppStrings.Get("tv.music.search.backspace"), AppStrings.Get("tv.music.search.backspace"), () => { if (_searchText.Length > 0) { _searchText = _searchText[..^1]; SyncSearchQueryText(); } }, 150, 54, "TvChipButton"); actions.Children.Add(backspace);
        var clear = SearchKey(AppStrings.Get("tv.music.search.clear"), AppStrings.Get("tv.music.search.clear"), () => { _searchText = string.Empty; SyncSearchQueryText(); }, 150, 54, "TvChipButton"); actions.Children.Add(clear);
        var submit = new Button { Content = AppStrings.Get("tv.music.search.submit"), Style = TvTheme.Style(this, "TvPrimaryButton"), Height = 54, Width = 180, Margin = new Thickness(10, 0, 0, 0), FocusVisualStyle = null }; SetName(submit, AppStrings.Get("tv.music.search.submit")); submit.Click += (_, _) => SubmitSearch(); actions.Children.Add(submit); body.Children.Add(actions);
        var help = Label(AppStrings.Get("tv.music.search.help"), 17, Res("TvTextMutedBrush"), wrap: true); help.Margin = new Thickness(2, 20, 0, 0); body.Children.Add(help);
        _searchKeyZone = new TvZone("searchKeys", TvZoneKind.Grid, _searchKeys, 10, onEdge: (index, direction) => { if (direction == TvInputAction.Down && index >= _searchKeys.Count - KeyboardRows[^1].Length) { FocusZone(_searchActionZone!, 0); return true; } return false; });
        _searchActionZone = new TvZone("searchActions", TvZoneKind.Horizontal, actions.Children.Cast<FrameworkElement>().ToList()); RegisterZones(_searchKeyZone, _searchActionZone);
        return CreateFrame(AppStrings.Get("tv.music.search.title"), AppStrings.Get("tv.music.search.subtitle"), body);
    }
    private void SubmitSearch()
    {
        var query = _searchText.Trim(); if (query.Length == 0) { _shell.ShowToast(AppStrings.Get("tv.music.search.needQuery")); return; } _generation++; var gen = _generation; _lastQuery = query; ShowLoading(AppStrings.Get("tv.music.search.loading", query), MusicView.Search, null); _ = LoadSearchPageAsync(gen, query, 0, false, "");
    }
    private async Task LoadSearchPageAsync(int gen, string query, int offset, bool append, string backFocus)
    {
        try
        {
            var result = await _bridge.SearchAsync(query, offset, 30); if (gen != _generation || _disposed) return;
            if (append) { _searchResults.AddRange(result.Tracks); _searchNextOffset = result.NextOffset; _searchHasMore = result.HasMore; _searchLoadingMore = false; RefreshSearchResults(); } else { _searchResults = result.Tracks.ToList(); _searchHandle = result.Handle; _searchTotal = result.Total; _searchNextOffset = result.NextOffset; _searchHasMore = result.HasMore; ShowView(MusicView.SearchResults); }
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException)
        { if (gen != _generation || _disposed) return; if (append) { _searchLoadingMore = false; _shell.ShowToast(UserMessage(error)); RefreshSearchResults(); } else ShowError(AppStrings.Get("tv.music.search.title"), error, SubmitSearch, MusicView.Search, null); }
    }
    private Grid BuildSearchResultsView()
    {
        _listPlaybackSignature = ListPlaybackSignature(_bridge.Snapshot);
        var subtitle = _searchTotal == 0 ? AppStrings.Get("tv.music.search.noResults") : AppStrings.Get("tv.music.search.results", _lastQuery, _searchTotal);
        _searchResultPanel = new StackPanel { Margin = new Thickness(64, 2, 64, 36) }; var rows = new List<FrameworkElement>();
        if (_searchResults.Count > 0)
        {
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
            var playAll = PlayAllButton(AppStrings.Get("tv.music.action.playLoaded"), () => { var first = _searchResults[0]; _ = PlayFromCollectionAsync(_searchHandle, first, MusicView.SearchResults, "searchResults:1"); }); controls.Children.Add(playAll);
            var refine = new Button { Content = AppStrings.Get("tv.music.search.title"), Style = TvTheme.Style(this, "TvChipButton"), Height = 46, Padding = new Thickness(24, 0, 24, 0), FontSize = 18, Margin = new Thickness(12, 0, 0, 0), FocusVisualStyle = null }; SetName(refine, AppStrings.Get("tv.music.search.title")); refine.Click += (_, _) => ShowView(MusicView.Search); controls.Children.Add(refine);
            _searchResultPanel.Children.Add(controls); rows.Add(playAll); rows.Add(refine);
        }
        for (var i = 0; i < _searchResults.Count; i++)
        {
            var index = i; var track = _searchResults[i]; var content = TrackRowContent(track, i + 1);
            var button = RowButton(content, AppStrings.Get("tv.music.track.accessible", i + 1, track.Name, track.ArtistLine), () => { _ = PlayFromCollectionAsync(_searchHandle, track, MusicView.SearchResults, $"searchResults:{index + 1}"); }, 84); button.Margin = new Thickness(0, 0, 0, 8); rows.Add(button); _searchResultPanel.Children.Add(button);
        }
        if (_searchResults.Count == 0) _searchResultPanel.Children.Add(Label(AppStrings.Get("tv.music.search.noResults"), 22, Res("TvTextMutedBrush")));
        if (_searchHasMore)
        {
            _searchMoreButton = new Button { Content = _searchLoadingMore ? AppStrings.Get("tv.music.action.loading") : AppStrings.Get("tv.music.action.loadMore"), Style = TvTheme.Style(this, "TvChipButton"), Height = 54, Padding = new Thickness(28, 0, 28, 0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), FocusVisualStyle = null }; SetName(_searchMoreButton, AppStrings.Get("tv.music.action.loadMore")); _searchMoreButton.Click += (_, _) => { if (_searchLoadingMore) return; _searchLoadingMore = true; RefreshSearchResults(); _ = LoadSearchPageAsync(_generation, _lastQuery, _searchNextOffset, true, ""); }; rows.Add(_searchMoreButton); _searchResultPanel.Children.Add(_searchMoreButton);
        }
        var scroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _searchResultPanel };
        if (rows.Count > 0) RegisterZone(new TvZone("searchResults", TvZoneKind.Vertical, rows)); return CreateFrame(AppStrings.Get("tv.music.search.resultsTitle", _lastQuery), subtitle, scroll);
    }
    private void RefreshSearchResults() { var memory = OnDeactivating(); if (_view != MusicView.SearchResults) return; ClearZones(); Content = BuildSearchResultsView(); if (memory is not null && RestoreFocus(memory)) return; FocusInitial(); }

    // ---------------- Playback intent & Now Playing ----------------
    private void OpenNowPlayingFrom(MusicView origin, string focusKey)
    {
        _returnView = origin; _returnFocusKey = focusKey; ShowView(MusicView.NowPlaying);
    }
    private async Task PlayFromCollectionAsync(string handle, NeteaseTrack track, MusicView origin, string focusKey)
    {
        if (!_bridge.IsReady) { _shell.ShowToast(AppStrings.Get("tv.music.notConnected")); return; } var gen = ++_generation; _returnView = origin; _returnFocusKey = focusKey; ShowLoading(AppStrings.Get("tv.music.playingTarget", track.Name), origin, focusKey);
        try { var started = await _bridge.PlayCollectionAsync(handle, track.Id); if (gen != _generation || _disposed) return; _returnView = origin; _returnFocusKey = focusKey; ShowView(MusicView.NowPlaying); }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (gen == _generation && !_disposed) ShowError(AppStrings.Get("tv.music.play.failed", track.Name), error, () => { _ = PlayFromCollectionAsync(handle, track, origin, focusKey); }, origin, focusKey); }
    }

    private Grid BuildNowPlayingView()
    {
        var controls = new List<FrameworkElement> { _npPrevious, _npPlayPause, _npNext, _npQueue, _npMode, _npLike, _npVolumeDown, _npVolumeUp };
        RegisterZone(new TvZone("npControls", TvZoneKind.Horizontal, controls, onFocusChanged: i => { _npControlIndex = i; if (_view == MusicView.NowPlaying && !_drawerOpen) UpdateNowPlayingHint(); }));
        RegisterZone(new TvZone("npSeek", TvZoneKind.Horizontal, [_npSeek]));
        return _nowPlayingRoot;
    }
    private Button HeroButton(string text, string accessible, string style, double width, double height, double fontSize, Thickness margin)
    {
        var button = new Button { Content = text, Style = TvTheme.Style(this, style), Width = width, Height = height, FontSize = fontSize, Margin = margin, Padding = new Thickness(10, 0, 10, 0), FocusVisualStyle = null }; SetName(button, accessible); return button;
    }
    private void BuildNowPlayingUi()
    {
        _nowPlayingRoot.Background = new SolidColorBrush(Color.FromRgb(0x0A, 0x0A, 0x0D));
        // The cover colours the whole stage, then falls back into a quiet dark room. Every layer below
        // belongs to this one Now Playing surface; the lyrics are never framed as a second window.
        _npBackdrop = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.58, Effect = new BlurEffect { Radius = 112, KernelType = KernelType.Gaussian }, IsHitTestVisible = false }; RenderOptions.SetBitmapScalingMode(_npBackdrop, BitmapScalingMode.LowQuality); _nowPlayingRoot.Children.Add(_npBackdrop);
        var ambient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0.82) };
        ambient.GradientStops.Add(new GradientStop(Color.FromArgb(0xA6, 0x0A, 0x0A, 0x0D), 0)); ambient.GradientStops.Add(new GradientStop(Color.FromArgb(0xDE, 0x0A, 0x0A, 0x0D), 0.48)); ambient.GradientStops.Add(new GradientStop(Color.FromArgb(0xF7, 0x0A, 0x0A, 0x0D), 1));
        _nowPlayingRoot.Children.Add(new Border { Background = ambient, IsHitTestVisible = false });
        var footShade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        footShade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x08, 0x08, 0x0A), 0)); footShade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x08, 0x08, 0x0A), 0.68)); footShade.GradientStops.Add(new GradientStop(Color.FromArgb(0xAD, 0x08, 0x08, 0x0B), 1));
        _nowPlayingRoot.Children.Add(new Border { Background = footShade, IsHitTestVisible = false });

        var layout = new Grid { Margin = new Thickness(52, 27, 56, 22) }; layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(580) }); layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); _nowPlayingRoot.Children.Add(layout);

        // A record-wallet portrait rather than a square thumbnail: the artwork sits in a large on-stage vinyl.
        // This is ambient album art, built from native WPF shapes, and shares the room with the text column.
        var stage = new Grid { Width = 568, Height = 568, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var rimBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        rimBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x3B, 0x39, 0x43), 0)); rimBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x12, 0x12, 0x17), 0.48)); rimBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x28, 0x25, 0x2E), 0.78)); rimBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0D, 0x0D, 0x11), 1));
        var recordRim = new System.Windows.Shapes.Ellipse { Width = 560, Height = 560, Fill = rimBrush, Stroke = new SolidColorBrush(Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1.25, Effect = new DropShadowEffect { BlurRadius = 64, ShadowDepth = 16, Opacity = 0.72, Color = Colors.Black } }; stage.Children.Add(recordRim);
        var recordBrush = new RadialGradientBrush { Center = new Point(0.48, 0.46), GradientOrigin = new Point(0.32, 0.23), RadiusX = 0.78, RadiusY = 0.78 };
        recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x3A, 0x38, 0x43), 0)); recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x22, 0x21, 0x29), 0.22)); recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x16, 0x16, 0x1C), 0.5)); recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x1D, 0x1C, 0x24), 0.72)); recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0C, 0x0C, 0x10), 0.91)); recordBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x25, 0x23, 0x2B), 1));
        stage.Children.Add(new System.Windows.Shapes.Ellipse { Width = 550, Height = 550, Fill = recordBrush, IsHitTestVisible = false });
        for (var groove = 0; groove < 22; groove++)
        {
            var diameter = 386 + groove * 7.3; var alpha = (byte)(groove % 3 == 0 ? 32 : 18);
            stage.Children.Add(new System.Windows.Shapes.Ellipse { Width = diameter, Height = diameter, Stroke = new SolidColorBrush(Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1, IsHitTestVisible = false });
        }
        var glint = new LinearGradientBrush { StartPoint = new Point(0.12, 0.08), EndPoint = new Point(0.88, 0.92) };
        glint.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0)); glint.GradientStops.Add(new GradientStop(Color.FromArgb(0x17, 0xFF, 0xFF, 0xFF), 0.35)); glint.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.56)); glint.GradientStops.Add(new GradientStop(Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF), 0.88)); glint.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
        stage.Children.Add(new System.Windows.Shapes.Ellipse { Width = 544, Height = 544, Fill = glint, IsHitTestVisible = false });
        stage.Children.Add(new System.Windows.Shapes.Ellipse { Width = 364, Height = 364, Stroke = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1, IsHitTestVisible = false });
        var artFrame = new Border { Width = 344, Height = 344, CornerRadius = new CornerRadius(172), Background = Res("TvSurfaceAltBrush"), BorderBrush = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 3, Opacity = 0.58, Color = Colors.Black } };
        var artHost = new Grid { Clip = new EllipseGeometry(new Point(171, 171), 170.5, 170.5) }; _npArtwork = new Image { Stretch = Stretch.UniformToFill }; RenderOptions.SetBitmapScalingMode(_npArtwork, BitmapScalingMode.HighQuality); _npArtGlyph = Label("♪", 108, Res("TvTextMutedBrush")); _npArtGlyph.HorizontalAlignment = HorizontalAlignment.Center; _npArtGlyph.VerticalAlignment = VerticalAlignment.Center; artHost.Children.Add(_npArtGlyph); artHost.Children.Add(_npArtwork); artFrame.Child = artHost; stage.Children.Add(artFrame); layout.Children.Add(stage);

        _npChrome.Margin = new Thickness(60, 2, 0, 0); Grid.SetColumn(_npChrome, 1); layout.Children.Add(_npChrome); _npChrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); _npChrome.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); _npChrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); _npChrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); _npChrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 22) };
        _npStatus = Label(AppStrings.Get("tv.music.now.paused"), 18, Res("TvAccentBrush"), FontWeights.SemiBold); info.Children.Add(_npStatus);
        _npTitle = Label(string.Empty, 44, Res("TvTextBrush"), FontWeights.Bold, wrap: true); _npTitle.MaxHeight = 118; _npTitle.Margin = new Thickness(0, 7, 0, 0); _npTitle.TextTrimming = TextTrimming.CharacterEllipsis; info.Children.Add(_npTitle);
        _npArtist = Label(string.Empty, 26, Res("TvTextBrush"), FontWeights.SemiBold); _npArtist.Margin = new Thickness(0, 10, 0, 0); info.Children.Add(_npArtist);
        _npAlbum = Label(string.Empty, 20, Res("TvTextSecondaryBrush")); _npAlbum.Margin = new Thickness(0, 6, 0, 0); info.Children.Add(_npAlbum);
        _npContext = Label(string.Empty, 17, Res("TvTextMutedBrush")); _npContext.Margin = new Thickness(0, 5, 0, 0); info.Children.Add(_npContext); Grid.SetRow(info, 0); _npChrome.Children.Add(info);

        // The lyric column is open typography on the same surface as the track: no card, opaque fill,
        // outline, separate heading bar, or focus layer. It stays present for the whole Now Playing view.
        _npLyricsPanel = new Border { Width = 760, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0), Padding = new Thickness(0), ClipToBounds = true };
        AutomationProperties.SetName(_npLyricsPanel, AppStrings.Get("tv.music.lyrics.title"));
        _npLyricsList = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        _npLyricsScroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), CanContentScroll = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Content = _npLyricsList };
        var lyricFade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) }; lyricFade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0)); lyricFade.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.07)); lyricFade.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.9)); lyricFade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1)); _npLyricsScroll.OpacityMask = lyricFade;
        _npLyricsPanel.Child = _npLyricsScroll; Grid.SetRow(_npLyricsPanel, 1); _npChrome.Children.Add(_npLyricsPanel);
        var seekGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) }; seekGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); seekGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _npProgress = new ProgressBar { Style = TvTheme.Style(this, "TvProgressBar"), Height = 10, Minimum = 0, Maximum = 1000, Value = 0 }; seekGrid.Children.Add(_npProgress);
        var times = new Grid { Margin = new Thickness(0, 10, 0, 0) }; _npPosition = Label("00:00", 19, Res("TvTextSecondaryBrush"), FontWeights.SemiBold); _npDuration = Label("00:00", 19, Res("TvTextSecondaryBrush")); _npDuration.HorizontalAlignment = HorizontalAlignment.Right; times.Children.Add(_npPosition); times.Children.Add(_npDuration); Grid.SetRow(times, 1); seekGrid.Children.Add(times);
        _npSeek = new Button { Content = seekGrid, Style = TvTheme.Style(this, "TvRowButton"), Height = 92, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 18, 0, 0), FocusVisualStyle = null }; SetName(_npSeek, AppStrings.Get("tv.music.control.seek")); Grid.SetRow(_npSeek, 2); _npChrome.Children.Add(_npSeek);

        // The primary button's focused halo needs about 12 px on either side. Keep enough gutter for it
        // to grow into, not over, its neighbours while the whole row still fits the Now Playing column.
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _npPrevious = HeroButton(AppStrings.Get("tv.music.control.previous"), AppStrings.Get("tv.music.control.previous"), "TvChipButton", 104, 50, 17, new Thickness(0, 0, 14, 0));
        _npPlayPause = HeroButton(AppStrings.Get("tv.music.control.pause"), AppStrings.Get("tv.music.control.pause"), "TvPrimaryButton", 156, 58, 20, new Thickness(0, 0, 16, 0));
        _npNext = HeroButton(AppStrings.Get("tv.music.control.next"), AppStrings.Get("tv.music.control.next"), "TvChipButton", 104, 50, 17, new Thickness(0, 0, 12, 0));
        _npQueue = HeroButton(AppStrings.Get("tv.music.control.queue"), AppStrings.Get("tv.music.control.queue"), "TvChipButton", 116, 50, 17, new Thickness(0, 0, 12, 0));
        _npMode = HeroButton(ModeLabel("playCycle"), AppStrings.Get("tv.music.control.mode"), "TvChipButton", 144, 50, 17, new Thickness(0, 0, 10, 0));
        _npLike = HeroButton(AppStrings.Get("tv.music.control.like"), AppStrings.Get("tv.music.control.like"), "TvChipButton", 112, 50, 17, new Thickness(0, 0, 10, 0));
        _npVolumeDown = HeroButton(AppStrings.Get("tv.music.control.volumeDown"), AppStrings.Get("tv.music.control.volumeDown"), "TvChipButton", 108, 50, 17, new Thickness(0, 0, 10, 0));
        _npVolumeReadout = Label("—", 17, Res("TvTextSecondaryBrush"), FontWeights.SemiBold); _npVolumeReadout.Width = 64; _npVolumeReadout.TextAlignment = TextAlignment.Center; _npVolumeReadout.VerticalAlignment = VerticalAlignment.Center; _npVolumeReadout.ToolTip = AppStrings.Get("tv.music.volume.hint");
        _npVolumeUp = HeroButton(AppStrings.Get("tv.music.control.volumeUp"), AppStrings.Get("tv.music.control.volumeUp"), "TvChipButton", 108, 50, 17, new Thickness(0, 0, 0, 0));
        _npPrevious.Click += async (_, _) => await _shell.SkipMusicAsync(-1); _npNext.Click += async (_, _) => await _shell.SkipMusicAsync(1); _npPlayPause.Click += (_, _) => _shell.ToggleMusicPlayback(); _npQueue.Click += (_, _) => _ = OpenQueueAsync();
        _npMode.Click += (_, _) => _ = CycleModeAsync(); _npLike.Click += (_, _) => _ = ToggleLikedAsync(); _npVolumeDown.Click += (_, _) => _ = AdjustVolumeAsync(-0.05); _npVolumeUp.Click += (_, _) => _ = AdjustVolumeAsync(0.05);
        _npVolumeDown.ToolTip = AppStrings.Get("tv.music.volume.hint"); _npVolumeUp.ToolTip = AppStrings.Get("tv.music.volume.hint");
        controls.Children.Add(_npPrevious); controls.Children.Add(_npPlayPause); controls.Children.Add(_npNext); controls.Children.Add(_npQueue); controls.Children.Add(_npMode); controls.Children.Add(_npLike); controls.Children.Add(_npVolumeDown); controls.Children.Add(_npVolumeReadout); controls.Children.Add(_npVolumeUp); Grid.SetRow(controls, 3); _npChrome.Children.Add(controls);
        _npHint = Label(AppStrings.Get("tv.music.now.hint"), 16, Res("TvTextMutedBrush")); _npHint.Margin = new Thickness(2, 14, 0, 0); _npHint.TextTrimming = TextTrimming.None; Grid.SetRow(_npHint, 4); _npChrome.Children.Add(_npHint);

        _npDrawer = new Border { Width = 740, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch, Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x15, 0x15, 0x1B)), BorderBrush = Res("TvBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18, 0, 0, 18), Padding = new Thickness(34, 34, 26, 26), Visibility = Visibility.Collapsed, Effect = new DropShadowEffect { BlurRadius = 46, ShadowDepth = 0, Opacity = 0.7 } };
        var drawerGrid = new Grid(); drawerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); drawerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); drawerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); _npDrawerTitle = Label(AppStrings.Get("tv.music.queue.title"), 32, Res("TvTextBrush"), FontWeights.SemiBold); drawerGrid.Children.Add(_npDrawerTitle);
        _npDrawerSubtitle = Label(string.Empty, 17, Res("TvTextSecondaryBrush")); _npDrawerSubtitle.Margin = new Thickness(0, 7, 0, 0); Grid.SetRow(_npDrawerSubtitle, 1); drawerGrid.Children.Add(_npDrawerSubtitle);
        _npDrawerScroll = new ScrollViewer { Style = TvTheme.Style(this, "TvVerticalScrollViewerStyle"), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _npDrawerList, Margin = new Thickness(0, 18, 0, 0) }; Grid.SetRow(_npDrawerScroll, 2); drawerGrid.Children.Add(_npDrawerScroll); _npDrawer.Child = drawerGrid; _nowPlayingRoot.Children.Add(_npDrawer);
    }
    private void UpdateNowPlayingHint()
    {
        if (_npHint is null) return; _npHint.Text = AppStrings.Get(_view == MusicView.NowPlaying && ActiveZone?.Id == "npSeek" ? "tv.music.seek.hint" : "tv.music.now.hint");
    }
    private void UpdateNowPlayingDisplay()
    {
        if (_disposed) return; var snapshot = _bridge.Snapshot; var track = snapshot?.Track;
        if (snapshot is null)
        {
            if (_artTrackId is not null) { _artTrackId = null; _artTicket++; _npArtwork.Source = null; _npBackdrop.Source = null; _npArtGlyph.Visibility = Visibility.Visible; }
            _npTitle.Text = AppStrings.Get("tv.music.now.none"); _npArtist.Text = string.Empty; _npAlbum.Text = string.Empty; _npContext.Text = string.Empty; _npStatus.Text = _bridge.IsReady ? AppStrings.Get("tv.music.now.noTrack") : AppStrings.Get("tv.music.notConnected"); _npPosition.Text = "00:00"; _npDuration.Text = "00:00"; _npProgress.Value = 0; _npPlayPause.Content = AppStrings.Get("tv.music.control.play"); _seekPreviewMs = null; ResetLyricState(); UpdateNowPlayingControls(snapshot, null); return;
        }
        _npTitle.Text = track?.Name ?? AppStrings.Get("tv.music.now.none"); _npArtist.Text = track?.ArtistLine ?? string.Empty; _npAlbum.Text = track?.Album.Name ?? string.Empty;
        var contextParts = new List<string>(); if (!string.IsNullOrWhiteSpace(snapshot.Context?.Title)) contextParts.Add(AppStrings.Get("tv.music.now.source", snapshot.Context.Title)); if (snapshot.Queue is { Total: > 0 } range && range.Index >= 0) contextParts.Add(AppStrings.Get("tv.music.now.contextQueue", range.Index + 1, range.Total)); _npContext.Text = string.Join("  ·  ", contextParts);
        var phase = snapshot.Phase; var position = snapshot.Progress?.PositionMs ?? 0; var duration = track?.DurationMs ?? 0; if (phase == "playing") position += Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - snapshot.ObservedAt); if (duration > 0) position = Math.Min(duration, Math.Max(0, position));
        var shown = _seekPreviewMs.HasValue && track is not null ? Math.Clamp(_seekPreviewMs.Value, 0, Math.Max(0, duration)) : position;
        _npPosition.Text = FormatTime(shown); _npDuration.Text = FormatTime(duration); _npProgress.Value = duration > 0 ? shown * 1000.0 / duration : 0; _npPosition.Foreground = Res(_seekPreviewMs.HasValue ? "TvAccentBrush" : "TvTextSecondaryBrush");
        var actionName = AppStrings.Get(phase is "paused" or "idle" ? "tv.music.control.play" : "tv.music.control.pause"); _npPlayPause.Content = actionName;
        var connected = _bridge.IsReady; _npStatus.Text = !connected ? AppStrings.Get("tv.music.now.disconnected") : phase switch { "playing" => AppStrings.Get("tv.music.now.playing"), "buffering" or "loading" => AppStrings.Get("tv.music.now.buffering"), "paused" => AppStrings.Get("tv.music.now.paused"), "idle" => AppStrings.Get("tv.music.now.idle"), _ => AppStrings.Get("tv.music.now.unknown") };
        if (track is null && _artTrackId is not null) { _artTrackId = null; _artTicket++; _npArtwork.Source = null; _npBackdrop.Source = null; _npArtGlyph.Visibility = Visibility.Visible; }
        else if (track is not null && _artTrackId != track.Id) { _artTrackId = track.Id; var ticket = ++_artTicket; _npArtwork.Source = null; _npBackdrop.Source = null; _npArtGlyph.Visibility = Visibility.Visible; _ = LoadNowPlayingArtworkAsync(track.CoverUrl, ticket); }
        if (track is null || phase == "idle") { _seekPreviewMs = null; _lyricTrackId = null; _lyricTicket++; ResetLyricState(); }
        else
        {
            if (_lyricTrackId != track.Id) { _lyricTrackId = track.Id; _seekPreviewMs = null; _lyrics = null; _lyricLoading = false; _lyricError = false; _lyricViews.Clear(); _activeLyricIndex = -2; EnsureLyrics(track.Id, false); }
            UpdateInlineLyrics((long)Math.Max(0, position));
        }
        UpdateNowPlayingControls(snapshot, track); UpdateNowPlayingHint();
    }

    private void ResetLyricState()
    {
        _lyrics = null; _lyricLoading = false; _lyricError = false; _lyricViews.Clear(); _activeLyricIndex = -2; StopLyricScrollAnimation();
        if (_npLyricsList is not null) RefreshLyricsPanel(_bridge.Snapshot?.Track);
    }
    private void EnsureLyrics(string trackId, bool force)
    {
        if (!force && _lyricCache.TryGetValue(trackId, out var cached))
        {
            _lyrics = cached; _lyricLoading = false; _lyricError = false; _activeLyricIndex = -2;
            if (_view == MusicView.NowPlaying) RefreshLyricsPanel(_bridge.Snapshot?.Track);
            return;
        }
        if (!_bridge.IsReady || (!force && _lyricFailed.Contains(trackId)))
        {
            _lyricLoading = false; _lyricError = true;
            if (_view == MusicView.NowPlaying) RefreshLyricsPanel(_bridge.Snapshot?.Track);
            return;
        }
        if (force) _lyricFailed.Remove(trackId); _lyricLoading = true; _lyricError = false; var ticket = ++_lyricTicket;
        if (_view == MusicView.NowPlaying) RefreshLyricsPanel(_bridge.Snapshot?.Track);
        _ = FetchLyricsAsync(trackId, ticket);
    }
    private async Task FetchLyricsAsync(string trackId, int ticket)
    {
        try
        {
            var lyrics = await _bridge.GetLyricsAsync(); if (_disposed || ticket != _lyricTicket || _lyricTrackId != trackId) return; if (lyrics.TrackId != trackId) throw new InvalidOperationException("歌词曲目与当前播放不一致");
            _lyrics = lyrics; _lyricLoading = false; _lyricError = false; _activeLyricIndex = -2; if (_lyricCache.Count >= 24) _lyricCache.Remove(_lyricCache.Keys.First()); _lyricCache[trackId] = lyrics; if (_view == MusicView.NowPlaying) RefreshLyricsPanel(_bridge.Snapshot?.Track); UpdateNowPlayingDisplay();
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        {
            if (_disposed || ticket != _lyricTicket) return; _lyricLoading = false; _lyricError = true; _lyricFailed.Add(trackId); if (_view == MusicView.NowPlaying) RefreshLyricsPanel(_bridge.Snapshot?.Track);
        }
    }
    private static int FindLyricIndex(NeteaseLyrics lyrics, long positionMs)
    {
        var result = 0; for (var i = 0; i < lyrics.Lines.Count; i++) { if (lyrics.Lines[i].TimeMs <= positionMs) result = i; else break; } return result;
    }
    private void RefreshLyricsPanel(NeteaseTrack? track)
    {
        if (_npLyricsList is null) return; _npLyricsList.Children.Clear(); _lyricViews.Clear(); _activeLyricIndex = -2; StopLyricScrollAnimation(); _npLyricsScroll.ScrollToTop();
        if (_lyricLoading || _lyricError || _lyrics is null || _lyrics.Lines.Count == 0)
        {
            var message = _lyricLoading ? AppStrings.Get("tv.music.lyrics.loading") : _lyricError ? AppStrings.Get("tv.music.lyrics.unavailable") : AppStrings.Get("tv.music.lyrics.empty");
            _npLyricsList.Children.Add(new Border { Padding = new Thickness(2, 54, 0, 0), Child = Label(message, 24, Res("TvTextSecondaryBrush"), wrap: true) }); return;
        }
        _npLyricsList.Children.Add(new Border { Height = LyricTopBreathingRoom, IsHitTestVisible = false });
        foreach (var line in _lyrics.Lines)
        {
            var main = new TextBlock { Text = line.Text, FontSize = 26, FontWeight = FontWeights.Normal, Foreground = Res("TvTextSecondaryBrush"), TextWrapping = TextWrapping.Wrap, LineHeight = 39 };
            var content = new StackPanel(); content.Children.Add(main); TextBlock? translation = null;
            if (!string.IsNullOrWhiteSpace(line.Translation))
            {
                translation = new TextBlock { Text = line.Translation, FontSize = 19, Foreground = Res("TvTextMutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), LineHeight = 29 }; content.Children.Add(translation);
            }
            // A lyric row is only text. There is deliberately no selection chip, card, or painted row background.
            var row = new Border { Child = content, Background = Brushes.Transparent, CornerRadius = new CornerRadius(0), Padding = new Thickness(2, 12, 0, 12), Opacity = 0.16 }; _npLyricsList.Children.Add(row); _lyricViews.Add((line, row, main, translation));
        }
        _npLyricsList.Children.Add(new Border { Height = LyricTopBreathingRoom, IsHitTestVisible = false });
        UpdateInlineLyrics(EffectiveNowPlayingPosition(_bridge.Snapshot));
    }
    private static long EffectiveNowPlayingPosition(NeteasePlaybackSnapshot? snapshot)
    {
        if (snapshot is null) return 0; var pos = snapshot.Progress?.PositionMs ?? 0; if (snapshot.Phase == "playing") pos += Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - snapshot.ObservedAt); var duration = snapshot.Track?.DurationMs ?? 0; return duration > 0 ? Math.Clamp(pos, 0, duration) : Math.Max(0, pos);
    }
    private void UpdateInlineLyrics(long positionMs)
    {
        if (_lyrics is null || _lyricViews.Count == 0) return; UpdateFullLyricsHighlight(FindLyricIndex(_lyrics, positionMs));
    }
    private void UpdateFullLyricsHighlight(int index)
    {
        if (index < 0 || index >= _lyricViews.Count) return; var changed = _activeLyricIndex != index; _activeLyricIndex = index;
        for (var i = 0; i < _lyricViews.Count; i++)
        {
            var active = i == index; var view = _lyricViews[i];
            // Keep the poem on the same surface at every beat. Distance dims neighbouring lines continuously;
            // only size, weight and a white foreground move to the current line. Never draw a selection card.
            view.Row.Opacity = active ? 1d : Math.Max(0.16, Math.Pow(0.76, Math.Abs(i - index))); view.Row.Background = Brushes.Transparent;
            view.Main.Foreground = Res(active ? "TvTextBrush" : "TvTextSecondaryBrush"); view.Main.FontSize = active ? 33 : 26; view.Main.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal; view.Main.LineHeight = active ? 50 : 39;
            if (view.Translation is not null) { view.Translation.Foreground = Res(active ? "TvTextBrush" : "TvTextMutedBrush"); view.Translation.FontSize = active ? 21 : 19; view.Translation.LineHeight = active ? 32 : 29; }
        }
        if (changed && _view == MusicView.NowPlaying) _ = Dispatcher.BeginInvoke(new Action(() => ScrollLyricIntoView(index)), DispatcherPriority.Loaded);
    }
    private void ScrollLyricIntoView(int index)
    {
        if (_disposed || _view != MusicView.NowPlaying || index < 0 || index >= _lyricViews.Count) return;
        try
        {
            var top = _lyricViews[index].Row.TranslatePoint(new Point(0, 0), _npLyricsList).Y; var viewport = _npLyricsScroll.ViewportHeight; if (viewport <= 0) return;
            // Reading stays on the lower half of the open column, with room for what is being sung next.
            var anchor = Math.Clamp(viewport * 0.46, 210, LyricViewportFocus); var target = Math.Max(0, top - anchor); _lyricScrollTarget = target;
            var from = _npLyricsScroll.VerticalOffset; BeginAnimation(LyricScrollOffsetProperty, null); SetCurrentValue(LyricScrollOffsetProperty, from);
            BeginAnimation(LyricScrollOffsetProperty, new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        catch (InvalidOperationException) { }
    }
    private void StopLyricScrollAnimation()
    {
        BeginAnimation(LyricScrollOffsetProperty, null); SetCurrentValue(LyricScrollOffsetProperty, _npLyricsScroll?.VerticalOffset ?? 0);
    }
    private async Task CycleModeAsync()
    {
        if (_controlBusy) return; var snapshot = _bridge.Snapshot; var current = SupportedMode(snapshot?.Mode); if (!_bridge.IsReady || snapshot?.Track is null || snapshot.Phase == "idle" || current.Length == 0) return; var next = NextMode(current); if (next == current) return; _controlBusy = true; UpdateNowPlayingControls(snapshot, snapshot.Track);
        try { await _bridge.SetModeAsync(next); } catch (Exception error) { if (!_disposed) _shell.ShowToast(error is NeteaseBridgeException ? error.Message : AppStrings.Get("tv.music.actionFailed")); } finally { _controlBusy = false; if (!_disposed) { UpdateNowPlayingDisplay(); } }
    }
    private async Task ToggleLikedAsync()
    {
        if (_controlBusy) return; var snapshot = _bridge.Snapshot; if (!_bridge.IsReady || snapshot?.Track is null || snapshot.Phase == "idle" || snapshot.Liked is not bool liked) return; _controlBusy = true; UpdateNowPlayingControls(snapshot, snapshot.Track);
        try { await _bridge.SetLikedAsync(!liked); } catch (Exception error) { if (!_disposed) _shell.ShowToast(error is NeteaseBridgeException ? error.Message : AppStrings.Get("tv.music.actionFailed")); } finally { _controlBusy = false; if (!_disposed) { UpdateNowPlayingDisplay(); } }
    }
    private async Task AdjustVolumeAsync(double delta)
    {
        if (_controlBusy) return; var snapshot = _bridge.Snapshot; if (!_bridge.IsReady || snapshot?.Track is null || snapshot.Phase == "idle" || snapshot.Volume is not double volume) return; var target = Math.Round(Math.Clamp(volume + delta, 0, 1), 2); if (Math.Abs(target - volume) < 0.001) return; _controlBusy = true; UpdateNowPlayingControls(snapshot, snapshot.Track);
        try { await _bridge.SetVolumeAsync(target); } catch (Exception error) { if (!_disposed) _shell.ShowToast(error is NeteaseBridgeException ? error.Message : AppStrings.Get("tv.music.actionFailed")); } finally { _controlBusy = false; if (!_disposed) { UpdateNowPlayingDisplay(); } }
    }
    private void AdjustSeekPreview(int direction)
    {
        if (_seekBusy || _seekPreviewMs.HasValue && _seekBusy) return; var snapshot = _bridge.Snapshot; var duration = snapshot?.Track?.DurationMs ?? 0; if (!_bridge.IsReady || snapshot?.Track is null || snapshot.Phase == "idle" || snapshot.Progress is null || duration <= 0) return; var max = Math.Max(0, duration - 300); var start = _seekPreviewMs ?? EffectiveNowPlayingPosition(snapshot); _seekPreviewMs = Math.Clamp(start + direction * 5000L, 0, max); UpdateNowPlayingDisplay();
    }
    private void CancelSeekPreview() { if (_seekPreviewMs.HasValue && !_seekBusy) { _seekPreviewMs = null; UpdateNowPlayingDisplay(); } }
    private async Task CommitSeekAsync()
    {
        if (_seekBusy || _seekPreviewMs is not long target) return; var snapshot = _bridge.Snapshot; if (!_bridge.IsReady || snapshot?.Track is null) { _seekPreviewMs = null; UpdateNowPlayingDisplay(); return; } _seekBusy = true; UpdateNowPlayingControls(snapshot, snapshot.Track);
        try { await _bridge.SeekAsync(target); } catch (Exception error) { if (!_disposed) _shell.ShowToast(error is NeteaseBridgeException ? error.Message : AppStrings.Get("tv.music.actionFailed")); } finally { _seekBusy = false; _seekPreviewMs = null; if (!_disposed) { UpdateNowPlayingDisplay(); } }
    }
    private void UpdateNowPlayingControls(NeteasePlaybackSnapshot? snapshot, NeteaseTrack? track)
    {
        var connected = _bridge.IsReady; var hasTrack = connected && snapshot is not null && track is not null && snapshot.Phase != "idle"; var ready = hasTrack;
        _npPrevious.IsEnabled = ready && snapshot?.Queue?.CanGoPrevious == true; _npNext.IsEnabled = ready && snapshot?.Queue?.CanGoNext == true; _npPlayPause.IsEnabled = ready; _npQueue.IsEnabled = ready && (snapshot?.Queue?.Total ?? 0) > 0;
        var mode = SupportedMode(snapshot?.Mode); var roam = IsPrivateRoamMode(snapshot?.Mode); _npMode.IsEnabled = ready && mode.Length > 0 && !roam && snapshot?.Phase != "idle"; _npMode.Content = ModeLabel(snapshot?.Mode); _npMode.Tag = ready && (roam || (mode.Length > 0 && mode != "playCycle")) ? "active" : null; SetName(_npMode, AppStrings.Get("tv.music.control.mode") + " · " + ModeLabel(snapshot?.Mode));
        var liked = snapshot?.Liked == true; _npLike.IsEnabled = ready && snapshot?.Liked is not null && snapshot?.Phase != "idle"; _npLike.Content = (liked ? "♥ " : "♡ ") + AppStrings.Get(liked ? "tv.music.control.liked" : "tv.music.control.like"); _npLike.Tag = liked && hasTrack ? "active" : null; var likeState = AppStrings.Get(liked ? "tv.music.like.yes" : "tv.music.like.no"); SetName(_npLike, track is null ? AppStrings.Get("tv.music.control.like") : AppStrings.Get("tv.music.like.accessible", track.Name, likeState));
        _npVolumeDown.IsEnabled = ready && snapshot?.Volume is > 0 and double && snapshot.Phase != "idle"; _npVolumeUp.IsEnabled = ready && snapshot?.Volume is < 1 and double && snapshot.Phase != "idle";
        if (snapshot?.Volume is double volume && snapshot.Phase != "idle") { var shown = (int)Math.Round(Math.Clamp(volume, 0, 1) * 100); _npVolumeReadout.Text = FormatPercent(volume); SetName(_npVolumeUp, AppStrings.Get("tv.music.volume.accessible", shown)); } else { _npVolumeReadout.Text = AppStrings.Get("tv.music.volume.unknown"); }
        _npSeek.IsEnabled = ready && snapshot?.Progress is not null && snapshot.Phase != "idle"; var duration = track?.DurationMs ?? 0; var current = _seekPreviewMs ?? EffectiveNowPlayingPosition(snapshot); _npSeek.IsEnabled = _npSeek.IsEnabled && duration > 0; SetName(_npSeek, AppStrings.Get("tv.music.seek.accessible", FormatTime(current), FormatTime(duration)));
        SetName(_npPrevious, AppStrings.Get("tv.music.control.previous")); SetName(_npNext, AppStrings.Get("tv.music.control.next")); SetName(_npPlayPause, AppStrings.Get("tv.music.control.playPause") + " · " + _npPlayPause.Content); SetName(_npQueue, AppStrings.Get("tv.music.control.queue")); SetName(_npVolumeDown, AppStrings.Get("tv.music.control.volumeDown")); SetName(_npVolumeUp, AppStrings.Get("tv.music.control.volumeUp"));
    }
    private void _npConnectionDependent(bool enabled) => UpdateNowPlayingControls(_bridge.Snapshot, _bridge.Snapshot?.Track);
    private async Task LoadNowPlayingArtworkAsync(string? url, int ticket)
    {
        var source = await _artwork.LoadAsync(url); if (_disposed || ticket != _artTicket || source is null) return; _npArtwork.Source = source; _npBackdrop.Source = source; _npArtGlyph.Visibility = Visibility.Collapsed;
    }

    private async Task OpenQueueAsync()
    {
        if (!_bridge.IsReady || _queueBusy || _drawerOpen || _view != MusicView.NowPlaying) return; var snapshot = _bridge.Snapshot; if (snapshot?.Track is null || (snapshot.Queue?.Total ?? 0) <= 0) { _shell.ShowToast(AppStrings.Get("tv.music.noCurrent")); return; } _queueBusy = true; _queueTracks.Clear();
        try
        {
            var offset = Math.Max(0, (snapshot.Queue?.Index ?? 0) - 3); var page = await _bridge.GetQueuePageAsync(offset, 80); if (_disposed || _view != MusicView.NowPlaying) return; _queueTracks.AddRange(page.Tracks); _queueOffset = page.Offset; _queueNextOffset = page.NextOffset; _queueTotal = page.Total; _queueCurrentIndex = page.CurrentIndex; _queueBusy = false; BuildQueueDrawer(snapshot.Track?.Id); _npDrawer.Visibility = Visibility.Visible; _drawerOpen = true;
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { if (!_disposed) _shell.ShowToast(UserMessage(error)); }
        finally { _queueBusy = false; }
    }
    private void BuildQueueDrawer(string? focusTrackId = null)
    {
        _npDrawerList.Children.Clear(); var buttons = new List<FrameworkElement>(); _npDrawerTitle.Text = AppStrings.Get("tv.music.queue.titleWithCount", _queueTotal); _npDrawerSubtitle.Text = _queueCurrentIndex >= 0 ? AppStrings.Get("tv.music.queue.subtitle", _queueCurrentIndex + 1, _queueTotal) : string.Empty;
        if (_queueOffset > 0)
        {
            var earlier = new Button { Content = AppStrings.Get("tv.music.action.loadEarlier"), Style = TvTheme.Style(this, "TvChipButton"), Height = 48, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12), FocusVisualStyle = null }; SetName(earlier, AppStrings.Get("tv.music.action.loadEarlier")); earlier.Click += async (_, _) => await LoadQueuePageAsync(true); buttons.Add(earlier); _npDrawerList.Children.Add(earlier);
        }
        foreach (var track in _queueTracks)
        {
            var original = track; var expanded = new NeteaseTrack(track.Id, track.Name, track.Artists, track.ArtistLine, new NeteaseAlbum(string.Empty, track.AlbumName, track.CoverUrl), track.DurationMs, track.CoverUrl); var content = TrackRowContent(expanded, track.QueueIndex + 1); var button = RowButton(content, AppStrings.Get("tv.music.queue.item", track.Name, track.ArtistLine), () => { _ = JumpInQueueAsync(original.Id); }, 84); button.Margin = new Thickness(0, 0, 0, 8); buttons.Add(button); _npDrawerList.Children.Add(button);
        }
        if (_queueNextOffset < _queueTotal)
        {
            var more = new Button { Content = _queueBusy ? AppStrings.Get("tv.music.action.loading") : AppStrings.Get("tv.music.action.loadMore"), Style = TvTheme.Style(this, "TvChipButton"), Height = 48, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), FocusVisualStyle = null }; SetName(more, AppStrings.Get("tv.music.action.loadMore")); more.Click += async (_, _) => await LoadQueuePageAsync(false); buttons.Add(more); _npDrawerList.Children.Add(more);
        }
        if (_queueTracks.Count == 0) _npDrawerList.Children.Add(Label(AppStrings.Get("tv.music.empty"), 22, Res("TvTextMutedBrush")));
        foreach (var old in Zones.Where(zone => zone.Id == "npQueue").ToList()) UnregisterZone(old); if (buttons.Count > 0) RegisterZone(new TvZone("npQueue", TvZoneKind.Vertical, buttons));
        if (focusTrackId is not null) { var index = _queueTracks.FindIndex(item => item.Id == focusTrackId); if (index >= 0) { var zone = Zones.FirstOrDefault(item => item.Id == "npQueue"); if (zone is not null) FocusZone(zone, index + (_queueOffset > 0 ? 1 : 0)); } }
    }
    private async Task LoadQueuePageAsync(bool earlier)
    {
        if (_queueBusy || !_drawerOpen || !_bridge.IsReady) return; _queueBusy = true; var requestOffset = earlier ? Math.Max(0, _queueOffset - 60) : _queueNextOffset;
        try
        {
            var page = await _bridge.GetQueuePageAsync(requestOffset, earlier ? Math.Max(1, _queueOffset - requestOffset) : 80); if (_disposed || !_drawerOpen || _view != MusicView.NowPlaying) return; var firstId = page.Tracks.Count > 0 ? page.Tracks[0].Id : null; if (earlier) { _queueTracks.InsertRange(0, page.Tracks); _queueOffset = page.Offset; } else { _queueTracks.AddRange(page.Tracks); _queueNextOffset = page.NextOffset; } _queueTotal = page.Total; _queueCurrentIndex = page.CurrentIndex; _queueBusy = false; BuildQueueDrawer(firstId);
        }
        catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { _queueBusy = false; if (!_disposed) _shell.ShowToast(UserMessage(error)); }
        finally { _queueBusy = false; }
    }
    private async Task JumpInQueueAsync(string trackId)
    {
        if (_queueBusy) return; _queueBusy = true; try { await _bridge.PlayInQueueAsync(trackId); if (!_disposed && _view == MusicView.NowPlaying) { _drawerOpen = false; _npDrawer.Visibility = Visibility.Collapsed; UpdateNowPlayingDisplay(); CloseQueueFocus(); } } catch (Exception error) when (error is NeteaseBridgeException or InvalidOperationException) { _shell.ShowToast(UserMessage(error)); } finally { _queueBusy = false; }
    }
    private void CloseQueueFocus() { _drawerOpen = false; _npDrawer.Visibility = Visibility.Collapsed; var control = Zones.FirstOrDefault(z => z.Id == "npControls"); if (control is not null) FocusZone(control, Math.Clamp(_npControlIndex, 0, control.Items.Count - 1)); }
    private void LeaveNowPlaying() { _drawerOpen = false; _npDrawer.Visibility = Visibility.Collapsed; ShowView(_returnView, _returnFocusKey); }
    protected override bool OnMoveOutOfZone(TvInputAction direction)
    {
        if (_view == MusicView.Hub) return MoveHubOutOfZone(direction);
        if (_view == MusicView.NowPlaying && !_drawerOpen)
        {
            if (ActiveZone?.Id == "npControls" && direction == TvInputAction.Up) { _seekPreviewMs = null; var seek = Zones.FirstOrDefault(z => z.Id == "npSeek"); if (seek is not null) { FocusZone(seek, 0); UpdateNowPlayingDisplay(); return true; } }
            if (ActiveZone?.Id == "npSeek" && direction == TvInputAction.Down) { _seekPreviewMs = null; var controls = Zones.FirstOrDefault(z => z.Id == "npControls"); if (controls is not null) { FocusZone(controls, Math.Clamp(_npControlIndex, 0, controls.Items.Count - 1)); UpdateNowPlayingDisplay(); return true; } }
            if (ActiveZone?.Id == "npControls" && direction == TvInputAction.Down) { _ = OpenQueueAsync(); return true; }
        }
        if (_view == MusicView.Playlists)
        {
            var grid = Zones.FirstOrDefault(z => z.Id == "playlists"); var filters = Zones.FirstOrDefault(z => z.Id == "playlistsFilter");
            if (ActiveZone?.Id == "playlistsFilter" && direction == TvInputAction.Down && grid is not null) { _playlistsIndex = 0; FocusZone(grid, 0); return true; }
            if (ActiveZone?.Id == "playlists" && direction == TvInputAction.Up && ActiveIndex < _playlistColumns && filters is not null) { FocusZone(filters, Math.Clamp(_playlistFilter, 0, filters.Items.Count - 1)); return true; }
        }
        if (_view == MusicView.Search && ActiveZone?.Id == "searchActions" && direction == TvInputAction.Up) { if (_searchKeyZone is not null) { FocusZone(_searchKeyZone, Math.Max(0, _searchKeys.Count - KeyboardRows[^1].Length)); return true; } }
        return false;
    }
    public override bool HandleAction(TvInputAction action)
    {
        if (_view == MusicView.NowPlaying)
        {
            if (action == TvInputAction.Back) return HandleBack();
            if (_drawerOpen)
            {
                if (action == TvInputAction.Left) { CloseQueueFocus(); return true; }
                if (action == TvInputAction.Up && ActiveZone?.Id == "npQueue" && ActiveIndex == 0) return true;
                if (action == TvInputAction.Down && ActiveZone?.Id == "npQueue" && ActiveIndex >= ActiveZone.Items.Count - 1) return true;
                if (action is TvInputAction.PlayPause or TvInputAction.NextEpisode or TvInputAction.PrevEpisode) return base.HandleAction(action);
                return base.HandleAction(action);
            }
            if (ActiveZone?.Id == "npSeek")
            {
                if (action == TvInputAction.Left) { AdjustSeekPreview(-1); return true; }
                if (action == TvInputAction.Right) { AdjustSeekPreview(1); return true; }
                if (action == TvInputAction.Select) { _ = CommitSeekAsync(); return true; }
            }
            if (action is TvInputAction.PlayPause or TvInputAction.NextEpisode or TvInputAction.PrevEpisode) return base.HandleAction(action);
        }
        return base.HandleAction(action);
    }
    public override bool HandleBack()
    {
        if (_view == MusicView.Hub) return false;
        _generation++;
        if (_view == MusicView.NowPlaying)
        {
            if (_drawerOpen) { CloseQueueFocus(); return true; }
            LeaveNowPlaying(); return true;
        }
        if (_view == MusicView.Search) { ShowView(MusicView.Hub, _hubFocusKey); return true; }
        if (_view == MusicView.SearchResults) { ShowView(MusicView.Search); return true; }
        if (_view == MusicView.PlaylistDetail) { if (_playlistFromHub) ShowView(MusicView.Hub, _playlistReturnFocus ?? _hubFocusKey); else ShowView(MusicView.Playlists, $"playlists:{_playlistsIndex}"); return true; }
        if (_view == MusicView.Loading || _view == MusicView.Error) { GoBackFromState(); return true; }
        GoBackToHub(); return true;
    }
    public override bool HandleMenu()
    {
        if (_view != MusicView.NowPlaying) return false;
        if (_drawerOpen) CloseQueueFocus(); else _ = OpenQueueAsync();
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _generation++; _lyricTicket++; _progressTimer.Stop(); _bridge.ConnectionChanged -= Bridge_ConnectionChanged; _bridge.PlaybackChanged -= Bridge_PlaybackChanged; _artwork.Dispose(); ClearZones(); PresentationChanged = null; GC.SuppressFinalize(this);
    }
}
