using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LineBoard.Core.Services;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

public partial class MainWindow : Window
{
    private const Key ServiceKey = Key.F12;
    private const KeyModifiers ServiceModifiers =
        KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift;
    private bool _serviceMode;
    private bool _restoringFromMinimize;
    private KdsViewModel? _vm;

    /// <summary>
    /// Set by App for a <c>--windowed</c> (demo/tablet) launch. That shell is already
    /// not-topmost and resizable, so ALLOW MINIMIZE never touches it.
    /// </summary>
    public bool WindowedLaunch { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        // This deliberately bypasses the configurable bump-bar map. Kitchen input can never
        // be rebound to the service chord, and handling it at the window tunnel means it wins
        // before the board sees F12 as ordinary input.
        AddHandler(KeyDownEvent, OnServiceChord, RoutingStrategies.Tunnel, handledEventsToo: true);

        // Kiosk: own keyboard focus the instant the window opens, so the operator's bump-bar keys
        // work immediately without first clicking the screen. The global key handler is a
        // window-level tunnel handler, so it only needs the WINDOW activated (not any child control).
        // The first order auto-selects in RebuildFrom, so a bump lands on it right away.
        Opened += (_, _) => { ApplyKioskShell(); Activate(); Focus(); };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unhook();
        _vm = DataContext as KdsViewModel;
        if (_vm is not null)
        {
            // SAVE in Settings and a save from the LAN page both end in NotifySettingsChanged on
            // the UI thread, which raises ShowMinimizeButton - so ALLOW MINIMIZE applies live with
            // no restart. (The LAN path does NOT raise SettingsApplied; MainView handles it itself.)
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.MinimizeRequested += OnMinimizeRequested;
        }
    }

    private void Unhook()
    {
        if (_vm is null) return;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.MinimizeRequested -= OnMinimizeRequested;
    }

    // The view-model is a singleton and may outlive this window (the Shots harness opens one
    // window per skin against it), so a closed window stops listening.
    protected override void OnClosed(EventArgs e)
    {
        Unhook();
        _vm = null;
        base.OnClosed(e);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KdsViewModel.ShowMinimizeButton)) ApplyKioskShell();
    }

    private bool AllowMinimize => _vm?.ShowMinimizeButton == true;

    /// <summary>
    /// ALLOW MINIMIZE: only Topmost changes. OFF = always on top (the kiosk as it always was);
    /// ON = not on top, so Alt-Tab, the Windows key and other windows work. The window stays
    /// full screen with no title bar either way, and WindowState is left alone so the headless
    /// Shots harness keeps its explicit size. Service mode and --windowed own their own shell.
    /// </summary>
    private void ApplyKioskShell()
    {
        if (_serviceMode || WindowedLaunch) return;
        Topmost = !AllowMinimize;
    }

    private void OnMinimizeRequested()
    {
        DiagnosticsLog.Info("window", "Minimized by the MINIMIZE button");
        WindowState = WindowState.Minimized;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || _restoringFromMinimize) return;
        if (change.GetOldValue<WindowState>() != WindowState.Minimized) return;
        if (change.GetNewValue<WindowState>() == WindowState.Minimized) return;

        // Back from the taskbar / Alt-Tab: put the kiosk back to full screen (Windows can restore
        // a minimized full-screen window as Normal) and take keyboard focus again, so the bump
        // bar works straight away without a tap on the screen first.
        _restoringFromMinimize = true;
        try
        {
            if (!_serviceMode && !WindowedLaunch && WindowState != WindowState.FullScreen)
                WindowState = WindowState.FullScreen;
            ApplyKioskShell();
            Activate();
            Focus();
        }
        finally { _restoringFromMinimize = false; }
        DiagnosticsLog.Info("window", "Restored from minimized; focus reclaimed");
    }

    private void OnServiceChord(object? sender, KeyEventArgs e)
    {
        if (e.Key != ServiceKey || e.KeyModifiers != ServiceModifiers) return;

        _serviceMode = !_serviceMode;
        if (_serviceMode)
        {
            // Keep the process and in-memory order queue alive, but release the kiosk shell so a
            // technician can Alt-Tab, minimize, inspect logs, or close it normally.
            Topmost = false;
            SystemDecorations = SystemDecorations.Full;
            CanResize = true;
            // Maximized follows the active Windows working area, including a headless/RDP
            // 640x480 fallback. A fixed service size can otherwise open partly off-screen.
            WindowState = WindowState.Maximized;
        }
        else
        {
            SystemDecorations = SystemDecorations.None;
            // Back to the kiosk as configured: always on top unless ALLOW MINIMIZE is on.
            Topmost = !AllowMinimize;
            WindowState = WindowState.FullScreen;
            Activate();
            Focus();
        }

        DiagnosticsLog.Info("service", _serviceMode
            ? "Service mode enabled by Ctrl+Alt+Shift+F12"
            : "Kiosk mode restored by Ctrl+Alt+Shift+F12");
        e.Handled = true;
    }
}
