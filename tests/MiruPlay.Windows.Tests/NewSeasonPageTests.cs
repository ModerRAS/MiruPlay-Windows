using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using MiruPlay.Windows.Controls;
using MiruPlay.Windows.Converters;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

/// <summary>
/// Drives the real desktop 新番 page on an STA thread against a stubbed HTTP
/// handler and a temporary cache directory: Bangumi week board (week switching,
/// today highlight, matched/unmatched cards), AirRadar schedule with cache
/// fallback + retry, and the local-library season wall.
/// </summary>
public sealed class NewSeasonPageTests
{
    private const string BangumiCalendarJson = """
    [
      {"weekday":{"id":1},"items":[
        {"id":101,"name":"Monday Show","name_cn":"周一新番","air_date":"2020-01-06","air_weekday":1},
        {"id":103,"name":"Next Monday","name_cn":"下周一新番","air_date":"2026-01-13","air_weekday":1},
        {"id":102,"name":"Future Show","air_date":"2099-01-20","air_weekday":1}
      ]},
      {"weekday":{"id":2},"items":[{"id":201,"name":"Tuesday Show","name_cn":"周二新番","air_date":"2020-01-07","air_weekday":2}]},
      {"weekday":{"id":3},"items":[]},
      {"weekday":{"id":4},"items":[]},
      {"weekday":{"id":5},"items":[]},
      {"weekday":{"id":6},"items":[]},
      {"weekday":{"id":7},"items":[]}
    ]
    """;

    private const string AirRadarJson = """
    {
      "schemaVersion": 1,
      "season": "2026-fall",
      "timezone": "Asia/Tokyo",
      "items": [
        {"subjectId":501,"name":"Tuesday Radar","nameCn":"周二雷达番","airDate":"2026-10-06","weekday":2,"time":"23:30","timeKnown":true},
        {"subjectId":502,"name":"Radar Unknown","airDate":"2026-10-06","weekday":3,"time":null,"timeKnown":false}
      ]
    }
    """;

    private static readonly TimeZoneInfo UtcPlus8 = TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");
    private static readonly DateTimeOffset FixedNow = new(2026, 1, 7, 10, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void DesktopNewSeasonPageRendersBangumiAndAirRadarSchedulesAndSeasonWall()
    {
        RunInSta(() =>
        {
            using var application = new TestApplication();
            BangumiWeekBoard();
            AirRadarScheduleAndStaleRefresh();
            AirRadarFallbackRetriesIntoRadarData();
            SeasonWallFollowsLibraryAndKeepsSelection();
        });
    }

    private static void BangumiWeekBoard()
    {
        var directory = NewTempDirectory();
        var handler = new StubHandler(request =>
            request.RequestUri?.AbsoluteUri == TvBangumiCalendarService.CalendarUrl
                ? Json(BangumiCalendarJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var matched = Series(1, "周一新番", "2026-01-05", 101);
        var page = new NewSeasonPage(() => handler, () => FixedNow, UtcPlus8, directory);
        try
        {
            page.Configure(() => string.Empty);
            page.SetSeries([matched]);
            var requested = new List<LibrarySeries>();
            page.SeriesRequested += (_, e) => requested.Add(e.Series);
            var window = ShowWindow(page);
            try
            {
                page.OnActivated();
                WaitUntil(() => !page.IsScheduleLoading && ScheduleCards(page).Count > 0, "Bangumi calendar");

                Assert.Equal(NewSeasonTab.Schedule, page.CurrentTab);
                Assert.Equal("1月5日 – 1月11日", Find<TextBlock>(page, "WeekRangeText").Text);
                var body = Find<StackPanel>(page, "ScheduleBody");
                Assert.Equal(7, body.Children.OfType<StackPanel>().Count());

                var cards = ScheduleCards(page);
                Assert.Equal(2, cards.Count);
                Assert.Equal("周一新番 · 1/5", AutomationProperties.GetName(cards[0]));
                Assert.Same(matched, cards[0].Tag);
                Assert.Equal("周二新番 · 1/6 · 未在媒体库", AutomationProperties.GetName(cards[1]));
                Assert.Null(cards[1].Tag);
                var texts = Texts(body);
                Assert.Contains("星期三", texts);
                Assert.Contains("1月7日", texts);
                Assert.Equal(1, texts.Count(text => text == "今天"));

                var previous = Find<Button>(page, "PreviousWeekButton");
                var next = Find<Button>(page, "NextWeekButton");
                var thisWeek = Find<Button>(page, "ThisWeekButton");
                Assert.True(previous.IsEnabled);
                Assert.True(next.IsEnabled);
                Assert.Equal(Visibility.Collapsed, thisWeek.Visibility);

                Click(next);
                Assert.Equal("1月12日 – 1月18日", Find<TextBlock>(page, "WeekRangeText").Text);
                Assert.False(next.IsEnabled);
                Assert.True(previous.IsEnabled);
                Assert.Equal(Visibility.Visible, thisWeek.Visibility);
                var nextWeekCards = ScheduleCards(page);
                Assert.Equal(3, nextWeekCards.Count);
                Assert.Contains(nextWeekCards, card =>
                    AutomationProperties.GetName(card).StartsWith("下周一新番 · 1/12", StringComparison.Ordinal));
                Assert.DoesNotContain("今天", Texts(body));

                Click(thisWeek);
                Assert.Equal("1月5日 – 1月11日", Find<TextBlock>(page, "WeekRangeText").Text);
                Assert.True(previous.IsEnabled);
                Assert.Equal(2, ScheduleCards(page).Count);

                Click(previous);
                Assert.Equal("12月29日 – 1月4日", Find<TextBlock>(page, "WeekRangeText").Text);
                Assert.False(previous.IsEnabled);
                Assert.Equal(Visibility.Visible, thisWeek.Visibility);
                Assert.Equal(2, ScheduleCards(page).Count);
                Click(thisWeek);
                Assert.Equal("1月5日 – 1月11日", Find<TextBlock>(page, "WeekRangeText").Text);

                Click(ScheduleCards(page).Single(card => ReferenceEquals(card.Tag, matched)));
                Assert.Same(matched, Assert.Single(requested));

                var notice = Find<TextBlock>(page, "NoticeText");
                var noticeBar = Find<Border>(page, "NoticeBar");
                Assert.Equal(Visibility.Collapsed, noticeBar.Visibility);
                Click(ScheduleCards(page).Single(card => card.Tag is null));
                Assert.Equal(Visibility.Visible, noticeBar.Visibility);
                Assert.Equal("「周二新番」未在媒体库中", notice.Text);
                Assert.Equal(Visibility.Collapsed, Find<Button>(page, "NoticeRetryButton").Visibility);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            page.Dispose();
            Directory.Delete(directory, true);
        }
    }

    private static void AirRadarScheduleAndStaleRefresh()
    {
        var directory = NewTempDirectory();
        var radarDown = false;
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://radar.example/api/schedule/latest")
                return radarDown ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(AirRadarJson);
            if (url == TvBangumiCalendarService.CalendarUrl) return Json(BangumiCalendarJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var matched = Series(2, "周二雷达番", "2026-10-06", 501);
        var page = new NewSeasonPage(() => handler, () => FixedNow, UtcPlus8, directory);
        try
        {
            page.Configure(() => "https://radar.example");
            page.SetSeries([matched]);
            var window = ShowWindow(page);
            try
            {
                page.OnActivated();
                WaitUntil(() => !page.IsScheduleLoading && ScheduleCards(page).Count > 0, "AirRadar schedule");

                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(page, "WeekNavPanel").Visibility);
                var source = Find<TextBlock>(page, "ScheduleSourceText");
                Assert.Equal(Visibility.Visible, source.Visibility);
                Assert.Equal("2026-fall 新番时间表", source.Text);
                var cards = ScheduleCards(page);
                Assert.Equal(2, cards.Count);
                Assert.Equal("周二雷达番 · 22:30", AutomationProperties.GetName(cards[0]));
                Assert.Same(matched, cards[0].Tag);
                Assert.Equal("Radar Unknown · 时间未知 · 未在媒体库", AutomationProperties.GetName(cards[1]));
                Assert.Null(cards[1].Tag);
                Assert.Equal(Visibility.Collapsed, Find<Border>(page, "NoticeBar").Visibility);

                radarDown = true;
                Click(Find<Button>(page, "RefreshScheduleButton"));
                WaitUntil(
                    () => !page.IsScheduleLoading && Find<Border>(page, "NoticeBar").Visibility == Visibility.Visible,
                    "stale AirRadar notice");
                Assert.Equal("时间表数据源暂不可用，显示缓存数据", Find<TextBlock>(page, "NoticeText").Text);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(page, "WeekNavPanel").Visibility);
                Assert.Equal("2026-fall 新番时间表", source.Text);
                Assert.Equal(2, ScheduleCards(page).Count);
                Assert.Equal(Visibility.Collapsed, Find<Button>(page, "NoticeRetryButton").Visibility);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            page.Dispose();
            Directory.Delete(directory, true);
        }
    }

    private static void AirRadarFallbackRetriesIntoRadarData()
    {
        var directory = NewTempDirectory();
        var radarDown = true;
        var handler = new StubHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://radar-down.example/api/schedule/latest")
                return radarDown ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(AirRadarJson);
            if (url == TvBangumiCalendarService.CalendarUrl) return Json(BangumiCalendarJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var matched = Series(1, "周一新番", "2026-01-05", 101);
        var page = new NewSeasonPage(() => handler, () => FixedNow, UtcPlus8, directory);
        try
        {
            page.Configure(() => "https://radar-down.example");
            page.SetSeries([matched]);
            var window = ShowWindow(page);
            try
            {
                page.OnActivated();
                WaitUntil(() => !page.IsScheduleLoading && ScheduleCards(page).Count > 0, "Bangumi fallback");

                Assert.Equal(Visibility.Visible, Find<StackPanel>(page, "WeekNavPanel").Visibility);
                Assert.Equal(Visibility.Collapsed, Find<TextBlock>(page, "ScheduleSourceText").Visibility);
                Assert.Equal("1月5日 – 1月11日", Find<TextBlock>(page, "WeekRangeText").Text);
                Assert.Equal(2, ScheduleCards(page).Count);
                Assert.Equal(Visibility.Visible, Find<Border>(page, "NoticeBar").Visibility);
                Assert.Equal("时间表数据源不可用，已回退到内置日历", Find<TextBlock>(page, "NoticeText").Text);
                var retry = Find<Button>(page, "NoticeRetryButton");
                Assert.Equal(Visibility.Visible, retry.Visibility);

                radarDown = false;
                Click(retry);
                WaitUntil(
                    () => !page.IsScheduleLoading
                        && Find<TextBlock>(page, "ScheduleSourceText").Visibility == Visibility.Visible
                        && Find<Border>(page, "NoticeBar").Visibility == Visibility.Collapsed,
                    "AirRadar retry");
                Assert.Equal("2026-fall 新番时间表", Find<TextBlock>(page, "ScheduleSourceText").Text);
                Assert.Equal(Visibility.Collapsed, Find<StackPanel>(page, "WeekNavPanel").Visibility);
                Assert.Equal(2, ScheduleCards(page).Count);
                Assert.Equal("周二雷达番 · 22:30 · 未在媒体库", AutomationProperties.GetName(ScheduleCards(page)[0]));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            page.Dispose();
            Directory.Delete(directory, true);
        }
    }

    private static void SeasonWallFollowsLibraryAndKeepsSelection()
    {
        var directory = NewTempDirectory();
        var handler = new StubHandler(request =>
            request.RequestUri?.AbsoluteUri == TvBangumiCalendarService.CalendarUrl
                ? Json(BangumiCalendarJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var autumnTuesday = Series(11, "秋番周二", "2026-10-06");
        var autumnWednesday = Series(12, "秋番周三", "2026-10-07");
        var springMonday = Series(13, "春番周一", "2026-04-06");
        var unknownDate = Series(14, "未知日期", null);
        var page = new NewSeasonPage(() => handler, () => FixedNow, UtcPlus8, directory);
        try
        {
            page.Configure(() => string.Empty);
            page.SetSeries([autumnTuesday, autumnWednesday, springMonday, unknownDate]);
            var requested = new List<LibrarySeries>();
            page.SeriesRequested += (_, e) => requested.Add(e.Series);
            var libraryRequested = false;
            page.LibraryRequested += (_, _) => libraryRequested = true;
            var window = ShowWindow(page);
            try
            {
                Click(Find<Button>(page, "SeasonTabButton"));
                Assert.Equal(NewSeasonTab.Season, page.CurrentTab);
                Assert.Equal(Visibility.Collapsed, Find<ScrollViewer>(page, "ScheduleScroll").Visibility);
                Assert.Equal(Visibility.Visible, Find<ScrollViewer>(page, "SeasonScroll").Visibility);
                Assert.Equal(Visibility.Visible, Find<Grid>(page, "SeasonToolbar").Visibility);

                var selector = Find<ComboBox>(page, "SeasonSelector");
                Assert.True(selector.IsEnabled);
                Assert.Equal(3, selector.Items.Count);
                Assert.Equal(0, selector.SelectedIndex);
                Assert.Equal("2026年9月新番 · 2 部", ((TextBlock)((ComboBoxItem)selector.Items[0]!).Content).Text);
                Assert.Equal("共 2 部 · 按更新星期分组", Find<TextBlock>(page, "SeasonCountText").Text);
                var cards = SeasonCards(page);
                Assert.Equal(2, cards.Count);
                Assert.Same(autumnTuesday, cards[0].Tag);
                Assert.Same(autumnWednesday, cards[1].Tag);
                Assert.Equal("秋番周二", AutomationProperties.GetName(cards[0]));
                var texts = Texts(Find<StackPanel>(page, "SeasonBody"));
                Assert.Contains("星期二", texts);
                Assert.Contains("星期三", texts);

                Click(cards[0]);
                Assert.Same(autumnTuesday, Assert.Single(requested));

                selector.SelectedIndex = 1;
                Assert.Equal("共 1 部 · 按更新星期分组", Find<TextBlock>(page, "SeasonCountText").Text);
                Assert.Same(springMonday, Assert.Single(SeasonCards(page)).Tag);
                Assert.Contains("星期一", Texts(Find<StackPanel>(page, "SeasonBody")));

                selector.SelectedIndex = 2;
                Assert.Same(unknownDate, Assert.Single(SeasonCards(page)).Tag);
                Assert.Contains("未知星期", Texts(Find<StackPanel>(page, "SeasonBody")));

                var nextWinter = Series(15, "明年冬番", "2027-01-05");
                page.SetSeries([autumnTuesday, autumnWednesday, springMonday, unknownDate, nextWinter]);
                Assert.Equal(4, selector.Items.Count);
                Assert.Equal(3, selector.SelectedIndex);
                var selectedGroup = Assert.IsType<TvSeasonGroup>(((ComboBoxItem)selector.SelectedItem!).Tag);
                Assert.True(selectedGroup.IsUnknown);
                Assert.Same(unknownDate, Assert.Single(SeasonCards(page)).Tag);

                page.SetSeries([]);
                Assert.False(selector.IsEnabled);
                Assert.Empty(selector.Items);
                var body = Find<StackPanel>(page, "SeasonBody");
                Assert.Contains("媒体库还没有内容", Texts(body));
                var openLibrary = body.Children.OfType<StackPanel>()
                    .SelectMany(panel => panel.Children.OfType<Button>())
                    .Single();
                Assert.Equal("前往片库", openLibrary.Content);
                Click(openLibrary);
                Assert.True(libraryRequested);

                Click(Find<Button>(page, "ScheduleTabButton"));
                WaitUntil(() => !page.IsScheduleLoading && ScheduleCards(page).Count > 0, "schedule with empty library");
                Assert.Equal(Visibility.Visible, Find<ScrollViewer>(page, "ScheduleScroll").Visibility);
                Assert.Equal("1月5日 – 1月11日", Find<TextBlock>(page, "WeekRangeText").Text);
                Assert.Equal(2, ScheduleCards(page).Count);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            page.Dispose();
            Directory.Delete(directory, true);
        }
    }

    private static Window ShowWindow(NewSeasonPage page)
    {
        var window = new Window
        {
            Content = page,
            Width = 1200,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 40,
            Top = 40,
        };
        window.Show();
        Pump();
        return window;
    }

    private static LibrarySeries Series(long id, string title, string? airDate, params int[] bangumiIds) => new(
        id,
        $"uuid-{id}",
        title,
        null,
        string.Empty,
        null,
        airDate,
        [],
        null,
        [],
        [])
    {
        ExternalIds = bangumiIds
            .Select(bangumiId => new ExternalMetadataId(
                "Bangumi",
                bangumiId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList(),
    };

    private static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "miruplay-newseason-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static T Find<T>(FrameworkElement root, string name) where T : class =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"Missing named element {name}");

    private static List<Button> ScheduleCards(NewSeasonPage page) =>
        Find<StackPanel>(page, "ScheduleBody").Children.OfType<StackPanel>()
            .SelectMany(section => section.Children.OfType<WrapPanel>())
            .SelectMany(panel => panel.Children.OfType<Button>())
            .ToList();

    private static List<Button> SeasonCards(NewSeasonPage page) =>
        Find<StackPanel>(page, "SeasonBody").Children.OfType<WrapPanel>()
            .SelectMany(panel => panel.Children.OfType<Button>())
            .ToList();

    private static List<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        CollectTexts(root, texts);
        return texts;
    }

    private static void CollectTexts(DependencyObject root, List<string> texts)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is TextBlock block) texts.Add(block.Text);
            if (child is DependencyObject dependency) CollectTexts(dependency, texts);
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private static void WaitUntil(Func<bool> condition, string description, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + description);
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static void RunInSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(90)), "NewSeasonPage UI test timed out");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class TestApplication : IDisposable
    {
        public TestApplication() => WpfTestHost.EnsureStarted();

        public void Dispose() { }
    }
}
