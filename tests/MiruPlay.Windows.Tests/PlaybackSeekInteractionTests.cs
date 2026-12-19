using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tests;

public sealed class PlaybackSeekInteractionTests
{
    [Fact]
    public void DraggingKeepsDraftWhileRemoteSnapshotsArriveAndSubmitsOnlyOnRelease()
    {
        var state = PlaybackSeekState.BeginPointer(10_000);
        state = state.DragTo(24_500, 120_000);
        state = state.Observe(10_400, 120_000, TimeSpan.FromMilliseconds(80));

        Assert.True(state.IsPointerHeld);
        Assert.Equal(24_500, state.DraftMs);
        Assert.False(state.IsPending);

        var (released, submit) = state.CompletePointer();

        Assert.False(released.IsPointerHeld);
        Assert.Equal(24_500, submit);
        Assert.Equal(24_500, released.PendingTargetMs);
    }

    [Fact]
    public void StaleSnapshotDuringInFlightSeekDoesNotBounceThumbBackwards()
    {
        var (pending, target) = PlaybackSeekState.Initial(10_000).MoveBy(20_000, 300_000);
        Assert.Equal(30_000, target);
        Assert.Equal(30_000, pending.PendingTargetMs);

        var stale = pending.Observe(10_200, 300_000, TimeSpan.FromMilliseconds(120));
        Assert.Equal(30_000, stale.DraftMs);
        Assert.Equal(30_000, stale.EffectiveTargetMs);
        Assert.True(stale.IsPending);

        var acknowledged = stale.Observe(29_700, 300_000, TimeSpan.FromMilliseconds(300));
        Assert.False(acknowledged.IsPointerHeld);
        Assert.Equal(29_700, acknowledged.DraftMs);
        Assert.Null(acknowledged.PendingTargetMs);
    }

    [Fact]
    public void RapidStepCommandsComposeFromThePendingTargetWithoutWaitingForRoundTrips()
    {
        var (first, firstTarget) = PlaybackSeekState.Initial(50_000).MoveBy(10_000, 100_000);
        var (second, secondTarget) = first.MoveBy(10_000, 100_000);
        var (third, thirdTarget) = second.MoveBy(-5_000, 100_000);

        Assert.Equal(60_000, firstTarget);
        Assert.Equal(70_000, secondTarget);
        Assert.Equal(65_000, thirdTarget);
        Assert.Equal(65_000, third.DraftMs);
        Assert.Equal(65_000, third.PendingTargetMs);
    }

    [Fact]
    public void CancelRestoresLatestConfirmedPositionAndNeverSubmits()
    {
        var held = PlaybackSeekState.BeginPointer(10_000).DragTo(75_000, 100_000);
        var cancelled = held.CancelPointer();

        Assert.False(cancelled.IsPointerHeld);
        Assert.Equal(10_000, cancelled.DraftMs);
        Assert.Null(cancelled.PendingTargetMs);
        Assert.Null(cancelled.CompletePointer().SubmitMs);
    }

    [Fact]
    public void TinyPointerNoiseIsNotSubmittedAndPendingGraceExpiresToFreshSnapshot()
    {
        var (unchanged, none) = PlaybackSeekState.BeginPointer(10_000).DragTo(10_012, 100_000).CompletePointer();
        Assert.Null(none);
        Assert.Equal(10_000, unchanged.DraftMs);

        var (pending, _) = PlaybackSeekState.Initial(10_000).MoveBy(30_000, 100_000);
        var unacknowledged = pending.Observe(10_100, 100_000, PlaybackSeekState.PendingGrace);
        Assert.Null(unacknowledged.PendingTargetMs);
        Assert.Equal(10_100, unacknowledged.DraftMs);
    }

    [Fact]
    public void FailureDropsPendingTargetAndValuesClampToTheMediaBounds()
    {
        var (pending, _) = PlaybackSeekState.Initial(90_000).MoveBy(50_000, 100_000);
        var failed = pending.Fail();
        Assert.Null(failed.PendingTargetMs);
        Assert.Equal(90_000, failed.DraftMs);

        Assert.Equal(0, PlaybackSeekState.Normalize(-5, 100_000));
        Assert.Equal(100_000, PlaybackSeekState.Normalize(500_000, 100_000));
        Assert.Equal(0, PlaybackSeekState.Normalize(double.NaN, 100_000));
    }
}
