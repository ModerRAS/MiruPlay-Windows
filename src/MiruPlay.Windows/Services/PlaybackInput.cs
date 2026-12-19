using System.Windows.Input;

namespace MiruPlay.Windows.Services;

public enum PlaybackInputAction
{
    None,
    TogglePlayback,
    SeekRelative,
    ToggleFullscreen,
    ExitFullscreen,
    Back,
    ToggleMute,
    VolumeUp,
    VolumeDown,
}

public readonly record struct PlaybackInputCommand(
    PlaybackInputAction Action,
    long DeltaMs = 0);

public enum PlaybackInputContext
{
    Page,
    VideoSurface,
    Button,
    TextEntry,
    SelectionControl,
    Slider,
}

public readonly record struct PlaybackInputDecision(
    PlaybackInputCommand Command,
    bool Handled);

/// <summary>
/// Maps keyboard input to playback intents. Temporary layers (Escape, Enter/slider, text)
/// are resolved by PlaybackPage before this map runs. Native controls keep their own keys.
/// </summary>
public static class PlaybackInputMap
{
    public static PlaybackInputCommand Resolve(Key key, ModifierKeys modifiers) =>
        Resolve(key, modifiers, PlaybackInputContext.Page).Command;

    public static PlaybackInputDecision Resolve(
        Key key,
        ModifierKeys modifiers,
        PlaybackInputContext context,
        bool isSelectionPopupOpen = false)
    {
        if (key == Key.Escape)
        {
            if (context == PlaybackInputContext.TextEntry) return Ignore();
            if (context == PlaybackInputContext.SelectionControl && isSelectionPopupOpen) return Ignore();
            if (context is PlaybackInputContext.SelectionControl) return Ignore();
            return Handle(PlaybackInputAction.ExitFullscreen);
        }

        if (key == Key.F11) return Handle(PlaybackInputAction.ToggleFullscreen);
        if (key == Key.Enter && modifiers == ModifierKeys.Alt) return Handle(PlaybackInputAction.ToggleFullscreen);
        if (key == Key.MediaPlayPause) return Handle(PlaybackInputAction.TogglePlayback);

        if (context == PlaybackInputContext.TextEntry || context == PlaybackInputContext.SelectionControl)
            return Ignore();

        // Native activation and slider semantics stay with the focused control.
        if (context == PlaybackInputContext.Button && modifiers == ModifierKeys.None && key is Key.Space or Key.Enter)
            return Ignore();
        if (context == PlaybackInputContext.Slider && modifiers == ModifierKeys.None &&
            key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            return Ignore();

        if (key == Key.Back && (modifiers == ModifierKeys.None || modifiers == ModifierKeys.Alt))
            return Handle(PlaybackInputAction.Back);

        if (key == Key.Left && modifiers == ModifierKeys.Alt) return Handle(PlaybackInputAction.Back);
        if (modifiers == ModifierKeys.Control && key is Key.Left or Key.Right)
            return Handle(PlaybackInputAction.SeekRelative, key == Key.Left ? -30_000 : 30_000);
        if (modifiers == ModifierKeys.None && key is Key.Left or Key.Right)
            return Handle(PlaybackInputAction.SeekRelative, key == Key.Left ? -5_000 : 5_000);
        if (modifiers == ModifierKeys.None && key is Key.J or Key.L)
            return Handle(PlaybackInputAction.SeekRelative, key == Key.J ? -10_000 : 10_000);

        if (modifiers == ModifierKeys.None)
        {
            return key switch
            {
                Key.Space or Key.K => Handle(PlaybackInputAction.TogglePlayback),
                Key.F => Handle(PlaybackInputAction.ToggleFullscreen),
                Key.M => Handle(PlaybackInputAction.ToggleMute),
                Key.Up or Key.PageUp => Handle(PlaybackInputAction.VolumeUp),
                Key.Down or Key.PageDown => Handle(PlaybackInputAction.VolumeDown),
                _ => Ignore(),
            };
        }

        return Ignore();
    }

    private static PlaybackInputDecision Handle(PlaybackInputAction action, long deltaMs = 0) =>
        new(new(action, deltaMs), true);

    private static PlaybackInputDecision Ignore() =>
        new(new(PlaybackInputAction.None), false);
}