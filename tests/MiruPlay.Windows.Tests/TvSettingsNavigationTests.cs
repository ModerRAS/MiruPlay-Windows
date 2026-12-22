using System.Windows.Threading;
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
