using System.Windows.Automation;
using System.Windows.Controls;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

[Collection("WpfUi")]
public sealed class TvDetailVersionChoiceTests
{
    [Fact]
    public void MultiVersionEpisodeOpensOnlyItsVersionsAndPlaysThePickedSource()
    {
        RunInSta(() =>
        {
            using var fixture = new Fixture(MultiVersionSeries());
            var plays = new List<(string Key, bool Resume)>();
            fixture.Screen.PlaybackLauncher = (_, episode, resume) => plays.Add((episode.ProgressKey, resume));

            Assert.True(fixture.Screen.FocusInitial());
            Assert.Equal("actions", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(3, fixture.Screen.ActiveZone!.Items.Count);
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Down));
            Assert.Equal("episodes", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(0, fixture.Screen.ActiveIndex);

            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));
            Assert.Empty(plays);
            Assert.Equal("versions", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(2, fixture.Screen.ActiveZone!.Items.Count);
            Assert.Equal(0, fixture.Screen.ActiveIndex);
            var firstChoice = Assert.IsType<Button>(fixture.Screen.ActiveZone.Items[0]);
            var accessibleName = AutomationProperties.GetName(firstChoice);
            Assert.Contains("第 1 集", accessibleName);
            Assert.Contains("bd", accessibleName);

            Assert.True(fixture.Screen.HandleAction(TvInputAction.Down));
            Assert.Equal(1, fixture.Screen.ActiveIndex);
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));

            var played = Assert.Single(plays);
            Assert.Equal("web-1", played.Key);
            Assert.False(played.Resume);
            Assert.Null(fixture.Screen.ActiveZone);
        });
    }

    [Fact]
    public void ChooserFocusesAndResumesTheLastWatchedVersionAndBackRestoresEpisodeFocus()
    {
        RunInSta(() =>
        {
            var series = MultiVersionSeries();
            series = series with
            {
                Episodes = series.Episodes.Select(episode => episode.ProgressKey == "web-1"
                    ? episode with { WatchedPositionMs = 360_000, WatchedDurationMs = 1_440_000, LastWatchedEpochMs = 50 }
                    : episode).ToList(),
            };
            using var fixture = new Fixture(series);
            var plays = new List<(string Key, bool Resume)>();
            fixture.Screen.PlaybackLauncher = (_, episode, resume) => plays.Add((episode.ProgressKey, resume));

            Assert.True(fixture.Screen.FocusInitial());
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Down));
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Right));
            Assert.Equal(1, fixture.Screen.ActiveIndex);
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));
            Assert.Equal("versions", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(0, fixture.Screen.ActiveIndex);

            Assert.False(fixture.Screen.HandleAction(TvInputAction.Back));
            Assert.True(fixture.Screen.HandleBack());
            Assert.Empty(plays);
            Assert.Equal("episodes", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(1, fixture.Screen.ActiveIndex);

            Assert.True(fixture.Screen.HandleAction(TvInputAction.Left));
            Assert.Equal(0, fixture.Screen.ActiveIndex);
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));
            Assert.Equal("versions", fixture.Screen.ActiveZone?.Id);
            Assert.Equal(1, fixture.Screen.ActiveIndex);
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));
            var played = Assert.Single(plays);
            Assert.Equal("web-1", played.Key);
            Assert.True(played.Resume);
        });
    }

    [Fact]
    public void RemoteVersionChooserShowsDecodedNamesAndFolders()
    {
        RunInSta(() =>
        {
            const string folder = "https://dav.example.com/dav/%E5%8A%A8%E6%BC%AB/Show/Season%201";
            var series = new LibrarySeries(9, "series-9", "Remote Show", null, "", 2026, null, [], null,
            [
                Episode(1, $"{folder}/Show%20-%2001%20BD.mkv", 1, 1, "bd-1") with { Title = "" },
                Episode(2, $"{folder}/Show%20-%2001%20WEB.mkv", 1, 1, "web-1") with { Title = "" },
            ], []);
            using var fixture = new Fixture(series);

            Assert.True(fixture.Screen.FocusInitial());
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Down));
            Assert.True(fixture.Screen.HandleAction(TvInputAction.Select));
            Assert.Equal("versions", fixture.Screen.ActiveZone?.Id);

            var first = Assert.IsType<Button>(fixture.Screen.ActiveZone!.Items[0]);
            var content = Assert.IsType<StackPanel>(first.Content);
            var texts = content.Children.OfType<TextBlock>().Select(text => text.Text).ToList();
            Assert.Contains("Show - 01 BD.mkv", texts);
            Assert.Contains("https://dav.example.com/dav/动漫/Show/Season 1", texts);
            Assert.All(texts, text =>
            {
                Assert.DoesNotContain("%E5", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("%20", text, StringComparison.OrdinalIgnoreCase);
            });
            var accessible = AutomationProperties.GetName(first);
            Assert.Contains("Show - 01 BD.mkv", accessible);
            Assert.Contains("动漫", accessible);
            Assert.DoesNotContain("%E5", accessible, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void SingleVersionEpisodeAndContinueActionSkipTheChooser()
    {
        RunInSta(() =>
        {
            var single = new LibrarySeries(7, "series-7", "Test Series", null, "Summary", 2026, null, [], null,
                [Episode(1, @"bd\01.mkv", 1, 1, "bd-1"), Episode(2, @"bd\02.mkv", 1, 2, "bd-2")], []);
            using var singleFixture = new Fixture(single);
            var singlePlays = new List<string>();
            singleFixture.Screen.PlaybackLauncher = (_, episode, _) => singlePlays.Add(episode.ProgressKey);
            Assert.True(singleFixture.Screen.FocusInitial());
            Assert.True(singleFixture.Screen.HandleAction(TvInputAction.Down));
            Assert.True(singleFixture.Screen.HandleAction(TvInputAction.Select));
            Assert.Equal("bd-1", Assert.Single(singlePlays));
            Assert.Equal("episodes", singleFixture.Screen.ActiveZone?.Id);

            var series = MultiVersionSeries();
            series = series with
            {
                Episodes = series.Episodes.Select(episode => episode.ProgressKey == "web-1"
                    ? episode with { WatchedPositionMs = 360_000, WatchedDurationMs = 1_440_000, LastWatchedEpochMs = 50 }
                    : episode).ToList(),
            };
            using var multiFixture = new Fixture(series);
            var multiPlays = new List<(string Key, bool Resume)>();
            multiFixture.Screen.PlaybackLauncher = (_, episode, resume) => multiPlays.Add((episode.ProgressKey, resume));
            Assert.True(multiFixture.Screen.FocusInitial());
            Assert.True(multiFixture.Screen.HandleAction(TvInputAction.Select));
            var played = Assert.Single(multiPlays);
            Assert.Equal("web-1", played.Key);
            Assert.True(played.Resume);
        });
    }

    private static LibrarySeries MultiVersionSeries() => new(7, "series-7", "Test Series", null, "Summary", 2026, null, [], null,
    [
        Episode(1, @"bd\01.mkv", 1, 1, "bd-1"),
        Episode(2, @"web\01.mkv", 1, 1, "web-1"),
        Episode(3, @"bd\02.mkv", 1, 2, "bd-2"),
        Episode(4, @"web\02.mkv", 1, 2, "web-2"),
    ], []);

    private static LibraryEpisode Episode(long id, string path, int season, double number, string key) =>
        new(id, key, key, season, number, number, $"Episode {number}", path, TimeSpan.FromMinutes(24), []);

    private static void RunInSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV detail chooser test timed out");
        Assert.Null(failure);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory;
        private readonly TvAppContext _context;
        private readonly TvShellWindow _shell;

        public Fixture(LibrarySeries series)
        {
            _directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-version-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            var settingsPath = Path.Combine(_directory, "settings.json");
            File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
            _context = new TvAppContext(settingsPath, Path.Combine(_directory, "state.db"));
            _shell = new TvShellWindow(new TvShellOptions
            {
                Context = _context,
                LoadLibrary = false,
                GamepadSource = new FakeXInputSource(),
            });
            Screen = new TvDetailScreen(_context, _shell, series);
        }

        public TvDetailScreen Screen { get; }

        public void Dispose()
        {
            Screen.DisposeScreen();
            _shell.Dispose();
            try { Directory.Delete(_directory, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
