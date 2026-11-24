using CommunityToolkit.Mvvm.ComponentModel;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.UI.ViewModels;

// Crash reports + SEND BUG REPORT (2026-10-05). Kept in its own file so it stays out of the
// way of the rest of the settings screen.
public partial class SettingsViewModel
{
    /// <summary>Upload crash reports automatically on the next launch (a real setting: SAVE persists it).</summary>
    [ObservableProperty] private bool _autoCrashUpload = true;

    /// <summary>The SEND BUG REPORT card. Null where no reporter runs (browser board, tests),
    /// which hides the card. Get-only, so it is never an "unsaved change".</summary>
    public BugReportPanel? BugReport { get; } =
        BugReports.Current is { } service ? new BugReportPanel(service) : null;

    public bool HasBugReport => BugReport is not null;

    private void LoadBugReportSettings(KdsSettings s)
        => AutoCrashUpload = s.BugReports?.AutoUpload ?? true;

    private void SaveBugReportSettings(KdsSettings s)
    {
        s.BugReports ??= new BugReportSettings();
        s.BugReports.AutoUpload = AutoCrashUpload;
    }
}
