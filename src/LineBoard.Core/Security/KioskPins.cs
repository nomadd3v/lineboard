using LineBoard.Core.Settings;

namespace LineBoard.Core.Security;

public enum AdminPinResult { Ok, WrongCurrentPin, InvalidPin, NoPinSet, LockedOut }

/// <summary>
/// The rules for the two PINs, applied to <see cref="KdsSettings"/> (callers persist).
///
/// BOARD PIN (the owner: "Pin is changeable in settings by anyone"): the kiosk is physically
/// trusted, so anyone at it can set, change or clear the board PIN without the old one.
///
/// ADMIN PIN (guards the LAN settings page on port 8080): separate from the board PIN. The first
/// one can be set freely; after that, changing it, clearing it or turning off "Require PIN for
/// admin panel" needs the CURRENT admin PIN at the kiosk, or a support reset code. The LAN page
/// itself can never change any of it. Every rule checks the SAVED hash, never a pending entry.
/// </summary>
public static class KioskPins
{
    // ── Board ────────────────────────────────────────────────────────────────

    public static bool SetBoardPin(KdsSettings s, string pin)
    {
        if (!PinHasher.IsValidPin(pin)) return false;
        s.BoardPinHash = PinHasher.Hash(pin);   // a new hash signs every browser out
        return true;
    }

    public static void ClearBoardPin(KdsSettings s) => s.BoardPinHash = "";

    /// <summary>Required but never set: /board fails closed until someone sets one at the kiosk.</summary>
    public static bool BoardLockedForWantOfPin(KdsSettings s) => s.BoardPinRequired && !PinHasher.IsSet(s.BoardPinHash);

    /// <summary>
    /// Call when BROWSER BOARD is saved. Turning it off moves the session epoch, so every browser
    /// that was signed in has to enter the PIN again once the board comes back.
    /// </summary>
    public static void OnBrowserBoardSaved(KdsSettings s, bool wasEnabled, bool nowEnabled)
    {
        if (wasEnabled && !nowEnabled) s.BoardSessionEpoch++;
    }

    // ── Admin ────────────────────────────────────────────────────────────────

    public static bool AdminPinIsSet(KdsSettings s) => PinHasher.IsSet(s.AdminPinHash);

    /// <summary>Does <paramref name="currentPin"/> unlock admin-PIN changes? Always true before the first PIN.</summary>
    public static bool AdminUnlocked(KdsSettings s, string? currentPin)
        => !AdminPinIsSet(s) || PinHasher.Verify(currentPin, s.AdminPinHash);

    public static AdminPinResult SetAdminPin(KdsSettings s, string? currentPin, string newPin)
    {
        if (!AdminUnlocked(s, currentPin)) return AdminPinResult.WrongCurrentPin;
        if (!PinHasher.IsValidPin(newPin)) return AdminPinResult.InvalidPin;
        s.AdminPinHash = PinHasher.Hash(newPin);
        return AdminPinResult.Ok;
    }

    /// <summary>Clearing the PIN also drops the requirement: a required PIN that does not exist would lock the page for good.</summary>
    public static AdminPinResult ClearAdminPin(KdsSettings s, string? currentPin)
    {
        if (!AdminUnlocked(s, currentPin)) return AdminPinResult.WrongCurrentPin;
        s.AdminPinHash = "";
        s.AdminPinRequired = false;
        return AdminPinResult.Ok;
    }

    /// <summary>Turning ON needs a PIN to exist; turning OFF needs the current PIN.</summary>
    public static AdminPinResult SetAdminRequired(KdsSettings s, bool required, string? currentPin)
    {
        if (required)
        {
            if (!AdminPinIsSet(s)) return AdminPinResult.NoPinSet;
            s.AdminPinRequired = true;
            return AdminPinResult.Ok;
        }
        if (!AdminUnlocked(s, currentPin)) return AdminPinResult.WrongCurrentPin;
        s.AdminPinRequired = false;
        return AdminPinResult.Ok;
    }

    /// <summary>A valid support code clears the admin PIN (and the requirement) and is spent.</summary>
    public static ResetCodeResult ApplyResetCode(KdsSettings s, string? code, byte[] key, string machineId, DateTime nowUtc)
    {
        var result = AdminResetCode.Verify(code, key, machineId, nowUtc, s.AdminResetUsedBucket, out var bucket);
        if (result != ResetCodeResult.Ok) return result;
        s.AdminPinHash = "";
        s.AdminPinRequired = false;
        s.AdminResetUsedBucket = bucket;
        return result;
    }
}
