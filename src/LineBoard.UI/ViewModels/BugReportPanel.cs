using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Services;

namespace LineBoard.UI.ViewModels;

/// <summary>
/// The SEND BUG REPORT card in Settings (PRINTER tab). Not a setting: sending happens at once
/// and nothing here is part of SAVE / CANCEL or the unsaved-changes check (it is exposed from
/// <see cref="SettingsViewModel"/> as a get-only property, which that check ignores).
///
/// Touch first: a kitchen screen usually has no keyboard, so the quick-pick chips describe the
/// common problems with no typing at all; the note box is optional.
/// </summary>
public partial class BugReportPanel : ObservableObject
{
    private readonly BugReportService _service;

    public BugReportPanel(BugReportService service)
    {
        _service = service;
        RefreshPending();
    }

    private static readonly IReadOnlyList<string> Picks =
        ["Screen froze", "Tickets missing", "Wrong layout", "Bump not working", "App crashed", "Slow"];

    /// <summary>Instance property so the (reflection) XAML binding can see it.</summary>
    public IReadOnlyList<string> QuickPicks => Picks;

    [ObservableProperty] private string _note = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool _isBusy;
    [ObservableProperty] private string? _status;
    /// <summary>sent | queued | failed | busy - picks the status colour.</summary>
    [ObservableProperty] private string _statusKind = "";
    [ObservableProperty] private int _pendingCount;

    public bool HasPending => PendingCount > 0;
    partial void OnPendingCountChanged(int value) => OnPropertyChanged(nameof(HasPending));
    public bool StatusIsSent => StatusKind == "sent";
    public bool StatusIsProblem => StatusKind is "queued" or "failed";
    partial void OnStatusKindChanged(string value)
    {
        OnPropertyChanged(nameof(StatusIsSent));
        OnPropertyChanged(nameof(StatusIsProblem));
    }

    public string PendingText => PendingCount == 1
        ? "1 report is waiting to be sent."
        : $"{PendingCount} reports are waiting to be sent.";

    [RelayCommand]
    private void QuickPick(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var parts = Note.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (parts.Remove(text) is false) parts.Add(text);   // tap again to take it back off
        Note = string.Join("; ", parts);
    }

    private bool CanSend() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        IsBusy = true;
        StatusKind = "busy";
        Status = "Sending...";
        try
        {
            var r = await Task.Run(() => _service.SendManualAsync(Note, "settings"));
            if (r.LastError is null && r.Remaining == 0)
            {
                StatusKind = "sent";
                Status = r.Sent > 1 ? $"Sent - thank you. ({r.Sent} reports delivered.)" : "Sent - thank you.";
                Note = "";
            }
            else if (r.LastError == "could not write the report to disk")
            {
                StatusKind = "failed";
                Status = "Could not save the report on this machine.";
            }
            else
            {
                StatusKind = "queued";
                Status = $"Saved, not sent yet ({r.LastError}). It goes automatically when the internet is back.";
                Note = "";
            }
        }
        catch (Exception ex)
        {
            StatusKind = "failed";
            Status = "Failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshPending();
        }
    }

    private void RefreshPending()
    {
        PendingCount = _service.PendingCount;
        OnPropertyChanged(nameof(PendingText));
    }
}
