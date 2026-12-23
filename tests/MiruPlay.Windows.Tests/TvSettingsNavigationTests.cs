using System.Windows.Threading;
using System.Text.Json;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

/// <summary>
/// TV settings interaction contract: left/right switches between the rail and the list;
/// a value can only be changed after Select enters that row's edit mode.
/// </summary>
[Collection("WpfUi")]
public sealed class TvSettingsNavigationTests
{
    [Fact]
    public void BrowseModeLeavesSettingsForTheRailAndReturnsToSameRowWithoutAdjusting() => OnSta((context, shell) =>
    {
        var screen = Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
        var original = context.Settings.PlaybackEndAction;
        shell.SimulateAction(TvInputAction.Down);
        shell.SimulateAction(TvInputAction.Down);
        Pump();
        var row = screen.ActiveIndex;
        Assert.True(row > 0);

        shell.SimulateAction(TvInputAction.Left);
        Pump();
        Assert.True(shell.IsNavFocused);
        Assert.Equal(TvScreenId.Settings, shell.Navigator.Current);
        Assert.Equal(original, context.Settings.PlaybackEndAction);
        Assert.Equal(AppStrings.Get("tv.hint.nav"), shell.HintTextBlock.Text);

        shell.SimulateAction(TvInputAction.Left);
        Pump();
        Assert.True(shell.IsNavFocused);

        shell.SimulateAction(TvInputAction.Right);
        Pump();
        Assert.False(shell.IsNavFocused);
        Assert.Equal("settings", screen.ActiveZone?.Id);
        Assert.Equal(row, screen.ActiveIndex);
        Assert.Equal(original, context.Settings.PlaybackEndAction);
        Assert.Equal(AppStrings.Get("tv.hint.settings"), shell.HintTextBlock.Text);
    });

    [Fact]
    public void SelectEntersEditModeThenLeftRightAdjustAndLeftFromBrowseLeavesToRail() => OnSta((context, shell) =>
    {
        var screen = Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
        var original = context.Settings.PlaybackEndAction;
        Assert.Equal("settings", screen.ActiveZone?.Id);
        Assert.Equal(0, screen.ActiveIndex);
        Assert.False(screen.IsEditing);

        shell.SimulateAction(TvInputAction.Left);
        Pump();
        Assert.True(shell.IsNavFocused);
        Assert.Equal(original, context.Settings.PlaybackEndAction);

        shell.SimulateAction(TvInputAction.Right);
        Pump();
        shell.SimulateAction(TvInputAction.Select);
        Pump();
        Assert.True(screen.IsEditing);
        Assert.True(screen.ShowsEditingAffordance);
        Assert.Equal(AppStrings.Get("tv.hint.settingsEditing"), shell.HintTextBlock.Text);

        shell.SimulateAction(TvInputAction.Right);
        Pump();
        Assert.NotEqual(original, context.Settings.PlaybackEndAction);
        Assert.False(shell.IsNavFocused);
        Assert.True(screen.ShowsEditingAffordance);

        shell.SimulateAction(TvInputAction.Left);
        Pump();
        Assert.Equal(original, context.Settings.PlaybackEndAction);

        shell.SimulateAction(TvInputAction.Back);
        Pump();
        Assert.False(screen.IsEditing);
        Assert.False(screen.ShowsEditingAffordance);
        Assert.Equal(AppStrings.Get("tv.hint.settings"), shell.HintTextBlock.Text);
        Assert.False(shell.IsNavFocused);

        shell.SimulateAction(TvInputAction.Left);
        Pump();
        Assert.True(shell.IsNavFocused);
        Assert.Equal(original, context.Settings.PlaybackEndAction);
    });

    [Fact]
    public void BackFromSettingsContentReturnsToRailThenLeavesSettings() => OnSta((context, shell) =>
    {
        shell.SimulateAction(TvInputAction.Back);
        Pump();
        Assert.True(shell.IsNavFocused);
        Assert.Equal(TvScreenId.Settings, shell.Navigator.Current);
        Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);

        shell.SimulateAction(TvInputAction.Back);
        Pump();
        Assert.False(shell.IsNavFocused);
        Assert.Equal(TvScreenId.Home, shell.Navigator.Current);
    });

    [Fact]
    public void BackWhileEditingOnlyLeavesEditMode() => OnSta((context, shell) =>
    {
        var screen = Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
        shell.SimulateAction(TvInputAction.Select);
        Pump();
        Assert.True(screen.IsEditing);
        Assert.True(screen.ShowsEditingAffordance);

        shell.SimulateAction(TvInputAction.Back);
        Pump();
        Assert.False(screen.IsEditing);
        Assert.False(screen.ShowsEditingAffordance);
        Assert.False(shell.IsNavFocused);
        Assert.Equal(TvScreenId.Settings, shell.Navigator.Current);
    });

    [Fact]
    public void ActionRowsAreNotEnteredIntoEditMode() => OnSta((context, shell) =>
    {
        var screen = Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
        for (var i = 0; i < 40; i++) shell.SimulateAction(TvInputAction.Down);
        Pump();
        // Last focusable rows are action rows (update check / exit TV mode): Select must not leave a stale edit state.
        Assert.True(screen.ActiveIndex > 0);
        shell.SimulateAction(TvInputAction.Select);
        Pump();
        Assert.False(screen.IsEditing);
    });

    [Fact]
    public void EverySettingsRowIsBrowsedWithoutChangingValuesAndInteractiveRowsEnterEditMode() => OnSta((context, shell) =>
    {
        var screen = Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
        var zone = Assert.IsType<TvZone>(screen.ActiveZone);
        var rowCount = zone.Items.Count;
        Assert.True(rowCount >= 30, "expected the full settings list, found " + rowCount + " focusable rows");
        var interactiveIds = new List<string>();
        var allIds = new List<string>();

        for (var i = 0; i < rowCount; i++)
        {
            Assert.Equal(i, screen.ActiveIndex);
            var id = screen.ActiveRowId;
            allIds.Add(id);
            var before = JsonSerializer.Serialize(context.Settings);
            Assert.False(screen.IsEditing);

            // Browse mode must be inert: Right does nothing here, Left leaves for the rail and returns to this row.
            shell.SimulateAction(TvInputAction.Right);
            Pump();
            Assert.False(screen.IsEditing);
            Assert.Equal(before, JsonSerializer.Serialize(context.Settings));

            shell.SimulateAction(TvInputAction.Left);
            Pump();
            Assert.True(shell.IsNavFocused);
            Assert.Equal(TvScreenId.Settings, shell.Navigator.Current);
            Assert.Equal(before, JsonSerializer.Serialize(context.Settings));
            shell.SimulateAction(TvInputAction.Right);
            Pump();
            Assert.False(shell.IsNavFocused);
            Assert.Equal(i, screen.ActiveIndex);
            Assert.Equal(before, JsonSerializer.Serialize(context.Settings));

            if (screen.ActiveRowIsInteractive)
            {
                interactiveIds.Add(id);
                shell.SimulateAction(TvInputAction.Select);
                Pump();
                Assert.True(screen.IsEditing, id + ": Select must enter edit mode");
                Assert.True(screen.ShowsEditingAffordance, id + ": edit mode must be prominent");
                Assert.Equal(AppStrings.Get("tv.hint.settingsEditing"), shell.HintTextBlock.Text);

                shell.SimulateAction(TvInputAction.Right);
                Pump();
                Assert.True(screen.IsEditing, id + ": Right adjusts inside edit mode");
                Assert.True(screen.ShowsEditingAffordance, id + ": the edit pill must mirror the adjusted value");
                var afterRight = JsonSerializer.Serialize(context.Settings);
                Assert.True(afterRight != before, id + ": Right must change the setting");

                shell.SimulateAction(TvInputAction.Left);
                Pump();
                Assert.True(screen.IsEditing, id + ": Left stays in edit mode");
                Assert.True(screen.ShowsEditingAffordance, id + ": the edit pill must mirror the adjusted value");

                shell.SimulateAction(TvInputAction.Back);
                Pump();
                Assert.False(screen.IsEditing, id + ": Back leaves edit mode");
                Assert.False(screen.ShowsEditingAffordance, id + ": the edit affordance must disappear");
                Assert.Equal("settings", screen.ActiveZone?.Id);
                Assert.False(shell.IsNavFocused);
                Assert.Equal(AppStrings.Get("tv.hint.settings"), shell.HintTextBlock.Text);
            }
            else
            {
                // The exit row closes the shell; every other non-interactive row must ignore Select without entering edit mode.
                if (id != "exit")
                {
                    shell.SimulateAction(TvInputAction.Select);
                    Pump();
                }
                Assert.False(screen.IsEditing, id + ": non-interactive row must not enter edit mode");
                Assert.False(screen.ShowsEditingAffordance, id + ": non-interactive row must not show the edit affordance");
            }

            if (i + 1 < rowCount)
            {
                shell.SimulateAction(TvInputAction.Down);
                Pump();
            }
        }

        var expectedInteractiveIds = new List<string>
        {
            "endAction", "subtitle", "hdrMode", "audioPassthrough", "upscaleQuality", "anime4kPreset", "interpolation",
            "rifeFactor", "rifeModel", "rifeHeight", "rifeGpuThread",
            "startMode", "preset", "exitHold", "gamepad", "gamepadDeadzone", "gamepadLayout", "clock", "sound"
        };
        Assert.Equal(expectedInteractiveIds, interactiveIds);
        Assert.Contains("rifeStatus", allIds);
        Assert.Contains("gamepadBackend", allIds);
        Assert.Contains("sourceName", allIds);
        Assert.Contains("scheduleSource", allIds);
        Assert.Contains("updateCheck", allIds);
        Assert.Contains("version", allIds);
        Assert.Contains("exit", allIds);
    });

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void OnSta(Action<TvAppContext, TvShellWindow> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
            var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
            var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false });
            try
            {
                shell.InitializeForSmokeTest();
                shell.ShowSettings();
                Pump();
                Assert.IsType<TvSettingsScreen>(shell.CurrentScreen);
                body(context, shell);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                shell.Dispose();
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV settings navigation test timed out");
        Assert.Null(failure);
    }
}
