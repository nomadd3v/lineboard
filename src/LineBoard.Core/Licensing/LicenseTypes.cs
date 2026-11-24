using LineBoard.Core.Services;

namespace LineBoard.Core.Licensing;

public enum LicenseState { Unlicensed, Licensed, Expired, Invalid, MachineMismatch }

/// <summary>
/// Result of a verification. <see cref="Watermark"/> is empty ONLY when fully licensed (or fully
/// blocked — the block overlay carries its own message then). <see cref="Blocked"/> is true once an
/// expired license is past its grace window: the display should lock, not just watermark.
/// </summary>
public sealed record LicenseInfo(LicenseState State, string? Customer, DateOnly? Expires, string Watermark, bool Blocked)
{
    public bool Ok => State == LicenseState.Licensed;
}

/// <summary>
/// What the licence cards show (on-device Settings and the LAN page): the verdict plus the
/// edition, this device's machine id and, for a dev licence, how its server check-ins are going.
/// </summary>
public sealed record LicenseStatus(LicenseState State, string? Edition, string? Customer, DateOnly? Expires,
    string Watermark, bool Blocked, string MachineId, string MachineIdSource, string? Path, string? DevNote)
{
    public string StateText => State switch
    {
        LicenseState.Licensed        => "LICENSED",
        LicenseState.Expired         => Blocked ? "EXPIRED (display locked)" : "EXPIRED (grace)",
        LicenseState.MachineMismatch => "NOT VALID FOR THIS DEVICE",
        LicenseState.Invalid         => Watermark.Contains("DEV LICENSE", StringComparison.Ordinal) ? "DEV LICENSE INACTIVE" : "INVALID",
        _                            => "UNLICENSED",
    };

    public string ExpiresText => Expires is { } e ? e.ToString("yyyy-MM-dd") : (State == LicenseState.Unlicensed ? "-" : "never");

    public static LicenseStatus From(LicenseInfo info) => new(info.State, null, info.Customer, info.Expires, info.Watermark,
        info.Blocked, LicenseCodec.MachineFingerprint(), LicenseCodec.MachineFingerprintSource, null, null);
}

/// <summary>Outcome of pasting a licence (LAN page).</summary>
public sealed record LicenseInstallResult(bool Ok, string Message, LicenseStatus Status);

public interface ILicenseService
{
    LicenseInfo Current { get; }
    /// <summary>Re-read and re-verify the license file (called at startup and on the display tick).</summary>
    LicenseInfo Refresh();

    /// <summary>The licence card: verdict, edition, machine id. Default: built from <see cref="Current"/>.</summary>
    LicenseStatus Status => LicenseStatus.From(Current);

    /// <summary>Verify a pasted licence and, if it is good for this device, save it and apply it now.</summary>
    LicenseInstallResult Install(string pasted) => new(false, "Licenses cannot be installed from here.", Status);
}

/// <summary>Where a <see cref="LicenseService"/> keeps its files and which keys it trusts (tests point it at a temp dir).</summary>
public sealed class LicenseServiceOptions
{
    public string UserLicensePath { get; init; } = LicenseService.UserLicensePath;
    public string InstallLicensePath { get; init; } = LicenseService.InstallLicensePath;
    /// <summary>clock.stamp and dev-bootstrap.stamp live here.</summary>
    public string StateDir { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LineBoard");
    public string MainPublicKeyB64 { get; init; } = LicenseService.PublicKeyB64;
    public string DevPublicKeyB64 { get; init; } = LicenseService.DevPublicKeyB64;
    /// <summary>Null = the Tailscale CLI probe (Windows/Linux/macOS).</summary>
    public ITailnetProbe? Probe { get; init; }
    /// <summary>Null = <see cref="LicenseCodec.MachineFingerprint()"/>.</summary>
    public Func<string>? MachineId { get; init; }
    /// <summary>Local wall clock. Null = DateTime.Now.</summary>
    public Func<DateTime>? Now { get; init; }
    /// <summary>
    /// Android: the licence server check-in is the tailnet proof, so check in every
    /// <see cref="DevLicense.CheckInEvery"/> (retry <see cref="DevLicense.CheckInRetry"/>) whatever
    /// the licence has left. Set together with a <see cref="CheckInProbe"/> as <see cref="Probe"/>.
    /// </summary>
    public bool CheckInIsTailnetProof { get; init; }
}
