using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LineBoard.Core.Licensing;
using LineBoard.Core.Security;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

/// <summary>
/// Licensing on Android: a per-device machine id, paste-install from the LAN page,
/// upgrade-only live re-check (a running board never locks), and the Android tailnet proof - a
/// verified check-in with the licence server's renewal service (mocked here) - with remote revocation.
/// Every service here runs on throwaway keys and a temp directory; nothing touches the real
/// %APPDATA%\LineBoard or the network.
/// </summary>
public class AndroidLicensingTests : IDisposable
{
    private static readonly ECDsa MainKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDsa DevKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string MainPub = Convert.ToBase64String(MainKey.ExportSubjectPublicKeyInfo());
    private static readonly string DevPub = Convert.ToBase64String(DevKey.ExportSubjectPublicKeyInfo());

    private const string Device = "A1B2C3D4E5F60718";       // example Android device id
    private const string OtherDevice = "0123456789ABCDEF";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lineboard-alic-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 10, 18, 12, 0, 0);
    private readonly TimeSpan _mono = TimeSpan.FromHours(1);

    public AndroidLicensingTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best-effort temp cleanup */ } }

    private DateOnly Today => DateOnly.FromDateTime(_now);
    private string UserPath => Path.Combine(_dir, "user", "license.key");
    private string InstallPath => Path.Combine(_dir, "install", "license.key");

    private static string Sign(License lic, ECDsa key)
    {
        var payload = LicenseCodec.PayloadBytes(lic);
        return LicenseCodec.ToB64Url(payload) + "." + LicenseCodec.ToB64Url(key.SignData(payload, HashAlgorithmName.SHA256));
    }

    private string Customer(int days = 365, int grace = 14, string? machine = null, int issuedAgo = 0) => Sign(new License
        { Customer = "Maya's", Issued = Today.AddDays(-issuedAgo), Expires = Today.AddDays(days), GraceDays = grace, MachineId = machine, Edition = "beta" }, MainKey);

    private string Bootstrap() => Sign(new License
        { Customer = "Internal Dev", Issued = Today.AddDays(-1), Expires = null, GraceDays = 14, Edition = "dev" }, MainKey);

    private string DevRenewed(int daysLeft = 7, string machine = Device) => Sign(new License
        { Customer = "Internal Dev - firetv", Issued = Today, Expires = Today.AddDays(daysLeft), GraceDays = 0, MachineId = machine, Edition = "dev" }, DevKey);

    private (LicenseService Svc, CheckInProbe Probe) Android(FakeHub? server = null)
    {
        var probe = new CheckInProbe(() => _mono);
        var svc = new LicenseService(new LicenseServiceOptions
        {
            UserLicensePath = UserPath, InstallLicensePath = InstallPath, StateDir = Path.Combine(_dir, "state"),
            MainPublicKeyB64 = MainPub, DevPublicKeyB64 = DevPub,
            Probe = probe, CheckInIsTailnetProof = true,
            MachineId = () => Device, Now = () => _now,
        });
        if (server is not null) svc.EnableDevRenewal(server);
        return (svc, probe);
    }

    private LicenseService Windows(bool onTailnet = false) => new(new LicenseServiceOptions
    {
        UserLicensePath = UserPath, InstallLicensePath = InstallPath, StateDir = Path.Combine(_dir, "state"),
        MainPublicKeyB64 = MainPub, DevPublicKeyB64 = DevPub,
        Probe = new FixedProbe(onTailnet), MachineId = () => Device, Now = () => _now,
    });

    private sealed class FixedProbe(bool on) : ITailnetProbe
    {
        public TailnetProbeResult Probe() => new(on, on ? "test: on" : "test: off");
    }

    /// <summary>The server's renewal service, in-process: the real issuer with the test dev key.</summary>
    private sealed class FakeHub(Func<DateOnly> today) : IDevRenewClient
    {
        public int Calls;
        public bool Reachable = true;
        public HashSet<string> Revoked = new(StringComparer.OrdinalIgnoreCase);
        public Task<(string? Token, string Detail)> RenewAsync(string machineId, string currentToken, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (!Reachable) return Task.FromResult<(string?, string)>((null, "HttpRequestException: No route to host"));
            var (tok, _, why) = DevLicenseIssuer.Issue(machineId, currentToken, today(), DevKey, "firetv", MainPub, DevPub, Revoked);
            return Task.FromResult(tok is null ? ((string?)null, $"HTTP 403: {{\"error\":\"{why}\"}}") : (tok, "ok"));
        }
    }

    private void Put(string path, string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, token);
    }

    // ═════════════════════ Machine fingerprint ═════════════════════

    [Fact]
    public void WindowsFingerprintFormula_IsPinned_SoBoundLicencesKeepVerifying()
    {
        // SHA-256("lineboard:kiosk"), first 16 hex, upper case. Changing this orphans every bound licence.
        Assert.Equal("FA2D1F3896E65FEF", LicenseCodec.FingerprintFromMachineName("kiosk"));
        // With no device-id provider (Windows), the live fingerprint is exactly that formula.
        if (LicenseCodec.DeviceIdProvider is null)
            Assert.Equal(LicenseCodec.FingerprintFromMachineName(Environment.MachineName), LicenseCodec.MachineFingerprint());
    }

    [Fact]
    public void DeviceIdFingerprint_IsStable_PerDevice_AndNeverTheMachineNameOne()
    {
        var a = LicenseCodec.FingerprintFromDeviceId("f00dfacecafe1234");
        Assert.Equal(a, LicenseCodec.FingerprintFromDeviceId("f00dfacecafe1234"));
        Assert.Equal(a, LicenseCodec.FingerprintFromDeviceId("  f00dfacecafe1234 "));
        Assert.NotEqual(a, LicenseCodec.FingerprintFromDeviceId("f00dfacecafe1235"));
        Assert.NotEqual(LicenseCodec.FingerprintFromMachineName("localhost"), LicenseCodec.FingerprintFromDeviceId("localhost"));
        Assert.True(DevLicenseIssuer.IsMachineId(a));   // the licence server accepts it as a machine id
    }

    [Fact]
    public void PersistedInstallId_IsMadeOnce_ThenReused()
    {
        var path = Path.Combine(_dir, "install.id");
        var first = LicenseCodec.PersistedInstallId(path);
        Assert.NotNull(first);
        Assert.True(first!.Length >= 16);
        Assert.Equal(first, LicenseCodec.PersistedInstallId(path));
        Assert.NotEqual(first, LicenseCodec.PersistedInstallId(Path.Combine(_dir, "other.id")));
    }

    // ═════════════════════ Paste-install ═════════════════════

    [Fact]
    public void Paste_GoodCustomerLicence_IsSavedAndAppliesAtOnce()
    {
        var svc = Windows();
        Assert.Equal(LicenseState.Unlicensed, svc.Refresh().State);
        int changed = 0;
        svc.Changed += () => changed++;

        var tok = Customer(machine: Device);
        // Pasted from an email: wrapped lines and stray spaces are stripped.
        var r = svc.Install("  " + tok[..40] + "\r\n" + tok[40..] + "\n");

        Assert.True(r.Ok, r.Message);
        Assert.True(svc.Current.Ok);
        Assert.Equal(tok, File.ReadAllText(UserPath));
        Assert.False(File.Exists(UserPath + ".new"));
        Assert.Equal(1, changed);
        Assert.Equal("beta", r.Status.Edition);
        Assert.Equal(Device, r.Status.MachineId);
    }

    [Fact]
    public void Paste_RefusesForgedMismatchedExpiredAndGarbage_AndNeverWrites()
    {
        var svc = Windows();
        svc.Refresh();
        var forged = Sign(new License { Customer = "x", Issued = Today, Edition = "beta" }, ECDsa.Create(ECCurve.NamedCurves.nistP256));
        var tampered = Customer()[..^4] + "AAAA";

        Assert.False(svc.Install(forged).Ok);
        Assert.False(svc.Install(tampered).Ok);
        Assert.False(svc.Install("hello").Ok);
        Assert.False(svc.Install("").Ok);
        var mismatch = svc.Install(Customer(machine: OtherDevice));
        Assert.False(mismatch.Ok);
        Assert.Contains(Device, mismatch.Message);           // tells the tech this device's id
        Assert.False(svc.Install(Customer(days: -3, grace: 14, issuedAgo: 400)).Ok);   // expired, even in grace

        Assert.False(File.Exists(UserPath));
        Assert.Equal(LicenseState.Unlicensed, svc.Current.State);
    }

    [Fact]
    public void Paste_DevLicenceNeverReplacesACustomerLicence()
    {
        Put(InstallPath, Customer());
        var svc = Windows(onTailnet: true);
        Assert.True(svc.Refresh().Ok);
        Assert.False(svc.Install(Bootstrap()).Ok);
        Assert.False(File.Exists(UserPath));
    }

    [Fact]
    public void Paste_NeverShortensAGoodCustomerLicence()
    {
        var longer = Customer(days: 365);
        Put(UserPath, longer);
        var svc = Windows();
        Assert.True(svc.Refresh().Ok);
        Assert.False(svc.Install(Customer(days: 30)).Ok);          // shorter: refused
        Assert.Equal(longer, File.ReadAllText(UserPath));
        var renewal = Customer(days: 730);
        Assert.True(svc.Install(renewal).Ok);                       // longer: a renewal goes in
        Assert.Equal(renewal, File.ReadAllText(UserPath));
    }

    [Fact]
    public void Paste_CustomerLicenceReplacesADevLicence()
    {
        Put(UserPath, Bootstrap());
        var svc = Windows();
        svc.Refresh();
        var tok = Customer();
        Assert.True(svc.Install(tok).Ok);
        Assert.Equal(tok, File.ReadAllText(UserPath));
        Assert.True(svc.Current.Ok);
    }

    [Fact]
    public void LanPage_ShowsTheCard_InstallsAPastedLicence_AndRespectsTheAdminPin()
    {
        var settings = new FakeSettings();
        var svc = Windows();
        svc.Refresh();
        var server = new WebSettingsServer(settings, license: svc)
        {
            BindAddress = IPAddress.Loopback, PortOverride = 0, SessionSecret = RandomNumberGenerator.GetBytes(32),
        };
        server.Start();
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (server.BoundPort == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            var port = server.BoundPort;

            var page = Http(port, "GET", "/");
            Assert.Contains("200", page.Status);
            Assert.Contains("This device's ID", page.Body);
            Assert.Contains(Device, page.Body);
            Assert.Contains("UNLICENSED", page.Body);

            // Admin PIN on: the licence route is behind it like every other settings route.
            Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminPin(settings.Current, null, "1357"));
            settings.Current.AdminPinRequired = true;
            var tok = Customer();
            var refused = Http(port, "POST", "/license", "license=" + Uri.EscapeDataString(tok));
            Assert.Contains("401", refused.Status);
            Assert.False(File.Exists(UserPath));

            // A cross-origin POST is refused even with the gate off.
            settings.Current.AdminPinRequired = false;
            var csrf = Http(port, "POST", "/license", "license=" + Uri.EscapeDataString(tok), origin: "http://evil.example");
            Assert.Contains("403", csrf.Status);
            Assert.False(File.Exists(UserPath));

            var ok = Http(port, "POST", "/license", "license=" + Uri.EscapeDataString(tok));
            Assert.Contains("200", ok.Status);
            Assert.Contains("LICENSED", ok.Body);
            Assert.True(svc.Current.Ok);

            var bad = Http(port, "POST", "/license", "license=garbage");
            Assert.Contains("400", bad.Status);
            Assert.True(svc.Current.Ok);                       // a bad paste never undoes a good licence
        }
        finally { server.Stop(); }
    }

    // ═════════════════════ Upgrade-only live re-check ═════════════════════

    [Fact]
    public void Startup_StillLocksAnExpiredPastGraceLicence_AndAPasteLiftsTheLock()
    {
        Put(UserPath, Customer(days: -30, grace: 14, issuedAgo: 400));
        var svc = Windows();
        Assert.True(svc.Refresh().Blocked);                   // startup semantics unchanged
        Assert.True(svc.Refresh().Blocked);                   // stays locked on later ticks

        Assert.True(svc.Install(Customer()).Ok);
        Assert.False(svc.Current.Blocked);
        Assert.True(svc.Current.Ok);
    }

    [Fact]
    public void RunningBoard_NeverLocks_WhenItsLicenceRunsOutMidShift()
    {
        Put(UserPath, Customer(days: 1, grace: 2));
        var svc = Windows();
        Assert.True(svc.Refresh().Ok);                        // startup: licensed

        _now = _now.AddDays(2);                               // in grace: banner, as before
        var grace = svc.Refresh();
        Assert.Equal(LicenseState.Expired, grace.State);
        Assert.False(grace.Blocked);

        _now = _now.AddDays(5);                               // past grace while running
        var late = svc.Refresh();
        Assert.False(late.Blocked);                           // never goes dark mid-shift
        Assert.StartsWith("LICENSE EXPIRED", late.Watermark); // but it says so

        // The next start locks, as it always did.
        Assert.True(Windows().Refresh().Blocked);
    }

    [Fact]
    public void LicenceDroppedInWhileRunning_UpgradesOnTheNextRecheck_AndRaisesChanged()
    {
        var svc = Windows();
        Assert.False(svc.Refresh().Ok);
        int changed = 0;
        svc.Changed += () => changed++;
        Put(InstallPath, Customer());
        Assert.True(svc.Refresh().Ok);
        Assert.Equal(1, changed);
        svc.Refresh();
        Assert.Equal(1, changed);                             // no change, no event
    }

    // ═════════════════════ Android tailnet proof (mocked renewal) ═════════════════════

    [Fact]
    public async Task Android_DevLicence_IsInertUntilAHubCheckIn_ThenLicensed()
    {
        var server = new FakeHub(() => Today);
        var (svc, _) = Android(server);
        svc.Refresh();
        int changed = 0;
        svc.Changed += () => Interlocked.Increment(ref changed);

        var r = svc.Install(Bootstrap());
        Assert.True(r.Ok, r.Message);
        await svc.PendingRenewal;

        Assert.Equal(1, server.Calls);
        Assert.True(svc.Current.Ok, svc.Current.Watermark);
        var saved = LicenseVerifier.ReadSigned(File.ReadAllText(UserPath), MainPub, DevPub, out var devKey);
        Assert.True(devKey);                                  // the bootstrap was replaced by a dev-key licence
        Assert.Equal(Device, saved!.MachineId);              // bound to the Android device id
        Assert.True(changed >= 1);
        Assert.Contains("check-in", svc.Status.DevNote);
    }

    [Fact]
    public async Task Android_NoHub_MeansNoProof_SoTheDevLicenceStaysInert()
    {
        Put(UserPath, DevRenewed());                          // a perfectly good dev-key licence
        var server = new FakeHub(() => Today) { Reachable = false };
        var (svc, _) = Android(server);
        svc.Refresh();
        await svc.PendingRenewal;
        var now = svc.Refresh();
        Assert.False(now.Ok);
        Assert.False(now.Blocked);
        Assert.Equal(DevLicense.OffTailnetWatermark, now.Watermark);

        var (noRenewal, _) = Android();                       // renewal never enabled: no proof either
        Assert.False(noRenewal.Refresh().Ok);
    }

    /// <summary>Something answering at the licence server's address off the tailnet.</summary>
    private sealed class ReplayHub(Func<string, string> answer) : IDevRenewClient
    {
        public Task<(string? Token, string Detail)> RenewAsync(string machineId, string currentToken, CancellationToken ct)
            => Task.FromResult<(string?, string)>((answer(currentToken), "ok"));
    }

    [Fact]
    public async Task Android_EchoedOrStaleAnswer_IsNotATailnetProof()
    {
        // Echo: returns the very token the device presented (valid, dev-key, bound here).
        Put(UserPath, DevRenewed());
        var (echo, _) = Android();
        echo.EnableDevRenewal(new ReplayHub(sent => sent));
        echo.Refresh();
        await echo.PendingRenewal;
        Assert.False(echo.Refresh().Ok);
        Assert.Equal(DevLicense.OffTailnetWatermark, echo.Current.Watermark);
        Assert.Contains("replay", echo.Status.DevNote);

        // Stale: an older genuine renewal (issued 3 days ago) replayed back.
        var old = Sign(new License { Customer = "Internal Dev - firetv", Issued = Today.AddDays(-3), Expires = Today.AddDays(4),
                                     GraceDays = 0, MachineId = Device, Edition = "dev" }, DevKey);
        var (stale, _) = Android();
        stale.EnableDevRenewal(new ReplayHub(_ => old));
        stale.Refresh();
        await stale.PendingRenewal;
        Assert.False(stale.Refresh().Ok);
        Assert.Contains("not fresh", stale.Status.DevNote);
    }

    [Fact]
    public async Task Android_ChecksInEvenWithDaysLeft_AndRewritesTheFileOnlyWhenExpiryMoves()
    {
        var tok = DevRenewed(daysLeft: 7);
        Put(UserPath, tok);
        var server = new FakeHub(() => Today);
        var (svc, _) = Android(server);
        svc.Refresh();
        await svc.PendingRenewal;
        Assert.Equal(1, server.Calls);                           // 7 days left, still checks in (it is the proof)
        Assert.True(svc.Current.Ok);
        Assert.Equal(tok, File.ReadAllText(UserPath));        // same expiry: no flash write
    }

    [Fact]
    public void CheckInProof_RunsOut_AndARevokeEndsItAtOnce()
    {
        var clock = TimeSpan.Zero;
        var p = new CheckInProbe(() => clock, validFor: TimeSpan.FromMinutes(20));
        Assert.False(p.Probe().OnTailnet);
        p.RecordSuccess();
        Assert.True(p.Probe().OnTailnet);
        clock += TimeSpan.FromMinutes(19);
        p.RecordFailure("timeout");                          // one missed check-in is tolerated
        Assert.True(p.Probe().OnTailnet);
        clock += TimeSpan.FromMinutes(2);
        Assert.False(p.Probe().OnTailnet);                    // window over
        p.RecordSuccess();
        p.Revoke();
        Assert.False(p.Probe().OnTailnet);
    }

    [Fact]
    public async Task Revoked_DevLicenceIsSetAside_NeverACustomerOne_AndNothingLocks()
    {
        Put(UserPath, DevRenewed());
        var server = new FakeHub(() => Today);
        var (svc, _) = Android(server);
        svc.Refresh();
        await svc.PendingRenewal;
        Assert.True(svc.Current.Ok);

        server.Revoked.Add(Device);
        // The check-in cadence runs on a real stopwatch, so a fresh service stands in for "the
        // next check-in, 15 min later".
        var fresh = Android(server).Svc;
        fresh.Refresh();
        await fresh.PendingRenewal;

        Assert.False(File.Exists(UserPath));
        Assert.True(File.Exists(UserPath + ".revoked"));
        Assert.False(fresh.Current.Ok);
        Assert.False(fresh.Current.Blocked);
    }

    [Fact]
    public void Issuer_RefusesARevokedMachine_AndTheRevokeListParses()
    {
        var list = DevLicenseIssuer.ParseRevokeList(["# lost device", "", $"{Device}  stolen", "not-an-id", " 0123456789abcdef"]);
        Assert.Equal(2, list.Count);
        Assert.Contains(Device.ToLowerInvariant(), list);     // case-insensitive
        var (tok, _, why) = DevLicenseIssuer.Issue(Device, Bootstrap(), Today, DevKey, "firetv", MainPub, DevPub, list);
        Assert.Null(tok);
        Assert.Equal(DevLicense.RevokedReason, why);
        Assert.True(DevLicense.IsRevocation($"HTTP 403: {{\"error\":\"{why}\"}}"));
        Assert.False(DevLicense.IsRevocation("HTTP 403: {\"error\":\"tagged devices\"}"));
        Assert.False(DevLicense.IsRevocation("HttpRequestException: machine revoked"));   // only a real 403 counts
        Assert.NotNull(DevLicenseIssuer.Issue(OtherDevice.Replace("0123", "9999"), Bootstrap(), Today, DevKey, "x", MainPub, DevPub, list).Token);
    }

    [Fact]
    public async Task Android_CustomerLicence_NeverChecksIn()
    {
        Put(UserPath, Customer(machine: Device));
        var server = new FakeHub(() => Today);
        var (svc, _) = Android(server);
        Assert.True(svc.Refresh().Ok);
        await svc.PendingRenewal;
        Assert.Equal(0, server.Calls);
    }

    // ── helpers ──

    internal sealed class FakeSettings : ISettingsService
    {
        public KdsSettings Current { get; } = new();
        public void Save() { }
        public void Reload() { }
    }

    private sealed record Reply(string Status, string Body);

    private static Reply Http(int port, string method, string path, string? body = null, string? origin = null)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        var s = c.GetStream();
        var sb = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n");
        if (origin is not null) sb.Append($"Origin: {origin}\r\n");
        if (body is not null)
            sb.Append($"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        if (body is not null) sb.Append(body);
        s.Write(Encoding.UTF8.GetBytes(sb.ToString()));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var all = Encoding.UTF8.GetString(ms.ToArray());
        int split = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return new Reply(all.Split("\r\n")[0], split < 0 ? "" : all[(split + 4)..]);
    }
}

/// <summary>
/// The global <see cref="LicenseCodec.DeviceIdProvider"/> swap, in a collection that runs on its
/// own (other test classes read the fingerprint, e.g. DevLicenseTests caches it).
/// </summary>
[CollectionDefinition(nameof(DeviceIdProviderCollection), DisableParallelization = true)]
public class DeviceIdProviderCollection { }

[Collection(nameof(DeviceIdProviderCollection))]
public class DeviceIdProviderTests
{
    [Fact]
    public void Provider_DrivesTheFingerprint_AndAMissingIdFallsBackToTheMachineName()
    {
        var before = LicenseCodec.DeviceIdProvider;
        try
        {
            LicenseCodec.DeviceIdProvider = () => "f00dfacecafe1234";
            Assert.Equal(LicenseCodec.FingerprintFromDeviceId("f00dfacecafe1234"), LicenseCodec.MachineFingerprint());
            Assert.Equal("device id", LicenseCodec.MachineFingerprintSource);

            foreach (var broken in new Func<string?>[] { () => null, () => "  ", () => throw new InvalidOperationException() })
            {
                LicenseCodec.DeviceIdProvider = broken;
                Assert.Equal(LicenseCodec.FingerprintFromMachineName(Environment.MachineName), LicenseCodec.MachineFingerprint());
                Assert.Equal("machine name", LicenseCodec.MachineFingerprintSource);
            }
        }
        finally { LicenseCodec.DeviceIdProvider = before; }
    }
}
