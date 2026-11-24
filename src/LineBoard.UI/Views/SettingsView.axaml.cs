using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using System.Linq;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

public partial class SettingsView : UserControl
{
    /// <summary>
    /// How many setting cards sit side by side. Avalonia has no media queries, so the view
    /// measures itself: 2 on the tablet portrait panel (800 wide), 3 on every landscape kiosk.
    /// Every UniformGrid on the screen binds to this, which is what keeps steppers and switch
    /// tiles from collapsing to 48px readouts in portrait.
    /// </summary>
    public static readonly StyledProperty<int> ColsProperty =
        AvaloniaProperty.Register<SettingsView, int>(nameof(Cols), 3);

    /// <summary>Skin tiles: six of them, so 3-across (two full rows) unless the panel is narrow.</summary>
    public static readonly StyledProperty<int> ThemeColsProperty =
        AvaloniaProperty.Register<SettingsView, int>(nameof(ThemeCols), 3);

    /// <summary>Key-assignment rows: eleven of them, label + capture box, 2-across until 1080p.</summary>
    public static readonly StyledProperty<int> KeyColsProperty =
        AvaloniaProperty.Register<SettingsView, int>(nameof(KeyCols), 2);

    /// <summary>Pairs of short cards (PRINTER: listener port + database link) share a row on landscape, stack in portrait.</summary>
    public static readonly StyledProperty<int> PairColsProperty =
        AvaloniaProperty.Register<SettingsView, int>(nameof(PairCols), 2);

    public int PairCols  { get => GetValue(PairColsProperty);  set => SetValue(PairColsProperty, value); }
    public int Cols      { get => GetValue(ColsProperty);      set => SetValue(ColsProperty, value); }
    public int ThemeCols { get => GetValue(ThemeColsProperty); set => SetValue(ThemeColsProperty, value); }
    public int KeyCols   { get => GetValue(KeyColsProperty);   set => SetValue(KeyColsProperty, value); }

    /// <summary>
    /// Panel mode (wide screens, set by MainView.ApplySettingsLayout): Settings floats over the
    /// dimmed board, shows a close X, and gets mouse affordances - hover states and desktop-size
    /// controls (the "panel" class drives the styles). Full-screen touch mode is untouched.
    /// </summary>
    public static readonly StyledProperty<bool> IsPanelProperty =
        AvaloniaProperty.Register<SettingsView, bool>(nameof(IsPanel));

    public bool IsPanel { get => GetValue(IsPanelProperty); set => SetValue(IsPanelProperty, value); }

    public SettingsView()
    {
        InitializeComponent();
        Classes.Set("tv-remote", LineBoard.UI.Input.TvRemote.Enabled);
        // TV remote: whatever the D-pad lands on scrolls into view (XYFocus does not do that itself).
        if (LineBoard.UI.Input.TvRemote.Enabled)
            AddHandler(GotFocusEvent, (_, e) => (e.Source as Control)?.BringIntoView(), RoutingStrategies.Bubble);
        // The card grid keys off THIS view's width - in panel mode that is the panel, not the window.
        SizeChanged += (_, e) =>
        {
            ApplyColumns(e.NewSize.Width);
            Classes.Set("short", e.NewSize.Height < LineBoard.UI.ViewModels.KdsViewModel.CompactShortBelow);
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPanelProperty) Classes.Set("panel", IsPanel);
    }

    private void ApplyColumns(double width)
    {
        // One breakpoint, between the portrait tablet (800) and the landscape kiosks (1280+),
        // placed so the 1024-wide kiosk lands on the 2-column layout: at 3-across its cards
        // would be ~300px, too narrow for a stepper's two 64px buttons plus a 4-digit readout.
        // Never 4-across: the rows hold three steppers, and a fourth column is an empty slot.
        // PHONE (2026-10-17): under 600 px every card gets the full width, skin tiles go two-up.
        bool phone = width < LineBoard.UI.ViewModels.KdsViewModel.CompactNarrowBelow;
        Classes.Set("phone", phone);
        var cols = phone ? 1 : width < 1100 ? 2 : 3;
        if (Cols != cols) Cols = cols;

        var themeCols = phone ? 2 : cols;
        if (ThemeCols != themeCols) ThemeCols = themeCols;

        var pairCols = width < 1100 ? 1 : 2;
        if (PairCols != pairCols) PairCols = pairCols;

        var keyCols = phone ? 1 : width >= 1700 ? 3 : 2;
        if (KeyCols != keyCols) KeyCols = keyCols;
    }

    /// <summary>
    /// Captures the next key press inside a read-only key-assignment TextBox and
    /// writes its <see cref="Key"/> name to the bound SettingsViewModel property
    /// (identified by the TextBox's Tag). Pure modifier keys are ignored.
    /// </summary>
    private void OnKeyBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        e.Handled = true;

        if (IsModifierKey(e.Key)) return;
        if (DataContext is not SettingsViewModel vm) return;
        if (tb.Tag is not string propertyName) return;

        var prop = typeof(SettingsViewModel).GetProperty(propertyName);
        if (prop is not null && prop.PropertyType == typeof(string) && prop.CanWrite)
            prop.SetValue(vm, e.Key.ToString());

        // TV remote: one press assigns and DISARMS the box, handing focus back to its row so the
        // D-pad moves on (the arrows are themselves assignable keys, so an armed box would trap it).
        if (LineBoard.UI.Input.TvRemote.Enabled) DisarmKeyBox(tb);
    }

    /// <summary>
    /// TV remote: the key rows take D-pad focus, not the boxes. OK on a row arms its box (the
    /// next press is the assignment); the box itself is only focusable while armed.
    /// </summary>
    private void OnKeyRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!LineBoard.UI.Input.TvRemote.Enabled || e.Key != Key.Enter) return;
        if (sender is not Border row) return;
        var tb = row.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Tag is string);
        if (tb is null) return;
        tb.Focusable = true;
        tb.Classes.Add("armed");
        tb.Focus(NavigationMethod.Directional);
        e.Handled = true;
    }

    private static void DisarmKeyBox(TextBox tb)
    {
        tb.Classes.Remove("armed");
        var row = tb.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("keyrow"));
        row?.Focus(NavigationMethod.Directional);
        tb.Focusable = false;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;
}
