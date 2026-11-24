using System.Security.Cryptography;
using LineBoard.Core.Licensing;

namespace LineBoard.Tests;

/// <summary>
/// Dev licences (the owner, 2026-10-06): inert off the dev tailnet, short-lived and renewed from the
/// server, signed by a dev-only key that can never mint a customer licence.
/// </summary>
public class DevLicenseTests
{
    private static readonly DateOnly Today = new(2026, 10, 6);
    private static readonly string Me = LicenseCodec.MachineFingerprint();

    private static readonly ECDsa MainKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDsa DevKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string MainPub = Convert.ToBase64String(MainKey.ExportSubjectPublicKeyInfo());
    private static readonly string DevPub = Convert.ToBase64String(DevKey.ExportSubjectPublicKeyInfo());

    private static string Sign(License lic, ECDsa key)
    {
        var payload = LicenseCodec.PayloadBytes(lic);
        return LicenseCodec.ToB64Url(payload) + "." + LicenseCodec.ToB64Url(key.SignData(payload, HashAlgorithmName.SHA256));
    }

    private static string Bootstrap(string? machine = null) => Sign(new License
        { Customer = "Internal Dev", Issued = Today.AddDays(-1), Expires = null, GraceDays = 14, MachineId = machine, Edition = "dev" }, MainKey);

    private static string Renewed(int daysLeft = 7, string edition = "dev", string? machine = "", ECDsa? key = null) => Sign(new License
        { Customer = "Internal Dev - dev-pc", Issued = Today, Expires = Today.AddDays(daysLeft), GraceDays = 0,
          MachineId = machine == "" ? Me : machine, Edition = edition }, key ?? DevKey);

    private static string Customer(int days = 365, int grace = 14, int issuedAgo = 0) => Sign(new License
        { Customer = "Maya", Issued = Today.AddDays(-issuedAgo), Expires = Today.AddDays(days), GraceDays = grace, Edition = "beta" }, MainKey);

    private static DevPolicy Policy(bool onTailnet, bool bootstrapOpen = true)
        => new() { DevPublicKeyB64 = DevPub, OnTailnet = () => onTailnet, BootstrapOpen = _ => bootstrapOpen };

    private static LicenseInfo V(string token, DevPolicy p, DateOnly? today = null) => LicenseVerifier.Verify(token, MainPub, today ?? Today, p);

    // ── Tailscale status parsing (the real probe's decision) ──

    private const string OursRunning = """{"BackendState":"Running","MagicDNSSuffix":"net-a.example","CurrentTailnet":{"Name":"example.github","MagicDNSSuffix":"net-a.example"}}""";

    [Fact] public void Status_RunningOnOurTailnet_Counts() => Assert.True(TailscaleStatus.Evaluate(OursRunning).OnTailnet);

    [Fact]
    public void Status_SuffixIsCaseInsensitive_AndFallsBackToCurrentTailnet()
    {
        Assert.True(TailscaleStatus.Evaluate("""{"BackendState":"Running","MagicDNSSuffix":"NET-A.EXAMPLE."}""").OnTailnet);
        Assert.True(TailscaleStatus.Evaluate("""{"BackendState":"Running","CurrentTailnet":{"MagicDNSSuffix":"net-a.example"}}""").OnTailnet);
    }

    [Theory]
    [InlineData("""{"BackendState":"Running","MagicDNSSuffix":"net-b.example"}""")]           // another tailnet
    [InlineData("""{"BackendState":"Stopped","MagicDNSSuffix":"net-a.example"}""")]           // stopped
    [InlineData("""{"BackendState":"NeedsLogin","MagicDNSSuffix":""}""")]                         // logged out
    [InlineData("""{"BackendState":"Running"}""")]                                                // no suffix
    [InlineData("")]                                                                              // timeout / no output
    [InlineData("tailscale: failed to connect to local tailscaled")]                              // unparsable
    [InlineData("[1,2,3]")]
    public void Status_AnythingElse_IsNotOnTailnet(string json) => Assert.False(TailscaleStatus.Evaluate(json).OnTailnet);

    // ── Tailnet gate: startup check, 5-minute recheck, 15-minute grace ──

    private sealed class FakeProbe : ITailnetProbe
    {
        public Queue<TailnetProbeResult> Next = new();
        public TailnetProbeResult Default = new(false, "missing");
        public int Calls;
        public TailnetProbeResult Probe() { Calls++; return Next.Count > 0 ? Next.Dequeue() : Default; }
    }

    private sealed class ThrowingProbe : ITailnetProbe { public TailnetProbeResult Probe() => throw new TimeoutException(); }

    [Fact]
    public void Gate_StartupProbeIsSynchronous_AndMustPass()
    {
        var on = new FakeProbe { Default = new(true, "ok") };
        Assert.True(new TailnetGate(on, () => TimeSpan.Zero, a => a()).IsOnTailnet());
        var missing = new FakeProbe { Default = new(false, "tailscale CLI not found") };
        Assert.False(new TailnetGate(missing, () => TimeSpan.Zero, a => a()).IsOnTailnet());
        Assert.False(new TailnetGate(new ThrowingProbe(), () => TimeSpan.Zero, a => a()).IsOnTailnet());
    }

    [Fact]
    public void Gate_RechecksEveryFiveMinutes_NotEveryCall()
    {
        var now = TimeSpan.Zero;
        var probe = new FakeProbe { Default = new(true, "ok") };
        var gate = new TailnetGate(probe, () => now, a => a());
        gate.IsOnTailnet(); gate.IsOnTailnet();
        now = TimeSpan.FromMinutes(4); gate.IsOnTailnet();
        Assert.Equal(1, probe.Calls);
        now = TimeSpan.FromMinutes(5); gate.IsOnTailnet();
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    public void Gate_GraceCoversAReconnect_ThenGoesInert()
    {
        var now = TimeSpan.Zero;
        var probe = new FakeProbe { Default = new(false, "Stopped") };
        probe.Next.Enqueue(new(true, "ok"));
        var gate = new TailnetGate(probe, () => now, a => a());
        Assert.True(gate.IsOnTailnet());                       // good at t=0
        now = TimeSpan.FromMinutes(10); Assert.True(gate.IsOnTailnet());   // failing, inside grace
        now = TimeSpan.FromMinutes(15); Assert.True(gate.IsOnTailnet());
        now = TimeSpan.FromMinutes(16); Assert.False(gate.IsOnTailnet());  // grace expired
        probe.Default = new(true, "back");
        now = TimeSpan.FromMinutes(21); gate.IsOnTailnet();                // background re-probe runs
        Assert.True(gate.IsOnTailnet());
    }

    [Fact]
    public void Gate_TimeoutNeverCounts()
    {
        var probe = new FakeProbe { Default = new(false, "tailscale status timed out after 5s") };
        Assert.False(new TailnetGate(probe, () => TimeSpan.Zero, a => a()).IsOnTailnet());
    }

    // ── Verifier: dev edition is tailnet-only, dev key is dev-only ──

    [Fact]
    public void RenewedDevLicence_OnTailnet_IsLicensed() => Assert.True(V(Renewed(), Policy(true)).Ok);

    [Fact]
    public void DevLicence_OffTailnet_IsInert_WithTheTailnetReason_AndNeverBlocks()
    {
        foreach (var t in new[] { Renewed(), Bootstrap(), Bootstrap(Me) })
        {
            var info = V(t, Policy(false));
            Assert.Equal(LicenseState.Invalid, info.State);
            Assert.False(info.Blocked);
            Assert.Contains("Dev license only works on the dev tailnet", info.Watermark);
        }
    }

    [Fact]
    public void EditionCheckIsCaseInsensitive_SoDEVCannotDodgeTheGate()
    {
        var t = Sign(new License { Customer = "x", Issued = Today, Edition = " DEV " }, MainKey);
        Assert.False(V(t, Policy(false)).Ok);
    }

    [Fact]
    public void ExpiredDevLicence_ShowsRenewReason_NotTheLockOverlay()
    {
        var info = V(Renewed(daysLeft: 7), Policy(true), Today.AddDays(8));
        Assert.Equal(LicenseState.Invalid, info.State);
        Assert.False(info.Blocked);
        Assert.Contains("Dev license expired - connect to the dev tailnet to renew", info.Watermark);
        Assert.True(V(Renewed(daysLeft: 7), Policy(true), Today.AddDays(7)).Ok);   // valid through the last day
    }

    [Fact]
    public void BootstrapLicence_CountsOnlyInsideItsWindow()
    {
        Assert.True(V(Bootstrap(), Policy(true, bootstrapOpen: true)).Ok);
        var closed = V(Bootstrap(), Policy(true, bootstrapOpen: false));
        Assert.False(closed.Ok);
        Assert.Contains("connect to the dev tailnet to renew", closed.Watermark);
    }

    [Fact]
    public void BootstrapWindowIsNotConsumedOffTailnet()
    {
        int asked = 0;
        var p = new DevPolicy { DevPublicKeyB64 = DevPub, OnTailnet = () => false, BootstrapOpen = _ => { asked++; return true; } };
        V(Bootstrap(), p);
        Assert.Equal(0, asked);
    }

    [Fact]
    public void DevKey_CannotSignACustomerLicence()
    {
        var forged = Sign(new License { Customer = "Evil", Issued = Today, Expires = Today.AddDays(999), MachineId = Me, Edition = "beta" }, DevKey);
        Assert.Equal(LicenseState.Invalid, V(forged, Policy(true)).State);
        Assert.Equal(LicenseState.Invalid, V(Renewed(edition: "pro"), Policy(true)).State);
        Assert.Null(LicenseVerifier.ReadSigned(forged, MainPub, DevPub, out _));
    }

    [Fact]
    public void DevKey_LicenceMustBeMachineBound()
        => Assert.Equal(LicenseState.Invalid, V(Renewed(machine: null), Policy(true)).State);

    [Fact]
    public void DevKeyLicence_IsRejectedWhenNoDevKeyIsConfigured()
        => Assert.False(LicenseVerifier.Verify(Renewed(), MainPub, Today).Ok);

    [Fact]
    public void CustomerLicence_DoesNotCareAboutTheTailnet()
        => Assert.True(V(Customer(), Policy(false)).Ok);

    [Fact]
    public void OldThreeArgVerify_TreatsDevAsInert()
        => Assert.False(LicenseVerifier.Verify(Bootstrap(), MainPub, Today).Ok);

    // ── Best-licence selection with the install-folder fallback ──

    private const string User = @"C:\Users\kiosk\AppData\Roaming\LineBoard\license.key";
    private const string Install = @"C:\KDS\license.key";

    [Fact]
    public void InertDevLicence_NeverHidesAValidCustomerLicence()
    {
        var (info, path) = LicenseSelector.Choose(
            [new LicenseCandidate(User, Bootstrap()), new LicenseCandidate(Install, Customer())], MainPub, Today, Policy(false));
        Assert.True(info.Ok);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void InertDevLicence_LosesToACustomerLicenceInGrace()
    {
        var (info, path) = LicenseSelector.Choose(
            [new LicenseCandidate(User, Renewed()), new LicenseCandidate(Install, Customer(days: -2, issuedAgo: 300))], MainPub, Today, Policy(false));
        Assert.Equal(LicenseState.Expired, info.State);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void OnlyAnInertDevLicence_ShowsItsReasonRatherThanPlainUnlicensed()
    {
        var (info, _) = LicenseSelector.Choose([new LicenseCandidate(User, Bootstrap())], MainPub, Today, Policy(false));
        Assert.Contains("the dev tailnet", info.Watermark);
    }

    [Fact]
    public void PerpetualBootstrapInInstallFolder_DoesNotOutliveItsWindow()
    {
        // C:\KDS keeps the bundled bootstrap; the renewed licence in %APPDATA% expired (no check-in).
        var (info, _) = LicenseSelector.Choose(
            [new LicenseCandidate(User, Renewed(daysLeft: 7)), new LicenseCandidate(Install, Bootstrap())],
            MainPub, Today.AddDays(9), Policy(true, bootstrapOpen: false));
        Assert.False(info.Ok);
    }

    // ── Bootstrap window bookkeeping ──

    [Fact]
    public void BootstrapWindow_OpensOnFirstSight_ClosesAfter24h_AndRollbackClosesIt()
    {
        var path = Path.Combine(Path.GetTempPath(), "lineboard-boot-" + Guid.NewGuid().ToString("N"), "stamp");
        var now = new DateTime(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);
        var w = new DevBootstrapWindow(path, () => now);
        var tok = Bootstrap();
        Assert.True(w.IsOpen(tok));
        now = now.AddHours(23); Assert.True(new DevBootstrapWindow(path, () => now).IsOpen(tok));  // survives restart
        now = now.AddHours(2);  Assert.False(new DevBootstrapWindow(path, () => now).IsOpen(tok));
        now = now.AddDays(-5);  Assert.False(new DevBootstrapWindow(path, () => now).IsOpen(tok)); // clock rolled back
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    // ── Renewal timing ──

    private static SignedLicense S(string path, string token)
    {
        var lic = LicenseVerifier.ReadSigned(token, MainPub, DevPub, out var dk)!;
        return new SignedLicense(path, token, lic, dk);
    }

    private static readonly DateTime Noon = Today.ToDateTime(new TimeOnly(12, 0));
    private static readonly LicenseInfo Ok = new(LicenseState.Licensed, "x", null, "", false);
    private static readonly LicenseInfo Inert = new(LicenseState.Invalid, "x", null, DevLicense.OffTailnetWatermark, false);

    [Fact]
    public void Renewal_SkippedOnACustomerLicence()
    {
        var plan = DevRenewalPlan.Decide(Ok, Install, [S(User, Bootstrap()), S(Install, Customer())], Noon, Me);
        Assert.False(plan.Renew);
    }

    [Fact]
    public void Renewal_BootstrapRenewsAtOnce_AndWritesOverEveryDevFileOnly()
    {
        var plan = DevRenewalPlan.Decide(Ok, User, [S(User, Bootstrap()), S(Install, Bootstrap())], Noon, Me);
        Assert.True(plan.Renew);
        Assert.Equal([User, Install], plan.WriteTo);

        var mixed = DevRenewalPlan.Decide(Inert, User, [S(User, Bootstrap()), S(Install, Customer(days: -400, issuedAgo: 800))], Noon, Me);
        Assert.True(mixed.Renew);
        Assert.Equal([User], mixed.WriteTo);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(4, false)]   // 4 days + rest of today left
    [InlineData(3, true)]    // 3 days + 12h at noon; one minute later it is under 3.5 days
    [InlineData(1, true)]
    [InlineData(-2, true)]   // already expired: still try (on the tailnet the licence server renews it)
    public void Renewal_WhenUnderThreeAndAHalfDaysLeft(int daysLeft, bool renew)
    {
        var now = daysLeft == 3 ? Noon.AddMinutes(1) : Noon;
        var plan = DevRenewalPlan.Decide(Ok, User, [S(User, Renewed(daysLeft))], now, Me);
        Assert.Equal(renew, plan.Renew);
    }

    [Fact]
    public void Renewal_IgnoresDevLicencesBoundToAnotherMachine()
        => Assert.False(DevRenewalPlan.Decide(Inert, User, [S(User, Bootstrap("0000000000000000"))], Noon, Me).Renew);

    // ── Server issuer ──

    [Fact]
    public void Issuer_SignsA7DayMachineBoundDevLicence_WithTheDevKey()
    {
        var (tok, lic, why) = DevLicenseIssuer.Issue(Me, Bootstrap(), Today, DevKey, "dev-pc", MainPub, DevPub);
        Assert.Equal("ok", why);
        Assert.Equal(Today.AddDays(7), lic!.Expires);
        Assert.Equal(0, lic.GraceDays);
        var back = LicenseVerifier.ReadSigned(tok, MainPub, DevPub, out var dk);
        Assert.True(dk);
        Assert.Equal(Me, back!.MachineId);
        Assert.True(V(tok!, Policy(true)).Ok);
    }

    [Fact]
    public void Issuer_RenewsAnExpiredDevLicence_SoAKioskCanComeBack()
        => Assert.NotNull(DevLicenseIssuer.Issue(Me, Renewed(daysLeft: -10), Today, DevKey, "dev-pc", MainPub, DevPub).Token);

    [Fact]
    public void Issuer_Refuses_CustomerForgedMismatchedOrBadId()
    {
        var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(DevLicenseIssuer.Issue(Me, Customer(), Today, DevKey, "x", MainPub, DevPub).Token);
        Assert.Null(DevLicenseIssuer.Issue(Me, Sign(new License { Edition = "dev" }, other), Today, DevKey, "x", MainPub, DevPub).Token);
        Assert.Null(DevLicenseIssuer.Issue(Me, Bootstrap("ABCDEF0123456789"), Today, DevKey, "x", MainPub, DevPub).Token);
        Assert.Null(DevLicenseIssuer.Issue("not-hex", Bootstrap(), Today, DevKey, "x", MainPub, DevPub).Token);
        Assert.Null(DevLicenseIssuer.Issue(Me, null, Today, DevKey, "x", MainPub, DevPub).Token);
    }

    // ── Writing the renewed licence ──

    [Fact]
    public void Store_ReplacesDevFiles_NeverACustomerLicence_AndRejectsBadTokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lineboard-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var devFile = Path.Combine(dir, "user.key");
        var custFile = Path.Combine(dir, "install.key");
        File.WriteAllText(devFile, Bootstrap());
        var customer = Customer();
        File.WriteAllText(custFile, customer);
        var fresh = Renewed();

        Assert.Null(DevLicenseStore.AcceptAndWrite(Bootstrap(), Me, [devFile], MainPub, DevPub));          // not dev-key signed
        Assert.Null(DevLicenseStore.AcceptAndWrite(Renewed(machine: "0000000000000000"), Me, [devFile], MainPub, DevPub));
        Assert.NotNull(DevLicenseStore.AcceptAndWrite(fresh, Me, [devFile, custFile], MainPub, DevPub));
        Assert.Equal(fresh, File.ReadAllText(devFile));
        Assert.Equal(customer, File.ReadAllText(custFile));
        Assert.False(File.Exists(devFile + ".new"));
        Directory.Delete(dir, true);
    }
}
