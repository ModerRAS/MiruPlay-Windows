namespace MiruPlay.Windows.Tv;

/// <summary>Spatial focus inside the two-row TV transport OSD.</summary>
public readonly record struct TvOsdFocus(int Row, int Index);

/// <summary>What a directional press means in the current TV playback input context.</summary>
public enum TvDirectionRoute
{
    MoveFocus,
    EnterFocus,
    SeekBack,
    SeekForward,
}

/// <summary>
/// Pure TV (10-foot) playback interaction rules. Remote keys are normalised to
/// <see cref="TvInputAction"/> before they reach this model, so the same rules
/// apply to keyboard, MCE and gamepad input and can be tested without an HWND.
/// </summary>
public static class TvPlayerInteraction
{
    public const int SeekStepMs = 10_000;
    public const int TransportCount = 5;
    public const int OptionCount = 4;
    public const int PreviousControlIndex = 0;
    public const int SeekBackControlIndex = 1;
    public const int PlayPauseControlIndex = 2;
    public const int SeekForwardControlIndex = 3;
    public const int NextControlIndex = 4;
    public const int SubtitlesControlIndex = 0;
    public const int AudioControlIndex = 1;
    public const int SpeedControlIndex = 2;
    public const int InfoControlIndex = 3;

    /// <summary>Land on the primary action, never on a destructive or adjacent-edition action.</summary>
    public static TvOsdFocus PrimaryFocus => new(0, PlayPauseControlIndex);

    public static int SeekDeltaMs(TvInputAction action) => action switch
    {
        TvInputAction.SeekBack => -SeekStepMs,
        TvInputAction.SeekForward => SeekStepMs,
        _ => 0,
    };

    /// <summary>
    /// Context first, not the button legend first: while playback has no focus
    /// ring, bare Left/Right are immediate remote transport shortcuts and
    /// Up/Down deliberately reveal the controls. Once the focus ring is visible,
    /// all four directions belong to focus navigation, so one press never seeks
    /// and moves the ring at the same time. An inconsistent focus flag without a
    /// visible OSD falls back to the direct playback layer.
    /// </summary>
    public static TvDirectionRoute RouteDirection(TvInputAction action, bool osdVisible, bool focusMode)
    {
        if (action is not (TvInputAction.Left or TvInputAction.Right or TvInputAction.Up or TvInputAction.Down))
            throw new ArgumentOutOfRangeException(nameof(action), action, "Only directional actions can be routed.");

        if (focusMode && osdVisible) return TvDirectionRoute.MoveFocus;
        return action switch
        {
            TvInputAction.Left => TvDirectionRoute.SeekBack,
            TvInputAction.Right => TvDirectionRoute.SeekForward,
            _ => TvDirectionRoute.EnterFocus,
        };
    }

    /// <summary>
    /// Move through the primary transport row and the secondary subtitles/audio/
    /// speed/info row. Left and right stay within a row. Up and down move between
    /// rows without wrapping past an edge, so focus never disappears off-screen.
    /// </summary>
    public static TvOsdFocus MoveFocus(TvOsdFocus focus, TvInputAction action)
    {
        var row = focus.Row;
        var index = focus.Index;
        if (row is < 0 or > 1 || index < 0 || index >= (row == 0 ? TransportCount : OptionCount))
            return PrimaryFocus;

        return action switch
        {
            TvInputAction.Left => new(row, Math.Max(0, index - 1)),
            TvInputAction.Right => new(row, Math.Min((row == 0 ? TransportCount : OptionCount) - 1, index + 1)),
            TvInputAction.Down when row == 0 => new(1, Math.Min(index, OptionCount - 1)),
            TvInputAction.Up when row == 1 => new(0, index),
            _ => focus,
        };
    }

    /// <summary>Focus the currently active track/speed instead of the first row.</summary>
    public static int PreferredDrawerFocus(IReadOnlyList<TvOsdDrawerItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var focusableIndex = 0;
        foreach (var item in items)
        {
            if (!item.IsFocusable) continue;
            if (item.IsSelected) return focusableIndex;
            focusableIndex++;
        }
        return 0;
    }
}
