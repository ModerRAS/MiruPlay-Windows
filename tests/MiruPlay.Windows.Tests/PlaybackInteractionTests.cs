using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class PlaybackInteractionTests
{
    [Fact]
    public void SingleClickWaitsForDoubleClickWindowThenTogglesPlayback()
    {
        var arbiter = new PlaybackPointerArbiter();
        Assert.Equal(PlaybackPointerAction.None, arbiter.Press(100, 100, 1000, false, windowActive: true, 500).Action);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Release(1080, 500).Action);
        Assert.True(arbiter.HasPendingClick);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Elapsed(1499).Action);
        Assert.Equal(PlaybackPointerAction.TogglePlayback, arbiter.Elapsed(1580).Action);
        Assert.False(arbiter.HasPendingClick);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Elapsed(2000).Action);
    }

    [Fact]
    public void DoubleClickCancelsThePendingSingleClickAndOnlyTogglesFullscreen()
    {
        var arbiter = new PlaybackPointerArbiter();
        arbiter.Press(100, 100, 1000, false, true, 500);
        arbiter.Release(1060, 500);

        var second = arbiter.Press(102, 100, 1230, isDoubleClick: true, windowActive: true, 500);

        Assert.Equal(PlaybackPointerAction.ToggleFullscreen, second.Action);
        Assert.False(arbiter.HasPendingClick);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Release(1290, 500).Action);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Elapsed(5000).Action);
    }

    [Fact]
    public void PressAlreadyReportedAsDoubleClickAlsoTogglesFullscreenWithoutSingleClick()
    {
        var arbiter = new PlaybackPointerArbiter();
        Assert.Equal(PlaybackPointerAction.ToggleFullscreen, arbiter.Press(10, 10, 100, true, true, 500).Action);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Release(140, 500).Action);
        Assert.False(arbiter.HasPendingClick);
    }

    [Fact]
    public void DragBeyondThresholdDoesNotToggleAndInactiveWindowClickOnlySuppresses()
    {
        var arbiter = new PlaybackPointerArbiter(dragThresholdDip: 6);
        arbiter.Press(100, 100, 1000, false, true, 500);
        arbiter.Move(103, 103, buttonDown: true); // below squared threshold
        arbiter.Move(105, 104, buttonDown: true); // sqrt(41) > 6
        arbiter.Release(1150, 500);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Elapsed(5000).Action);

        Assert.Equal(PlaybackPointerAction.None, arbiter.Press(100, 100, 6000, false, windowActive: false, 500).Action);
        arbiter.Release(6060, 500);
        Assert.Equal(PlaybackPointerAction.None, arbiter.Elapsed(9000).Action);
    }

    [Fact]
    public void WheelAccumulatorHandlesHighResolutionDeltasReversalsAndHugeBursts()
    {
        var wheel = new PlaybackWheelAccumulator();
        Assert.Equal(0, wheel.Add(60, out var direction));
        Assert.Equal(0, direction);
        Assert.Equal(1, wheel.Add(60, out direction));
        Assert.Equal(1, direction);

        Assert.Equal(0, wheel.Add(-60, out direction)); // reversal drops the partial positive remainder
        Assert.Equal(0, direction);
        Assert.Equal(1, wheel.Add(-60, out direction));
        Assert.Equal(-1, direction);

        Assert.Equal(1, wheel.Add(1200, out direction)); // one bounded step for a synthetic burst
        Assert.Equal(1, direction);
        Assert.Equal(1, wheel.Add(120, out direction));
        Assert.Equal(0, wheel.Add(0, out direction));
    }
}
