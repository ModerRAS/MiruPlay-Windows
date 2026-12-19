namespace MiruPlay.Windows.Services;

/// <summary>
/// Optimistic seek state shared by mouse capture and keyboard stepping.
/// Draft values never masquerade as the player's confirmed position.
/// </summary>
public readonly record struct PlaybackSeekState(
    long ConfirmedMs,
    long DraftMs,
    bool IsPointerHeld,
    long? PendingTargetMs,
    TimeSpan PendingAge)
{
    public static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(3);
    public const long AckToleranceMs = 1_500;

    public bool IsPending => PendingTargetMs is not null;
    public long EffectiveTargetMs => PendingTargetMs ?? ConfirmedMs;

    public static PlaybackSeekState Initial(long positionMs) => new(positionMs, positionMs, false, null, TimeSpan.Zero);

    public static PlaybackSeekState BeginPointer(long positionMs) =>
        new(positionMs, positionMs, true, null, TimeSpan.Zero);

    public PlaybackSeekState DragTo(double valueMs, long durationMs)
    {
        if (!IsPointerHeld) return this;
        var draft = Normalize(valueMs, durationMs);
        return this with { DraftMs = draft };
    }

    /// <summary>Returns the state after release and the target to submit, if it changed.</summary>
    public (PlaybackSeekState State, long? SubmitMs) CompletePointer()
    {
        if (!IsPointerHeld) return (this, null);
        if (Math.Abs(DraftMs - ConfirmedMs) < 50)
            return (new(ConfirmedMs, ConfirmedMs, false, null, TimeSpan.Zero), null);
        return (new(ConfirmedMs, DraftMs, false, DraftMs, TimeSpan.Zero), DraftMs);
    }

    public PlaybackSeekState CancelPointer() =>
        IsPointerHeld ? new(ConfirmedMs, ConfirmedMs, false, PendingTargetMs, PendingAge) : this;

    public (PlaybackSeekState State, long TargetMs) MoveBy(long deltaMs, long durationMs, bool fromPointer = false)
    {
        var baseMs = fromPointer && IsPointerHeld ? DraftMs : EffectiveTargetMs;
        var target = Normalize(baseMs + deltaMs, durationMs);
        if (fromPointer && IsPointerHeld) return (this with { DraftMs = target }, target);
        return (new(ConfirmedMs, target, false, target, TimeSpan.Zero), target);
    }

    public (PlaybackSeekState State, long TargetMs) SubmitKeyboard(long targetMs, long durationMs)
    {
        var target = Normalize(targetMs, durationMs);
        return (new(ConfirmedMs, target, false, target, TimeSpan.Zero), target);
    }

    /// <summary>
    /// Reconciles a player snapshot. While captured the slider must not be overwritten.
    /// A pending target is released when confirmed, when the grace expires, or when a
    /// failure cancels it; stale snapshots never bounce the thumb backwards.
    /// </summary>
    public PlaybackSeekState Observe(long remoteMs, long durationMs, TimeSpan pendingAge)
    {
        var remote = Normalize(remoteMs, durationMs);
        if (IsPointerHeld)
        {
            var draftMoved = DraftMs != ConfirmedMs;
            return this with { ConfirmedMs = remote, DraftMs = draftMoved ? DraftMs : remote };
        }
        if (PendingTargetMs is long target)
        {
            if (Math.Abs(remote - target) <= AckToleranceMs || pendingAge >= PendingGrace)
                return new(remote, remote, false, null, TimeSpan.Zero);
            return this with { ConfirmedMs = remote, DraftMs = target, PendingAge = pendingAge };
        }
        return PlaybackSeekState.Initial(remote);
    }

    public PlaybackSeekState Fail() =>
        IsPointerHeld ? this : new(ConfirmedMs, ConfirmedMs, false, null, TimeSpan.Zero);

    public static long Normalize(double valueMs, long durationMs)
    {
        if (double.IsNaN(valueMs) || double.IsInfinity(valueMs)) return 0;
        var max = Math.Max(0, durationMs);
        return (long)Math.Round(Math.Clamp(valueMs, 0, max), MidpointRounding.AwayFromZero);
    }
}