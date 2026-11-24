using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

/// <summary>
/// The built-in Ticket Format Tool. Avalonia has no media queries, so the view measures itself
/// (same approach as SettingsView.ApplyColumns): at 1150 px and up every pane shows at once; below
/// that (kiosk at 1024) the rules stay on the right and the left side shows one of TICKETS /
/// LINES / PREVIEW, chosen by the tab row.
/// </summary>
public partial class TicketToolView : UserControl
{
    public const double WideBreakpoint = 1150;

    public bool IsWide { get; private set; } = true;

    public TicketToolView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);   // Bounds is already the new size here
        DataContextChanged += (_, _) => Hook();
    }

    private TicketToolViewModel? _hooked;

    private void Hook()
    {
        if (_hooked is not null) _hooked.PropertyChanged -= OnVmChanged;
        _hooked = DataContext as TicketToolViewModel;
        if (_hooked is not null) _hooked.PropertyChanged += OnVmChanged;
        ApplyLayout(Bounds.Width);
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TicketToolViewModel.Pane) && !IsWide) ApplyLayout(Bounds.Width);
    }

    private void ApplyLayout(double width)
    {
        if (width <= 0) return;
        var body = this.FindControl<Grid>("Body");
        var tabs = this.FindControl<Control>("PaneTabs");
        var caps = this.FindControl<Control>("CapturesPane");
        var lines = this.FindControl<Control>("LinesPane");
        var preview = this.FindControl<Control>("PreviewPane");
        var rules = this.FindControl<Control>("RulesPane");
        if (body is null || tabs is null || caps is null || lines is null || preview is null || rules is null) return;

        IsWide = width >= WideBreakpoint;
        var cols = body.ColumnDefinitions;
        if (IsWide)
        {
            cols[0].Width = new GridLength(width >= 1500 ? 300 : 250);
            cols[1].Width = new GridLength(12);
            cols[2].Width = new GridLength(1, GridUnitType.Star);
            cols[4].Width = new GridLength(width >= 1500 ? 380 : 330);
            tabs.IsVisible = false;
            Place(caps, 0, 1, 3, true);
            Place(lines, 2, 1, 1, true);
            Place(preview, 2, 3, 1, true);
            // The preview gets about a quarter of the height; the line list gets the rest.
            preview.Height = Math.Clamp(Bounds.Height * 0.25, 170, 300);
        }
        else
        {
            var vm = DataContext as TicketToolViewModel;
            var pane = vm?.Pane ?? "TICKETS";
            cols[0].Width = new GridLength(1, GridUnitType.Star);
            cols[1].Width = new GridLength(0);
            cols[2].Width = new GridLength(0);
            cols[4].Width = new GridLength(width < 900 ? 280 : 320);
            tabs.IsVisible = true;
            Place(caps, 0, 1, 3, pane == "TICKETS");
            Place(lines, 0, 1, 3, pane == "LINES");
            Place(preview, 0, 1, 3, pane == "PREVIEW");
            preview.Height = double.NaN;
        }
    }

    private static void Place(Control c, int col, int row, int rowSpan, bool visible)
    {
        Grid.SetColumn(c, col);
        Grid.SetRow(c, row);
        Grid.SetRowSpan(c, rowSpan);
        c.IsVisible = visible;
    }
}
