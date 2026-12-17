using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Controls;

public sealed class NewSeasonSeriesRequestedEventArgs(LibrarySeries series) : EventArgs
{
    public LibrarySeries Series { get; } = series;
}

public enum NewSeasonTab
{
    Schedule,
    Season,
}

/// <summary>
/// Desktop 新番 page. Shares the schedule/season services with the TV shell
/// (Bangumi weekly calendar, optional AirRadar source and local release-season
/// grouping) but uses the Fluent desktop layout: a two-view segmented switch,
/// a week toolbar and wrapped poster cards that follow the library wall.
/// </summary>
public partial class NewSeasonPage : UserControl, IDisposable
{
    private const double ScheduleCardWidth = 136;
    private const double SchedulePosterHeight = 186;
    private const double LibraryCardWidth = 174;
    private const double LibraryCardHeight = 292;
    private const double LibraryPosterHeight = 230;
    private const int NoticeSeconds = 5;

    private readonly CloudDriveAutomationStore _cloudDriveConfig = new();
    private readonly TvBangumiCalendarService _calendar;
    private readonly AirRadarScheduleService _airRadar;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeZoneInfo _localZone;
    private readonly Dictionary<string, BitmapImage?> _posterCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Image Target, string Path)> _pendingSeasonPosters = [];
    private readonly DispatcherTimer _noticeTimer;

    private Func<string> _getScheduleUrl = () => string.Empty;
    private NewSeasonTab _tab = NewSeasonTab.Schedule;
    private IReadOnlyList<LibrarySeries> _series = [];
    private IReadOnlyList<TvSeasonGroup> _seasonGroups = [];
    private string? _selectedSeasonKey;
    private bool _rebuildingSeasonSelector;
    private bool _seasonDirty = true;

    private int _weekOffset;
    private bool _scheduleLoadStarted;
    private bool _scheduleLoading;
    private string _scheduleUrlLoaded = string.Empty;
    private TvBangumiCalendarData? _calendarData;
    private bool _calendarStale;
    private string? _calendarError;
    private AirRadarScheduleData? _airRadarData;
    private bool _airRadarStale;
    private string? _airRadarError;
    private string? _transientNotice;

    private int _scheduleBuildVersion;
    private int _seasonBuildVersion;
    private bool _disposed;

    public NewSeasonPage() : this(null, null, null) { }

    internal NewSeasonPage(Func<HttpMessageHandler>? handlerFactory, Func<DateTimeOffset>? clock, TimeZoneInfo? localZone, string? cacheDirectory = null)
    {
        InitializeComponent();
        _clock = clock ?? (() => DateTimeOffset.Now);
        _localZone = localZone ?? TimeZoneInfo.Local;
        handlerFactory ??= () => OutboundHttpProxy.CreateHandler(() => _cloudDriveConfig.Load());
        _calendar = new TvBangumiCalendarService(
            handler: handlerFactory(),
            cachePath: cacheDirectory is null ? null : Path.Combine(cacheDirectory, "bangumi-calendar.json"));
        _airRadar = new AirRadarScheduleService(() => _getScheduleUrl(), handler: handlerFactory(), cacheDirectory: cacheDirectory);
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(NoticeSeconds) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            _transientNotice = null;
            UpdateNoticeUi();
        };
        RebuildSeasonGroups();
        UpdateTabUi();
        UpdateWeekNavigationUi();
        UpdateNoticeUi();
    }

    public event EventHandler<NewSeasonSeriesRequestedEventArgs>? SeriesRequested;
    public event EventHandler? LibraryRequested;

    internal NewSeasonTab CurrentTab => _tab;
    internal bool IsScheduleLoading => _scheduleLoading;

    /// <summary>Supplies the desktop settings lookup; the URL is re-read on every activation and refresh.</summary>
    public void Configure(Func<string> getScheduleUrl)
    {
        ArgumentNullException.ThrowIfNull(getScheduleUrl);
        _getScheduleUrl = getScheduleUrl;
    }

    /// <summary>Pushes the currently loaded (and already organized) library into the 季番 view.</summary>
    public void SetSeries(IReadOnlyList<LibrarySeries> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (_disposed || ReferenceEquals(_series, series)) return;
        _series = series;
        RebuildSeasonGroups();
    }

    /// <summary>Called by the shell whenever the page becomes the visible foreground page.</summary>
    public void OnActivated()
    {
        if (_disposed) return;
        if (_tab == NewSeasonTab.Schedule) EnsureScheduleLoaded();
        else if (_seasonDirty) BuildSeasonBody();
    }

    /// <summary>Called after settings changed (for example from the WebUI) while this page stays visible.</summary>
    public void OnSettingsChanged()
    {
        if (_disposed || !IsVisible || _tab != NewSeasonTab.Schedule) return;
        EnsureScheduleLoaded();
    }

    private void EnsureScheduleLoaded()
    {
        var url = NormalizeScheduleUrl();
        if (_scheduleLoadStarted && string.Equals(url, _scheduleUrlLoaded, StringComparison.Ordinal)) return;
        _scheduleLoadStarted = true;
        _scheduleUrlLoaded = url;
        _ = LoadScheduleAsync();
    }

    private string NormalizeScheduleUrl() => AppSettingsStore.NormalizeScheduleDataSourceUrl(_getScheduleUrl());

    private void SwitchTab(NewSeasonTab tab)
    {
        if (_disposed || _tab == tab) return;
        _tab = tab;
        _transientNotice = null;
        _noticeTimer.Stop();
        UpdateTabUi();
        if (tab == NewSeasonTab.Schedule) EnsureScheduleLoaded();
        else if (_seasonDirty) BuildSeasonBody();
        UpdateNoticeUi();
        if (tab == NewSeasonTab.Schedule) ScheduleScroll.ScrollToTop();
        else SeasonScroll.ScrollToTop();
    }

    private void UpdateTabUi()
    {
        var schedule = _tab == NewSeasonTab.Schedule;
        ScheduleTabButton.Tag = schedule ? "Selected" : null;
        SeasonTabButton.Tag = schedule ? null : "Selected";
        ScheduleToolbar.Visibility = schedule ? Visibility.Visible : Visibility.Collapsed;
        SeasonToolbar.Visibility = schedule ? Visibility.Collapsed : Visibility.Visible;
        ScheduleScroll.Visibility = schedule ? Visibility.Visible : Visibility.Collapsed;
        SeasonScroll.Visibility = schedule ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChangeWeek(int offset)
    {
        var clamped = Math.Clamp(offset, -1, 1);
        if (clamped == _weekOffset) return;
        _weekOffset = clamped;
        UpdateWeekNavigationUi();
        BuildSchedule();
        ScheduleScroll.ScrollToTop();
    }

    private void UpdateWeekNavigationUi()
    {
        var airRadar = _airRadarData is not null;
        WeekNavPanel.Visibility = airRadar ? Visibility.Collapsed : Visibility.Visible;
        var season = airRadar ? _airRadarData?.Season : null;
        if (!string.IsNullOrWhiteSpace(season))
        {
            ScheduleSourceText.Text = AppStrings.Get("tv.schedule.airradarSeason", season);
            ScheduleSourceText.Visibility = Visibility.Visible;
        }
        else
        {
            ScheduleSourceText.Text = string.Empty;
            ScheduleSourceText.Visibility = Visibility.Collapsed;
        }

        var today = DateOnly.FromDateTime(_clock().DateTime);
        var weekStart = TvBangumiCalendarService.WeekStartFor(today).AddDays(_weekOffset * 7);
        var weekEnd = weekStart.AddDays(6);
        WeekRangeText.Text = AppStrings.Get("wpf.season.weekRange", weekStart.Month, weekStart.Day, weekEnd.Month, weekEnd.Day);
        PreviousWeekButton.IsEnabled = _weekOffset > -1;
        NextWeekButton.IsEnabled = _weekOffset < 1;
        ThisWeekButton.Visibility = _weekOffset == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateNoticeUi()
    {
        var scheduleTab = _tab == NewSeasonTab.Schedule;
        LoadingBar.Visibility = scheduleTab && _scheduleLoading
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshScheduleButton.IsEnabled = !_scheduleLoading;

        string? text = null;
        var isError = false;
        var showRetry = false;
        if (_transientNotice is not null)
        {
            text = _transientNotice;
        }
        else if (scheduleTab)
        {
            if (_calendarError is not null)
            {
                text = AppStrings.Get("wpf.season.error", _calendarError);
                isError = true;
                showRetry = true;
            }
            else if (_airRadarError is not null)
            {
                text = AppStrings.Get("tv.schedule.airradarFallback");
                showRetry = true;
            }
            else if (_airRadarData is not null && _airRadarStale)
            {
                text = AppStrings.Get("tv.schedule.airradarStale");
            }
            else if (_calendarData is not null && _calendarStale)
            {
                text = AppStrings.Get("tv.schedule.stale");
            }
            else if (_scheduleLoading && _calendarData is null && _airRadarData is null)
            {
                text = AppStrings.Get("tv.schedule.loading");
            }
        }

        if (string.IsNullOrEmpty(text))
        {
            NoticeBar.Visibility = Visibility.Collapsed;
            NoticeRetryButton.Visibility = Visibility.Collapsed;
            return;
        }

        NoticeText.Text = text;
        NoticeText.Foreground = isError ? (Brush)FindResource("ErrorBrush") : (Brush)FindResource("TextPrimary");
        NoticeIcon.Foreground = isError ? (Brush)FindResource("ErrorBrush") : (Brush)FindResource("TextSecondary");
        NoticeRetryButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
        NoticeRetryButton.IsEnabled = !_scheduleLoading;
        NoticeBar.Visibility = Visibility.Visible;
    }

    private async Task LoadScheduleAsync(bool forceRefresh = false)
    {
        if (_disposed || _scheduleLoading) return;
        _scheduleLoading = true;
        _transientNotice = null;
        _noticeTimer.Stop();
        UpdateNoticeUi();
        try
        {
            var url = NormalizeScheduleUrl();
            _scheduleUrlLoaded = url;
            _scheduleLoadStarted = true;
            if (url.Length == 0)
            {
                _airRadarData = null;
                _airRadarStale = false;
                _airRadarError = null;
                UpdateWeekNavigationUi();
                await LoadCalendarAsync(forceRefresh);
                return;
            }

            AirRadarScheduleLoadResult result;
            try
            {
                result = await _airRadar.LoadAsync(forceRefresh);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                result = new AirRadarScheduleLoadResult(null, false, error.Message);
            }
            if (_disposed) return;
            if (result.Data is null)
            {
                _airRadarData = null;
                _airRadarStale = false;
                _airRadarError = result.Error ?? "unknown";
                UpdateWeekNavigationUi();
                UpdateNoticeUi();
                await LoadCalendarAsync(forceRefresh);
                return;
            }

            _airRadarData = result.Data;
            _airRadarStale = result.Stale;
            _airRadarError = null;
            _calendarData = null;
            _calendarStale = false;
            _calendarError = null;
            UpdateWeekNavigationUi();
            BuildSchedule();
            UpdateNoticeUi();
        }
        finally
        {
            _scheduleLoading = false;
            if (!_disposed) UpdateNoticeUi();
        }
    }

    private async Task LoadCalendarAsync(bool forceRefresh)
    {
        _calendarError = null;
        UpdateNoticeUi();
        try
        {
            var result = await _calendar.LoadAsync(forceRefresh);
            if (_disposed) return;
            if (result.Data is null)
            {
                _calendarData = null;
                _calendarError = result.Error ?? "unknown";
                BuildSchedule();
                return;
            }
            _calendarData = result.Data;
            _calendarStale = result.Stale;
            BuildSchedule();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_disposed) return;
            _calendarData = null;
            _calendarError = error.Message;
            BuildSchedule();
        }
        finally
        {
            if (!_disposed) UpdateNoticeUi();
        }
    }

    private void BuildSchedule()
    {
        if (_disposed) return;
        _scheduleBuildVersion++;
        ScheduleBody.Children.Clear();
        if (_airRadarData is not null)
        {
            BuildAirRadarSchedule(_airRadarData);
            return;
        }
        if (_calendarData is null) return;

        var today = DateOnly.FromDateTime(_clock().DateTime);
        var sections = TvBangumiCalendarService.BuildWeek(_calendarData, today, _weekOffset);
        if (sections.All(section => section.Entries.Count == 0))
        {
            AddEmptyWeekMessage();
            return;
        }
        foreach (var section in sections)
        {
            var day = section;
            AddDaySection(
                TvAirWeekdayLabels.Title(day.Weekday),
                day.Date.ToString("m", CultureInfo.CurrentCulture),
                day.IsToday,
                day.Entries.Count,
                panel =>
                {
                    foreach (var entry in day.Entries)
                    {
                        var local = TvBangumiCalendarService.MatchLibrary(_series, entry.Item);
                        panel.Children.Add(CreateScheduleCard(
                            entry.Item.DisplayName,
                            entry.DateText,
                            entry.Item.ImageUrl,
                            local,
                            "b:",
                            url => _calendar.GetImageAsync(url)));
                    }
                });
        }
    }

    private void BuildAirRadarSchedule(AirRadarScheduleData data)
    {
        var days = AirRadarScheduleService.BuildWeek(data, _localZone);
        if (days.All(day => day.Entries.Count == 0))
        {
            AddEmptyWeekMessage();
            return;
        }
        foreach (var day in days)
        {
            var current = day;
            AddDaySection(
                TvAirWeekdayLabels.Title(ToTvAirWeekday(current.Weekday)),
                null,
                false,
                current.Entries.Count,
                panel =>
                {
                    foreach (var entry in current.Entries)
                    {
                        var local = AirRadarScheduleService.MatchLibrary(_series, entry.Item);
                        var meta = string.IsNullOrEmpty(entry.TimeText)
                            ? AppStrings.Get("tv.schedule.timeUnknown")
                            : entry.TimeText;
                        panel.Children.Add(CreateScheduleCard(
                            entry.Item.DisplayName(),
                            meta,
                            entry.Item.Image,
                            local,
                            "a:",
                            url => _airRadar.GetImageAsync(url)));
                    }
                });
        }
    }

    private void AddEmptyWeekMessage() =>
        ScheduleBody.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("tv.schedule.emptyWeek"),
            Style = (Style)FindResource("SecondaryText"),
            FontSize = 15,
            Margin = new Thickness(0, 6, 0, 0),
        });

    private void AddDaySection(string weekdayTitle, string? dateText, bool isToday, int itemCount, Action<WrapPanel> fill)
    {
        var accent = (Brush)FindResource("AnimeRed");
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = weekdayTitle,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = isToday ? accent : (Brush)FindResource("TextPrimary"),
        });
        if (!string.IsNullOrEmpty(dateText))
        {
            titleRow.Children.Add(new TextBlock
            {
                Text = dateText,
                FontSize = 13,
                Foreground = (Brush)FindResource("TextSecondary"),
                Margin = new Thickness(10, 0, 0, 3),
                VerticalAlignment = VerticalAlignment.Bottom,
            });
        }
        if (isToday)
        {
            titleRow.Children.Add(new Border
            {
                Background = accent,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 2, 8, 3),
                Margin = new Thickness(10, 0, 0, 2),
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock
                {
                    Text = AppStrings.Get("tv.schedule.today"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AccentForeground"),
                },
            });
        }
        header.Children.Add(titleRow);
        if (itemCount > 0)
        {
            var count = new TextBlock
            {
                Text = AppStrings.Get("wpf.season.itemsCount", itemCount),
                Style = (Style)FindResource("SecondaryText"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            Grid.SetColumn(count, 1);
            header.Children.Add(count);
        }
        section.Children.Add(header);
        if (itemCount == 0)
        {
            section.Children.Add(new TextBlock
            {
                Text = AppStrings.Get("wpf.season.emptyDay"),
                Style = (Style)FindResource("SecondaryText"),
                FontSize = 13,
                Margin = new Thickness(0, 0, 0, 10),
            });
        }
        else
        {
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
            fill(wrap);
            section.Children.Add(wrap);
        }
        section.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)FindResource("SubtleBorder"),
            Margin = new Thickness(0, 0, 14, 18),
            Opacity = 0.6,
        });
        ScheduleBody.Children.Add(section);
    }

    private Button CreateScheduleCard(
        string title,
        string metaText,
        string? posterUrl,
        LibrarySeries? localSeries,
        string cachePrefix,
        Func<string?, Task<byte[]?>> getImage)
    {
        var card = new Button
        {
            Style = (Style)FindResource("MediaCardButton"),
            Width = ScheduleCardWidth,
            Margin = new Thickness(0, 0, 14, 16),
            Tag = localSeries,
            ToolTip = title,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        var available = localSeries is not null;
        var accessible = available
            ? $"{title} · {metaText}"
            : $"{title} · {metaText} · {AppStrings.Get("tv.schedule.notInLibraryShort")}";
        AutomationProperties.SetName(card, accessible);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SchedulePosterHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var poster = new Grid { Background = (Brush)FindResource("AccentBlue") };
        poster.Children.Add(new TextBlock
        {
            Text = InitialOf(title),
            FontSize = 40,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = available ? 1 : 0.72,
        };
        poster.Children.Add(image);
        if (!available)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x20, 0x20, 0x20)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 3),
                Margin = new Thickness(8, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock
                {
                    Text = AppStrings.Get("tv.schedule.notInLibraryShort"),
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8)),
                },
            };
            poster.Children.Add(badge);
        }
        root.Children.Add(poster);

        var copy = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        copy.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 38,
        });
        copy.Children.Add(new TextBlock
        {
            Text = metaText,
            Style = (Style)FindResource("SecondaryText"),
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetRow(copy, 1);
        root.Children.Add(copy);
        card.Content = root;

        if (!string.IsNullOrWhiteSpace(posterUrl))
        {
            var cacheKey = cachePrefix + posterUrl;
            if (_posterCache.TryGetValue(cacheKey, out var cached) && cached is not null)
                image.Source = cached;
            else
                _ = LoadRemotePosterAsync(image, cacheKey, posterUrl!, getImage, _scheduleBuildVersion);
        }
        card.Click += (_, _) => OnScheduleCardClick(localSeries, title);
        return card;
    }

    private void OnScheduleCardClick(LibrarySeries? localSeries, string title)
    {
        if (localSeries is not null)
        {
            SeriesRequested?.Invoke(this, new NewSeasonSeriesRequestedEventArgs(localSeries));
            return;
        }
        _transientNotice = AppStrings.Get("tv.schedule.notInLibrary", title);
        _noticeTimer.Stop();
        _noticeTimer.Start();
        UpdateNoticeUi();
    }

    private async Task LoadRemotePosterAsync(Image target, string cacheKey, string url, Func<string?, Task<byte[]?>> getImage, int version)
    {
        try
        {
            if (!_posterCache.TryGetValue(cacheKey, out var image))
            {
                var bytes = await getImage(url);
                if (bytes is null) return;
                using var stream = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 260;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                image = bitmap;
                _posterCache[cacheKey] = image;
            }
            if (!_disposed && version == _scheduleBuildVersion && image is not null) target.Source = image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // Missing artwork must never hide a schedule entry.
        }
    }

    private static TvAirWeekday ToTvAirWeekday(DayOfWeek weekday) => weekday == DayOfWeek.Sunday
        ? TvAirWeekday.Sunday
        : (TvAirWeekday)(int)weekday;

    private static string InitialOf(string title) => string.IsNullOrWhiteSpace(title) ? "M" : title[..1].ToUpperInvariant();

    private static string SeasonKey(TvSeasonGroup group) =>
        group.IsUnknown ? "unknown" : $"{group.Year}-{group.StartMonth}";

    private void RebuildSeasonGroups()
    {
        if (_disposed) return;
        _seasonGroups = TvReleaseSeason.Group(_series);
        var previousKey = _selectedSeasonKey;
        _rebuildingSeasonSelector = true;
        try
        {
            SeasonSelector.Items.Clear();
            foreach (var group in _seasonGroups)
            {
                SeasonSelector.Items.Add(new ComboBoxItem
                {
                    Tag = group,
                    Content = new TextBlock
                    {
                        Text = AppStrings.Get("wpf.season.option", group.Title, group.Count),
                        Style = (Style)FindResource("ComboItemText"),
                    },
                });
            }
            var selectedIndex = -1;
            if (previousKey is not null)
            {
                for (var index = 0; index < _seasonGroups.Count; index++)
                {
                    if (SeasonKey(_seasonGroups[index]) != previousKey) continue;
                    selectedIndex = index;
                    break;
                }
            }
            if (selectedIndex < 0 && _seasonGroups.Count > 0) selectedIndex = 0;
            SeasonSelector.SelectedIndex = selectedIndex;
            SeasonSelector.IsEnabled = _seasonGroups.Count > 0;
            _selectedSeasonKey = selectedIndex >= 0 ? SeasonKey(_seasonGroups[selectedIndex]) : null;
        }
        finally
        {
            _rebuildingSeasonSelector = false;
        }
        _seasonDirty = true;
        if (_tab == NewSeasonTab.Season && IsVisible) BuildSeasonBody();
    }

    private void BuildSeasonBody()
    {
        if (_disposed) return;
        _seasonDirty = false;
        _seasonBuildVersion++;
        _pendingSeasonPosters.Clear();
        SeasonBody.Children.Clear();
        if (_seasonGroups.Count == 0)
        {
            SeasonCountText.Text = string.Empty;
            var empty = new StackPanel { Margin = new Thickness(0, 20, 0, 0), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left };
            empty.Children.Add(new TextBlock
            {
                Text = AppStrings.Get("wpf.season.emptyLibraryTitle"),
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
            });
            empty.Children.Add(new TextBlock
            {
                Text = AppStrings.Get("wpf.season.emptyLibrary"),
                Style = (Style)FindResource("SecondaryText"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 14),
            });
            var openLibrary = new Button
            {
                Content = AppStrings.Get("wpf.season.openLibrary"),
                Style = (Style)FindResource("SecondaryButton"),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            openLibrary.Click += (_, _) => LibraryRequested?.Invoke(this, EventArgs.Empty);
            empty.Children.Add(openLibrary);
            SeasonBody.Children.Add(empty);
            return;
        }

        var group = _seasonGroups.FirstOrDefault(candidate => SeasonKey(candidate) == _selectedSeasonKey) ?? _seasonGroups[0];
        SeasonCountText.Text = AppStrings.Get("wpf.season.seasonSummary", group.Count);
        foreach (var week in group.Weeks)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = week.Title,
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = week.Weekday == TvAirWeekday.Unknown
                    ? (Brush)FindResource("TextSecondary")
                    : (Brush)FindResource("TextPrimary"),
            });
            header.Children.Add(new TextBlock
            {
                Text = "  " + AppStrings.Get("wpf.season.itemsCount", week.Series.Count),
                Style = (Style)FindResource("SecondaryText"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
            });
            SeasonBody.Children.Add(header);
            var wrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            foreach (var series in week.Series) wrap.Children.Add(CreateLibraryCard(series));
            SeasonBody.Children.Add(wrap);
        }
        StartSeasonPosterLoading();
    }

    private Button CreateLibraryCard(LibrarySeries series)
    {
        var card = new Button
        {
            Style = (Style)FindResource("MediaCardButton"),
            Width = LibraryCardWidth,
            Height = LibraryCardHeight,
            Margin = new Thickness(0, 0, 16, 18),
            Tag = series,
            ToolTip = series.Title,
        };
        AutomationProperties.SetName(card, series.Title);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(LibraryPosterHeight) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var poster = new Grid { Background = (Brush)FindResource("AccentBlue") };
        poster.Children.Add(new TextBlock
        {
            Text = series.Initial,
            FontSize = 54,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var image = new Image { Stretch = Stretch.UniformToFill };
        poster.Children.Add(image);
        root.Children.Add(poster);
        var copy = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        Grid.SetRow(copy, 1);
        copy.Children.Add(new TextBlock
        {
            Text = series.Title,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = series.Title,
        });
        copy.Children.Add(new TextBlock
        {
            Text = series.MetadataLine,
            Style = (Style)FindResource("SecondaryText"),
            FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        root.Children.Add(copy);
        card.Content = root;
        if (!string.IsNullOrWhiteSpace(series.PosterPath)) _pendingSeasonPosters.Add((image, series.PosterPath!));
        card.Click += (_, _) => SeriesRequested?.Invoke(this, new NewSeasonSeriesRequestedEventArgs(series));
        return card;
    }

    private void StartSeasonPosterLoading()
    {
        if (_pendingSeasonPosters.Count == 0) return;
        var version = _seasonBuildVersion;
        var sources = _pendingSeasonPosters.ToList();
        _pendingSeasonPosters.Clear();
        _ = Task.Run(() =>
        {
            foreach (var (target, path) in sources)
            {
                if (version != _seasonBuildVersion) return;
                var image = TvImages.Load(path);
                if (image is null) continue;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_disposed || version != _seasonBuildVersion) return;
                    target.Source = image;
                }));
            }
        });
    }

    private void ScheduleTab_Click(object sender, RoutedEventArgs e) => SwitchTab(NewSeasonTab.Schedule);

    private void SeasonTab_Click(object sender, RoutedEventArgs e) => SwitchTab(NewSeasonTab.Season);

    private void PreviousWeek_Click(object sender, RoutedEventArgs e) => ChangeWeek(_weekOffset - 1);

    private void NextWeek_Click(object sender, RoutedEventArgs e) => ChangeWeek(_weekOffset + 1);

    private void ThisWeek_Click(object sender, RoutedEventArgs e) => ChangeWeek(0);

    private void RefreshSchedule_Click(object sender, RoutedEventArgs e) => _ = LoadScheduleAsync(forceRefresh: true);

    private void NoticeRetryButton_Click(object sender, RoutedEventArgs e) => _ = LoadScheduleAsync(forceRefresh: true);

    private void SeasonSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rebuildingSeasonSelector || SeasonSelector.SelectedItem is not ComboBoxItem { Tag: TvSeasonGroup group }) return;
        _selectedSeasonKey = SeasonKey(group);
        BuildSeasonBody();
        SeasonScroll.ScrollToTop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _noticeTimer.Stop();
        _posterCache.Clear();
        _pendingSeasonPosters.Clear();
        _calendar.Dispose();
        _airRadar.Dispose();
        GC.SuppressFinalize(this);
    }
}
