using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using LineBoard.Core.Relay;
using LineBoard.Core.Security;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// BOARD PIN and ADMIN PIN: hashing, lockout, session tokens, the kiosk rules, the
/// support reset code, and the HTTP / WebSocket gates over real sockets.
/// </summary>
public class PinTests
{
    private sealed class Settings : ISettingsService
    {
        public KdsSettings Current { get; } = new();
        public int Saves;
        public void Save() => Saves++;
        public void Reload() { }
    }

    // ── Hashing ───────────────────────────────────────────────────────────────

    [Fact]
    public void Hash_IsSaltedAndVerifies_AndNeverStoresThePin()
    {
        var a = PinHasher.Hash("4821");
        var b = PinHasher.Hash("4821");
        Assert.NotEqual(a, b);                                       // salted
        Assert.True(PinHasher.Verify("4821", a));
        Assert.True(PinHasher.Verify("4821", b));
        Assert.False(PinHasher.Verify("4822", a));
        Assert.False(PinHasher.Verify("", a));
        Assert.False(PinHasher.Verify("4821", ""));
        Assert.False(PinHasher.Verify("4821", "4821"));              // a plaintext "hash" never verifies
        Assert.StartsWith("pbkdf2-sha256$", a);
        Assert.DoesNotContain(a.Split('$'), part => part == "4821");  // no field holds the PIN
    }

    [Theory]
    [InlineData("1234", true)] [InlineData("123456", true)] [InlineData("123", false)]
    [InlineData("1234567", false)] [InlineData("12a4", false)] [InlineData(" 1234", false)] [InlineData(null, false)]
    public void Pin_Is4To6Digits(string? pin, bool ok) => Assert.Equal(ok, PinHasher.IsValidPin(pin));

    [Fact]
    public void Settings_StoreOnlyHashes_AndTheBrowserNeverSeesThem()
    {
        var settings = new Settings();
        KioskPins.SetBoardPin(settings.Current, "5150");
        KioskPins.SetAdminPin(settings.Current, null, "9087");
        var json = System.Text.Json.JsonSerializer.Serialize(settings.Current);
        Assert.True(PinHasher.Verify("5150", settings.Current.BoardPinHash));
        Assert.True(PinHasher.Verify("9087", settings.Current.AdminPinHash));
        Assert.DoesNotContain("\"5150\"", json);
        Assert.DoesNotContain("\"9087\"", json);

        var relay = new BoardRelay(new OrderService(settings), settings);
        var snap = BoardRelayJson.Serialize(relay.BuildSnapshot(DateTime.UtcNow));
        Assert.DoesNotContain(settings.Current.BoardPinHash, snap);
        Assert.DoesNotContain(settings.Current.AdminPinHash, snap);
        Assert.DoesNotContain("pbkdf2", snap);
        Assert.True(PinHasher.IsSet(settings.Current.BoardPinHash));   // live settings untouched
    }

    // ── Lockout ───────────────────────────────────────────────────────────────

    [Fact]
    public void Limiter_FiveWrong_Then30s_ThenDoubling_AndSuccessResets()
    {
        var now = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        var lim = new PinRateLimiter(() => now);
        for (int i = 0; i < 4; i++) Assert.Equal(TimeSpan.Zero, lim.RecordFailure("10.0.0.9"));
        Assert.False(lim.IsLockedOut("10.0.0.9", out _));
        Assert.Equal(TimeSpan.FromSeconds(30), lim.RecordFailure("10.0.0.9"));
        Assert.True(lim.IsLockedOut("10.0.0.9", out var left));
        Assert.Equal(TimeSpan.FromSeconds(30), left);
        Assert.False(lim.IsLockedOut("10.0.0.10", out _));          // per IP

        now = now.AddSeconds(29);
        Assert.True(lim.IsLockedOut("10.0.0.9", out _));
        now = now.AddSeconds(2);
        Assert.False(lim.IsLockedOut("10.0.0.9", out _));

        for (int i = 0; i < 4; i++) lim.RecordFailure("10.0.0.9");
        Assert.Equal(TimeSpan.FromSeconds(60), lim.RecordFailure("10.0.0.9"));   // grows
        now = now.AddSeconds(61);
        for (int i = 0; i < 4; i++) lim.RecordFailure("10.0.0.9");
        Assert.Equal(TimeSpan.FromSeconds(120), lim.RecordFailure("10.0.0.9"));

        now = now.AddSeconds(121);
        lim.RecordSuccess("10.0.0.9");
        for (int i = 0; i < 4; i++) lim.RecordFailure("10.0.0.9");
        Assert.Equal(TimeSpan.FromSeconds(30), lim.RecordFailure("10.0.0.9"));   // back to the start
    }

    [Fact]
    public void Limiter_CapsAt15Minutes()
    {
        var now = DateTime.UtcNow;
        var lim = new PinRateLimiter(() => now);
        TimeSpan last = default;
        for (int round = 0; round < 12; round++)
        {
            for (int i = 0; i < 5; i++) { var l = lim.RecordFailure("ip"); if (l > TimeSpan.Zero) last = l; }
            now += last + TimeSpan.FromSeconds(1);
        }
        Assert.Equal(PinRateLimiter.MaxLockout, last);
    }

    // ── Session tokens ────────────────────────────────────────────────────────

    [Fact]
    public void Token_IsBoundToScopeEpochAndPinHash()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var now = DateTime.UtcNow;
        var t = WebSessionTokens.Issue(secret, "board", "0", "hashA", now);
        Assert.True(WebSessionTokens.Validate(t, secret, "board", "0", "hashA", now));
        Assert.True(WebSessionTokens.Validate(t, secret, "board", "0", "hashA", now.AddDays(400)));   // board: no expiry
        Assert.False(WebSessionTokens.Validate(t, secret, "board", "0", "hashB", now));   // PIN changed
        Assert.False(WebSessionTokens.Validate(t, secret, "board", "1", "hashA", now));   // board turned off
        Assert.False(WebSessionTokens.Validate(t, secret, "admin", "0", "hashA", now));   // other scope
        Assert.False(WebSessionTokens.Validate(t, RandomNumberGenerator.GetBytes(32), "board", "0", "hashA", now));
        Assert.False(WebSessionTokens.Validate(t[..^2] + (t[^2] == 'A' ? "B" : "A") + t[^1], secret, "board", "0", "hashA", now));
        Assert.False(WebSessionTokens.Validate("junk", secret, "board", "0", "hashA", now));
        Assert.False(WebSessionTokens.Validate(t, secret, "board", "0", "hashA", now.AddHours(13), TimeSpan.FromHours(12)));
        Assert.True(WebSessionTokens.Validate(t, secret, "board", "0", "hashA", now.AddHours(11), TimeSpan.FromHours(12)));
    }

    // ── Kiosk rules ───────────────────────────────────────────────────────────

    [Fact]
    public void BoardPin_AnyoneCanChangeOrClearIt_WithoutTheOldOne()
    {
        var s = new KdsSettings();
        Assert.True(s.BoardPinRequired);                              // default: required
        Assert.True(KioskPins.BoardLockedForWantOfPin(s));            // ...and unset = fail closed
        Assert.True(KioskPins.SetBoardPin(s, "1111"));
        Assert.True(KioskPins.SetBoardPin(s, "2222"));                // no old PIN asked
        Assert.True(PinHasher.Verify("2222", s.BoardPinHash));
        Assert.False(KioskPins.SetBoardPin(s, "12"));
        KioskPins.ClearBoardPin(s);
        Assert.False(PinHasher.IsSet(s.BoardPinHash));

        KioskPins.OnBrowserBoardSaved(s, wasEnabled: true, nowEnabled: false);
        Assert.Equal(1, s.BoardSessionEpoch);                         // off signs everyone out
        KioskPins.OnBrowserBoardSaved(s, wasEnabled: false, nowEnabled: true);
        Assert.Equal(1, s.BoardSessionEpoch);
    }

    [Fact]
    public void AdminPin_FirstIsFree_ThenEveryChangeNeedsTheCurrentPin()
    {
        var s = new KdsSettings();
        Assert.False(s.AdminPinRequired);                                         // off by default
        Assert.Equal(AdminPinResult.NoPinSet, KioskPins.SetAdminRequired(s, true, null));
        Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminPin(s, null, "4321")); // first one: free
        Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminRequired(s, true, null));
        Assert.True(s.AdminPinRequired);

        Assert.Equal(AdminPinResult.WrongCurrentPin, KioskPins.SetAdminPin(s, null, "9999"));
        Assert.Equal(AdminPinResult.WrongCurrentPin, KioskPins.SetAdminPin(s, "1111", "9999"));
        Assert.Equal(AdminPinResult.WrongCurrentPin, KioskPins.ClearAdminPin(s, "1111"));
        Assert.Equal(AdminPinResult.WrongCurrentPin, KioskPins.SetAdminRequired(s, false, null));
        Assert.True(PinHasher.Verify("4321", s.AdminPinHash));
        Assert.True(s.AdminPinRequired);

        Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminPin(s, "4321", "5678"));
        Assert.Equal(AdminPinResult.WrongCurrentPin, KioskPins.SetAdminRequired(s, false, "4321"));   // old one is dead
        Assert.Equal(AdminPinResult.Ok, KioskPins.SetAdminRequired(s, false, "5678"));
        Assert.Equal(AdminPinResult.Ok, KioskPins.ClearAdminPin(s, "5678"));
        Assert.False(KioskPins.AdminPinIsSet(s));
        Assert.False(s.AdminPinRequired);
    }

    // ── Support reset code ────────────────────────────────────────────────────

    private static readonly byte[] ResetKey = AdminResetCode.DeriveKey(Encoding.ASCII.GetBytes("test private key bytes"));
    private const string Machine = "0123456789abcdef";

    [Fact]
    public void ResetCode_IsShort_AndVerifiesForThisMachineOnly()
    {
        var issued = new DateTime(2026, 10, 5, 14, 20, 0, DateTimeKind.Utc);
        var code = AdminResetCode.Generate(ResetKey, Machine, issued);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$", code);

        Assert.Equal(ResetCodeResult.Ok, AdminResetCode.Verify(code, ResetKey, Machine, issued, 0, out var bucket));
        Assert.Equal(AdminResetCode.HourBucket(issued), bucket);
        Assert.Equal(ResetCodeResult.Ok, AdminResetCode.Verify(code.ToLowerInvariant().Replace("-", " "), ResetKey, "0123456789ABCDEF", issued, 0, out _));
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify(code, ResetKey, "fedcba9876543210", issued, 0, out _));
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify(code, AdminResetCode.DeriveKey([1, 2, 3]), Machine, issued, 0, out _));
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify("ABCDE-FGHJK", ResetKey, Machine, issued, 0, out _));
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify("", ResetKey, Machine, issued, 0, out _));
        Assert.Equal(ResetCodeResult.NotConfigured, AdminResetCode.Verify(code, [], Machine, issued, 0, out _));
    }

    [Fact]
    public void ResetCode_LivesAbout24Hours_ToleratesSkew_AndWorksOnce()
    {
        var issued = new DateTime(2026, 10, 5, 14, 20, 0, DateTimeKind.Utc);
        var code = AdminResetCode.Generate(ResetKey, Machine, issued);
        Assert.Equal(ResetCodeResult.Ok, AdminResetCode.Verify(code, ResetKey, Machine, issued.AddHours(23), 0, out _));
        Assert.Equal(ResetCodeResult.Ok, AdminResetCode.Verify(code, ResetKey, Machine, issued.AddHours(-11), 0, out _));   // slow kiosk clock
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify(code, ResetKey, Machine, issued.AddHours(26), 0, out _));
        Assert.Equal(ResetCodeResult.Invalid, AdminResetCode.Verify(code, ResetKey, Machine, issued.AddHours(-14), 0, out _));

        var s = new KdsSettings();
        KioskPins.SetAdminPin(s, null, "4321");
        KioskPins.SetAdminRequired(s, true, null);
        Assert.Equal(ResetCodeResult.Ok, KioskPins.ApplyResetCode(s, code, ResetKey, Machine, issued.AddHours(1)));
        Assert.False(KioskPins.AdminPinIsSet(s));
        Assert.False(s.AdminPinRequired);

        KioskPins.SetAdminPin(s, null, "7777");
        Assert.Equal(ResetCodeResult.AlreadyUsed, KioskPins.ApplyResetCode(s, code, ResetKey, Machine, issued.AddHours(2)));
        Assert.True(PinHasher.Verify("7777", s.AdminPinHash));
        var next = AdminResetCode.Generate(ResetKey, Machine, issued.AddHours(3));
        Assert.Equal(ResetCodeResult.Ok, KioskPins.ApplyResetCode(s, next, ResetKey, Machine, issued.AddHours(3)));
    }

    [Fact]
    public void ResetCode_ShipsUnconfigured_UntilTheKeyIsPasted()
    {
        // This build was made without the license private key: the reset path refuses every
        // code, visibly. Paste LineBoard.LicenseGen reset-key output into EmbeddedKeyB64 to enable it.
        var s = new KdsSettings();
        KioskPins.SetAdminPin(s, null, "4321");
        if (AdminResetCode.EmbeddedKey.Length == 0)
            Assert.Equal(ResetCodeResult.NotConfigured, KioskPins.ApplyResetCode(s, "ABCDE-FGHJK", AdminResetCode.EmbeddedKey, Machine, DateTime.UtcNow));
        Assert.True(KioskPins.AdminPinIsSet(s));
    }

    // ── Kiosk Settings screen ─────────────────────────────────────────────────

    private static void Tap(SettingsViewModel vm, string digits)
    {
        foreach (var d in digits) vm.PinPadKeyCommand.Execute(d.ToString());
    }

    [Fact]
    public void Kiosk_TurningTheBoardOnWithNoPin_AsksForOne_AndTheKeypadIsNotAnUnsavedChange()
    {
        var settings = new Settings();
        var vm = new SettingsViewModel(settings);
        Assert.False(vm.PinPadOpen);
        vm.BrowserBoardEnabled = true;
        Assert.True(vm.PinPadOpen);
        Assert.Equal("CREATE A BOARD PIN", vm.PinPadTitle);

        Tap(vm, "2468");
        Assert.Equal("●●●●", vm.PinPadDisplay);   // masked
        vm.PinPadOkCommand.Execute(null);
        Tap(vm, "2468");
        vm.PinPadOkCommand.Execute(null);
        Assert.False(vm.PinPadOpen);
        Assert.True(PinHasher.Verify("2468", settings.Current.BoardPinHash));
        Assert.True(settings.Saves > 0);                               // saved on OK, not on SAVE
        Assert.Equal(["BrowserBoardEnabled"], vm.UnsavedChangeNames());   // only the switch itself

        vm.SetBoardPinCommand.Execute(null);                           // anyone can change it
        Assert.Equal("NEW BOARD PIN", vm.PinPadTitle);
        Tap(vm, "1357");
        Assert.Equal(["BrowserBoardEnabled"], vm.UnsavedChangeNames());
        vm.ClosePinPad();
        Assert.Equal(0, vm.PinPadEntryLength);
    }

    [Fact]
    public void Kiosk_MismatchedConfirm_StartsAgain()
    {
        var settings = new Settings();
        var vm = new SettingsViewModel(settings);
        vm.SetBoardPinCommand.Execute(null);
        Tap(vm, "1234"); vm.PinPadOkCommand.Execute(null);
        Tap(vm, "1235"); vm.PinPadOkCommand.Execute(null);
        Assert.True(vm.PinPadOpen);
        Assert.Contains("did not match", vm.PinPadMessage);
        Assert.False(PinHasher.IsSet(settings.Current.BoardPinHash));
    }

    [Fact]
    public void Kiosk_AdminCard_LocksOnceSet_AndChangesNeedTheOldPin()
    {
        SettingsViewModel.KioskLimiter = new PinRateLimiter();
        var settings = new Settings();
        KioskPins.SetAdminPin(settings.Current, null, "4321");
        KioskPins.SetAdminRequired(settings.Current, true, null);

        var vm = new SettingsViewModel(settings);
        Assert.True(vm.AdminLocked);

        // Locked: turning the requirement off, clearing or changing does nothing.
        vm.SetAdminRequiredCommand.Execute("Off");
        Assert.True(settings.Current.AdminPinRequired);
        vm.ClearAdminPinCommand.Execute(null);
        Assert.True(KioskPins.AdminPinIsSet(settings.Current));
        vm.SetAdminPinCommand.Execute(null);
        Assert.Equal("ADMIN PIN", vm.PinPadTitle);                     // it asks for the CURRENT pin

        Tap(vm, "1111"); vm.PinPadOkCommand.Execute(null);
        Assert.Equal("Wrong PIN. Try again.", vm.PinPadMessage);
        Assert.True(vm.AdminLocked);

        Tap(vm, "4321"); vm.PinPadOkCommand.Execute(null);
        Assert.False(vm.PinPadOpen);
        Assert.True(vm.AdminUnlocked);
        vm.SetAdminRequiredCommand.Execute("Off");
        Assert.False(settings.Current.AdminPinRequired);

        // A fresh visit to Settings is locked again.
        Assert.True(new SettingsViewModel(settings).AdminLocked);
        Assert.Empty(vm.UnsavedChangeNames());
    }

    [Fact]
    public void Kiosk_AdminUnlock_LocksOutAfterFiveWrong()
    {
        var now = DateTime.UtcNow;
        SettingsViewModel.KioskLimiter = new PinRateLimiter(() => now);
        var settings = new Settings();
        KioskPins.SetAdminPin(settings.Current, null, "4321");
        var vm = new SettingsViewModel(settings);
        vm.UnlockAdminCommand.Execute(null);
        for (int i = 0; i < 5; i++) { Tap(vm, "0000"); vm.PinPadOkCommand.Execute(null); }
        Assert.Contains("Wait 30 seconds", vm.PinPadMessage);
        Tap(vm, "4321"); vm.PinPadOkCommand.Execute(null);             // even the right PIN waits
        Assert.True(vm.AdminLocked);
        now = now.AddSeconds(31);
        Tap(vm, "4321"); vm.PinPadOkCommand.Execute(null);
        Assert.True(vm.AdminUnlocked);
        SettingsViewModel.KioskLimiter = new PinRateLimiter();
    }

    [Fact]
    public void Kiosk_SupportCode_ClearsTheAdminPin()
    {
        var oldKey = SettingsViewModel.ResetKey;
        var oldNow = SettingsViewModel.UtcNow;
        SettingsViewModel.KioskLimiter = new PinRateLimiter();
        try
        {
            var now = new DateTime(2026, 10, 5, 9, 0, 0, DateTimeKind.Utc);
            SettingsViewModel.ResetKey = () => ResetKey;
            SettingsViewModel.UtcNow = () => now;
            var settings = new Settings();
            KioskPins.SetAdminPin(settings.Current, null, "4321");
            KioskPins.SetAdminRequired(settings.Current, true, null);
            var vm = new SettingsViewModel(settings);
            Assert.Matches("^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", vm.MachineIdDisplay);

            vm.EnterSupportCodeCommand.Execute(null);
            Assert.True(vm.PinPadIsCode);
            Tap(vm, "ABCDEFGHJK"); vm.PinPadOkCommand.Execute(null);
            Assert.Contains("not valid", vm.PinPadMessage);

            var code = AdminResetCode.Generate(ResetKey, LineBoard.Core.Licensing.LicenseCodec.MachineFingerprint(), now);
            Tap(vm, code.Replace("-", ""));
            Assert.Equal(code, vm.PinPadDisplay);                      // a code shows as typed, grouped
            vm.PinPadOkCommand.Execute(null);
            Assert.False(vm.PinPadOpen);
            Assert.False(KioskPins.AdminPinIsSet(settings.Current));
            Assert.False(settings.Current.AdminPinRequired);
            Assert.True(vm.AdminUnlocked);

            // Not configured (no key in this build): a visible refusal, nothing cleared.
            SettingsViewModel.ResetKey = () => [];
            KioskPins.SetAdminPin(settings.Current, null, "1212");
            var vm2 = new SettingsViewModel(settings);
            vm2.EnterSupportCodeCommand.Execute(null);
            Tap(vm2, "ABCDEFGHJK"); vm2.PinPadOkCommand.Execute(null);
            Assert.Contains("not configured", vm2.PinPadMessage);
            Assert.True(KioskPins.AdminPinIsSet(settings.Current));
        }
        finally
        {
            SettingsViewModel.ResetKey = oldKey;
            SettingsViewModel.UtcNow = oldNow;
        }
    }

    [Fact]
    public void Kiosk_ResetToDefaults_NeverTouchesEitherPin()
    {
        var settings = new Settings();
        KioskPins.SetBoardPin(settings.Current, "1111");
        KioskPins.SetAdminPin(settings.Current, null, "2222");
        KioskPins.SetAdminRequired(settings.Current, true, null);
        var board = settings.Current.BoardPinHash;
        var admin = settings.Current.AdminPinHash;

        var vm = new SettingsViewModel(settings);
        vm.ResetDefaults();
        vm.Save();
        Assert.Equal(board, settings.Current.BoardPinHash);
        Assert.Equal(admin, settings.Current.AdminPinHash);
        Assert.True(settings.Current.AdminPinRequired);
    }

    [Fact]
    public void Kiosk_SavingTheBoardOff_SignsBrowsersOut()
    {
        var settings = new Settings();
        settings.Current.BrowserBoardEnabled = true;
        var vm = new SettingsViewModel(settings);
        vm.BrowserBoardEnabled = false;
        vm.Save();
        Assert.Equal(1, settings.Current.BoardSessionEpoch);
    }

    [Fact]
    public void Kiosk_EscClosesTheKeypadFirst()
    {
        var (kds, _, _) = CarryOverTests.NewBoard();
        kds.OpenSettingsCommand.Execute(null);
        kds.Settings!.SetBoardPinCommand.Execute(null);
        Assert.True(kds.Settings.PinPadOpen);
        kds.HandleSettingsEscape();
        Assert.False(kds.Settings.PinPadOpen);
        Assert.True(kds.IsSettingsOpen);
    }

    // ── Over real sockets ─────────────────────────────────────────────────────

    private sealed class Host : IDisposable
    {
        public Settings Settings { get; } = new();
        public OrderService Orders { get; }
        public WebSettingsServer Server { get; }
        public DateTime Now = DateTime.UtcNow;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"lineboard-pin-{Guid.NewGuid():N}");

        public Host(string? boardPin = "2468", bool board = true)
        {
            Settings.Current.BrowserBoardEnabled = board;
            if (boardPin is not null) KioskPins.SetBoardPin(Settings.Current, boardPin);
            Orders = new OrderService(Settings);
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "index.html"), "<!doctype html><title>THE-BOARD-APP</title>");
            File.WriteAllText(Path.Combine(Root, "main.js"), "export {}");
            Server = new WebSettingsServer(Settings, new BoardRelay(Orders, Settings))
            {
                BoardRoot = Root,
                BindAddress = IPAddress.Loopback,
                PortOverride = 0,
                SessionSecret = RandomNumberGenerator.GetBytes(32),
            };
            Server.UtcNow = () => Now;
            Server.Start();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Server.BoundPort == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.NotEqual(0, Server.BoundPort);
        }

        public int Port => Server.BoundPort;

        public void Dispose()
        {
            Server.Stop();
            try { Directory.Delete(Root, true); } catch { /* best-effort temp cleanup */ }
        }
    }

    private sealed record Reply(string Status, string Head, string Body)
    {
        public string? SetCookie(string name)
        {
            foreach (var line in Head.Split("\r\n"))
                if (line.StartsWith("Set-Cookie: " + name + "=", StringComparison.Ordinal)) return line["Set-Cookie: ".Length..];
            return null;
        }
        public string? CookieValue(string name) => SetCookie(name)?.Split(';')[0];
    }

    private static Reply Http(int port, string method, string path, string? body = null, string? cookie = null)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        var s = c.GetStream();
        var sb = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n");
        if (cookie is not null) sb.Append($"Cookie: {cookie}\r\n");
        if (body is not null)
            sb.Append($"Content-Type: application/x-www-form-urlencoded\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        if (body is not null) sb.Append(body);
        s.Write(Encoding.UTF8.GetBytes(sb.ToString()));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var all = Encoding.UTF8.GetString(ms.ToArray());
        int split = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split < 0 ? all : all[..split];
        return new Reply(head.Split("\r\n")[0], head, split < 0 ? "" : all[(split + 4)..]);
    }

    private static string SignIn(Host host, string pin = "2468")
    {
        var r = Http(host.Port, "POST", "/board/pin", "pin=" + pin);
        Assert.Contains("303", r.Status);
        return r.CookieValue(WebSettingsServer.BoardCookie)!;
    }

    private static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    [Fact]
    public void Board_ShowsThePinScreen_UntilTheRightPin_ThenTheApp()
    {
        using var host = new Host();
        var first = Http(host.Port, "GET", "/board/");
        Assert.Contains("200", first.Status);
        Assert.Contains("Enter the board PIN", first.Body);
        Assert.DoesNotContain("THE-BOARD-APP", first.Body);
        Assert.Contains("200", Http(host.Port, "GET", "/board/main.js").Status);   // static files stay public

        var wrong = Http(host.Port, "POST", "/board/pin", "pin=1111");
        Assert.Contains("401", wrong.Status);
        Assert.Contains("Wrong PIN", wrong.Body);
        Assert.Null(wrong.SetCookie(WebSettingsServer.BoardCookie));

        var right = Http(host.Port, "POST", "/board/pin", "pin=2468");
        Assert.Contains("303", right.Status);
        var set = right.SetCookie(WebSettingsServer.BoardCookie)!;
        Assert.Contains("HttpOnly", set);
        Assert.Contains("SameSite=Strict", set);
        Assert.Contains("Path=/board", set);

        var cookie = right.CookieValue(WebSettingsServer.BoardCookie)!;
        Assert.Contains("THE-BOARD-APP", Http(host.Port, "GET", "/board/", cookie: cookie).Body);
        Assert.Contains("204", Http(host.Port, "GET", "/board/session", cookie: cookie).Status);
        Assert.Contains("401", Http(host.Port, "GET", "/board/session").Status);
        Assert.DoesNotContain("THE-BOARD-APP", Http(host.Port, "GET", "/board/", cookie: "lineboard_board=forged.token").Body);
    }

    [Fact]
    public void Board_LocksAnIpOutAfterFiveWrong()
    {
        using var host = new Host();
        for (int i = 0; i < 4; i++) Assert.Contains("401", Http(host.Port, "POST", "/board/pin", "pin=0000").Status);
        var fifth = Http(host.Port, "POST", "/board/pin", "pin=0000");
        Assert.Contains("429", fifth.Status);
        Assert.Contains("Retry-After: 30", fifth.Head);

        var rightButLocked = Http(host.Port, "POST", "/board/pin", "pin=2468");
        Assert.Contains("429", rightButLocked.Status);
        Assert.Null(rightButLocked.SetCookie(WebSettingsServer.BoardCookie));

        // The lockout page goes back with a GET once the wait is over; a reload would re-POST
        // the wrong PIN. And no tablet keyboard pops over the keypad.
        Assert.DoesNotContain("location.reload", fifth.Body);
        Assert.Contains("location.replace('/board/')", fifth.Body);
        Assert.Contains("inputmode=\"none\"", Http(host.Port, "GET", "/board/").Body);

        host.Now = host.Now.AddSeconds(31);
        Assert.Contains("303", Http(host.Port, "POST", "/board/pin", "pin=2468").Status);
    }

    [Fact]
    public async Task Board_AParallelBurstOfGuesses_StillGetsOnlyFiveTries()
    {
        using var host = new Host();
        var replies = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => Http(host.Port, "POST", "/board/pin", $"pin={1000 + i}"))));
        Assert.True(replies.Count(r => r.Status.Contains("401")) <= 4, string.Join(" | ", replies.Select(r => r.Status)));
        Assert.Equal(20, replies.Count(r => r.Status.Contains("401") || r.Status.Contains("429")));
        Assert.Contains("429", Http(host.Port, "POST", "/board/pin", "pin=2468").Status);   // the right PIN waits too
    }

    [Fact]
    public void Board_AnEncodedIndexName_StillGetsThePinScreen()
    {
        using var host = new Host();
        Assert.DoesNotContain("THE-BOARD-APP", Http(host.Port, "GET", "/board/%69ndex.html").Body);
    }

    [Fact]
    public async Task Board_SocketNeedsTheSession_AndAPinChangeSendsTheBrowserBack()
    {
        using var host = new Host();
        var order = new LineBoard.Core.Models.KdsOrder { OrderNumber = "77", Items = [new() { Name = "Soup", Quantity = 1 }] };
        host.Orders.AddOrder(order);
        var uri = new Uri($"ws://127.0.0.1:{host.Port}/board/ws");

        using (var anon = new ClientWebSocket())
            await Assert.ThrowsAnyAsync<Exception>(() => anon.ConnectAsync(uri, CancellationToken.None));
        using (var forged = new ClientWebSocket())
        {
            forged.Options.SetRequestHeader("Cookie", "lineboard_board=AAAA.BBBB");
            await Assert.ThrowsAnyAsync<Exception>(() => forged.ConnectAsync(uri, CancellationToken.None));
        }

        var cookie = SignIn(host);
        var board = new RemoteBoard();
        var signedOut = new TaskCompletionSource();
        var client = new RemoteBoardClient(uri, board)
        {
            ConfigureSocket = o => o.SetRequestHeader("Cookie", cookie),
            SignedOut = () => signedOut.TrySetResult(),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = client.RunAsync(cts.Token);
        Assert.True(await Eventually(() => board.Orders.GetOrder(order.Id) is not null), "signed-in socket got no board");

        // Anyone at the kiosk changes the board PIN: the open socket closes with 4401 and the
        // browser is told to go back to the PIN screen; the old cookie is dead.
        KioskPins.SetBoardPin(host.Settings.Current, "1357");
        var done = await Task.WhenAny(signedOut.Task, Task.Delay(5000));
        Assert.True(done == signedOut.Task, "browser was not sent back to the PIN screen");
        await run;   // the client loop ends itself
        Assert.Contains("401", Http(host.Port, "GET", "/board/session", cookie: cookie).Status);
        Assert.DoesNotContain("THE-BOARD-APP", Http(host.Port, "GET", "/board/", cookie: cookie).Body);
        Assert.Contains("THE-BOARD-APP", Http(host.Port, "GET", "/board/", cookie: SignIn(host, "1357")).Body);
    }

    [Fact]
    public async Task Board_RefusedSocket_AsksTheSession_AndSignsOutOn401()
    {
        using var host = new Host();
        var cookie = SignIn(host);
        KioskPins.SetBoardPin(host.Settings.Current, "8642");          // revoked before it connects
        var board = new RemoteBoard();
        var signedOut = new TaskCompletionSource();
        var client = new RemoteBoardClient(new Uri($"ws://127.0.0.1:{host.Port}/board/ws"), board)
        {
            ConfigureSocket = o => o.SetRequestHeader("Cookie", cookie),
            SignedOut = () => signedOut.TrySetResult(),
            SessionCheck = () => Task.FromResult<bool?>(
                Http(host.Port, "GET", "/board/session", cookie: cookie).Status.Contains("204")),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = client.RunAsync(cts.Token);
        var done = await Task.WhenAny(signedOut.Task, Task.Delay(10000));
        Assert.True(done == signedOut.Task, "a refused board never went back to the PIN screen");
        await run;
    }

    [Fact]
    public async Task Board_TurnedOffAndOn_NeedsThePinAgain()
    {
        using var host = new Host();
        var cookie = SignIn(host);
        Assert.Contains("204", Http(host.Port, "GET", "/board/session", cookie: cookie).Status);
        var vm = new SettingsViewModel(host.Settings);
        vm.BrowserBoardEnabled = false; vm.Save();
        vm.BrowserBoardEnabled = true;  vm.Save();
        Assert.Contains("401", Http(host.Port, "GET", "/board/session", cookie: cookie).Status);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Board_RequiredButUnset_FailsClosed()
    {
        using var host = new Host(boardPin: null);
        var page = Http(host.Port, "GET", "/board/");
        Assert.Contains("No board PIN has been set", page.Body);
        Assert.DoesNotContain("THE-BOARD-APP", page.Body);
        Assert.Contains("503", Http(host.Port, "POST", "/board/pin", "pin=0000").Status);
        using var ws = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            ws.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/board/ws"), CancellationToken.None));

        host.Settings.Current.BoardPinRequired = false;                 // the kiosk chose no PIN
        Assert.Contains("THE-BOARD-APP", Http(host.Port, "GET", "/board/").Body);
    }

    // ── Admin PIN on the LAN settings page ────────────────────────────────────

    [Fact]
    public void Admin_OffByDefault_PageIsOpen()
    {
        using var host = new Host();
        Assert.False(host.Settings.Current.AdminPinRequired);
        var page = Http(host.Port, "GET", "/");
        Assert.Contains("200", page.Status);
        Assert.Contains("itemFontSize", page.Body);
    }

    [Fact]
    public void Admin_Required_GatesEveryRouteButHealth_AndTheWebCannotChangeThePin()
    {
        using var host = new Host();
        KioskPins.SetAdminPin(host.Settings.Current, null, "9087");
        KioskPins.SetAdminRequired(host.Settings.Current, true, null);
        var hash = host.Settings.Current.AdminPinHash;
        host.Settings.Current.WarningMinutes = 5;

        var page = Http(host.Port, "GET", "/");
        Assert.Contains("401", page.Status);
        Assert.Contains("Enter the admin PIN", page.Body);
        Assert.DoesNotContain("itemFontSize", page.Body);
        Assert.Contains("401", Http(host.Port, "GET", "/logs").Status);
        Assert.Contains("401", Http(host.Port, "GET", "/logs/kds.log").Status);
        Assert.Contains("401", Http(host.Port, "GET", "/logs/captures.zip").Status);
        Assert.Contains("200", Http(host.Port, "GET", "/health").Status);   // public liveness probe

        var save = Http(host.Port, "POST", "/save", "warningMinutes=9");
        Assert.Contains("401", save.Status);
        Assert.Equal(5, host.Settings.Current.WarningMinutes);             // nothing changed

        Assert.Contains("401", Http(host.Port, "POST", "/admin-pin", "pin=2468").Status);   // the BOARD pin is not the admin pin
        var login = Http(host.Port, "POST", "/admin-pin", "pin=9087");
        Assert.Contains("303", login.Status);
        var set = login.SetCookie(WebSettingsServer.AdminCookie)!;
        Assert.Contains("HttpOnly", set);
        Assert.Contains("SameSite=Strict", set);
        var cookie = login.CookieValue(WebSettingsServer.AdminCookie)!;

        Assert.Contains("itemFontSize", Http(host.Port, "GET", "/", cookie: cookie).Body);
        var post = Http(host.Port, "POST", "/save",
            "warningMinutes=9&adminPinRequired=&AdminPinRequired=false&AdminPinHash=x&adminPinHash=x&BoardPinRequired=false&boardPinHash=y",
            cookie: cookie);
        Assert.Contains("303", post.Status);
        Assert.Equal(9, host.Settings.Current.WarningMinutes);             // the form applies...
        Assert.True(host.Settings.Current.AdminPinRequired);               // ...but never the PIN settings
        Assert.Equal(hash, host.Settings.Current.AdminPinHash);
        Assert.True(host.Settings.Current.BoardPinRequired);
        Assert.True(PinHasher.Verify("2468", host.Settings.Current.BoardPinHash));

        // A board cookie is not an admin session, and the admin session ends after a shift.
        Assert.Contains("401", Http(host.Port, "GET", "/", cookie: SignIn(host)).Status);
        host.Now = host.Now.AddHours(13);
        Assert.Contains("401", Http(host.Port, "GET", "/", cookie: cookie).Status);
    }

    [Fact]
    public void Admin_PinChangeAtTheKiosk_EndsWebSessions_AndLockoutApplies()
    {
        using var host = new Host();
        KioskPins.SetAdminPin(host.Settings.Current, null, "9087");
        KioskPins.SetAdminRequired(host.Settings.Current, true, null);
        var cookie = Http(host.Port, "POST", "/admin-pin", "pin=9087").CookieValue(WebSettingsServer.AdminCookie)!;
        Assert.Contains("200", Http(host.Port, "GET", "/", cookie: cookie).Status);

        KioskPins.SetAdminPin(host.Settings.Current, "9087", "1122");
        Assert.Contains("401", Http(host.Port, "GET", "/", cookie: cookie).Status);

        for (int i = 0; i < 4; i++) Http(host.Port, "POST", "/admin-pin", "pin=0000");
        Assert.Contains("429", Http(host.Port, "POST", "/admin-pin", "pin=0000").Status);
        Assert.Contains("429", Http(host.Port, "POST", "/admin-pin", "pin=1122").Status);
    }
}
