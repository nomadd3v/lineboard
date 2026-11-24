using Avalonia.Input;
using LineBoard.Core.Enums;

namespace LineBoard.UI.Input;

/// <summary>
/// Fire TV / Android TV remote support (2026-10-16). The Android head turns it on and translates the
/// remote's own buttons into F-keys (MainActivity.DispatchKeyEvent); the board handles those here, ahead
/// of the configurable bump-bar map, so a remapped bump bar never steals a remote button:
///   ≡ Menu  -> F9: open Settings (closes it again while open)
///   ⏪ Rew   -> F6: Recall last bump
///   ⏯ Play  -> F7: In progress
///   ⏩ FF    -> F8: Bump item
///   Back    -> Escape: close Settings / Trash; never exits the app
/// Off on desktop and browser, where F6-F9 stay ordinary bump-bar keys.
/// </summary>
public static class TvRemote
{
    public static bool Enabled { get; set; }

    public const Key Menu = Key.F9;

    public static bool TryMapAction(Key key, out KdsAction action)
    {
        action = key switch
        {
            Key.F6 => KdsAction.Recall,
            Key.F7 => KdsAction.InProgress,
            Key.F8 => KdsAction.BumpItem,
            _ => (KdsAction)(-1),
        };
        return Enabled && (int)action >= 0;
    }
}
