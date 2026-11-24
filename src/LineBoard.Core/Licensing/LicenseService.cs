using System.Diagnostics;
using System.Security.Cryptography;
using LineBoard.Core.Services;

namespace LineBoard.Core.Licensing;

/// <summary>
/// Offline license verification. The app embeds only the PUBLIC key, so a license can be verified
/// but never minted without the vendor's private key.
///
/// DEFAULT-DENY: the result starts Unlicensed and is promoted to <see cref="LicenseState.Licensed"/>
/// ONLY after an affirmative signature-and-expiry check. Any failure (missing/unreadable/tampered)
/// stays non-licensed. FAIL-OPEN means the app still RUNS (watermarked) when unlicensed — it never
/// blocks the kitchen display. A verification error must never be treated as "licensed".
///
/// LOCKS ONLY AT STARTUP: the first evaluation of a run may lock the display (expired
/// past grace). Every later re-check (the minute tick, a paste, a renewal) may lift a lock or show a
/// banner, but never locks a board that is already running - a kitchen must not go dark mid-shift.
/// An expired-past-grace licence found by a later re-check shows an EXPIRED banner instead and locks
/// at the next start.
///
/// Dev licences (edition dev) additionally need this machine on the dev tailnet, and are renewed
/// from the licence server every few days — see <see cref="DevLicense"/>.
/// </summary>
public sealed class LicenseService : ILicenseService
{
    // Vendor ECDSA P-256 public key (SubjectPublicKeyInfo, base64). Private key is held by the
    // vendor keygen tool only and never ships. Replace via: dotnet run --project your own keygen (the vendor keygen tool is not part of this repo)
    public const string PublicKeyB64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpn4mKq9B5m27I3Go4W8iwmThaVuwb8VUmkr13/jMS+ZyzsEsV4IQTlfMkwWgjNYfHiAJ3vZBJYKQT2gBN+rTog==";

    /// <summary>
    /// DEV-ONLY signing key. Its private half lives on the licence server only
    /// (~/.lineboard-license-dev/private.pem) and is used by the renewal service. Licences it signs are
    /// accepted ONLY when the edition is dev and they are machine-bound; anything else it signed is
    /// rejected, so a server compromise cannot mint a customer licence.
    /// </summary>
    public const string DevPublicKeyB64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAELzz4+o4TqSbcnPaqxsY+Wz6Omos+gMiFsbqWNC60AE7s/gLiHWjfjVtUQ5MQXkvj4NEqGzAmfJRphZYW+/6i+A==";

    /// <summary>
    /// The user's license: %APPDATA%\LineBoard\license.key on Windows. Checked first. On Android this
    /// is app-private storage (~/.config/LineBoard/license.key inside the app sandbox), so the only
    /// way to put a licence there is the LAN settings page (paste) - see <see cref="Install"/>.
    /// </summary>
    public static string UserLicensePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LineBoard", "license.key");

    /// <summary>
    /// The install-folder backup: license.key beside the exe (C:\KDS\license.key - kds-install.ps1
    /// puts a copy there). Used when the CURRENT Windows user has no license of its own, e.g. the
    /// kiosk was switched to a different auto-logon account after install.
    /// </summary>
    public static string InstallLicensePath => Path.Combine(AppContext.BaseDirectory, "license.key");

    /// <summary>Which file the current result came from (null = none found). Logged when it changes.</summary>
    public string? ActivePath { get; private set; }
    private string? _loggedChoice;
    private License? _active;

    private readonly LicenseServiceOptions _o;
    private readonly TailnetGate _tailnet;
    private readonly DevBootstrapWindow _bootstrap;
    private readonly DevPolicy _devPolicy;
    private readonly object _lock = new();
    private bool _evaluated;

    /// <summary>
    /// Raised (on whatever thread made the change - a renewal runs in the background) when a
    /// re-check after startup changed the verdict, so the UI can re-read at once instead of on the
    /// next minute tick.
    /// </summary>
    public event Action? Changed;

    // Renewal (opt-in: only the real apps enable it - headless tools never touch the network).
    private IDevRenewClient? _renewClient;
    private readonly Stopwatch _mono = Stopwatch.StartNew();
    private TimeSpan? _lastRenewCheck;
    private bool _lastRenewFailed;
    private int _renewing;
    private string? _lastRenewDetail;
    private Task _renewTask = Task.CompletedTask;

    public LicenseService() : this(new LicenseServiceOptions()) { }

    public LicenseService(ITailnetProbe probe) : this(new LicenseServiceOptions { Probe = probe }) { }

    public LicenseService(LicenseServiceOptions options)
    {
        _o = options;
        _tailnet = new TailnetGate(_o.Probe ?? new TailscaleCliProbe());
        _bootstrap = new DevBootstrapWindow(Path.Combine(_o.StateDir, "dev-bootstrap.stamp"));
        _devPolicy = new DevPolicy
        {
            DevPublicKeyB64 = _o.DevPublicKeyB64,
            OnTailnet = _tailnet.IsOnTailnet,
            BootstrapOpen = _bootstrap.IsOpen,
            MachineId = MachineId,
        };
    }

    private string MachineId() => _o.MachineId?.Invoke() ?? LicenseCodec.MachineFingerprint();
    private DateTime Now() => _o.Now?.Invoke() ?? DateTime.Now;

    /// <summary>Turn on automatic dev-licence renewal from the licence server (the Desktop and Android apps).</summary>
    public void EnableDevRenewal(IDevRenewClient client) => _renewClient = client;

    /// <summary>The background renewal in flight (tests await it).</summary>
    public Task PendingRenewal => Volatile.Read(ref _renewTask);

    // Starts Unlicensed (default-deny) until Refresh() proves otherwise.
    public LicenseInfo Current { get; private set; } =
        new(LicenseState.Unlicensed, null, null, "UNLICENSED — LineBoard · contact support", false);

    private string StampPath => Path.Combine(_o.StateDir, "clock.stamp");

    /// <summary>
    /// Kiosks lose their clock: a dead CMOS battery or a failed time sync can boot the box years
    /// into the future, which would take an expiring licence straight past its grace window and
    /// BLOCK a live kitchen display with no warning. It can equally jump backwards, which would
    /// silently un-expire a licence. We therefore track the highest date ever seen and refuse to
    /// believe an implausible jump: the licence date never regresses, and a leap of more than a
    /// year forward is treated as a broken clock, not as expiry.
    /// </summary>
    internal static DateOnly PlausibleToday(DateOnly systemToday, DateOnly? lastSeen)
    {
        if (lastSeen is not { } seen) return systemToday;
        if (systemToday < seen) return seen;                                  // clock rolled back
        if (systemToday.DayNumber - seen.DayNumber > 365) return seen;        // implausible jump
        return systemToday;
    }

    private DateOnly Today()
    {
        var systemToday = DateOnly.FromDateTime(Now());
        DateOnly? lastSeen = null;
        try
        {
            if (File.Exists(StampPath) && DateOnly.TryParse(File.ReadAllText(StampPath).Trim(), out var st))
                lastSeen = st;
        }
        catch { /* a missing or unreadable stamp just means "no history" */ }

        var today = PlausibleToday(systemToday, lastSeen);
        if (today != lastSeen)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StampPath)!);
                File.WriteAllText(StampPath, today.ToString("yyyy-MM-dd"));
            }
            catch { /* best effort - never block the display on this */ }
        }
        return today;
    }

    private List<LicenseCandidate> ReadCandidates()
    {
        var candidates = new List<LicenseCandidate>();
        foreach (var path in new[] { _o.UserLicensePath, _o.InstallLicensePath }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { if (File.Exists(path)) candidates.Add(new LicenseCandidate(path, File.ReadAllText(path).Trim())); }
            catch { /* unreadable == not there (still fail-open) */ }
        }
        return candidates;
    }

    public LicenseInfo Refresh()
    {
        bool changed;
        LicenseInfo result;
        List<LicenseCandidate> candidates;
        string? chosen;
        lock (_lock)
        {
            var today = Today();
            candidates = ReadCandidates();
            (var info, chosen) = LicenseSelector.Choose(candidates, _o.MainPublicKeyB64, today, _devPolicy);

            // Locks only at startup: a later re-check never turns a running board dark.
            if (info.Blocked && _evaluated && !Current.Blocked)
                info = info with
                {
                    Blocked = false,
                    Watermark = $"LICENSE EXPIRED {info.Expires:yyyy-MM-dd} — contact support",
                };

            var before = Current;
            changed = _evaluated && (before.State != info.State || before.Watermark != info.Watermark ||
                                     before.Blocked != info.Blocked || before.Expires != info.Expires ||
                                     before.Customer != info.Customer);
            _evaluated = true;
            Current = result = info;
            ActivePath = chosen;
            var tok = candidates.FirstOrDefault(c => c.Path == chosen)?.Token;
            _active = chosen is null ? null : LicenseVerifier.ReadSigned(tok, _o.MainPublicKeyB64, _o.DevPublicKeyB64, out _);

            var choice = $"{chosen ?? "(none)"}|{info.State}|{info.Watermark}|{info.Blocked}";
            if (choice != _loggedChoice)
            {
                _loggedChoice = choice;
                DiagnosticsLog.Info("license", chosen is null
                    ? $"no license file (checked {_o.UserLicensePath} then {_o.InstallLicensePath}) - running watermarked"
                    : $"using {chosen} -> {info.State}{(info.Expires is { } e ? $" (expires {e:yyyy-MM-dd})" : "")}" +
                      $"{(info.Watermark.Length > 0 ? $" [{info.Watermark}]" : "")}" +
                      $"; candidates: {string.Join(", ", candidates.Select(c => c.Path))}");
            }
        }

        MaybeRenew(result, chosen, candidates);
        if (changed) RaiseChanged();
        return result;
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { DiagnosticsLog.Error("license", ex); }
    }

    /// <summary>The licence card: verdict, edition, this device's id, dev check-in state.</summary>
    public LicenseStatus Status
    {
        get
        {
            lock (_lock)
            {
                var c = Current;
                string? devNote = null;
                if (DevLicense.IsDevEdition(_active?.Edition) || _lastRenewDetail is not null)
                {
                    var since = (_o.Probe as CheckInProbe)?.SinceLastSuccess;
                    devNote = since is { } s ? $"last server check-in {Math.Max(0, s.TotalMinutes):0} min ago"
                            : _o.CheckInIsTailnetProof ? "no server check-in yet this run" : null;
                    if (_lastRenewDetail is not null) devNote = (devNote is null ? "" : devNote + "; ") + "last renewal: " + _lastRenewDetail;
                }
                return new LicenseStatus(c.State, _active?.Edition, c.Customer, c.Expires, c.Watermark, c.Blocked,
                    MachineId(), _o.MachineId is null ? LicenseCodec.MachineFingerprintSource : "device id",
                    ActivePath, devNote);
            }
        }
    }

    /// <summary>
    /// Paste-install (LAN settings page). Accepts only a licence that is genuine (main key, or the
    /// dev key under its dev-only rules), meant for this device, and an improvement:
    ///  • a customer licence must verify LICENSED right now - an expired, mismatched or tampered one
    ///    is refused and nothing is written (a good licence still replaces a good one, even a shorter one);
    ///  • a dev licence is accepted only when no customer licence is installed (same rule as
    ///    renewal: dev never overwrites customer). It may not be active yet - on Android it becomes
    ///    active after the first server check-in, which is kicked off at once.
    /// Saved atomically to <see cref="LicenseServiceOptions.UserLicensePath"/> and applied at once.
    /// </summary>
    public LicenseInstallResult Install(string pasted)
    {
        var token = new string((pasted ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        if (token.Length == 0) return new(false, "Nothing pasted.", Status);
        if (token.Length > 4096) return new(false, "That is too long to be a license.", Status);

        var me = MachineId();
        var lic = LicenseVerifier.ReadSigned(token, _o.MainPublicKeyB64, _o.DevPublicKeyB64, out var devKey);
        if (lic is null)
            return new(false, "Not a genuine LineBoard license (signature check failed). Nothing was changed.", Status);
        if (!string.IsNullOrEmpty(lic.MachineId) && !string.Equals(lic.MachineId, me, StringComparison.OrdinalIgnoreCase))
            return new(false, $"That license is for another device ({lic.MachineId}). This device's ID is {me}. Nothing was changed.", Status);

        bool isDev = DevLicense.IsDevEdition(lic.Edition);
        lock (_lock)
        {
            if (isDev)
            {
                foreach (var c in ReadCandidates())
                {
                    var cur = LicenseVerifier.ReadSigned(c.Token, _o.MainPublicKeyB64, _o.DevPublicKeyB64, out _);
                    if (cur is not null && !DevLicense.IsDevEdition(cur.Edition))
                        return new(false, "This KDS already has a customer license; a dev license never replaces one. Nothing was changed.", Status);
                }
            }
            else
            {
                var verdict = LicenseVerifier.Verify(token, _o.MainPublicKeyB64, Today(), _devPolicy);
                if (!verdict.Ok)
                    return new(false, verdict.State == LicenseState.Expired
                        ? $"That license expired {lic.Expires:yyyy-MM-dd}. Nothing was changed."
                        : "That license does not verify on this device. Nothing was changed.", Status);
                // No downgrades from the LAN page: the page is open when the admin PIN is off, so a
                // good customer licence is only ever replaced by one that runs at least as long.
                foreach (var c in ReadCandidates())
                {
                    var cur = LicenseVerifier.Verify(c.Token, _o.MainPublicKeyB64, Today(), _devPolicy);
                    var curLic = LicenseVerifier.ReadSigned(c.Token, _o.MainPublicKeyB64, _o.DevPublicKeyB64, out _);
                    if (cur.Ok && curLic is not null && !DevLicense.IsDevEdition(curLic.Edition) && curLic.Expires > lic.Expires)
                        return new(false, $"This KDS already has a license that runs longer (to {curLic.Expires:yyyy-MM-dd}). Nothing was changed.", Status);
                }
            }

            try
            {
                var path = _o.UserLicensePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".new";
                File.WriteAllText(tmp, token);
                File.Move(tmp, path, overwrite: true);
                DiagnosticsLog.Info("license", $"license installed from the LAN page -> {path} (edition {lic.Edition}, {(devKey ? "dev" : "main")} key)");
            }
            catch (Exception ex)
            {
                return new(false, "Could not save the license: " + ex.Message, Status);
            }
            if (isDev) { _lastRenewCheck = null; _lastRenewFailed = false; }   // check in now, not in 6 h
        }

        var now = Refresh();
        var st = Status;
        if (now.Ok) return new(true, "License installed and active.", st);
        if (isDev)
            return new(true, _renewClient is null
                ? "Dev license saved. It is active only on the dev tailnet."
                : "Dev license saved. Checking in with the licence server over the dev tailnet now - it turns active within a minute if this device is on the tailnet. Reload to see.", st);
        return new(true, "License saved.", st);
    }

    /// <summary>
    /// At startup and every <see cref="DevLicense.RenewEvery"/> (every <see cref="DevLicense.RetryAfterFail"/>
    /// after a failed attempt): if we run on a dev licence with under 3.5 days left (or a bootstrap
    /// one), ask the licence server for a fresh one in the background. Never on the calling (UI) thread.
    /// With <see cref="LicenseServiceOptions.CheckInIsTailnetProof"/> (Android) it checks in every
    /// <see cref="DevLicense.CheckInEvery"/> instead, and each verified answer is the tailnet proof.
    /// </summary>
    private void MaybeRenew(LicenseInfo info, string? chosen, List<LicenseCandidate> candidates)
    {
        if (_renewClient is null) return;
        var proof = _o.CheckInIsTailnetProof;
        var now = _mono.Elapsed;
        var wait = proof
            ? (_lastRenewFailed ? DevLicense.CheckInRetry : DevLicense.CheckInEvery)
            : (_lastRenewFailed ? DevLicense.RetryAfterFail : DevLicense.RenewEvery);
        lock (_lock)
        {
            if (_lastRenewCheck is { } last && now - last < wait) return;
            if (Interlocked.CompareExchange(ref _renewing, 1, 0) != 0) return;
            _lastRenewCheck = now;
        }

        var signed = new List<SignedLicense>();
        foreach (var c in candidates)
        {
            var lic = LicenseVerifier.ReadSigned(c.Token, _o.MainPublicKeyB64, _o.DevPublicKeyB64, out var devKey);
            if (lic is not null) signed.Add(new SignedLicense(c.Path, c.Token!, lic, devKey));
        }
        var machine = MachineId();
        var plan = DevRenewalPlan.Decide(info, chosen, signed, Now(), machine, alwaysCheckIn: proof);
        if (!plan.Renew) { _lastRenewFailed = false; Volatile.Write(ref _renewing, 0); return; }

        var client = _renewClient;
        var currentBest = signed.Where(s => s.DevKey && DevLicense.IsDevEdition(s.License.Edition))
                                .Select(s => s.License.Expires ?? DateOnly.MinValue).DefaultIfEmpty(DateOnly.MinValue).Max();
        var task = Task.Run(async () =>
        {
            var upgraded = false;
            try
            {
                DiagnosticsLog.Info("license", $"dev licence {(proof ? "check-in" : "renewal")}: {plan.Reason}");
                var (token, detail) = await client.RenewAsync(machine, plan.Present!, CancellationToken.None);
                var good = token is null ? null : DevLicenseStore.Validate(token, machine, _o.MainPublicKeyB64, _o.DevPublicKeyB64);
                // Android: the answer is the tailnet proof, so it must be FRESH. Anything answering
                // at the licence server's address off the tailnet could echo back the token it was just sent
                // (dev-key signed, bound here) - that must not count. A new Issued date cannot be
                // forged without the dev private key. A day of slack covers clock / timezone skew.
                string? stale = null;
                if (proof && good is not null)
                {
                    if (string.Equals(token!.Trim(), plan.Present!.Trim(), StringComparison.Ordinal))
                        stale = "check-in answer was the token we sent (replay)";
                    else if (good.Issued < DateOnly.FromDateTime(Now()).AddDays(-1))
                        stale = $"check-in answer is not fresh (issued {good.Issued:yyyy-MM-dd})";
                    if (stale is not null) good = null;
                }
                if (good is null)
                {
                    _lastRenewFailed = true;
                    _lastRenewDetail = stale ?? (token is null ? detail : "renewed token rejected");
                    (_o.Probe as CheckInProbe)?.RecordFailure(_lastRenewDetail);
                    DiagnosticsLog.Info("license", $"dev licence renewal failed: {_lastRenewDetail}");
                    if (DevLicense.IsRevocation(detail)) upgraded = Revoked(plan.WriteTo);
                    return;
                }

                _lastRenewFailed = false;
                _lastRenewDetail = $"ok, valid to {good.Expires:yyyy-MM-dd}";
                if (_o.Probe is CheckInProbe cp)
                {
                    cp.RecordSuccess();
                    _tailnet.RecheckNow();
                }
                // Write only when it moves the expiry forward: a check-in every 15 min must not
                // rewrite flash storage every 15 min (about once a day instead).
                if ((good.Expires ?? DateOnly.MinValue) > currentBest)
                {
                    var written = DevLicenseStore.AcceptAndWrite(token!, machine, plan.WriteTo, _o.MainPublicKeyB64, _o.DevPublicKeyB64);
                    DiagnosticsLog.Info("license", written is null ? "dev licence renewal: could not write the new licence"
                                                                   : $"dev licence renewed -> {written}");
                }
                upgraded = true;
            }
            catch (Exception ex) { _lastRenewFailed = true; _lastRenewDetail = ex.GetType().Name; DiagnosticsLog.Error("license", ex); }
            finally
            {
                Volatile.Write(ref _renewing, 0);
                if (upgraded) { try { Refresh(); } catch { /* the minute tick will catch up */ } }
            }
        });
        Volatile.Write(ref _renewTask, task);
    }

    /// <summary>
    /// The server refused this machine as REVOKED: end the tailnet proof and set aside every dev
    /// licence file (renamed *.revoked, never a customer licence) so the dev licence is gone on
    /// every head, Windows included, instead of lingering until it expires. Banner, never a lock.
    /// </summary>
    private bool Revoked(IReadOnlyList<string> devPaths)
    {
        DiagnosticsLog.Info("license", "the licence server REVOKED this machine's dev licence");
        if (_o.Probe is CheckInProbe cp) { cp.Revoke(); _tailnet.RecheckNow(dropGrace: true); }
        foreach (var path in devPaths)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cur = LicenseVerifier.ReadSigned(File.ReadAllText(path).Trim(), _o.MainPublicKeyB64, _o.DevPublicKeyB64, out _);
                if (cur is null || !DevLicense.IsDevEdition(cur.Edition)) continue;
                File.Move(path, path + ".revoked", overwrite: true);
            }
            catch { /* e.g. C:\KDS not writable - the tailnet gate / expiry still ends it */ }
        }
        return true;
    }
}
