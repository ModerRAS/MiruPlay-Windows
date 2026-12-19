namespace MiruPlay.Windows.Services;

public enum PlaybackPointerAction
{
    None,
    TogglePlayback,
    ToggleFullscreen,
}

public readonly record struct PlaybackPointerResult(PlaybackPointerAction Action);

/// <summary>
/// Arbitrates a primary click on the video surface with double-click fullscreen.
/// A single click is delivered on the host timer (Elapsed) so the second press
/// can cancel it without briefly toggling playback.
/// </summary>
public sealed class PlaybackPointerArbiter(double dragThresholdDip = 6)
{
    private bool _pressed;
    private bool _dragged;
    private bool _suppressRelease;
    private bool _pendingClick;
    private double _downX;
    private double _downY;
    private long _pendingDeadlineMs;

    public bool HasPendingClick => _pendingClick;

    public long PendingDeadlineMs => _pendingDeadlineMs;

    public PlaybackPointerResult Press(double x, double y, long nowMs, bool isDoubleClick, bool windowActive, int doubleClickMs)
    {
        if (!windowActive)
        {
            _suppressRelease = true;
            return new(PlaybackPointerAction.None);
        }

        if (_pressed) return new(PlaybackPointerAction.None);

        if (isDoubleClick || (_pendingClick && nowMs <= _pendingDeadlineMs))
        {
            _pendingClick = false;
            _pressed = true;
            _dragged = false;
            _suppressRelease = true;
            return new(PlaybackPointerAction.ToggleFullscreen);
        }

        _pressed = true;
        _dragged = false;
        _suppressRelease = false;
        _downX = x;
        _downY = y;
        return new(PlaybackPointerAction.None);
    }

    public void Move(double x, double y, bool buttonDown)
    {
        if (!_pressed || !buttonDown || _dragged) return;
        var dx = x - _downX;
        var dy = y - _downY;
        if (dx * dx + dy * dy >= dragThresholdDip * dragThresholdDip) _dragged = true;
    }

    public PlaybackPointerResult Release(long nowMs, int doubleClickMs)
    {
        if (!_pressed) return new(PlaybackPointerAction.None);
        _pressed = false;
        var suppress = _suppressRelease || _dragged;
        _suppressRelease = false;
        _dragged = false;
        if (suppress) return new(PlaybackPointerAction.None);
        _pendingClick = true;
        _pendingDeadlineMs = nowMs + Math.Max(1, doubleClickMs);
        return new(PlaybackPointerAction.None);
    }

    public PlaybackPointerResult Elapsed(long nowMs)
    {
        if (!_pendingClick || nowMs < _pendingDeadlineMs) return new(PlaybackPointerAction.None);
        _pendingClick = false;
        return new(PlaybackPointerAction.TogglePlayback);
    }

    public void CancelPending() => _pendingClick = false;

    public void Reset()
    {
        _pressed = false;
        _dragged = false;
        _suppressRelease = false;
        _pendingClick = false;
    }
}

/// <summary>Accumulates wheel notches (120 units) into bounded volume steps.</summary>
public sealed class PlaybackWheelAccumulator
{
    private int _remainder;

    public int Add(int rawDelta, out int direction)
    {
        direction = 0;
        if (rawDelta == 0) return 0;
        var sign = Math.Sign(rawDelta);
        if (_remainder != 0 && Math.Sign(_remainder) != sign) _remainder = 0;
        // Precision touchpads may emit very large synthetic deltas; cap one event
        // so a single burst cannot jump the volume from 0 to 100.
        var bounded = Math.Clamp(rawDelta, -120, 120);
        _remainder = Math.Clamp(_remainder + bounded, -480, 480);
        var notches = Math.Abs(_remainder) / 120;
        direction = notches == 0 ? 0 : sign;
        _remainder -= sign * notches * 120;
        return notches;
    }

    public void Reset() => _remainder = 0;
}
