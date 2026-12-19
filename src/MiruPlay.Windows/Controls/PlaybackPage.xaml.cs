using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Controls;

public sealed class PlaybackSeekEventArgs(long value, bool isAbsolute) : EventArgs
{
    public long Value { get; } = value;
    public bool IsAbsolute { get; } = isAbsolute;
}

public sealed class PlaybackTrackEventArgs(int? trackId) : EventArgs
{
    public int? TrackId { get; } = trackId;
}

public sealed class PlaybackEpisodeEventArgs(LibraryEpisode episode) : EventArgs
{
    public LibraryEpisode Episode { get; } = episode;
}

public sealed class PlaybackInputEventArgs(PlaybackInputCommand command) : EventArgs
{
    public PlaybackInputCommand Command { get; } = command;
}

public sealed class PlaybackPageActionEventArgs(PlaybackPageAction action) : EventArgs
{
    public PlaybackPageAction Action { get; } = action;
}

public partial class PlaybackPage : UserControl
{
    private static readonly PlaybackSubtitleOption NoSubtitles = new(null, AppStrings.Get("player.noSubs"));
    private static readonly TimeSpan VolumePendingGrace = TimeSpan.FromSeconds(2);
    private readonly DispatcherTimer _chromeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly Stopwatch _activity = Stopwatch.StartNew();
    private readonly Stopwatch _seekPendingAge = new();
    private readonly Stopwatch _volumePendingAge = new();
    private readonly PlaybackPointerArbiter _pointerArbiter = new();
    private readonly PlaybackWheelAccumulator _wheelAccumulator = new();
    private PlaybackPageViewState? _state;
    private LibrarySeries? _series;
    private LibraryEpisode? _episode;
    private MpvPlaybackQueue? _queue;
    private PlaybackSeekState _seek = PlaybackSeekState.Initial(0);
    private long _durationMs;
    private bool _isPresenting;
    private bool _drawerAllowed = true;
    private bool _chromeVisible;
    private bool _pointerOverChrome;
    private bool _pointerPressedOnChrome;
    private bool _keyboardNavigating;
    private bool _volumeDragging;
    private double? _volumePendingTarget;
    private bool _windowActive = true;
    private (double X, double Y, bool LeftButtonDown)? _lastNativePointer;
    private Window? _hostWindow;
    private long _requestId;

    public PlaybackPage()
    {
        InitializeComponent();
        _chromeTimer.Tick += ChromeTimer_Tick;
        _osdTimer.Tick += OsdTimer_Tick;
        Timeline.ValueChanged += Timeline_ValueChanged;
        Timeline.LostMouseCapture += Timeline_LostMouseCapture;
        VolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        OverflowVolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        VolumeSlider.PreviewMouseLeftButtonDown += VolumeSlider_PreviewMouseLeftButtonDown;
        OverflowVolumeSlider.PreviewMouseLeftButtonDown += VolumeSlider_PreviewMouseLeftButtonDown;
        MpvHost.PointerMoved += MpvHost_PointerMoved;
        MpvHost.PointerLeft += MpvHost_PointerLeft;
        MpvHost.PointerWheel += MpvHost_PointerWheel;
        MpvHost.PointerButtonChanged += MpvHost_PointerButtonChanged;
    }

    public MpvWindowHost VideoHost => MpvHost;

    public event EventHandler<PlaybackPageActionEventArgs>? ActionRequested;

    // Compatibility events remain until MainWindow moves to ActionRequested in the integration task.
    public event EventHandler? BackRequested;
    public event EventHandler? TogglePlaybackRequested;
    public event EventHandler? StopRequested;
    public event EventHandler<PlaybackSeekEventArgs>? SeekRequested;
    public event EventHandler? PreviousRequested;
    public event EventHandler? NextRequested;
    public event EventHandler<PlaybackEpisodeEventArgs>? EpisodeRequested;
    public event EventHandler<PlaybackTrackEventArgs>? AudioTrackRequested;
    public event EventHandler<PlaybackTrackEventArgs>? SubtitleTrackRequested;
    public event EventHandler? FullscreenRequested;
    public event EventHandler<PlaybackInputEventArgs>? InputActionRequested;
    public event EventHandler? RetryRequested;

    public void Present(PlaybackPageViewState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var episodeChanged = _state is null || !ReferenceEquals(_state.Episode, state.Episode);
        var durationMs = Math.Max(1, state.Transport.DurationMs);
        var durationChanged = Math.Abs(durationMs - _durationMs) > 100;
        _state = state;
        _series = state.Series;
        _episode = state.Episode;
        _durationMs = durationMs;

        _isPresenting = true;
        try
        {
            TitleText.Text = state.Header.Title;
            MediaInfoText.Text = string.IsNullOrWhiteSpace(state.Header.MediaInfo) ? state.Header.FileName : state.Header.MediaInfo;
            Timeline.Maximum = durationMs;
            if (episodeChanged || durationChanged && !_seek.IsPending)
                _seek = PlaybackSeekState.Initial(PlaybackSeekState.Normalize(state.Transport.PositionMs, durationMs));
            else
                _seek = _seek.Observe(state.Transport.PositionMs, durationMs, _seekPendingAge.Elapsed);
            UpdateTimelinePresentation();
            PlayPauseText.Text = state.Transport.IsPaused ? AppStrings.Get("wpf.play.play") : AppStrings.Get("wpf.play2.pause");
            PlayPauseIcon.Text = state.Transport.IsPaused ? "\uE768" : "\uE769";
            PreviousButton.IsEnabled = state.Transport.CanPlayPrevious;
            NextButton.IsEnabled = state.Transport.CanPlayNext;
            StatusText.Text = state.Error is not null
                ? AppStrings.Get("wpf.play2.playError")
                : state.Transport.IsPaused
                    ? AppStrings.Get("wpf.play2.paused")
                    : state.Transport.IsPlaying
                        ? AppStrings.Get("wpf.play.now")
                        : AppStrings.Get("wpf.play2.preparing");
            ErrorText.Text = state.Error?.Message ?? string.Empty;
            ErrorPanel.Visibility = state.Error is null ? Visibility.Collapsed : Visibility.Visible;

            SetAudioOptions(OverflowAudioTrackSelector, state.Options);
            SetSubtitleOptions(OverflowSubtitleTrackSelector, state.Options);
            SetSpeedOptions(OverflowSpeedSelector, state.Options);
            UpdateVolumePresentation(state.Options);

            EpisodeList.ItemsSource = state.EpisodeGroups;
            QueueSummaryText.Text = AppStrings.Get("wpf.play2.queueSummary", state.EpisodeGroups.Count, state.Episode.DisplayNumber);
        }
        finally
        {
            _isPresenting = false;
        }

        ApplyLayout(state.Layout);
        ApplyFullscreen(state.IsFullscreen);
        UpdatePopupGeometry();
        UpdateChromeVisibility();
    }

    public void Prepare(LibrarySeries? series, MpvPlaybackQueue? queue, LibraryEpisode episode)
    {
        _series = series;
        _queue = queue;
        _episode = episode;
        Present(PlaybackPagePresentation.BuildViewState(
            series,
            queue,
            episode,
            info: null,
            errorMessage: null,
            AvailableWidth(),
            isFullscreen: false,
            isChromeVisible: true));
    }

    public void UpdateSession(IPlaybackSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _episode ??= session.Episode;
        Present(PlaybackPagePresentation.BuildViewState(
            _series,
            _queue,
            _episode,
            session.PlaybackInfo,
            session.LastError,
            AvailableWidth(),
            _state?.IsFullscreen == true,
            _chromeVisible));
        StatusText.ToolTip = FormatNativeDiagnostics(session.GetNativeDiagnostics());
    }

    public void ShowCommandError(string message)
    {
        if (_state is null) return;
        _volumeDragging = false;
        _volumePendingTarget = null;
        _volumePendingAge.Reset();
        _seek = _seek.Fail();
        _seekPendingAge.Reset();
        _activity.Restart();
        Present(_state with { Error = new(message) });
        RegisterActivity();
        ShowOsd(message);
    }

    public void SetFullscreen(bool fullscreen)
    {
        if (_state is null || _state.IsFullscreen == fullscreen) return;
        _activity.Restart();
        _keyboardNavigating = false;
        Present(_state with
        {
            IsFullscreen = fullscreen,
            Layout = PlaybackPagePresentation.ResolveLayout(AvailableWidth(), fullscreen),
        });
    }

    public void SetEpisodeSidebarVisible(bool visible)
    {
        _drawerAllowed = visible;
        EpisodeDrawerButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) EpisodeDrawerPopup.IsOpen = false;
    }

    public void Clear()
    {
        EpisodeDrawerPopup.IsOpen = false;
        OptionsOverflowPopup.IsOpen = false;
        FullscreenChromePopup.IsOpen = false;
        PlaybackOsdPopup.IsOpen = false;
        _osdTimer.Stop();
        _chromeVisible = false;
        _pointerOverChrome = false;
        _pointerPressedOnChrome = false;
        _keyboardNavigating = false;
        _volumeDragging = false;
        _volumePendingTarget = null;
        _volumePendingAge.Reset();
        _seek = PlaybackSeekState.Initial(0);
        _seekPendingAge.Reset();
        _durationMs = 0;
        MpvHost.IsCursorHiddenByChrome = false;
        _pointerArbiter.Reset();
        _wheelAccumulator.Reset();
        _state = null;
        _series = null;
        _episode = null;
        _queue = null;
        EpisodeList.ItemsSource = null;
        OverflowAudioTrackSelector.ItemsSource = null;
        OverflowSubtitleTrackSelector.ItemsSource = null;
        Timeline.Value = 0;
        Timeline.Maximum = 1;
        ElapsedText.Text = "0:00";
        DurationText.Text = "0:00";
        ErrorPanel.Visibility = Visibility.Collapsed;
        StatusText.Text = AppStrings.Get("wpf.play.ready");
        StatusText.ToolTip = null;
    }

    public void ClearSession() => Clear();

    private static string? FormatNativeDiagnostics(MpvNativeDiagnostics? diagnostics)
    {
        if (diagnostics is null) return null;
        var properties = string.Join(" · ", diagnostics.Properties.Select(item => $"{item.Name}={item.Value}"));
        var summary = string.IsNullOrWhiteSpace(properties) ? AppStrings.Get("diag.noProps") : properties;
        var logs = diagnostics.RecentLogs;
        return logs.Count == 0
            ? AppStrings.Get("diag.summary", summary, 0, "")
            : AppStrings.Get("diag.summary", summary, logs.Count, " · " + logs[^1].Text);
    }

    public bool FocusInitial() => PlayPauseButton.Focus();

    private static void SetAudioOptions(ComboBox selector, PlaybackOptionsViewState options)
    {
        selector.ItemsSource = options.AudioTracks;
        selector.SelectedValue = options.SelectedAudioTrackId;
        selector.IsEnabled = options.AudioTracks.Count > 0;
        AutomationProperties.SetName(selector, options.AudioTracks.Count > 0 ? AppStrings.Get("player.audio") : AppStrings.Get("wpf.play2.noAudioTrack"));
    }

    private static void SetSubtitleOptions(ComboBox selector, PlaybackOptionsViewState options)
    {
        var items = new[] { NoSubtitles }
            .Concat(options.SubtitleTracks.Select(track => new PlaybackSubtitleOption(track.Id, track.DisplayLabel)))
            .ToArray();
        selector.ItemsSource = items;
        selector.SelectedValue = options.SelectedSubtitleTrackId;
        selector.IsEnabled = options.SubtitleTracks.Count > 0;
        AutomationProperties.SetName(selector, options.SubtitleTracks.Count > 0 ? AppStrings.Get("player.subtitle") : AppStrings.Get("wpf.play2.noSubTrack"));
    }

    private static void SetSpeedOptions(ComboBox selector, PlaybackOptionsViewState options)
    {
        selector.ItemsSource = options.Speeds;
        selector.SelectedItem = options.Speeds.OrderBy(item => Math.Abs(item.Value - options.Speed)).FirstOrDefault();
    }

    private void UpdateVolumePresentation(PlaybackOptionsViewState options)
    {
        var pendingAlive = _volumePendingTarget is double && _volumePendingAge.Elapsed < VolumePendingGrace;
        if (!_volumeDragging && !pendingAlive)
        {
            _volumePendingTarget = null;
            _volumePendingAge.Reset();
        }
        else if (!_volumeDragging && _volumePendingTarget is double pending && Math.Abs(options.VolumePercent - pending) < 0.01)
        {
            _volumePendingTarget = null;
            _volumePendingAge.Reset();
        }

        if (!_volumeDragging)
        {
            var shown = _volumePendingTarget ?? options.VolumePercent;
            VolumeSlider.Value = shown;
            OverflowVolumeSlider.Value = shown;
        }

        var muteGlyph = options.IsMuted || options.VolumePercent <= 0 ? "\uE74F" : "\uE767";
        MuteIcon.Text = muteGlyph;
        OverflowMuteIcon.Text = muteGlyph;
        MuteButton.ToolTip = options.IsMuted ? AppStrings.Get("player.unmute") : AppStrings.Get("player.mute");
        OverflowMuteButton.ToolTip = MuteButton.ToolTip;
    }

    private void ApplyLayout(PlaybackLayoutProfile layout)
    {
        EpisodeDrawer.Width = layout.DrawerWidth;
        TransportPanel.Margin = new Thickness(0);
    }

    private void ApplyFullscreen(bool fullscreen)
    {
        // The chrome stays in one Popup in both modes; only the stage geometry changes.
        WindowHeader.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(VideoBorder, fullscreen ? 0 : 1);
        Grid.SetRowSpan(VideoBorder, fullscreen ? 2 : 1);
    }

    private void UpdatePopupGeometry()
    {
        if (_state is null) return;
        EpisodeDrawer.Height = Math.Max(1, ActualHeight);
        EpisodeDrawerPopup.HorizontalOffset = Math.Max(0, ActualWidth - EpisodeDrawer.Width);
        EpisodeDrawerPopup.VerticalOffset = 0;
        var width = Math.Max(1, ActualWidth);
        ChromePanel.Width = width;
        ChromePanel.Measure(new Size(width, double.PositiveInfinity));
        var chromeHeight = ChromePanel.DesiredSize.Height;
        FullscreenChromePopup.HorizontalOffset = 0;
        FullscreenChromePopup.VerticalOffset = Math.Max(0, ActualHeight - chromeHeight);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_state is null) return;
            var measured = ChromePanel.ActualHeight > 0 ? ChromePanel.ActualHeight : ChromePanel.DesiredSize.Height;
            FullscreenChromePopup.HorizontalOffset = 0;
            FullscreenChromePopup.VerticalOffset = Math.Max(0, ActualHeight - measured);
        }, DispatcherPriority.Loaded);
    }

    private double AvailableWidth() => ActualWidth > 0 ? ActualWidth : 1200;

    private void RaiseAction(PlaybackPageAction action) => ActionRequested?.Invoke(this, new(action));

    private long NextRequestId() => Interlocked.Increment(ref _requestId);

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackBackAction());
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackToggleAction());
        TogglePlaybackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackStopAction());
        StopRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Previous_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackPreviousAction());
        PreviousRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackNextAction());
        NextRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BackSeek_Click(object sender, RoutedEventArgs e) => SeekBy(-10_000);

    private void ForwardSeek_Click(object sender, RoutedEventArgs e) => SeekBy(10_000);

    private void RaiseSeek(long value, bool absolute)
    {
        RaiseAction(new PlaybackSeekAction(value, absolute));
        SeekRequested?.Invoke(this, new(value, absolute));
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackToggleFullscreenAction());
        FullscreenRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        RaiseAction(new PlaybackRetryAction());
        RetryRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Episode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryEpisode episode }) return;
        EpisodeDrawerPopup.IsOpen = false;
        RaiseAction(new PlaybackSelectEpisodeAction(episode));
        EpisodeRequested?.Invoke(this, new(episode));
    }

    private void AudioTrack_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPresenting || sender is not ComboBox { SelectedItem: MpvAudioTrack track } selector) return;
        selector.IsEnabled = false;
        var requestId = NextRequestId();
        RaiseAction(new PlaybackSelectAudioTrackAction(track.Id, requestId));
        AudioTrackRequested?.Invoke(this, new(track.Id));
        ShowOsd(AppStrings.Get("wpf.play2.audioTrack", track.DisplayLabel));
    }

    private void SubtitleTrack_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPresenting || sender is not ComboBox { SelectedItem: PlaybackSubtitleOption option } selector) return;
        selector.IsEnabled = false;
        var requestId = NextRequestId();
        RaiseAction(new PlaybackSelectSubtitleTrackAction(option.TrackId, requestId));
        SubtitleTrackRequested?.Invoke(this, new(option.TrackId));
        ShowOsd(AppStrings.Get("wpf.play2.subTrack", option.DisplayLabel));
    }

    private void Speed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isPresenting || sender is not ComboBox { SelectedItem: PlaybackSpeedOption option } selector) return;
        selector.IsEnabled = false;
        RaiseAction(new PlaybackSetSpeedAction(option.Value, NextRequestId()));
        ShowOsd(AppStrings.Get("wpf.play2.speedRate", option.DisplayLabel));
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (_state is null) return;
        var muted = !_state.Options.IsMuted;
        RaiseAction(new PlaybackSetMutedAction(muted, NextRequestId()));
        ShowOsd(muted ? AppStrings.Get("wpf.play2.muted") : AppStrings.Get("wpf.play2.volPercent", _state.Options.VolumePercent.ToString("0", CultureInfo.CurrentCulture)));
    }

    private double CurrentVolumePercent()
    {
        if (_state is null) return 0;
        if (_volumeDragging) return VolumeSlider.Value;
        return _volumePendingTarget ?? _state.Options.VolumePercent;
    }

    private void AdjustVolumeBy(double delta)
    {
        if (_state is null) return;
        var target = Math.Clamp(CurrentVolumePercent() + delta, 0, 100);
        target = Math.Round(target, MidpointRounding.AwayFromZero);
        _volumePendingTarget = target;
        _volumePendingAge.Restart();
        VolumeSlider.Value = target;
        OverflowVolumeSlider.Value = target;
        if (_state.Options.IsMuted)
            RaiseAction(new PlaybackSetMutedAction(false, NextRequestId()));
        RaiseAction(new PlaybackSetVolumeAction(target, NextRequestId()));
        ShowOsd(AppStrings.Get("wpf.play2.volPercent", target.ToString("0", CultureInfo.CurrentCulture)));
    }

    private void VolumeSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state is null || e.ChangedButton != MouseButton.Left) return;
        _volumeDragging = true;
        _volumePendingTarget = null;
        _volumePendingAge.Reset();
        _keyboardNavigating = false;
        _activity.Restart();
        UpdateChromeVisibility();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isPresenting || !_volumeDragging || sender is not Slider slider) return;
        var value = Math.Round(Math.Clamp(slider.Value, 0, 100), MidpointRounding.AwayFromZero);
        if (!ReferenceEquals(slider, VolumeSlider)) VolumeSlider.Value = value;
        if (!ReferenceEquals(slider, OverflowVolumeSlider)) OverflowVolumeSlider.Value = value;
        _activity.Restart();
        ShowOsd(AppStrings.Get("wpf.play2.volPercent", value.ToString("0", CultureInfo.CurrentCulture)));
    }

    private void Volume_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider) return;
        _pointerPressedOnChrome = false;
        if (_volumeDragging)
        {
            _volumeDragging = false;
            _volumePendingTarget = slider.Value;
            _volumePendingAge.Restart();
            VolumeSlider.Value = slider.Value;
            OverflowVolumeSlider.Value = slider.Value;
        }
        RaiseVolume(sender);
    }

    private void Volume_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown) RaiseVolume(sender);
    }

    private void RaiseVolume(object sender)
    {
        if (_isPresenting || sender is not Slider slider) return;
        var value = Math.Round(Math.Clamp(slider.Value, 0, 100), MidpointRounding.AwayFromZero);
        _volumePendingTarget = value;
        _volumePendingAge.Restart();
        VolumeSlider.Value = value;
        OverflowVolumeSlider.Value = value;
        RaiseAction(new PlaybackSetVolumeAction(value, NextRequestId()));
        ShowOsd(AppStrings.Get("wpf.play2.volPercent", value.ToString("0", CultureInfo.CurrentCulture)));
    }

    private void VolumeSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _pointerPressedOnChrome = false;
        RestoreFocusAfterPointer();
    }

    private void Volume_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => e.Handled = true;

    private void Timeline_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state is null || e.ChangedButton != MouseButton.Left) return;
        _keyboardNavigating = false;
        _seek = PlaybackSeekState.BeginPointer(PlaybackSeekState.Normalize(Timeline.Value, _durationMs));
        _seekPendingAge.Reset();
        _activity.Restart();
    }

    private void Timeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isPresenting || _state is null || !_seek.IsPointerHeld) return;
        _seek = _seek.DragTo(e.NewValue, _durationMs);
        ElapsedText.Text = PlaybackPagePresentation.FormatTime(_seek.DraftMs);
        _activity.Restart();
    }

    private void Timeline_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_state is null || !_seek.IsPointerHeld) return;
        CompleteTimelinePointer();
    }

    private void Timeline_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_state is null || !_seek.IsPointerHeld) return;
        CompleteTimelinePointer();
    }

    private void CompleteTimelinePointer()
    {
        var (next, submit) = _seek.CompletePointer();
        _seek = next;
        UpdateTimelinePresentation();
        if (submit is not long target) return;
        _seekPendingAge.Restart();
        RaiseSeek(target, true);
        ShowSeekOsd(target);
        UpdateChromeVisibility();
    }

    private bool CancelSeekDrag()
    {
        if (!_seek.IsPointerHeld) return false;
        _seek = _seek.CancelPointer();
        _seekPendingAge.Reset();
        UpdateTimelinePresentation();
        if (Timeline.IsMouseCaptureWithin) Mouse.Capture(null);
        _activity.Restart();
        UpdateChromeVisibility();
        return true;
    }

    private void Timeline_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && CancelSeekDrag()) e.Handled = true;
    }

    private void Timeline_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_state is null || e.Key is not (Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
        var target = PlaybackSeekState.Normalize(Timeline.Value, _durationMs);
        var previous = _seek.ConfirmedMs;
        var (next, submitted) = _seek.SubmitKeyboard(target, _durationMs);
        _seek = next;
        if (Math.Abs(submitted - previous) < 50)
        {
            UpdateTimelinePresentation();
            e.Handled = true;
            return;
        }
        _seekPendingAge.Restart();
        UpdateTimelinePresentation();
        RaiseSeek(submitted, true);
        ShowSeekOsd(submitted);
        e.Handled = true;
    }

    private void Timeline_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => e.Handled = true;

    private void SeekBy(long deltaMs)
    {
        if (_state is null) return;
        if (_seek.IsPointerHeld)
        {
            var (dragged, preview) = _seek.MoveBy(deltaMs, _durationMs, fromPointer: true);
            _seek = dragged;
            Timeline.Value = preview;
            ElapsedText.Text = PlaybackPagePresentation.FormatTime(preview);
            return;
        }
        var (next, target) = _seek.MoveBy(deltaMs, _durationMs);
        _seek = next;
        _seekPendingAge.Restart();
        UpdateTimelinePresentation();
        RaiseSeek(target, true);
        ShowSeekOsd(target);
        UpdateChromeVisibility();
    }

    private void UpdateTimelinePresentation()
    {
        var draft = Math.Clamp(_seek.DraftMs, 0, _durationMs);
        Timeline.Value = draft;
        ElapsedText.Text = PlaybackPagePresentation.FormatTime(draft);
        DurationText.Text = PlaybackPagePresentation.FormatTime(_durationMs);
    }

    private void ShowSeekOsd(long targetMs) =>
        ShowOsd(AppStrings.Get("wpf.play2.seekTo", PlaybackPagePresentation.FormatTime(targetMs)));

    private void EpisodeDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (!_drawerAllowed) return;
        OptionsOverflowPopup.IsOpen = false;
        EpisodeDrawerPopup.IsOpen = !EpisodeDrawerPopup.IsOpen;
        RegisterActivity();
    }

    private void EpisodeDrawerClose_Click(object sender, RoutedEventArgs e) => EpisodeDrawerPopup.IsOpen = false;

    private void OptionsOverflow_Click(object sender, RoutedEventArgs e)
    {
        EpisodeDrawerPopup.IsOpen = false;
        OptionsOverflowPopup.IsOpen = !OptionsOverflowPopup.IsOpen;
        RegisterActivity();
    }

    private void PlaybackRoot_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _keyboardNavigating = true;
        // Chinese/Japanese IMEs report letter hotkeys as ImeProcessed. Resolve
        // the underlying key so media shortcuts do not start a composition.
        var key = e.Key switch
        {
            Key.System when e.SystemKey != Key.None => e.SystemKey,
            Key.ImeProcessed when e.ImeProcessedKey != Key.None => e.ImeProcessedKey,
            _ => e.Key,
        };
        _pointerArbiter.CancelPending();
        if (key == Key.Escape && CancelSeekDrag())
        {
            RegisterActivity();
            e.Handled = true;
            return;
        }
        var focused = Keyboard.FocusedElement;
        if (key == Key.Escape && focused is ComboBox { IsDropDownOpen: true })
        {
            RegisterActivity();
            return;
        }
        if (key == Key.Escape && DismissTopLayer())
        {
            RegisterActivity();
            e.Handled = true;
            return;
        }
        RegisterActivity();
        var context = focused switch
        {
            TextBoxBase or PasswordBox => PlaybackInputContext.TextEntry,
            ComboBox => PlaybackInputContext.SelectionControl,
            Slider => PlaybackInputContext.Slider,
            ButtonBase => PlaybackInputContext.Button,
            _ => PlaybackInputContext.Page,
        };
        var selectionOpen = focused is ComboBox { IsDropDownOpen: true };
        var decision = PlaybackInputMap.Resolve(key, Keyboard.Modifiers, context, selectionOpen);
        if (!decision.Handled) return;
        InputActionRequested?.Invoke(this, new(decision.Command));
        HandleMappedInput(decision.Command);
        e.Handled = true;
    }

    private bool DismissTopLayer()
    {
        if (OptionsOverflowPopup.IsOpen)
        {
            OptionsOverflowPopup.IsOpen = false;
            RestoreChromeFocus(OptionsOverflowButton);
            return true;
        }
        if (EpisodeDrawerPopup.IsOpen)
        {
            EpisodeDrawerPopup.IsOpen = false;
            RestoreChromeFocus(EpisodeDrawerButton);
            return true;
        }
        return false;
    }

    private void RestoreChromeFocus(Control target)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_state is not null && _chromeVisible) target.Focus();
        }, DispatcherPriority.Input);
    }

    private void HandleMappedInput(PlaybackInputCommand command)
    {
        switch (command.Action)
        {
            case PlaybackInputAction.TogglePlayback:
                RaiseAction(new PlaybackToggleAction());
                TogglePlaybackRequested?.Invoke(this, EventArgs.Empty);
                break;
            case PlaybackInputAction.SeekRelative:
                SeekBy(command.DeltaMs);
                break;
            case PlaybackInputAction.ToggleFullscreen:
                RaiseAction(new PlaybackToggleFullscreenAction());
                FullscreenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case PlaybackInputAction.ExitFullscreen:
                RaiseAction(new PlaybackExitFullscreenAction());
                break;
            case PlaybackInputAction.Back:
                Back_Click(this, new RoutedEventArgs());
                break;
            case PlaybackInputAction.ToggleMute:
                ToggleMute();
                break;
            case PlaybackInputAction.VolumeUp:
                AdjustVolumeBy(5);
                break;
            case PlaybackInputAction.VolumeDown:
                AdjustVolumeBy(-5);
                break;
        }
    }

    private void EpisodeDrawerPopup_Closed(object? sender, EventArgs e) => RegisterActivity();

    private void OptionsOverflowPopup_Closed(object? sender, EventArgs e) => RegisterActivity();

    private void ChromePanel_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pointerArbiter.CancelPending();
        _keyboardNavigating = false;
        if (e.ChangedButton == MouseButton.Left) _pointerPressedOnChrome = true;
        _activity.Restart();
        UpdateChromeVisibility();
    }

    private void ChromePanel_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _pointerPressedOnChrome = false;
        _activity.Restart();
        RestoreFocusAfterPointer();
        UpdateChromeVisibility();
    }

    private void ChromePanel_MouseEnter(object sender, MouseEventArgs e)
    {
        _pointerOverChrome = true;
        RegisterActivity();
    }

    private void ChromePanel_MouseLeave(object sender, MouseEventArgs e)
    {
        _pointerOverChrome = false;
        RegisterActivity(pointer: true);
    }

    private void ChromePanel_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Slider/Thumb hover and capture are tracked by their own interaction state.
        if (_volumeDragging || _seek.IsPointerHeld || ChromePanel.IsMouseCaptureWithin) return;
        _pointerPressedOnChrome = false;
        UpdateChromeVisibility();
    }

    private void RestoreFocusAfterPointer()
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_state is null || _volumeDragging || _seek.IsPointerHeld) return;
            if (EpisodeDrawerPopup.IsOpen || OptionsOverflowPopup.IsOpen) return;
            var focused = Keyboard.FocusedElement;
            if (focused is DependencyObject node && IsInsideChrome(node) && focused is ButtonBase or Slider)
                PlaybackRoot.Focus();
        }, DispatcherPriority.Input);
    }

    private static bool IsInsideChrome(DependencyObject node)
    {
        for (var current = node; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name: "ChromePanel" }) return true;
            if (current is not System.Windows.Media.Visual) break;
        }
        return node is FrameworkElement { Name: "MuteButton" or "PlayPauseButton" or "BackSeekButton" or "ForwardSeekButton" };
    }

    private void PlaybackRoot_PreviewMouseMove(object sender, MouseEventArgs e) => RegisterActivity(pointer: true);
    private void ChromePanel_PreviewMouseMove(object sender, MouseEventArgs e) => RegisterActivity(pointer: true);

    private void MpvHost_PointerMoved(object? sender, MpvPointerMovedEventArgs e)
    {
        // Windows also delivers WM_MOUSEMOVE for coalesced/no-op samples after
        // the cursor is hidden. Only a real coordinate or button change is user activity.
        var current = (e.X, e.Y, e.LeftButtonDown);
        if (_lastNativePointer == current) return;
        _lastNativePointer = current;
        _pointerArbiter.Move(e.X, e.Y, e.LeftButtonDown);
        _pointerOverChrome = false;
        RegisterActivity(pointer: true);
    }

    private void MpvHost_PointerLeft(object? sender, EventArgs e)
    {
        _wheelAccumulator.Reset();
        _lastNativePointer = null;
        _pointerOverChrome = false;
        UpdateChromeVisibility();
    }

    private void MpvHost_PointerWheel(object? sender, MpvWheelChangedEventArgs e)
    {
        if (_state is null || !_windowActive || e.Delta == 0) return;
        var notches = _wheelAccumulator.Add(e.Delta, out var direction);
        RegisterActivity(pointer: true);
        if (notches == 0) return;
        AdjustVolumeBy(direction * Math.Min(notches, 4) * 5);
    }

    private void MpvHost_PointerButtonChanged(object? sender, MpvPointerButtonChangedEventArgs e)
    {
        if (_state is null) return;
        _lastNativePointer = (e.X, e.Y, e.IsPressed);
        Keyboard.Focus(PlaybackRoot);
        var now = Environment.TickCount64;
        var doubleClickMs = MpvWindowHost.DoubleClickTimeMs;
        if (e.IsPressed)
        {
            var result = _pointerArbiter.Press(e.X, e.Y, now, e.IsDoubleClick, _windowActive, doubleClickMs);
            ApplyPointerAction(result.Action);
        }
        else
        {
            _pointerArbiter.Release(now, doubleClickMs);
        }
        _pointerOverChrome = false;
        RegisterActivity(pointer: true);
    }

    private void ApplyPointerAction(PlaybackPointerAction action)
    {
        switch (action)
        {
            case PlaybackPointerAction.ToggleFullscreen:
                RaiseAction(new PlaybackToggleFullscreenAction());
                FullscreenRequested?.Invoke(this, EventArgs.Empty);
                break;
            case PlaybackPointerAction.TogglePlayback:
                RaiseAction(new PlaybackToggleAction());
                TogglePlaybackRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void RegisterActivity(bool pointer = false)
    {
        _activity.Restart();
        if (pointer) _keyboardNavigating = false;
        UpdateChromeVisibility();
    }

    private PlaybackChromeContext BuildChromeContext()
    {
        var state = _state ?? throw new InvalidOperationException();
        return new(
            IsFullscreen: state.IsFullscreen,
            IsPlaying: state.Transport.IsPlaying,
            IsPaused: state.Transport.IsPaused,
            HasError: state.Error is not null,
            IsDrawerOpen: EpisodeDrawerPopup.IsOpen,
            IsOverflowOpen: OptionsOverflowPopup.IsOpen,
            IsSeeking: _seek.IsPointerHeld || _volumeDragging,
            IsKeyboardFocusWithinChrome: ChromePanel.IsKeyboardFocusWithin,
            IdleFor: _activity.Elapsed,
            IsKeyboardNavigating: _keyboardNavigating,
            IsPointerOverChrome: _pointerOverChrome,
            IsPointerPressedOnChrome: _pointerPressedOnChrome,
            IsWindowActive: _windowActive);
    }

    private void UpdateChromeVisibility()
    {
        if (_state is null)
        {
            if (FullscreenChromePopup.IsOpen) FullscreenChromePopup.IsOpen = false;
            return;
        }
        var context = BuildChromeContext();
        var show = PlaybackPagePresentation.ShouldShowChrome(context);
        if (!show)
        {
            if (!FullscreenChromePopup.IsOpen && !_chromeVisible) return;
            // A mouse click can leave residual WPF focus. Never close the popup
            // while the control still owns real keyboard navigation focus.
            if (_keyboardNavigating && ChromePanel.IsKeyboardFocusWithin) return;
            if (ChromePanel.IsKeyboardFocusWithin)
            {
                PlaybackRoot.Focus();
                if (ChromePanel.IsKeyboardFocusWithin) Keyboard.ClearFocus();
            }
            _chromeVisible = false;
            FullscreenChromePopup.IsOpen = false;
            MpvHost.IsCursorHiddenByChrome = true;
            return;
        }
        _chromeVisible = true;
        MpvHost.IsCursorHiddenByChrome = false;
        UpdatePopupGeometry();
        if (!FullscreenChromePopup.IsOpen) FullscreenChromePopup.IsOpen = true;
    }

    private void ChromeTimer_Tick(object? sender, EventArgs e)
    {
        UpdateChromeVisibility();
        if (_state is null || !_windowActive) return;
        var action = _pointerArbiter.Elapsed(Environment.TickCount64).Action;
        if (action == PlaybackPointerAction.None) return;
        ApplyPointerAction(action);
        RegisterActivity();
    }

    private void ShowOsd(string text)
    {
        PlaybackOsdText.Text = text;
        PlaybackOsdPopup.IsOpen = true;
        _osdTimer.Stop();
        _osdTimer.Start();
    }

    private void OsdTimer_Tick(object? sender, EventArgs e)
    {
        _osdTimer.Stop();
        PlaybackOsdPopup.IsOpen = false;
    }

    private void PlaybackRoot_Loaded(object sender, RoutedEventArgs e)
    {
        _chromeTimer.Start();
        _activity.Restart();
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null)
        {
            _windowActive = _hostWindow.IsActive;
            _hostWindow.Activated += HostWindow_Activated;
            _hostWindow.Deactivated += HostWindow_Deactivated;
        }
        UpdatePopupGeometry();
        UpdateChromeVisibility();
    }

    private void HostWindow_Activated(object? sender, EventArgs e)
    {
        _windowActive = true;
        RegisterActivity();
    }

    private void HostWindow_Deactivated(object? sender, EventArgs e)
    {
        _windowActive = false;
        _pointerArbiter.Reset();
        _wheelAccumulator.Reset();
        _lastNativePointer = null;
        _pointerOverChrome = false;
        _pointerPressedOnChrome = false;
        _keyboardNavigating = false;
        EpisodeDrawerPopup.IsOpen = false;
        OptionsOverflowPopup.IsOpen = false;
        if (_seek.IsPointerHeld) CancelSeekDrag();
        if (_volumeDragging)
        {
            _volumeDragging = false;
            _volumePendingTarget = null;
            _volumePendingAge.Reset();
        }
        UpdateChromeVisibility();
    }

    private void PlaybackRoot_Unloaded(object sender, RoutedEventArgs e)
    {
        _chromeTimer.Stop();
        _osdTimer.Stop();
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= HostWindow_Activated;
            _hostWindow.Deactivated -= HostWindow_Deactivated;
            _hostWindow = null;
        }
        EpisodeDrawerPopup.IsOpen = false;
        OptionsOverflowPopup.IsOpen = false;
        FullscreenChromePopup.IsOpen = false;
        PlaybackOsdPopup.IsOpen = false;
        _pointerArbiter.Reset();
        _wheelAccumulator.Reset();
        _lastNativePointer = null;
        _chromeVisible = false;
    }

    private void PlaybackRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_state is not null)
        {
            _state = _state with { Layout = PlaybackPagePresentation.ResolveLayout(e.NewSize.Width, _state.IsFullscreen) };
            ApplyLayout(_state.Layout);
        }
        UpdatePopupGeometry();
    }

    private sealed record PlaybackSubtitleOption(int? TrackId, string DisplayLabel);
}
