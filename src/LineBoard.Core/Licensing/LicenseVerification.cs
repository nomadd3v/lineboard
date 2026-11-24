using System.Diagnostics;
using System.Security.Cryptography;
using LineBoard.Core.Services;

namespace LineBoard.Core.Licensing;

/// <summary>Validates a renewed dev token and writes it atomically over the dev licence files.</summary>
public static class DevLicenseStore
{
    /// <summary>The decoded licence if the token is dev-key signed, edition dev and bound to this machine; else null.</summary>
    public static License? Validate(string token, string machineId, string? mainPub = null, string? devPub = null)
    {
        var lic = LicenseVerifier.ReadSigned(token.Trim(), mainPub ?? LicenseService.PublicKeyB64, devPub ?? LicenseService.DevPublicKeyB64, out var devKey);
        return lic is null || !devKey || !DevLicense.IsDevEdition(lic.Edition) ||
               !string.Equals(lic.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
            ? null : lic;
    }

    /// <summary>Returns a description of where it was written, or null if rejected / unwritable.</summary>
    public static string? AcceptAndWrite(string token, string machineId, IReadOnlyList<string> paths,
        string? mainPub = null, string? devPub = null)
    {
        mainPub ??= LicenseService.PublicKeyB64;
        devPub ??= LicenseService.DevPublicKeyB64;
        token = token.Trim();
        if (Validate(token, machineId, mainPub, devPub) is null) return null;

        var ok = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                // Never overwrite a customer licence: re-read and only replace a dev one (or nothing).
                if (File.Exists(path))
                {
                    var cur = LicenseVerifier.ReadSigned(File.ReadAllText(path).Trim(), mainPub, devPub, out _);
                    if (cur is not null && !DevLicense.IsDevEdition(cur.Edition)) continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".new";
                File.WriteAllText(tmp, token);
                File.Move(tmp, path, overwrite: true);
                ok.Add(path);
            }
            catch { /* e.g. C:\KDS not writable by the kiosk user - the other copy still works */ }
        }
        return ok.Count == 0 ? null : string.Join(", ", ok);
    }
}

/// <summary>One license file found on disk.</summary>
public sealed record LicenseCandidate(string Path, string? Token);

/// <summary>
/// Picks the license to run under from the files found, in precedence order (the user's
/// %APPDATA% license first, then the install-folder backup). Pure, so it is tested directly.
///
/// The BEST result wins, so an expired or broken per-user license never hides a valid install-folder
/// license. Precedence only breaks ties between equally good results: a valid user license beats a
/// valid install-folder one. An inert dev licence ranks as Invalid, so it never hides a customer one.
/// </summary>
public static class LicenseSelector
{
    public static (LicenseInfo Info, string? Path) Choose(IReadOnlyList<LicenseCandidate> candidates,
        string publicKeyB64, DateOnly today)
        => Choose(candidates, publicKeyB64, today, DevPolicy.Deny);

    public static (LicenseInfo Info, string? Path) Choose(IReadOnlyList<LicenseCandidate> candidates,
        string publicKeyB64, DateOnly today, DevPolicy dev)
    {
        LicenseInfo? best = null;
        string? bestPath = null;
        foreach (var c in candidates)
        {
            var info = LicenseVerifier.Verify(c.Token, publicKeyB64, today, dev);
            if (best is null || Rank(info) > Rank(best))   // strictly better: earlier file wins ties
            {
                best = info;
                bestPath = c.Path;
            }
        }
        return best is null ? (LicenseVerifier.Verify(null, publicKeyB64, today), null) : (best, bestPath);
    }

    /// <summary>Licensed, then expired-in-grace (still runs), then blocked, mismatch, invalid, missing.</summary>
    internal static int Rank(LicenseInfo info) => info.State switch
    {
        LicenseState.Licensed        => 5,
        LicenseState.Expired         => info.Blocked ? 3 : 4,
        LicenseState.MachineMismatch => 2,
        LicenseState.Invalid         => 1,
        _                            => 0,
    };
}

/// <summary>
/// Pure (no file I/O, no clock) license verification — the security-critical logic, split out so
/// it can be tested deterministically. Same DEFAULT-DENY contract: returns a non-licensed result
/// on ANY problem; only the final lines grant <see cref="LicenseState.Licensed"/>.
/// </summary>
public static class LicenseVerifier
{
    public static LicenseInfo Verify(string? token, string publicKeyB64, DateOnly today)
        => Verify(token, publicKeyB64, today, DevPolicy.Deny);

    /// <summary>
    /// Checks the signature against the main key, then the dev key. Returns the decoded licence and
    /// whether the DEV key signed it, or null if neither key verifies the exact payload bytes. The dev
    /// key is honoured for edition-dev, machine-bound licences ONLY.
    /// </summary>
    public static License? ReadSigned(string? token, string publicKeyB64, string? devPublicKeyB64, out bool devKey)
    {
        devKey = false;
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Trim().Split('.');
        if (parts.Length != 2) return null;

        byte[] payload, sig;
        try { payload = LicenseCodec.FromB64Url(parts[0]); sig = LicenseCodec.FromB64Url(parts[1]); }
        catch { return null; }

        // Verify the signature over the EXACT decoded payload bytes (never re-serialize).
        bool mainOk = SigOk(publicKeyB64, payload, sig);
        bool devOk = !mainOk && !string.IsNullOrEmpty(devPublicKeyB64) && SigOk(devPublicKeyB64, payload, sig);
        if (!mainOk && !devOk) return null;

        // Parse the SAME bytes that were signed.
        License? lic;
        try { lic = LicenseCodec.FromPayload(payload); }
        catch { return null; }
        if (lic is null) return null;

        // A stolen dev key must never mint a customer licence.
        if (devOk && (!DevLicense.IsDevEdition(lic.Edition) || string.IsNullOrEmpty(lic.MachineId))) return null;
        devKey = devOk;
        return lic;
    }

    private static bool SigOk(string pubB64, byte[] payload, byte[] sig)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(pubB64), out _);
            return ecdsa.VerifyData(payload, sig, HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    public static LicenseInfo Verify(string? token, string publicKeyB64, DateOnly today, DevPolicy dev)
    {
        if (string.IsNullOrWhiteSpace(token)) return Deny(LicenseState.Unlicensed);

        var lic = ReadSigned(token, publicKeyB64, dev.DevPublicKeyB64, out bool devKey);
        if (lic is null) return Deny(LicenseState.Invalid);

        // Optional device binding.
        if (!string.IsNullOrEmpty(lic.MachineId) &&
            !string.Equals(lic.MachineId, dev.MachineId?.Invoke() ?? LicenseCodec.MachineFingerprint(), StringComparison.OrdinalIgnoreCase))
            return new LicenseInfo(LicenseState.MachineMismatch, lic.Customer, lic.Expires,
                WatermarkFor(LicenseState.MachineMismatch, lic.Expires), Blocked: false);

        // Dev licences: inert (Invalid, watermarked, never BLOCKED) when expired, off the dev tailnet,
        // or a main-key bootstrap past its window.
        if (DevLicense.IsDevEdition(lic.Edition))
        {
            if (lic.Expires is DateOnly dexp && today > dexp)
                return new LicenseInfo(LicenseState.Invalid, lic.Customer, lic.Expires, DevLicense.ExpiredWatermark, Blocked: false);
            if (!dev.OnTailnet())
                return new LicenseInfo(LicenseState.Invalid, lic.Customer, lic.Expires, DevLicense.OffTailnetWatermark, Blocked: false);
            if (!devKey && !dev.BootstrapOpen(token))
                return new LicenseInfo(LicenseState.Invalid, lic.Customer, lic.Expires, DevLicense.ExpiredWatermark, Blocked: false);
            return new LicenseInfo(LicenseState.Licensed, lic.Customer, lic.Expires, "", Blocked: false);
        }

        // Expiry (null = perpetual). After the expiry date: watermark the header during the grace
        // window (GraceDays), then BLOCK the display. Grace is signed in the license, so the vendor
        // controls it per customer and it can't be tampered.
        if (lic.Expires is DateOnly exp && today > exp)
        {
            var blockOn = exp.AddDays(Math.Max(0, lic.GraceDays));
            if (today > blockOn)
                return new LicenseInfo(LicenseState.Expired, lic.Customer, lic.Expires, "", Blocked: true);

            int daysLeft = blockOn.DayNumber - today.DayNumber;
            return new LicenseInfo(LicenseState.Expired, lic.Customer, lic.Expires,
                $"LICENSE EXPIRED {exp:yyyy-MM-dd} — renew within {daysLeft} day{(daysLeft == 1 ? "" : "s")}",
                Blocked: false);
        }

        // ── Affirmative success — the only path that grants a license ──
        return new LicenseInfo(LicenseState.Licensed, lic.Customer, lic.Expires, "", Blocked: false);
    }

    private static LicenseInfo Deny(LicenseState state)
        => new(state, null, null, WatermarkFor(state, null), Blocked: false);

    private static string WatermarkFor(LicenseState state, DateOnly? expires) => state switch
    {
        LicenseState.Licensed        => "",
        LicenseState.Expired         => $"LICENSE EXPIRED {expires:yyyy-MM-dd} — contact support",
        LicenseState.MachineMismatch => "LICENSE NOT VALID FOR THIS DEVICE — contact support",
        _                            => "UNLICENSED — LineBoard · contact support",
    };
}

/// <summary>
/// Server-side (server renewal service) issuing logic, pure so it is unit-tested. Signs ONLY edition-dev,
/// machine-bound, 7-day licences, and only for a caller presenting a genuine dev licence.
/// </summary>
public static class DevLicenseIssuer
{
    public static bool IsMachineId(string? id)
        => id is { Length: 16 } && id.All(Uri.IsHexDigit);

    /// <summary>
    /// Parses the licence server's revoke list (~/.lineboard-license-dev/revoked.txt): one machine id per line,
    /// anything after the id (a note) and lines starting with # are ignored.
    /// </summary>
    public static HashSet<string> ParseRevokeList(IEnumerable<string> lines)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var id = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
            if (IsMachineId(id)) set.Add(id);
        }
        return set;
    }

    /// <summary>Returns the new token, or null with the refusal reason.</summary>
    public static (string? Token, License? License, string Reason) Issue(string? machineId, string? presented,
        DateOnly today, ECDsa devPrivateKey, string nodeName, string? mainPub = null, string? devPub = null,
        IReadOnlySet<string>? revoked = null)
    {
        if (!IsMachineId(machineId)) return (null, null, "bad machine id");
        if (revoked is not null && revoked.Contains(machineId!)) return (null, null, DevLicense.RevokedReason);
        var cur = LicenseVerifier.ReadSigned(presented, mainPub ?? LicenseService.PublicKeyB64,
            devPub ?? LicenseService.DevPublicKeyB64, out _);
        if (cur is null) return (null, null, "presented licence is not genuine");
        if (!DevLicense.IsDevEdition(cur.Edition)) return (null, null, "presented licence is not a dev licence");
        if (!string.IsNullOrEmpty(cur.MachineId) && !string.Equals(cur.MachineId, machineId, StringComparison.OrdinalIgnoreCase))
            return (null, null, "presented licence is bound to a different machine");

        var lic = new License
        {
            Customer  = $"Internal Dev - {nodeName}",
            Issued    = today,
            Expires   = today.AddDays((int)DevLicense.Lifetime.TotalDays),
            GraceDays = 0,
            MachineId = machineId!.ToUpperInvariant(),
            Edition   = DevLicense.EditionName,
        };
        var payload = LicenseCodec.PayloadBytes(lic);
        var sig = devPrivateKey.SignData(payload, HashAlgorithmName.SHA256);
        return (LicenseCodec.ToB64Url(payload) + "." + LicenseCodec.ToB64Url(sig), lic, "ok");
    }
}
