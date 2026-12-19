using MiruPlay.Windows.Tv;

namespace MiruPlay.Windows.Tests;

public sealed class TvPlayerInteractionTests
{
    [Fact]
    public void SeekButtonsAreSymmetricTenSecondSteps()
    {
        Assert.Equal(10_000, TvPlayerInteraction.SeekStepMs);
        Assert.Equal(-10_000, TvPlayerInteraction.SeekDeltaMs(TvInputAction.SeekBack));
        Assert.Equal(10_000, TvPlayerInteraction.SeekDeltaMs(TvInputAction.SeekForward));
        Assert.Equal(0, TvPlayerInteraction.SeekDeltaMs(TvInputAction.Select));
    }

    [Fact]
    public void RevealingTheOsdFocusesPlayPauseNotPreviousEpisode()
    {
        var focus = TvPlayerInteraction.PrimaryFocus;
        Assert.Equal(new TvOsdFocus(0, 2), focus);
        Assert.Equal(TvPlayerInteraction.PlayPauseControlIndex, focus.Index);
        Assert.Equal(focus, TvPlayerInteraction.MoveFocus(focus, TvInputAction.Up));
    }

    [Theory]
    [InlineData(false, TvInputAction.Left, TvDirectionRoute.SeekBack)]
    [InlineData(false, TvInputAction.Right, TvDirectionRoute.SeekForward)]
    [InlineData(false, TvInputAction.Up, TvDirectionRoute.EnterFocus)]
    [InlineData(false, TvInputAction.Down, TvDirectionRoute.EnterFocus)]
    [InlineData(true, TvInputAction.Left, TvDirectionRoute.SeekBack)]
    [InlineData(true, TvInputAction.Right, TvDirectionRoute.SeekForward)]
    [InlineData(true, TvInputAction.Up, TvDirectionRoute.EnterFocus)]
    [InlineData(true, TvInputAction.Down, TvDirectionRoute.EnterFocus)]
    public void DirectPlaybackRoutesLeftRightToSeekAndUpDownToFocusReveal(bool osdVisible, TvInputAction action, TvDirectionRoute expected)
    {
        // The ambient OSD is only a readout; it must not turn bare Left/Right into focus navigation.
        Assert.Equal(expected, TvPlayerInteraction.RouteDirection(action, osdVisible, focusMode: false));
    }

    [Fact]
    public void VisibleFocusModeOwnsEveryDirectionUntilClosed()
    {
        foreach (var action in new[] { TvInputAction.Left, TvInputAction.Right, TvInputAction.Up, TvInputAction.Down })
        {
            Assert.Equal(TvDirectionRoute.MoveFocus, TvPlayerInteraction.RouteDirection(action, osdVisible: true, focusMode: true));
            // Malformed/hidden OSD while a stale focus flag is set recovers to the direct layer.
            Assert.NotEqual(TvDirectionRoute.MoveFocus, TvPlayerInteraction.RouteDirection(action, osdVisible: false, focusMode: true));
        }
        Assert.Equal(TvDirectionRoute.SeekBack, TvPlayerInteraction.RouteDirection(TvInputAction.Left, osdVisible: false, focusMode: true));
        Assert.Equal(TvDirectionRoute.SeekForward, TvPlayerInteraction.RouteDirection(TvInputAction.Right, osdVisible: false, focusMode: true));
        Assert.Equal(TvDirectionRoute.EnterFocus, TvPlayerInteraction.RouteDirection(TvInputAction.Up, osdVisible: false, focusMode: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => TvPlayerInteraction.RouteDirection(TvInputAction.Select, true, true));
    }

    [Fact]
    public void HorizontalMovementExploresTransportAndOptionRows()
    {
        var focus = TvPlayerInteraction.PrimaryFocus;
        focus = TvPlayerInteraction.MoveFocus(focus, TvInputAction.Left);
        Assert.Equal(new TvOsdFocus(0, TvPlayerInteraction.SeekBackControlIndex), focus);
        focus = TvPlayerInteraction.MoveFocus(focus, TvInputAction.Left);
        Assert.Equal(new TvOsdFocus(0, TvPlayerInteraction.PreviousControlIndex), focus);
        Assert.Equal(focus, TvPlayerInteraction.MoveFocus(focus, TvInputAction.Left));

        focus = TvPlayerInteraction.PrimaryFocus;
        focus = TvPlayerInteraction.MoveFocus(focus, TvInputAction.Right);
        Assert.Equal(new TvOsdFocus(0, TvPlayerInteraction.SeekForwardControlIndex), focus);
        focus = TvPlayerInteraction.MoveFocus(focus, TvInputAction.Right);
        Assert.Equal(new TvOsdFocus(0, TvPlayerInteraction.NextControlIndex), focus);
        Assert.Equal(focus, TvPlayerInteraction.MoveFocus(focus, TvInputAction.Right));

        var options = TvPlayerInteraction.PrimaryFocus with { Row = 1, Index = 3 };
        Assert.Equal(options, TvPlayerInteraction.MoveFocus(options, TvInputAction.Right));
        Assert.Equal(options with { Index = 0 }, TvPlayerInteraction.MoveFocus(TvPlayerInteraction.MoveFocus(TvPlayerInteraction.MoveFocus(TvPlayerInteraction.MoveFocus(options, TvInputAction.Left), TvInputAction.Left), TvInputAction.Left), TvInputAction.Left));
    }

    [Fact]
    public void DownFromPlayPauseLandsOnSpeedAndUpReturnsToPlayPause()
    {
        var options = TvPlayerInteraction.MoveFocus(TvPlayerInteraction.PrimaryFocus, TvInputAction.Down);
        Assert.Equal(new TvOsdFocus(1, TvPlayerInteraction.SpeedControlIndex), options);
        Assert.Equal(options, TvPlayerInteraction.MoveFocus(options, TvInputAction.Down));
        Assert.Equal(TvPlayerInteraction.PrimaryFocus, TvPlayerInteraction.MoveFocus(options, TvInputAction.Up));
    }

    [Fact]
    public void MovingBetweenRowsPreservesAlignedColumnAndClampsAtEdge()
    {
        var next = new TvOsdFocus(0, TvPlayerInteraction.NextControlIndex);
        var info = TvPlayerInteraction.MoveFocus(next, TvInputAction.Down);
        Assert.Equal(new TvOsdFocus(1, TvPlayerInteraction.InfoControlIndex), info);
        Assert.Equal(new TvOsdFocus(0, TvPlayerInteraction.SeekForwardControlIndex), TvPlayerInteraction.MoveFocus(info, TvInputAction.Up));
    }

    [Fact]
    public void MalformedFocusRecoversToPrimaryControl()
    {
        Assert.Equal(TvPlayerInteraction.PrimaryFocus, TvPlayerInteraction.MoveFocus(new TvOsdFocus(4, 99), TvInputAction.Left));
        Assert.Equal(TvPlayerInteraction.PrimaryFocus, TvPlayerInteraction.MoveFocus(new TvOsdFocus(1, -2), TvInputAction.Right));
    }

    [Fact]
    public void OpeningADrawerFocusesTheAlreadySelectedOption()
    {
        var subtitleItems = new List<TvOsdDrawerItem>
        {
            new("关闭", null, IsFocusable: true, IsSelected: false),
            new("简体中文", "SRT", IsFocusable: true, IsSelected: true),
            new("English", "SRT", IsFocusable: true, IsSelected: false),
        };
        Assert.Equal(1, TvPlayerInteraction.PreferredDrawerFocus(subtitleItems));

        var speedItems = new List<TvOsdDrawerItem>
        {
            new("0.5x", null, IsFocusable: true),
            new("0.75x", null, IsFocusable: true),
            new("1x", null, IsFocusable: true, IsSelected: true),
        };
        Assert.Equal(2, TvPlayerInteraction.PreferredDrawerFocus(speedItems));

        var information = new List<TvOsdDrawerItem>
        {
            new("视频", "H.264"),
            new("音频", "AAC"),
        };
        Assert.Equal(0, TvPlayerInteraction.PreferredDrawerFocus(information));
    }
}
