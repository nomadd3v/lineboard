using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LineBoard.Core.Licensing;

/// <summary>
/// Dev licences. They must be inert outside the intended environment. A licence whose edition is <c>dev</c> counts ONLY while this machine
/// is signed into the dev tailnet, and only for a short life that the licence server keeps renewing:
///
///  • Renewed dev licences are signed by a SEPARATE dev key (<see cref="LicenseService.DevPublicKeyB64"/>)
///    that lives on the licence server. The KDS accepts that key for edition dev ONLY, so a server compromise can
///    never mint a customer licence. They last <see cref="Lifetime"/> and are machine-bound.
///  • A dev licence signed with the MAIN key (the perpetual one already issued, or one bundled in a
///    dev installer) is a BOOTSTRAP: on the tailnet it counts for <see cref="BootstrapWindow"/> after
///    it is first seen, long enough to renew, then it is inert.
///  • Off the tailnet (checked locally via the Tailscale CLI, with a short reconnect grace) every
///    dev licence is inert: the board keeps running under the normal unlicensed banner.
/// </summary>
public static class DevLicense
{
    public const string EditionName = "dev";
    /// <summary>MagicDNS suffix of OUR tailnet. Any other tailnet does not count.</summary>
    public const string TailnetSuffix = "net-a.example";
    /// <summary>The server's renewal service. Bound to the licence server's tailnet IP only.</summary>
    public const string RenewUrl = "http://127.0.0.1:5337/renew";

    public static readonly TimeSpan Lifetime        = TimeSpan.FromDays(7);
    public static readonly TimeSpan RenewBelow      = TimeSpan.FromDays(3.5);
    public static readonly TimeSpan RenewEvery      = TimeSpan.FromHours(6);
    public static readonly TimeSpan RetryAfterFail  = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan BootstrapWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan TailnetRecheck  = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan TailnetGrace    = TimeSpan.FromMinutes(15);

    // Android: no Tailscale CLI, so the tailnet proof is a successful check-in with the
    // renewal service (only reachable over the tailnet, and it whois-checks the caller). The device
    // checks in every CheckInEvery; a verified check-in counts for CheckInValidFor, then the
    // TailnetGate grace (15 min) applies on top. Off the tailnet, a dev licence goes inert within
    // CheckInValidFor + TailnetRecheck + TailnetGrace (about 40 min) at most.
    public static readonly TimeSpan CheckInEvery     = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan CheckInValidFor  = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan CheckInRetry     = TimeSpan.FromMinutes(5);

    /// <summary>The renewal service's refusal reason for a machine on the licence server's revoke list.</summary>
    public const string RevokedReason = "machine revoked";

    public const string OffTailnetWatermark = "DEV LICENSE INACTIVE — Dev license only works on the dev tailnet";
    public const string ExpiredWatermark    = "DEV LICENSE EXPIRED — Dev license expired - connect to the dev tailnet to renew";

    /// <summary>Did the renewal service refuse this machine because it is on the revoke list?</summary>
    public static bool IsRevocation(string? detail)
        => detail is not null && detail.StartsWith("HTTP 403", StringComparison.Ordinal) &&
           detail.Contains(RevokedReason, StringComparison.Ordinal);

    /// <summary>The ONE edition test used everywhere (so "DEV" / " dev " can't dodge the gate).</summary>
    public static bool IsDevEdition(string? edition)
        => string.Equals(edition?.Trim(), EditionName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Time left on a dev licence: valid through the END of its Expires day (local).</summary>
    public static TimeSpan Remaining(License lic, DateTime nowLocal)
        => lic.Expires is DateOnly e ? e.AddDays(1).ToDateTime(TimeOnly.MinValue) - nowLocal : TimeSpan.MaxValue;
}

/// <summary>What the licence verifier needs to know about dev licences on this machine.</summary>
public sealed class DevPolicy
{
    /// <summary>Public key that may sign edition-dev licences ONLY. Null = no dev key accepted.</summary>
    public string? DevPublicKeyB64 { get; init; }
    /// <summary>Is this machine on the dev tailnet right now (cached, cheap)?</summary>
    public Func<bool> OnTailnet { get; init; } = () => false;
    /// <summary>Is the bootstrap window still open for this main-key dev token?</summary>
    public Func<string, bool> BootstrapOpen { get; init; } = _ => false;
    /// <summary>This device's id for machine-bound licences. Null = <see cref="LicenseCodec.MachineFingerprint()"/>.</summary>
    public Func<string>? MachineId { get; init; }

    /// <summary>Fail-closed default: no dev key, never on the tailnet, no bootstrap.</summary>
    public static readonly DevPolicy Deny = new();
}

// ───────────────────────────── Tailnet probe ─────────────────────────────

public sealed record TailnetProbeResult(bool OnTailnet, string Detail);

/// <summary>Is this machine signed into OUR tailnet? Behind an interface so it can be mocked.</summary>
public interface ITailnetProbe
{
    TailnetProbeResult Probe();
}

/// <summary>Pure parser for <c>tailscale status --json</c>.</summary>
public static class TailscaleStatus
{
    public static TailnetProbeResult Evaluate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(false, "no output from tailscale");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? state = root.TryGetProperty("BackendState", out var bs) && bs.ValueKind == JsonValueKind.String ? bs.GetString() : null;
            string? suffix = root.TryGetProperty("MagicDNSSuffix", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (string.IsNullOrEmpty(suffix) &&
                root.TryGetProperty("CurrentTailnet", out var ct) && ct.ValueKind == JsonValueKind.Object &&
                ct.TryGetProperty("MagicDNSSuffix", out var cm) && cm.ValueKind == JsonValueKind.String)
                suffix = cm.GetString();
            suffix = suffix?.Trim().TrimEnd('.');

            if (!string.Equals(state, "Running", StringComparison.Ordinal))
                return new(false, $"tailscale BackendState={state ?? "?"} (suffix {suffix ?? "?"})");
            if (!string.Equals(suffix, DevLicense.TailnetSuffix, StringComparison.OrdinalIgnoreCase))
                return new(false, $"tailscale is on a different tailnet ({suffix ?? "?"})");
            return new(true, $"tailscale Running on {suffix}");
        }
        catch (Exception ex) { return new(false, "unparsable tailscale status: " + ex.GetType().Name); }
    }
}

/// <summary>
/// Runs Tailscale's CLI (<c>status --json</c>) with a short timeout. Windows: %ProgramFiles%\Tailscale
/// first, then PATH. Linux/macOS: PATH. Android: there is no CLI and no cheap reliable check, so it
/// fails CLOSED (dev licences are inert there).
/// </summary>
public sealed class TailscaleCliProbe : ITailnetProbe
{
    private readonly TimeSpan _timeout;
    public TailscaleCliProbe(TimeSpan? timeout = null) => _timeout = timeout ?? TimeSpan.FromSeconds(5);

    internal static IEnumerable<string> Candidates()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                         Environment.GetEnvironmentVariable("ProgramW6432") })
                if (!string.IsNullOrEmpty(root)) yield return Path.Combine(root, "Tailscale", "tailscale.exe");
        }
        var exe = OperatingSystem.IsWindows() ? "tailscale.exe" : "tailscale";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return Path.Combine(dir.Trim('"'), exe);
        if (OperatingSystem.IsMacOS()) yield return "/Applications/Tailscale.app/Contents/MacOS/Tailscale";
    }

    public TailnetProbeResult Probe()
    {
        if (OperatingSystem.IsAndroid()) return new(false, "android: no tailnet check, dev licence inert");
        string? exe = null;
        try { exe = Candidates().FirstOrDefault(File.Exists); } catch { } // an unreadable install path just means "CLI not found"
        if (exe is null) return new(false, "tailscale CLI not found");

        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("status");
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--peers=false");
            using var p = Process.Start(psi);
            if (p is null) return new(false, "tailscale CLI did not start");
            var outTask = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit((int)_timeout.TotalMilliseconds))
            {
                try { p.Kill(entireProcessTree: true); } catch { } // the process may already have exited
                return new(false, $"tailscale status timed out after {_timeout.TotalSeconds:0}s");
            }
            // A logged-out / stopped client exits non-zero but may still print JSON; Evaluate decides.
            return TailscaleStatus.Evaluate(outTask.Wait(_timeout) ? outTask.Result : null);
        }
        catch (Exception ex) { return new(false, "tailscale CLI failed: " + ex.GetType().Name); }
    }
}

/// <summary>
/// The Android tailnet proof. There is no Tailscale CLI on Android, so "on the dev
/// tailnet" means "a renewal-service check-in succeeded recently": the service listens on the licence server's
/// tailnet IP only and whois-checks every caller, and a check-in only counts when the token it
/// returns is signed by the dev key, edition dev, and bound to THIS device. <see cref="Probe"/> only
/// reads the time of the last verified check-in (no I/O), so the gate's synchronous startup probe
/// never waits on the network. Nothing is persisted: after a restart the dev licence stays inert
/// until the first check-in of this run succeeds.
/// </summary>
public sealed class CheckInProbe : ITailnetProbe
{
    private readonly Func<TimeSpan> _clock;
    private readonly TimeSpan _validFor;
    private readonly object _lock = new();
    private TimeSpan? _lastGood;
    private string _lastDetail = "no check-in yet";

    public CheckInProbe(Func<TimeSpan>? monotonic = null, TimeSpan? validFor = null)
    {
        var sw = Stopwatch.StartNew();
        _clock = monotonic ?? (() => sw.Elapsed);
        _validFor = validFor ?? DevLicense.CheckInValidFor;
    }

    /// <summary>Called by the renewal path once a returned token has been verified.</summary>
    public void RecordSuccess()
    {
        lock (_lock) { _lastGood = _clock(); _lastDetail = "check-in ok"; }
    }

    /// <summary>A failed or refused check-in. Does not cancel an earlier success (its window runs out on its own).</summary>
    public void RecordFailure(string detail)
    {
        lock (_lock) _lastDetail = detail;
    }

    /// <summary>A revoke: the proof ends now.</summary>
    public void Revoke()
    {
        lock (_lock) { _lastGood = null; _lastDetail = "revoked by the licence server"; }
    }

    /// <summary>Time since the last verified check-in, or null if none this run.</summary>
    public TimeSpan? SinceLastSuccess { get { lock (_lock) return _lastGood is { } g ? _clock() - g : null; } }

    public TailnetProbeResult Probe()
    {
        lock (_lock)
        {
            if (_lastGood is { } g && _clock() - g <= _validFor)
                return new(true, $"server check-in {(_clock() - g).TotalMinutes:0} min ago");
            return new(false, "no recent server check-in: " + _lastDetail);
        }
    }
}

/// <summary>
/// Caches the tailnet probe: the first question probes synchronously (startup), after that a
/// re-probe runs in the background every <see cref="DevLicense.TailnetRecheck"/> so the UI tick
/// never waits on a process. A dev licence keeps counting for <see cref="DevLicense.TailnetGrace"/>
/// after the last good probe (a Tailscale reconnect), measured on a MONOTONIC clock because wall
/// clocks on unattended machines jump.
/// </summary>
public sealed class TailnetGate
{
    private readonly ITailnetProbe _probe;
    private readonly Func<TimeSpan> _clock;
    private readonly Action<Action> _background;
    private readonly TimeSpan _recheck, _grace;
    private readonly object _lock = new();
    private TimeSpan? _lastCheck, _lastGood;
    private bool _running;

    public TailnetProbeResult? LastResult { get; private set; }

    public TailnetGate(ITailnetProbe probe, Func<TimeSpan>? monotonic = null, Action<Action>? background = null,
        TimeSpan? recheck = null, TimeSpan? grace = null)
    {
        _probe = probe;
        var sw = Stopwatch.StartNew();
        _clock = monotonic ?? (() => sw.Elapsed);
        _background = background ?? (a => Task.Run(a));
        _recheck = recheck ?? DevLicense.TailnetRecheck;
        _grace = grace ?? DevLicense.TailnetGrace;
    }

    /// <summary>Cheap: answers from cache, scheduling a background re-probe when one is due.</summary>
    public bool IsOnTailnet()
    {
        bool first;
        lock (_lock) first = _lastCheck is null && !_running;
        if (first) RunProbe();                 // startup: one synchronous probe
        else
        {
            bool due;
            lock (_lock)
            {
                due = !_running && _lastCheck is { } lc && _clock() - lc >= _recheck;
                if (due) _running = true;
            }
            if (due) _background(() => RunProbe(alreadyMarked: true));
        }
        lock (_lock) return _lastGood is { } g && _clock() - g <= _grace;
    }

    /// <summary>
    /// Re-probe now, on the calling thread. For a probe that is a memory read (Android's
    /// <see cref="CheckInProbe"/>) after a check-in, so the licence upgrades at once instead of
    /// at the next 5-minute recheck. A revoke also clears the grace.
    /// </summary>
    public void RecheckNow(bool dropGrace = false)
    {
        if (dropGrace) lock (_lock) _lastGood = null;
        RunProbe();
    }

    private void RunProbe(bool alreadyMarked = false)
    {
        if (!alreadyMarked) lock (_lock) _running = true;
        TailnetProbeResult r;
        try { r = _probe.Probe(); }
        catch (Exception ex) { r = new(false, "probe threw " + ex.GetType().Name); }
        lock (_lock)
        {
            var changed = LastResult?.OnTailnet != r.OnTailnet;
            LastResult = r;
            _lastCheck = _clock();
            if (r.OnTailnet) _lastGood = _lastCheck;
            _running = false;
            if (changed) Services.DiagnosticsLog.Info("license", "tailnet check: " + r.Detail);
        }
    }
}

// ───────────────────────────── Bootstrap window ─────────────────────────────

/// <summary>
/// A main-key dev licence counts for <see cref="DevLicense.BootstrapWindow"/> from the first time
/// THIS machine saw it on the tailnet, then it is inert (it must have been renewed by then). The
/// first-seen time is stamped per token (by hash) in a small file. A clock rolled back before the
/// stamp counts as closed.
/// </summary>
public sealed class DevBootstrapWindow
{
    private readonly string _stampPath;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _window;

    public DevBootstrapWindow(string stampPath, Func<DateTime>? utcNow = null, TimeSpan? window = null)
    {
        _stampPath = stampPath;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _window = window ?? DevLicense.BootstrapWindow;
    }

    internal static string TokenId(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())))[..16];

    public bool IsOpen(string token)
    {
        var id = TokenId(token);
        var now = _utcNow();
        var stamps = Read();
        if (!stamps.TryGetValue(id, out var first))
        {
            stamps[id] = first = now;
            Write(stamps);
        }
        return now >= first && now - first <= _window;
    }

    private Dictionary<string, DateTime> Read()
    {
        var d = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_stampPath)) return d;
            foreach (var line in File.ReadAllLines(_stampPath))
            {
                var p = line.Split(' ', 2);
                if (p.Length == 2 && DateTime.TryParse(p[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t))
                    d[p[0]] = t.ToUniversalTime();
            }
        }
        catch { } // an unreadable or corrupt stamp file is treated as "no stamps recorded"
        return d;
    }

    private void Write(Dictionary<string, DateTime> d)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stampPath)!);
            File.WriteAllLines(_stampPath, d.Select(kv => $"{kv.Key} {kv.Value:O}"));
        }
        catch { /* unwritable stamp: the window is judged from memory this run */ }
    }
}

// ───────────────────────────── Renewal ─────────────────────────────

/// <summary>Talks to the licence server's renewal service. Returns the new token, or null with a reason.</summary>
public interface IDevRenewClient
{
    Task<(string? Token, string Detail)> RenewAsync(string machineId, string currentToken, CancellationToken ct);
}

public sealed class HttpDevRenewClient : IDevRenewClient
{
    private readonly string _url;
    // SocketsHttpHandler explicitly: it is already the default on Windows, and on Android it keeps
    // the call off AndroidMessageHandler (Java's stack, which refuses cleartext http:// on API 28+).
    // The APK also carries a network-security-config that allows cleartext to the licence server IP only.
    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        { Timeout = TimeSpan.FromSeconds(15) };
    public HttpDevRenewClient(string? url = null) => _url = url ?? DevLicense.RenewUrl;

    public async Task<(string? Token, string Detail)> RenewAsync(string machineId, string currentToken, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.PostAsJsonAsync(_url, new RenewRequest(machineId, currentToken), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (null, $"HTTP {(int)resp.StatusCode}: {Trim(body)}");
            var r = JsonSerializer.Deserialize<RenewResponse>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return string.IsNullOrWhiteSpace(r?.License) ? (null, "empty response") : (r!.License!.Trim(), "ok");
        }
        catch (Exception ex) { return (null, ex.GetType().Name + ": " + Trim(ex.Message)); }
    }

    private static string Trim(string s) => s.Length > 200 ? s[..200] : s;
}

public sealed record RenewRequest(string MachineId, string License);
public sealed record RenewResponse(string? License, string? Expires);

/// <summary>A licence file whose signature checked out, decoded.</summary>
public sealed record SignedLicense(string Path, string Token, License License, bool DevKey);

/// <summary>Pure: should the KDS ask the licence server for a fresh dev licence, presenting which token?</summary>
public static class DevRenewalPlan
{
    public sealed record Plan(bool Renew, string? Present, IReadOnlyList<string> WriteTo, string Reason);

    /// <param name="alwaysCheckIn">
    /// Android: the check-in IS the tailnet proof, so a dev licence checks in every time regardless
    /// of how long it has left. Desktop keeps the 3.5-day rule (its proof is the Tailscale CLI).
    /// </param>
    public static Plan Decide(LicenseInfo chosen, string? chosenPath, IReadOnlyList<SignedLicense> signed, DateTime nowLocal, string machineId,
        bool alwaysCheckIn = false)
    {
        var none = Array.Empty<string>();
        var chosenSigned = signed.FirstOrDefault(s => s.Path == chosenPath);
        if (chosen.Ok && chosenSigned is not null && !DevLicense.IsDevEdition(chosenSigned.License.Edition))
            return new(false, null, none, "running on a customer licence");

        var dev = signed.Where(s => DevLicense.IsDevEdition(s.License.Edition) &&
                                    (string.IsNullOrEmpty(s.License.MachineId) ||
                                     string.Equals(s.License.MachineId, machineId, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
        if (dev.Count == 0) return new(false, null, none, "no dev licence");

        // Write the new licence over every dev licence file (never over a customer licence).
        var writeTo = dev.Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var best = dev.Where(s => s.DevKey).OrderByDescending(s => s.License.Expires ?? DateOnly.MinValue).FirstOrDefault();
        if (best is not null)
        {
            var left = DevLicense.Remaining(best.License, nowLocal);
            if (alwaysCheckIn) return new(true, best.Token, writeTo, $"check-in (dev licence good for {left.TotalDays:0.0} more days)");
            if (left >= DevLicense.RenewBelow) return new(false, null, none, $"dev licence good for {left.TotalDays:0.0} more days");
            return new(true, best.Token, writeTo, $"dev licence has {Math.Max(0, left.TotalDays):0.0} days left");
        }
        return new(true, dev[0].Token, writeTo, "bootstrap dev licence - renewing");
    }
}
