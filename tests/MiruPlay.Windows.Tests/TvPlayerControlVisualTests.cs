using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MiruPlay.Windows.Services;
using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

/// <summary>
/// Regression coverage for the TV music player chrome. Focus animation is a
/// render transform, so it must fit inside the gutters reserved by the real row.
/// </summary>
[Collection("WpfUi")]
public sealed class TvPlayerControlVisualTests
{
    [Fact]
    public void DisabledPlayerButtonsAreVisiblyDistinctFromEnabledOnes()
    {
        RunOnSta(() =>
        {
            WpfTestHost.EnsureStarted();
            var root = new Border();
            TvTheme.Apply(root);
            var accent = ((SolidColorBrush)TvTheme.Resource(root, "TvAccentBrush")).Color;
            var surface = ((SolidColorBrush)TvTheme.Resource(root, "TvSurfaceAltBrush")).Color;

            var chip = Mount(root, "TvChipButton", enabled: true);
            var disabledChip = Mount(root, "TvChipButton", enabled: false);
            Assert.Equal(1d, chip.Opacity);
            Assert.True(disabledChip.Opacity <= 0.45, $"Disabled chip opacity {disabledChip.Opacity} is too close to enabled");
            Assert.Equal(0d, Named<Border>(disabledChip, "Ring").Opacity);
            Assert.Equal(surface, BrushColor(Named<Border>(chip, "Bg")));
            Assert.Equal(surface, BrushColor(Named<Border>(disabledChip, "Bg")));

            // "Active but unavailable" (for example the fixed mode in private roam) must not look enabled.
            var activeChip = Mount(root, "TvChipButton", enabled: true, tag: "active");
            var disabledActiveChip = Mount(root, "TvChipButton", enabled: false, tag: "active");
            Assert.Equal(BrushColor(Named<Border>(activeChip, "Bg")), BrushColor(Named<Border>(disabledActiveChip, "Bg")));
            Assert.Equal(1d, activeChip.Opacity);
            Assert.True(disabledActiveChip.Opacity <= 0.45, $"Disabled active chip opacity {disabledActiveChip.Opacity} is too close to enabled");

            var primary = Mount(root, "TvPrimaryButton", enabled: true);
            var disabledPrimary = Mount(root, "TvPrimaryButton", enabled: false);
            Assert.Equal(accent, BrushColor(Named<Border>(primary, "Bg")));
            Assert.Equal(surface, BrushColor(Named<Border>(disabledPrimary, "Bg")));
            Assert.True(disabledPrimary.Opacity < primary.Opacity);
            Assert.Equal(0d, Named<Border>(disabledPrimary, "Ring").Opacity);
        });
    }

    [Fact]
    public void NowPlayingFocusHalosFitInsideReservedGuttersWithoutIntersectingNeighbours()
    {
        RunOnSta(() =>
        {
            WpfTestHost.EnsureStarted();
            var directory = Path.Combine(Path.GetTempPath(), "miruplay-player-layout-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
            var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
            var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false, EnableMusicBridge = true });
            try
            {
                shell.InitializeForSmokeTest();
                Pump();
                shell.SimulateAction(TvInputAction.Left);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Select);
                Pump();
                var music = Assert.IsType<TvMusicScreen>(shell.CurrentScreen);
                var buttons = music.NowPlayingButtonsForTest;
                Assert.Equal(8, buttons.Count);

                // Each button owns its layout slot. A focused template scales its
                // background and adds the ring outside that background, so the
                // visible extent can be wider than Width without changing layout.
                var slots = new List<(double Left, double Right, double FocusOverflow, string Label)>();
                var cursor = 0d;
                foreach (var button in buttons)
                {
                    Assert.True(double.IsFinite(button.Width) && button.Width > 0, $"Missing width for {button} ");
                    button.ApplyTemplate();
                    var ring = Named<Border>(button, "Ring");
                    var scale = FocusScale(button);
                    Assert.True(scale > 1, $"Missing focus scale for {button} ");
                    var ringOverflow = Math.Max(0, -ring.Margin.Left);
                    var focusedWidth = (button.Width + 2 * ringOverflow) * scale;
                    var overflow = (focusedWidth - button.Width) / 2;
                    var left = cursor + button.Margin.Left;
                    var right = left + button.Width;
                    slots.Add((left, right, overflow, button.Content?.ToString() ?? button.Name));
                    cursor = right + button.Margin.Right;
                }

                // At 1080p the open player column leaves 1102 px after the record stage and outer gutters.
                Assert.True(cursor <= 1102, $"Now Playing controls need {cursor} px, exceeding the 1102 px column");
                for (var i = 1; i < slots.Count; i++)
                {
                    var left = slots[i - 1];
                    var right = slots[i];
                    var gap = right.Left - left.Right;
                    Assert.True(gap > left.FocusOverflow + 0.5, $"{left.Label} focus halo crosses the {gap:F1} px gutter by {left.FocusOverflow - gap:F1} px");
                    Assert.True(gap > right.FocusOverflow + 0.5, $"{right.Label} focus halo crosses the {gap:F1} px gutter by {right.FocusOverflow - gap:F1} px");
                }

                // The two buttons flanking Play previously collided with its larger halo.
                var play = slots[1];
                var beforePlay = play.Left - slots[0].Right;
                var afterPlay = slots[2].Left - play.Right;
                Assert.True(beforePlay >= 14, $"Previous-to-Play gutter is only {beforePlay} px");
                Assert.True(afterPlay >= 14, $"Play-to-Next gutter is only {afterPlay} px");
            }
            finally
            {
                shell.Dispose();
                Pump();
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    [Fact]
    public void MusicNowPlayingHasNoAmbientAutoHideTimer()
    {
        var instanceFields = typeof(TvMusicScreen).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.DoesNotContain(instanceFields, field => field.Name.Contains("ambient", StringComparison.OrdinalIgnoreCase));
        var timers = instanceFields.Where(field => typeof(DispatcherTimer).IsAssignableFrom(field.FieldType)).Select(field => field.Name).ToArray();
        Assert.Equal(["_progressTimer"], timers);
    }

    [Fact]
    public void InlineLyricsUseOpenColumnHighlightWithoutCardsAndFollowPlayback()
    {
        RunOnSta(() =>
        {
            WpfTestHost.EnsureStarted();
            var directory = Path.Combine(Path.GetTempPath(), "miruplay-inline-lyrics-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var settingsPath = Path.Combine(directory, "settings.json");
            File.WriteAllText(settingsPath, """{"MediaSourceSchemaVersion":1,"MediaSources":[]}""");
            var context = new TvAppContext(settingsPath, Path.Combine(directory, "state.db"));
            var shell = new TvShellWindow(new TvShellOptions { Context = context, LoadLibrary = false, EnableMusicBridge = true });
            try
            {
                shell.InitializeForSmokeTest(); Pump();
                shell.SimulateAction(TvInputAction.Left);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Down);
                shell.SimulateAction(TvInputAction.Select); Pump();
                var music = Assert.IsType<TvMusicScreen>(shell.CurrentScreen);
                music.OpenNowPlaying(); Pump();
                Assert.True(music.IsNowPlaying);
                Assert.DoesNotContain(music.NowPlayingButtonsForTest, button => button.Content?.ToString() == "歌词");
                music.Measure(new Size(1920, 1080)); music.Arrange(new Rect(0, 0, 1920, 1080)); music.UpdateLayout(); Pump();

                var panel = FieldValue<Border>(music, "_npLyricsPanel");
                var scroll = FieldValue<ScrollViewer>(music, "_npLyricsScroll");
                Assert.Equal(Visibility.Visible, panel.Visibility);
                Assert.True(panel.ActualWidth > 0 && panel.ActualWidth <= 760.5, "Lyrics should occupy the right-hand column, not a full-screen overlay");
                Assert.True(scroll.ViewportHeight > 300, "Inline lyrics need a real scroll viewport");
                Assert.Null(typeof(TvMusicScreen).GetField("_lyricsOpen", BindingFlags.Instance | BindingFlags.NonPublic));
                var chrome = FieldValue<Grid>(music, "_npChrome");
                Assert.Same(chrome, panel.Parent);
                Assert.Same(scroll, panel.Child);
                Assert.Equal(new Thickness(0), panel.BorderThickness);
                Assert.Equal(new Thickness(0), panel.Padding);
                Assert.Equal(new CornerRadius(0), panel.CornerRadius);
                Assert.Equal(Colors.Transparent, BrushColor(panel));
                Assert.IsType<LinearGradientBrush>(scroll.OpacityMask);
                Assert.True(panel.ActualWidth < chrome.ActualWidth, "Lyrics must be an open column on the shared Now Playing surface, not a framed second pane");
                var artwork = FieldValue<Image>(music, "_npArtwork");
                var artMask = Assert.IsType<EllipseGeometry>(Assert.IsType<Grid>(artwork.Parent).Clip);
                Assert.Equal(170.5d, artMask.RadiusX);
                Assert.Equal(170.5d, artMask.RadiusY);

                // Keep the deterministic fixture independent of bridge updates while exercising the real scroll animation.
                FieldValue<DispatcherTimer>(music, "_progressTimer").Stop();
                var lines = Enumerable.Range(0, 18).Select(i => new NeteaseLyricLine(i * 1500L, $"Line {i}", $"译文 {i}")).ToArray();
                var lyrics = new NeteaseLyrics("inline-fixture", lines, false);
                SetField(music, "_lyrics", lyrics); SetField(music, "_lyricTrackId", "inline-fixture"); SetField(music, "_lyricLoading", false); SetField(music, "_lyricError", false);
                InvokePrivate(music, "RefreshLyricsPanel", new object?[] { null }); music.UpdateLayout(); Pump();
                Assert.Equal(0, FieldValue<int>(music, "_activeLyricIndex"));

                InvokePrivate(music, "UpdateInlineLyrics", new object?[] { 5100L }); music.UpdateLayout(); Pump();
                Assert.Equal(3, FieldValue<int>(music, "_activeLyricIndex"));
                var views = Assert.IsAssignableFrom<System.Collections.IList>(typeof(TvMusicScreen).GetField("_lyricViews", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(music));
                Assert.Equal(18, views.Count);
                var rows = views.Cast<object>().Select(view => Assert.IsType<Border>(view.GetType().GetField("Item2")!.GetValue(view))).ToArray();
                var mains = views.Cast<object>().Select(view => Assert.IsType<TextBlock>(view.GetType().GetField("Item3")!.GetValue(view))).ToArray();
                var translations = views.Cast<object>().Select(view => view.GetType().GetField("Item4")!.GetValue(view) as TextBlock).ToArray();
                var primary = Assert.IsType<SolidColorBrush>(mains[3].Foreground).Color;
                Assert.Equal(primary, ((SolidColorBrush)TvTheme.Resource(music, "TvTextBrush")).Color);
                Assert.All(rows, row => Assert.Equal(Colors.Transparent, BrushColor(row)));
                Assert.Equal(1d, rows[3].Opacity);
                Assert.True(rows[0].Opacity < rows[4].Opacity && rows[4].Opacity < rows[3].Opacity, "Distant lyrics should recede without painting a selection chip behind the active line");
                Assert.Equal(33d, mains[3].FontSize);
                Assert.Equal(FontWeights.SemiBold, mains[3].FontWeight);
                Assert.Equal(26d, mains[0].FontSize);
                Assert.Equal(FontWeights.Normal, mains[0].FontWeight);
                Assert.NotNull(translations[3]);
                Assert.Equal(primary, Assert.IsType<SolidColorBrush>(translations[3]!.Foreground).Color);
                Assert.Equal(21d, translations[3]!.FontSize);
                var firstTarget = FieldValue<double>(music, "_lyricScrollTarget");
                Assert.True(firstTarget > 0, "The viewport should target the active line below the top spacer");
                Assert.True(music.HasAnimatedProperties, "Auto-follow should animate the scroll offset, not only remember an index");
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                PumpFor(650);

                InvokePrivate(music, "UpdateInlineLyrics", new object?[] { 12000L }); PumpFor(650);
                Assert.Equal(8, FieldValue<int>(music, "_activeLyricIndex"));
                Assert.True(FieldValue<double>(music, "_lyricScrollTarget") > firstTarget, "Later lines should advance the scroll target");
                Assert.Equal(1d, rows[8].Opacity);
                Assert.True(rows[3].Opacity < 1d);
                Assert.Equal(33d, mains[8].FontSize);
                Assert.Equal(26d, mains[3].FontSize);
                Assert.Equal(21d, translations[8]!.FontSize);
                Assert.Equal(19d, translations[3]!.FontSize);
                InvokePrivate(music, "UpdateInlineLyrics", new object?[] { 11900L }); PumpFor(80);
                Assert.Equal(7, FieldValue<int>(music, "_activeLyricIndex"));
            }
            finally
            {
                shell.Dispose();
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static Button Mount(Border root, string style, bool enabled, string? tag = null)
    {
        var button = new Button { Width = 180, Height = 56, Style = TvTheme.Style(root, style), IsEnabled = enabled, Tag = tag };
        root.Child = button;
        root.Measure(new Size(1920, 1080));
        root.Arrange(new Rect(0, 0, 1920, 1080));
        root.UpdateLayout();
        button.ApplyTemplate();
        return button;
    }

    private static T Named<T>(Button button, string name) where T : class
    {
        return Assert.IsType<T>(button.Template.FindName(name, button));
    }

    private static Color BrushColor(Border border) => Assert.IsType<SolidColorBrush>(border.Background).Color;

    private static double FocusScale(Button button)
    {
        var template = Assert.IsType<ControlTemplate>(button.Template);
        var trigger = Assert.Single(template.Triggers.OfType<Trigger>(), item => item.Property == UIElement.IsKeyboardFocusedProperty && Equals(item.Value, true));
        var storyboard = Assert.Single(trigger.EnterActions.OfType<BeginStoryboard>()).Storyboard;
        var animations = storyboard.Children.OfType<DoubleAnimation>().Where(item => Storyboard.GetTargetName(item) == "Scale").ToArray();
        Assert.Equal(2, animations.Length);
        Assert.Equal(animations[0].To, animations[1].To);
        return Assert.IsType<double>(animations[0].To);
    }

    private static T FieldValue<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(target));
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }

    private static object? InvokePrivate(object target, string name, object?[] arguments)
    {
        var method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method!.Invoke(target, arguments);
    }

    private static void PumpFor(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        do { Pump(); Thread.Sleep(20); } while (Environment.TickCount64 < until);
        Pump();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "TV player visual test timed out");
        Assert.Null(failure);
    }
}
