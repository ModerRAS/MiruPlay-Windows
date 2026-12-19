using System.Windows.Controls;
using System.Windows.Threading;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

[CollectionDefinition("WpfUi", DisableParallelization = true)]
public sealed class WpfUiCollectionDefinition
{
}

/// <summary>
/// Smoke test for the real borderless TV shell: constructs it on an STA thread
/// with a temporary settings/state database (no user data) and drives it through
/// the same action path remote keys use. It uses the deterministic smoke entry
/// point instead of creating an HWND, so the assertions do not depend on the WPF
/// message pump racing other tests (Application/Dispatcher state in the shared
/// test host).
/// </summary>
[Collection("WpfUi")]
public sealed class TvShellSmokeTests
{
    [Fact]
    public void ShellStartsOnHomeAndNavigatesWithRemoteActions()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Run();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV shell smoke test timed out");
        Assert.Null(failure);
    }

    private static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-shell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
        var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
        var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false });
        try
        {
            shell.InitializeForSmokeTest();

            Assert.Equal(TvScreenId.Home, shell.Navigator.Current);
            Assert.Equal(TvScreenId.Home, shell.CurrentScreen?.Id);
            Assert.NotNull(shell.CurrentScreen?.ActiveZone);
            Pump();

            shell.SimulateAction(TvInputAction.Down); // hero -> continue row
            shell.SimulateAction(TvInputAction.Up);   // back to hero
            Pump();

            shell.SimulateAction(TvInputAction.Left); // focus navigation rail
            shell.SimulateAction(TvInputAction.Down);
            shell.SimulateAction(TvInputAction.Select);
            Pump();

            Assert.True(
                shell.Navigator.Current == TvScreenId.Library && shell.CurrentScreen?.Id == TvScreenId.Library,
                $"expected Library, navigator={shell.Navigator.Current}, screen={shell.CurrentScreen?.Id}");

            shell.SimulateAction(TvInputAction.Back);
            Pump();
            Assert.True(
                shell.Navigator.Current == TvScreenId.Home,
                $"expected Home after Back, navigator={shell.Navigator.Current}, screen={shell.CurrentScreen?.Id}");
        }
        finally
        {
            shell.Dispose();
            Pump();
        }
    }

    [Fact]
    public void MusicEntryOpensTheOfflineHubWithFocusAndBackReturnsHome()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-music-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var settingsPath = Path.Combine(directory, "settings.json");
                File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
                var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
                var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false, EnableMusicBridge = true });
                try
                {
                    shell.InitializeForSmokeTest();
                    Pump();
                    shell.SimulateAction(TvInputAction.Left); // hero -> navigation rail
                    shell.SimulateAction(TvInputAction.Down); // Home -> Library
                    shell.SimulateAction(TvInputAction.Down); // -> Season
                    shell.SimulateAction(TvInputAction.Down); // -> Music
                    shell.SimulateAction(TvInputAction.Select);
                    Pump();
                    var music = Assert.IsType<TvMusicScreen>(shell.CurrentScreen);
                    Assert.Equal(TvScreenId.Music, shell.Navigator.Current);
                    Assert.Equal(TvMusicScreen.MusicView.Hub, music.ViewForTest);
                    Assert.NotNull(music.ActiveZone);
                    Assert.Equal("hub", music.ActiveZone!.Id); // The offline hub still has a usable, named retry control.
                    Assert.Equal(AppStrings.Get("tv.music.action.refresh"), Assert.IsType<Button>(music.ActiveZone.Items[0]).Content);
                    shell.SimulateAction(TvInputAction.Back);
                    Pump();
                    Assert.Equal(TvScreenId.Home, shell.Navigator.Current);
                    Assert.Equal(TvScreenId.Home, shell.CurrentScreen?.Id);
                }
                finally
                {
                    shell.Dispose();
                    Pump();
                }
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV music hub smoke test timed out");
        Assert.Null(failure);
    }

    [Fact]
    public void StoppingGamepadPollingDoesNotDisposeMusicBridge()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-bridge-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var settingsPath = Path.Combine(directory, "settings.json");
                File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
                var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
                var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false, EnableMusicBridge = true });
                try
                {
                    shell.InitializeForSmokeTest();
                    var bridge = Assert.IsType<NeteaseMusicBridge>(shell.MusicBridge);
                    var disposed = typeof(NeteaseMusicBridge).GetField("_disposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    Assert.NotNull(disposed);
                    var stopPolling = typeof(TvShellWindow).GetMethod("StopGamepadPolling", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    Assert.NotNull(stopPolling);
                    stopPolling.Invoke(shell, null);
                    Assert.False((bool)disposed.GetValue(bridge)!);
                    shell.Dispose();
                    Assert.True((bool)disposed.GetValue(bridge)!);
                }
                finally { shell.Dispose(); }
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV bridge lifecycle test timed out");
        Assert.Null(failure);
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
