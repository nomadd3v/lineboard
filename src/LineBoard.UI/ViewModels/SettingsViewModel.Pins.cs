using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Licensing;
using LineBoard.Core.Security;

namespace LineBoard.UI.ViewModels;

/// <summary>
/// BOARD PIN and ADMIN PIN on the WORKFLOW tab (2026-10-05).
///
/// PIN changes are saved the moment the keypad's OK is accepted, like a password change - not
/// on SAVE - so the rules below cannot be side-stepped by CANCEL, and RESET TO DEFAULTS (which
/// only resets this screen's fields) never touches either PIN.
///
///  BOARD PIN: anyone at the kiosk may set, change or clear it (the owner: "Pin is changeable in
///             settings by anyone"). Turning BROWSER BOARD on with no PIN asks for one.
///  ADMIN PIN: guards the LAN settings page. The first PIN is free; after that the admin card is
///             LOCKED until the current admin PIN is entered here (or a support code clears it).
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>Kiosk-side lockout, shared across Settings opens so closing the screen does not reset it.</summary>
    public static PinRateLimiter KioskLimiter { get; set; } = new();

    /// <summary>The reset key and clock the support-code check uses (tests replace them).</summary>
    public static Func<byte[]> ResetKey { get; set; } = () => AdminResetCode.EmbeddedKey;
    public static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private enum PadFlow { None, NewBoardPin, ConfirmBoardPin, AdminUnlock, NewAdminPin, ConfirmAdminPin, SupportCode }

    private PadFlow _flow;
    private string _entry = "";
    private string _firstEntry = "";
    private string? _adminPin;                 // the verified current admin PIN, for this Settings visit only
    private bool _thenRequireAdmin;            // "ON" chosen with no admin PIN yet: create one, then turn it on
    private bool _loading;

    // ── Keypad overlay state (screen state, listed in NotSettings) ─────────────
    [ObservableProperty] private bool _pinPadOpen;
    [ObservableProperty] private string _pinPadTitle = "";
    [ObservableProperty] private string _pinPadPrompt = "";
    [ObservableProperty] private string _pinPadDisplay = "";
    [ObservableProperty] private string? _pinPadMessage;
    [ObservableProperty] private bool _pinPadIsCode;
    [ObservableProperty] private string? _pinStatus;

    /// <summary>The support-code keys: Crockford base32, the only characters a code can hold.</summary>
    public IReadOnlyList<string> CodeKeys { get; } =
        Array.ConvertAll("0123456789ABCDEFGHJKMNPQRSTVWXYZ".ToCharArray(), c => c.ToString());

    // ── Board PIN ─────────────────────────────────────────────────────────────
    [ObservableProperty] private bool _boardPinRequired = true;

    public bool BoardPinIsSet => PinHasher.IsSet(_settings.Current.BoardPinHash);

    public string BoardPinStatus => BoardPinIsSet
        ? "Set. Browsers ask for it before the board opens; changing it signs every browser out."
        : BoardPinRequired
            ? "Not set: browsers cannot open the board until you set one."
            : "Not set, and not required: anyone on the network can open the board.";

    partial void OnBrowserBoardEnabledChanged(bool value)
    {
        if (!_loading && value && BoardPinRequired && !BoardPinIsSet) StartBoardPin(creating: true);
    }

    partial void OnBoardPinRequiredChanged(bool value)
    {
        OnPropertyChanged(nameof(BoardPinStatus));
        if (!_loading && value && BrowserBoardEnabled && !BoardPinIsSet) StartBoardPin(creating: true);
    }

    [RelayCommand] private void SetBoardPin() => StartBoardPin(creating: !BoardPinIsSet);

    [RelayCommand]
    private void ClearBoardPin()
    {
        KioskPins.ClearBoardPin(_settings.Current);
        _settings.Save();
        PinStatus = "Board PIN cleared.";
        RaisePinState();
    }

    private void StartBoardPin(bool creating)
        => OpenPad(PadFlow.NewBoardPin, creating ? "CREATE A BOARD PIN" : "NEW BOARD PIN",
                   "4 to 6 digits. Browsers enter it to open this board.");

    // ── Admin PIN ─────────────────────────────────────────────────────────────

    public bool AdminPinIsSet => KioskPins.AdminPinIsSet(_settings.Current);
    public bool AdminPinRequiredSaved => _settings.Current.AdminPinRequired;
    public bool AdminPinNotRequiredSaved => !_settings.Current.AdminPinRequired;

    /// <summary>The admin controls show only before the first PIN, or once the current one is entered.</summary>
    public bool AdminUnlocked => !AdminPinIsSet || _adminPin is not null;
    public bool AdminLocked => !AdminUnlocked;

    public string AdminPinStatus => !AdminPinIsSet
        ? "No admin PIN yet. The LAN settings page is open to anyone on the network."
        : AdminPinRequiredSaved
            ? "Set and required: the LAN settings page asks for it."
            : "Set, but not required: the LAN settings page is open.";

    public string MachineIdDisplay { get; } = AdminResetCode.GroupMachineId(LicenseCodec.MachineFingerprint());

    [RelayCommand] private void UnlockAdmin() => OpenPad(PadFlow.AdminUnlock, "ADMIN PIN", "Enter the current admin PIN.");

    [RelayCommand]
    private void SetAdminPin()
    {
        if (!AdminUnlocked) { UnlockAdmin(); return; }
        OpenPad(PadFlow.NewAdminPin, AdminPinIsSet ? "NEW ADMIN PIN" : "CREATE AN ADMIN PIN",
                "4 to 6 digits. Keep it from the line staff; changing it later needs this PIN.");
    }

    [RelayCommand]
    private void ClearAdminPin()
    {
        var r = KioskPins.ClearAdminPin(_settings.Current, _adminPin);
        if (r != AdminPinResult.Ok) { PinStatus = "Enter the current admin PIN first."; return; }
        _settings.Save();
        _adminPin = null;
        PinStatus = "Admin PIN cleared. The LAN settings page no longer asks for a PIN.";
        RaisePinState();
    }

    [RelayCommand]
    private void SetAdminRequired(string? which)
    {
        bool on = which == "On";
        if (on && !AdminPinIsSet)
        {
            _thenRequireAdmin = true;   // make the PIN first, then turn the requirement on
            SetAdminPin();
            return;
        }
        var r = KioskPins.SetAdminRequired(_settings.Current, on, _adminPin);
        if (r == AdminPinResult.WrongCurrentPin) { PinStatus = "Enter the current admin PIN first."; return; }
        if (r != AdminPinResult.Ok) return;
        _settings.Save();
        PinStatus = on ? "The LAN settings page now asks for the admin PIN." : "The LAN settings page no longer asks for a PIN.";
        RaisePinState();
    }

    [RelayCommand]
    private void EnterSupportCode()
        => OpenPad(PadFlow.SupportCode, "SUPPORT CODE",
                   $"Call support with this MACHINE ID: {MachineIdDisplay}. Type the 10-character code they read you.");

    // ── The keypad ──────────────────────────────────────────────────────────

    private void OpenPad(PadFlow flow, string title, string prompt)
    {
        _flow = flow;
        _entry = "";
        if (flow is PadFlow.NewBoardPin or PadFlow.NewAdminPin) _firstEntry = "";
        PinPadTitle = title;
        PinPadPrompt = prompt;
        PinPadIsCode = flow == PadFlow.SupportCode;
        PinPadMessage = null;
        RefreshPadDisplay();
        PinPadOpen = true;
    }

    /// <summary>Close the keypad without doing anything (CANCEL, or Esc).</summary>
    [RelayCommand]
    public void ClosePinPad()
    {
        PinPadOpen = false;
        _flow = PadFlow.None;
        _entry = _firstEntry = "";
        _thenRequireAdmin = false;
        PinPadDisplay = "";
    }

    [RelayCommand]
    private void PinPadKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        int max = PinPadIsCode ? 10 : PinHasher.MaxLength;
        if (_entry.Length >= max) return;
        if (!PinPadIsCode && !(key.Length == 1 && char.IsAsciiDigit(key[0]))) return;
        _entry += key;
        PinPadMessage = null;
        RefreshPadDisplay();
    }

    [RelayCommand]
    private void PinPadBack()
    {
        if (_entry.Length > 0) _entry = _entry[..^1];
        RefreshPadDisplay();
    }

    [RelayCommand]
    private void PinPadClear()
    {
        _entry = "";
        RefreshPadDisplay();
    }

    private void RefreshPadDisplay()
        => PinPadDisplay = PinPadIsCode
            ? (_entry.Length > 5 ? _entry[..5] + "-" + _entry[5..] : _entry)
            : new string('●', _entry.Length);

    [RelayCommand]
    private void PinPadOk()
    {
        switch (_flow)
        {
            case PadFlow.NewBoardPin:
            case PadFlow.NewAdminPin:
                if (!PinHasher.IsValidPin(_entry)) { Fail("Use 4 to 6 digits."); return; }
                _firstEntry = _entry;
                _flow = _flow == PadFlow.NewBoardPin ? PadFlow.ConfirmBoardPin : PadFlow.ConfirmAdminPin;
                _entry = "";
                PinPadPrompt = "Enter the same PIN again to confirm.";
                PinPadMessage = null;
                RefreshPadDisplay();
                return;

            case PadFlow.ConfirmBoardPin:
                if (_entry != _firstEntry) { Restart(PadFlow.NewBoardPin, "The two PINs did not match. Start again."); return; }
                KioskPins.SetBoardPin(_settings.Current, _entry);
                _settings.Save();
                Done("Board PIN set. Browsers that were signed in must enter the new PIN.");
                return;

            case PadFlow.ConfirmAdminPin:
            {
                if (_entry != _firstEntry) { Restart(PadFlow.NewAdminPin, "The two PINs did not match. Start again."); return; }
                var r = KioskPins.SetAdminPin(_settings.Current, _adminPin, _entry);
                if (r != AdminPinResult.Ok) { Done("Enter the current admin PIN first."); return; }
                _adminPin = _entry;   // the new PIN is what unlocks the card now
                if (_thenRequireAdmin) KioskPins.SetAdminRequired(_settings.Current, true, _adminPin);
                _settings.Save();
                Done(_thenRequireAdmin
                    ? "Admin PIN set. The LAN settings page now asks for it."
                    : "Admin PIN set.");
                return;
            }

            case PadFlow.AdminUnlock:
                if (KioskLimiter.IsLockedOut("kiosk-admin", out var wait)) { Fail(LockedText(wait)); return; }
                if (!PinHasher.Verify(_entry, _settings.Current.AdminPinHash))
                {
                    var lockout = KioskLimiter.RecordFailure("kiosk-admin");
                    Core.Services.DiagnosticsLog.Info("pins", "admin PIN wrong at the kiosk");
                    Fail(lockout > TimeSpan.Zero ? LockedText(lockout) : "Wrong PIN. Try again.");
                    return;
                }
                KioskLimiter.RecordSuccess("kiosk-admin");
                _adminPin = _entry;
                Done("Unlocked. Admin PIN settings can be changed until you leave Settings.");
                return;

            case PadFlow.SupportCode:
            {
                if (KioskLimiter.IsLockedOut("kiosk-reset", out var w)) { Fail(LockedText(w)); return; }
                var r = KioskPins.ApplyResetCode(_settings.Current, _entry, ResetKey(), LicenseCodec.MachineFingerprint(), UtcNow());
                switch (r)
                {
                    case ResetCodeResult.Ok:
                        KioskLimiter.RecordSuccess("kiosk-reset");
                        _settings.Save();
                        _adminPin = null;
                        Core.Services.DiagnosticsLog.Info("pins", "admin PIN cleared by a support reset code");
                        Done("Support code accepted. The admin PIN is cleared; set a new one.");
                        return;
                    case ResetCodeResult.NotConfigured:
                        Fail("Support reset is not configured in this build. Call support.");
                        return;
                    case ResetCodeResult.AlreadyUsed:
                        Fail("That code was already used. Ask support for a new one.");
                        return;
                    default:
                        var lockout = KioskLimiter.RecordFailure("kiosk-reset");
                        Core.Services.DiagnosticsLog.Info("pins", "support reset code refused at the kiosk");
                        Fail(lockout > TimeSpan.Zero ? LockedText(lockout) : "That code is not valid for this KDS. Check it and try again.");
                        return;
                }
            }
        }
    }

    private void Fail(string message)
    {
        _entry = "";
        PinPadMessage = message;
        RefreshPadDisplay();
    }

    private void Restart(PadFlow flow, string message)
    {
        OpenPad(flow, PinPadTitle, flow == PadFlow.NewBoardPin
            ? "4 to 6 digits. Browsers enter it to open this board."
            : "4 to 6 digits. Keep it from the line staff; changing it later needs this PIN.");
        PinPadMessage = message;
    }

    private void Done(string status)
    {
        ClosePinPad();
        PinStatus = status;
        RaisePinState();
    }

    private static string LockedText(TimeSpan wait)
        => $"Too many wrong tries. Wait {Math.Ceiling(wait.TotalSeconds):0} seconds.";

    private void RaisePinState()
    {
        OnPropertyChanged(nameof(BoardPinIsSet));
        OnPropertyChanged(nameof(BoardPinStatus));
        OnPropertyChanged(nameof(AdminPinIsSet));
        OnPropertyChanged(nameof(AdminPinRequiredSaved));
        OnPropertyChanged(nameof(AdminPinNotRequiredSaved));
        OnPropertyChanged(nameof(AdminUnlocked));
        OnPropertyChanged(nameof(AdminLocked));
        OnPropertyChanged(nameof(AdminPinStatus));
    }

    /// <summary>Test hook: the digits typed so far are never exposed to the view.</summary>
    public int PinPadEntryLength => _entry.Length;
}
