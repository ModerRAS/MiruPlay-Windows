using System.Reflection;
using System.Windows.Threading;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvSeasonScreenNavigationTests
{
    [Fact]
    public void WeekdayColumnsNavigateInsideTheirOwnGrid()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                WpfTestHost.EnsureStarted();
                Run();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Season navigation test timed out");
        Assert.Null(failure);
    }

    private static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-season-nav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
        var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
        TvSeasonScreen? screen = null;
        try
        {
            Assert.Equal(DayOfWeek.Monday, new DateOnly(2026, 4, 6).DayOfWeek);
            Assert.Equal(DayOfWeek.Tuesday, new DateOnly(2026, 4, 7).DayOfWeek);
            var series = new List<LibrarySeries>();
            for (var index = 1; index <= 2; index++) series.Add(Series(index, $"Monday {index}", "2026-04-06"));
            for (var index = 1; index <= 8; index++) series.Add(Series(10 + index, $"Tuesday {index}", "2026-04-07"));
            var backingField = typeof(TvAppContext).GetField("<AllSeries>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(backingField);
            backingField!.SetValue(context, series);

            // A null shell is sufficient: navigation never invokes click callbacks.
            screen = new TvSeasonScreen(context, null!);
            Assert.True(screen.FocusInitial());
            Assert.True(screen.HandleAction(TvInputAction.Right));

            var dayZones = screen.Zones.Where(zone => zone.Id.StartsWith("season-grid", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, dayZones.Count);
            Assert.Equal(2, dayZones[0].Items.Count);
            Assert.Equal(8, dayZones[1].Items.Count);
            Assert.Equal(6, dayZones[1].Columns);

            // Down from Monday's first card lands on Tuesday's first card in that column;
            // the old flattened zone jumped to the fifth Tuesday card instead.
            screen.FocusZone(dayZones[0], 0);
            Assert.True(screen.HandleAction(TvInputAction.Down));
            Assert.Same(dayZones[1], screen.ActiveZone);
            Assert.Equal(0, screen.ActiveIndex);

            Assert.True(screen.HandleAction(TvInputAction.Down));
            Assert.Same(dayZones[1], screen.ActiveZone);
            Assert.Equal(6, screen.ActiveIndex);
            Assert.True(screen.HandleAction(TvInputAction.Right));
            Assert.Equal(7, screen.ActiveIndex);
            Assert.True(screen.HandleAction(TvInputAction.Left));
            Assert.Equal(6, screen.ActiveIndex);

            // A middle-column Tuesday card is not at the left navigation edge.
            screen.FocusZone(dayZones[1], 4);
            Assert.True(screen.HandleAction(TvInputAction.Left));
            Assert.Same(dayZones[1], screen.ActiveZone);
            Assert.Equal(3, screen.ActiveIndex);

            // Up from Tuesday's top row returns to Monday's last row in the same column.
            screen.FocusZone(dayZones[1], 0);
            Assert.True(screen.HandleAction(TvInputAction.Up));
            Assert.Same(dayZones[0], screen.ActiveZone);
            Assert.Equal(0, screen.ActiveIndex);
        }
        finally
        {
            screen?.Dispose();
            context.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    private static LibrarySeries Series(long id, string title, string airDate) =>
        new(id, $"uuid-{id}", title, null, string.Empty, 2026, airDate, [], null, [], []);
}
