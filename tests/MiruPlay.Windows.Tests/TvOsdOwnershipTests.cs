using System.Runtime.InteropServices;
using System.Windows.Interop;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

[Collection("WpfUi")]
public sealed class TvOsdOwnershipTests
{
    private const uint GwOwner = 4;

    [Fact]
    public void OsdWindowIsOwnedByTheShellSoWindowsVirtualDesktopHidesItWithTheHost()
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV OSD ownership test timed out");
        Assert.Null(failure);
    }

    private static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "miruplay-tv-osd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var settingsPath = Path.Combine(directory, "settings.json");
        File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
        var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
        var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false });
        try
        {
            // The HWND is enough: ownership is a Win32 window relationship and
            // does not require showing the fullscreen shell during tests.
            var shellHandle = new WindowInteropHelper(shell).EnsureHandle();
            var osd = shell.EnsureOsd();
            var osdHandle = new WindowInteropHelper(osd).Handle;

            Assert.NotEqual(IntPtr.Zero, shellHandle);
            Assert.NotEqual(IntPtr.Zero, osdHandle);
            Assert.Same(shell, osd.Owner);
            // An unowned layered WPF window gets a hidden parking owner and the
            // virtual-desktop manager leaves it visible on every desktop. A real
            // owner makes Windows cloak the OSD together with the video shell.
            Assert.Equal(shellHandle, GetWindow(osdHandle, GwOwner));
        }
        finally
        {
            shell.Dispose();
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
}
