using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Services;

namespace LineBoard.UI.ViewModels;

// Ticket Format Tool, built in (2026-10-05, the owner: "i want the ticket tool built into the kds and
// accessible from admin panel"). It used to be a separate exe that Settings could only launch
// when it happened to sit beside the KDS, and the installer never shipped it. Now it opens over
// Settings (PRINTER tab). Not a setting: it saves rules.json on its own SAVE, live, and nothing
// here is part of the Settings SAVE / CANCEL or the unsaved-changes check (the members are
// get-only or listed in NotSettings).
public partial class SettingsViewModel
{
    private readonly IRulesService? _rules;
    private TicketToolViewModel? _ticketTool;

    /// <summary>False where no rules service runs (browser board): the card hides its button.</summary>
    public bool CanOpenTicketTool => _rules is not null;

    /// <summary>The open tool, or null.</summary>
    public TicketToolViewModel? TicketTool
    {
        get => _ticketTool;
        private set
        {
            if (SetProperty(ref _ticketTool, value)) OnPropertyChanged(nameof(IsTicketToolOpen));
        }
    }

    public bool IsTicketToolOpen => TicketTool is not null;

    [RelayCommand]
    private void OpenTicketTool()
    {
        if (_rules is null) return;
        TicketTool = new TicketToolViewModel(_rules, _settings, TicketToolViewModel.CaptureDir, CloseTicketToolNow);
    }

    /// <summary>The tool's CLOSE and Esc: asks first when rule edits are unsaved.</summary>
    public void CloseTicketTool()
    {
        if (TicketTool is null) return;
        if (TicketTool.ConfirmingClose) { TicketTool.ConfirmingClose = false; return; }   // Esc = keep editing
        TicketTool.RequestClose();
    }

    private void CloseTicketToolNow() => TicketTool = null;
}
