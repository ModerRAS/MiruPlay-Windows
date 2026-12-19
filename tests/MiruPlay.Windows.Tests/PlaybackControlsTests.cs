using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiruPlay.Windows.Controls;
using MiruPlay.Windows.Converters;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class PlaybackControlsTests
{
    [Fact]
    public void WpfPagesPresentHierarchyAndPreserveNativeControlKeys()
    {
        RunInSta(() =>
        {
            using var application = new TestApplication();
            var episode = new LibraryEpisode(
                1,
                "episode",
                "episode",
                1,
                1,
                1,
                "第一集",
                "episode.mkv",
                TimeSpan.FromMinutes(24),
                []);
            var series = new LibrarySeries(
                1,
                "series",
                "测试系列",
                null,
                "简介",
                2026,
                null,
                [],
                null,
                [episode],
                [new LibraryExtra(2, 1, 1, 1, "制作花絮", "extra.mkv", TimeSpan.FromMinutes(2))]);

            var detail = new SeriesDetailPage();
            detail.Present(SeriesDetailPresentation.BuildViewState(series));
            Assert.Equal("播放第一集", ((Button)detail.FindName("PrimaryActionButton")).Content);
            Assert.Single(((ListBox)detail.FindName("SeasonSelector")).Items);
            Assert.Single(((ListView)detail.FindName("ExtrasList")).Items);

            var queue = new MpvPlaybackQueue([episode], episode.ProgressKey);
            var playback = new PlaybackPage();
            playback.Present(PlaybackPagePresentation.BuildViewState(
                series,
                queue,
                episode,
                info: null,
                errorMessage: null,
                availableWidthDip: 1200,
                isFullscreen: false,
                isChromeVisible: true));
            var window = new Window { Content = playback, Width = 1440, Height = 810, ShowInTaskbar = false };
            window.Show();
            try
            {
                // Settle layout: the control overlay is hosted by one Popup over the video,
                // while all other controls live only in the options overflow.
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var root = (Grid)playback.FindName("PlaybackRoot");
                var stagePopup = (System.Windows.Controls.Primitives.Popup)playback.FindName("FullscreenChromePopup");
                var chrome = (Border)playback.FindName("ChromePanel");
                var overflowButton = (Button)playback.FindName("OptionsOverflowButton");
                Assert.Same(chrome, stagePopup.Child);
                Assert.Equal(2, root.RowDefinitions.Count);
                Assert.Contains(stagePopup, root.Children.Cast<UIElement>()); // popup is not an in-flow Grid row
                Assert.Null(playback.FindName("WindowChromeHost"));
                Assert.Null(playback.FindName("InlineOptionsPanel"));
                Assert.Equal(Visibility.Visible, overflowButton.Visibility);
                Assert.NotNull(playback.FindName("OverflowSpeedSelector"));
                Assert.NotNull((Button)playback.FindName("BackSeekButton"));
                Assert.NotNull((Button)playback.FindName("ForwardSeekButton"));
                var actions = new List<PlaybackPageAction>();
                playback.ActionRequested += (_, e) => actions.Add(e.Action);

                var playButton = (Button)playback.FindName("PlayPauseButton");
                Assert.True(playButton.Focus());
                var space = RaisePreviewKey(playback, window, Key.Space);
                Assert.False(space.Handled);
                Assert.Empty(actions);

                // F11 keeps its global semantics; Escape requests only "exit fullscreen",
                // leaving MainWindow to decide (and no-op when already windowed).
                var f11 = RaisePreviewKey(playback, window, Key.F11);
                Assert.True(f11.Handled);
                Assert.IsType<PlaybackToggleFullscreenAction>(Assert.Single(actions));

                actions.Clear();
                var escape = RaisePreviewKey(playback, window, Key.Escape);
                Assert.True(escape.Handled);
                Assert.IsType<PlaybackExitFullscreenAction>(Assert.Single(actions));

                actions.Clear();
                var forward = RaisePreviewKey(playback, window, Key.Right);
                Assert.True(forward.Handled);
                var seek = Assert.IsType<PlaybackSeekAction>(Assert.Single(actions));
                Assert.True(seek.IsAbsolute);
                Assert.True(seek.ValueMs > 0);

                actions.Clear();
                Assert.NotEqual(0, GetWindowLong(playback.VideoHost.Handle, -16) & 0x0100); // SS_NOTIFY receives native double clicks.
                SendMessage(playback.VideoHost.Handle, 0x0203, IntPtr.Zero, IntPtr.Zero);
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Assert.IsType<PlaybackToggleFullscreenAction>(Assert.Single(actions));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    private static KeyEventArgs RaisePreviewKey(UIElement target, Visual source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        target.RaiseEvent(args);
        return args;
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
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class TestApplication : IDisposable
    {
        public TestApplication() => WpfTestHost.EnsureStarted();

        public void Dispose() { }
    }
}
