using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Services;
using LineBoard.Core.ViewModels;
using LineBoard.UI.Input;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

// TV-remote handling for the Settings pane (focus confinement and D-pad movement).
public partial class MainView
{
    // TV remote: Settings has no pointer. While it is open the board and header behind it are
    // disabled so the D-pad (XYFocus, turned on in the constructor) cannot wander onto them, and
    // focus starts on the selected tab; OK presses the focused control.
    private void OnSettingsVisibilityForRemote(bool open)
    {
        // Focus is confined by MoveSettingsFocus / FocusFirstSetting (they only ever pick controls
        // inside SettingsPane) and the board branch of OnGlobalKeyDown is skipped while Settings is
        // open, so the board is NOT disabled here: toggling IsEnabled restyled every card on the
        // board (450-600 controls, 0.4-0.7 s and a 2 s stall per open/close on a low-end TV box).
        if (open)
        {
            Dispatcher.UIThread.Post(FocusFirstSetting, DispatcherPriority.ContextIdle);
            if (DataContext is KdsViewModel { Settings: { } svm })
                svm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(SettingsViewModel.ConfirmingDiscard) or nameof(SettingsViewModel.ConfirmingReset)
                        && (svm.ConfirmingDiscard || svm.ConfirmingReset))
                        Dispatcher.UIThread.Post(OnSettingsConfirmStrip, DispatcherPriority.ContextIdle);
                };
        }
        else TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();   // or the ring stays on a hidden button
    }

    /// <summary>
    /// Right / Left step through Settings' controls in reading order; Down / Up step to the next
    /// control that starts below / ends above the current one (so Down from a tab enters the page
    /// instead of picking the next tab, and Down from a stepper's + goes to the next row). Always
    /// clamped, never wrapped: Up from the first tab stays put rather than landing on the footer.
    /// </summary>
    private void MoveSettingsFocus(Key key)
    {
        var current = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as InputElement;
        var controls = SettingsFocusables();
        int i = current is null ? -1 : controls.IndexOf(current);
        if (i < 0) { FocusFirstSetting(); return; }
        Rect Box(InputElement c) => c is Visual v && v.TranslatePoint(default, SettingsPane) is { } p
            ? new Rect(p, v.Bounds.Size) : default;
        var cur = Box(controls[i]);
        int j = i;
        switch (key)
        {
            case Key.Right: j = Math.Min(i + 1, controls.Count - 1); break;
            case Key.Left:  j = Math.Max(i - 1, 0); break;
            case Key.Down:
                for (int k = i + 1; k < controls.Count; k++)
                    if (Box(controls[k]).Top >= cur.Bottom - 1) { j = k; break; }
                break;
            case Key.Up:
                for (int k = i - 1; k >= 0; k--)
                    if (Box(controls[k]).Bottom <= cur.Top + 1) { j = k; break; }
                break;
        }
        if (j != i) controls[j].Focus(NavigationMethod.Directional);
    }

    /// <summary>Settings' focusable controls in reading (visual tree) order.</summary>
    private List<InputElement> SettingsFocusables() => SettingsPane.GetVisualDescendants().OfType<InputElement>()
        .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();

    /// <summary>A confirm strip (discard / reset) replaced the footer: put the ring on its KEEP button.</summary>
    private void OnSettingsConfirmStrip()
    {
        var keep = SettingsFocusables().OfType<Button>()
            .FirstOrDefault(b => b.Content is string t && t.StartsWith("KEEP", StringComparison.Ordinal));
        keep?.Focus(NavigationMethod.Directional);
    }

    private void FocusFirstSetting()
    {
        var controls = SettingsFocusables();
        var first = controls.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("tab") && b.Classes.Contains("on"))
                    ?? controls.FirstOrDefault();
        first?.Focus(NavigationMethod.Directional);
    }
}
