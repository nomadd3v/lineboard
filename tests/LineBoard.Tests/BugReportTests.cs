using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Crash reports + "Send bug report": the outbox (what is kept, what is evicted, what is
/// deleted after upload), the server status-code contract, the payload size cap, and above all
/// the redaction - nothing secret may leave a kiosk.
/// </summary>
public class BugReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lineboard-reports-{Guid.NewGuid():N}");
    private readonly string _log;

    public BugReportTests()
    {
        Directory.CreateDirectory(_dir);
        _log = Path.Combine(_dir, "kds.log");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* scratch */ }
    }

    private BugReportOutbox NewOutbox() => new(Path.Combine(_dir, "outbox"));

    // ── Redaction ──────────────────────────────────────────────────────────────

    [Fact]
    public void Redact_StripsNestedPosDbPassword_AndKeepsOrdinaryFields()
    {
        var s = new KdsSettings { ColumnCount = 7, ThemePreset = "CleanSquare" };
        s.PosFeed.Password = "hunter2";
        s.PosFeed.Host = "10.0.0.5";

        var node = SettingsRedactor.Redact(s)!;
        var json = node.ToJsonString();

        Assert.DoesNotContain("hunter2", json);
        Assert.Equal(SettingsRedactor.Redacted, (string?)node["PosFeed"]!["Password"]);
        Assert.Equal("10.0.0.5", (string?)node["PosFeed"]!["Host"]);
        Assert.Equal(7, (int)node["ColumnCount"]!);
        Assert.Equal("CleanSquare", (string?)node["ThemePreset"]);
    }

    [Fact]
    public void Redact_EmptySecretStaysEmpty_SoSupportCanSeeItWasNeverSet()
    {
        var node = SettingsRedactor.Redact(new KdsSettings())!;   // Password defaults to ""
        Assert.Equal("", (string?)node["PosFeed"]!["Password"]);
    }

    [Fact]
    public void Redact_CatchesPinAndTokenFieldsAddedLater_WithoutKnowingTheirNames()
    {
        // A board PIN is being added on another branch; redaction is by key NAME, so it is
        // covered without this code ever referencing it.
        var node = JsonNode.Parse("""
            { "BoardPinHash": "abc123", "BoardPin": "4321", "Pin": "1", "AdminPinCode": "9",
              "Nested": { "ApiToken": "t0k", "Items": [ { "ClientSecret": "s" } ] },
              "PinnedPaneEnabled": true, "Spinner": "keep", "ColumnCount": 4 }
            """);
        SettingsRedactor.Redact(node);
        var json = node!.ToJsonString();

        foreach (var secret in new[] { "abc123", "4321", "t0k", "\"s\"" })
            Assert.DoesNotContain(secret, json);
        Assert.Equal(SettingsRedactor.Redacted, (string?)node["Pin"]);
        Assert.Equal(SettingsRedactor.Redacted, (string?)node["AdminPinCode"]);
        Assert.True((bool)node["PinnedPaneEnabled"]!);
        Assert.Equal("keep", (string?)node["Spinner"]);
        Assert.Equal(4, (int)node["ColumnCount"]!);
    }

    [Theory]
    [InlineData("Password", true)]
    [InlineData("PasswordEnvironmentVariable", true)]
    [InlineData("BoardPinHash", true)]
    [InlineData("board_pin", true)]
    [InlineData("PIN", true)]
    [InlineData("PinnedPane", false)]
    [InlineData("Spinner", false)]
    [InlineData("ButtonMappings", false)]
    [InlineData("Endpoint", false)]
    public void IsSecretKey(string name, bool secret) => Assert.Equal(secret, SettingsRedactor.IsSecretKey(name));

    // ── Outbox ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Outbox_WritesReadsAndListsOldestFirst()
    {
        var box = NewOutbox();
        var a = new BugReport { Kind = "crash", CreatedUtc = new DateTime(2026, 10, 5, 1, 0, 0, DateTimeKind.Utc) };
        var b = new BugReport { Kind = "manual", CreatedUtc = new DateTime(2026, 10, 5, 2, 0, 0, DateTimeKind.Utc), Note = "hi" };
        box.Write(b);
        box.Write(a);

        var pending = box.Pending();
        Assert.Equal(2, pending.Count);
        Assert.Equal(a.Id, box.Read(pending[0])!.Id);
        Assert.Equal("hi", box.Read(pending[1])!.Note);
        Assert.Empty(Directory.GetFiles(box.Dir, "*.tmp"));
    }

    [Fact]
    public void Outbox_CapsCount_EvictingTheOldest()
    {
        var box = NewOutbox();
        var start = new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc);
        var ids = new List<string>();
        for (int i = 0; i < BugReportOutbox.MaxReports + 5; i++)
        {
            var r = new BugReport { Kind = "crash", CreatedUtc = start.AddMinutes(i) };
            ids.Add(r.Id);
            box.Write(r);
        }
        var kept = box.Pending().Select(p => box.Read(p)!.Id).ToList();
        Assert.Equal(BugReportOutbox.MaxReports, kept.Count);
        Assert.Equal(ids.Skip(5), kept);   // the 5 oldest went
    }

    [Fact]
    public void CaptureCrash_WritesSynchronouslyWithMachineFacts()
    {
        var old = BugReports.Outbox;
        BugReports.Outbox = NewOutbox();
        BugReports.CustomerProvider = () => "Maya's";
        try
        {
            Exception ex;
            try { throw new InvalidOperationException("boom"); } catch (Exception e) { ex = e; }
            var path = BugReports.CaptureCrash(ex, "test");

            Assert.NotNull(path);
            var r = BugReports.Outbox.Read(path!)!;
            Assert.Equal("crash", r.Kind);
            Assert.Equal("System.InvalidOperationException", r.Exception!.Type);
            Assert.Contains("boom", r.Exception.Stack);
            Assert.Equal("Maya's", r.Customer);
            Assert.False(string.IsNullOrEmpty(r.Machine));
            Assert.False(string.IsNullOrEmpty(r.Os));
            Assert.Matches("^[0-9a-f]{32}$", r.Id);
        }
        finally { BugReports.Outbox = old; BugReports.CustomerProvider = null; }
    }

    [Fact]
    public void CaptureNonFatal_OncePerSignature_AndCappedPerSession()
    {
        var old = BugReports.Outbox;
        BugReports.Outbox = NewOutbox();
        BugReports.ResetSession();
        try
        {
            static Exception Thrown(Func<Exception> make) { try { throw make(); } catch (Exception e) { return e; } }
            var same = Thrown(() => new InvalidOperationException("x"));
            Assert.NotNull(BugReports.CaptureNonFatal(same, "ui"));
            Assert.Null(BugReports.CaptureNonFatal(same, "ui"));                       // duplicate
            Assert.NotNull(BugReports.CaptureNonFatal(Thrown(() => new ArgumentException("a")), "ui"));
            Assert.NotNull(BugReports.CaptureNonFatal(Thrown(() => new FormatException("f")), "ui"));
            Assert.Null(BugReports.CaptureNonFatal(Thrown(() => new TimeoutException("t")), "ui"));   // cap 3
            Assert.Equal(3, BugReports.Outbox.Count);
        }
        finally { BugReports.Outbox = old; BugReports.ResetSession(); }
    }

    // ── Upload ─────────────────────────────────────────────────────────────────

    private sealed class FakeHandler(Func<HttpRequestMessage, string, HttpStatusCode> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Req, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Seen.Add((request, body));
            return new HttpResponseMessage(respond(request, body));
        }
    }

    private BugReportService NewService(BugReportOutbox box, FakeHandler handler, KdsSettings? settings = null)
    {
        settings ??= new KdsSettings();
        return new BugReportService(() => settings, box, handler, _log);
    }

    [Fact]
    public async Task Upload_2xx_DeletesAndSendsLogTailRedactedSettingsAndKey()
    {
        File.WriteAllText(_log, "line one\nline two\n");
        var box = NewOutbox();
        box.Write(new BugReport { Kind = "crash" });
        var settings = new KdsSettings();
        settings.PosFeed.Password = "hunter2";
        var handler = new FakeHandler((_, _) => HttpStatusCode.Created);
        using var svc = NewService(box, handler, settings);

        var r = await svc.UploadPendingAsync();

        Assert.Equal(1, r.Sent);
        Assert.True(r.AllSent);
        Assert.Equal(0, box.Count);
        var (req, body) = Assert.Single(handler.Seen);
        Assert.Equal(BugReportSettings.DefaultEndpoint, req.RequestUri!.ToString());
        Assert.Equal(BugReportService.IngestKey, req.Headers.GetValues(BugReportService.IngestHeader).Single());
        Assert.Contains("line two", body);
        Assert.DoesNotContain("hunter2", body);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("crash", (string?)json["kind"]);
        Assert.NotNull(json["settings"]);
    }

    [Fact]
    public async Task Upload_5xxOrOffline_KeepsEverything_AndStopsAtTheFirstFailure()
    {
        var box = NewOutbox();
        box.Write(new BugReport { CreatedUtc = DateTime.UtcNow.AddMinutes(-2) });
        box.Write(new BugReport { CreatedUtc = DateTime.UtcNow.AddMinutes(-1) });
        var handler = new FakeHandler((_, _) => HttpStatusCode.ServiceUnavailable);
        using var svc = NewService(box, handler);

        var r = await svc.UploadPendingAsync();

        Assert.Equal(0, r.Sent);
        Assert.Equal(2, r.Remaining);
        Assert.Equal("HTTP 503", r.LastError);
        Assert.Single(handler.Seen);   // did not hammer a dead server with the rest
        Assert.Equal(2, box.Count);
    }

    [Fact]
    public async Task Upload_NetworkError_IsQueuedNotThrown()
    {
        var box = NewOutbox();
        box.Write(new BugReport());
        var handler = new FakeHandler((_, _) => throw new HttpRequestException("no route to host"));
        using var svc = NewService(box, handler);

        var r = await svc.UploadPendingAsync();

        Assert.Equal(1, r.Remaining);
        Assert.Contains("no route", r.LastError);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Upload_PermanentRejection_DropsTheReport_AndCarriesOn(HttpStatusCode status)
    {
        var box = NewOutbox();
        box.Write(new BugReport { CreatedUtc = DateTime.UtcNow.AddMinutes(-2), Note = "bad" });
        box.Write(new BugReport { CreatedUtc = DateTime.UtcNow.AddMinutes(-1), Note = "good" });
        var handler = new FakeHandler((_, body) => body.Contains("\"bad\"") ? status : HttpStatusCode.OK);
        using var svc = NewService(box, handler);

        var r = await svc.UploadPendingAsync();

        Assert.Equal(1, r.Dropped);
        Assert.Equal(1, r.Sent);
        Assert.Equal(0, box.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    public void Classify_RetryableStatuses_AreQueued(int status)
        => Assert.Equal(BugReportOutcome.Queued, BugReportService.Classify(status).Item1);

    [Fact]
    public async Task Upload_CorruptOutboxFile_IsDeleted()
    {
        var box = NewOutbox();
        Directory.CreateDirectory(box.Dir);
        File.WriteAllText(Path.Combine(box.Dir, "0000000000000000001-junk.json"), "{ not json");
        var handler = new FakeHandler((_, _) => HttpStatusCode.OK);
        using var svc = NewService(box, handler);

        var r = await svc.UploadPendingAsync();

        Assert.Equal(1, r.Dropped);
        Assert.Empty(handler.Seen);
        Assert.Equal(0, box.Count);
    }

    [Fact]
    public async Task Upload_UsesTheConfiguredEndpoint()
    {
        var box = NewOutbox();
        box.Write(new BugReport());
        var settings = new KdsSettings();
        settings.BugReports.Endpoint = "https://example.test/api/report";
        var handler = new FakeHandler((_, _) => HttpStatusCode.OK);
        using var svc = NewService(box, handler, settings);

        await svc.UploadPendingAsync();

        Assert.Equal("https://example.test/api/report", handler.Seen.Single().Req.RequestUri!.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://x/y")]
    public void ResolveEndpoint_FallsBackToTheBuiltIn(string? configured)
        => Assert.Equal(BugReportSettings.DefaultEndpoint, BugReportSettings.ResolveEndpoint(configured));

    [Fact]
    public async Task SendManual_UploadsEvenWithAutoUploadOff()
    {
        var box = NewOutbox();
        var settings = new KdsSettings();
        settings.BugReports.AutoUpload = false;
        var handler = new FakeHandler((_, _) => HttpStatusCode.Created);
        using var svc = NewService(box, handler, settings);

        var r = await svc.SendManualAsync("Screen froze", "test");

        Assert.Equal(1, r.Sent);
        var json = JsonNode.Parse(handler.Seen.Single().Body)!;
        Assert.Equal("manual", (string?)json["kind"]);
        Assert.Equal("Screen froze", (string?)json["note"]);
    }

    // ── Payload size + log tail ────────────────────────────────────────────────

    [Fact]
    public void BuildPayload_TrimsTheLogUntilItFits()
    {
        var tail = new string('x', 500_000);
        var bytes = BugReportService.BuildPayload(new BugReport(), tail, new KdsSettings(), maxBytes: 100_000);
        Assert.True(bytes.Length <= 100_000, $"payload {bytes.Length} bytes");
        Assert.Contains("[...]", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void BuildPayload_DoesNotEscapeOrdinaryLogCharacters()
    {
        // The default JSON encoder would turn < > & ' and non-ASCII into \uXXXX (6x inflation).
        var bytes = BugReportService.BuildPayload(new BugReport(), "<tag> & 'q' café", null);
        Assert.Contains("<tag> & 'q' café", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void ReadLogTail_StartsOnALineBoundary_AndHonoursTheCap()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 1000; i++) sb.Append($"[line {i:D4}] some log text here\n");
        File.WriteAllText(_log, sb.ToString());

        var tail = BugReportService.ReadLogTail(_log, 4096)!;

        Assert.True(Encoding.UTF8.GetByteCount(tail) <= 4096);
        Assert.StartsWith("[line ", tail);
        Assert.EndsWith("[line 0999] some log text here\n", tail);
        Assert.Null(BugReportService.ReadLogTail(Path.Combine(_dir, "missing.log"), 4096));
    }

    // ── LAN settings page ──────────────────────────────────────────────────────

    [Fact]
    public async Task WebPage_PostBugReport_SendsTheNote_ThenThrottles()
    {
        var box = NewOutbox();
        var handler = new FakeHandler((_, _) => HttpStatusCode.Created);
        using var svc = NewService(box, handler);
        var old = BugReports.Current;
        BugReports.Current = svc;
        var server = new WebSettingsServer(new SettingsService(Path.Combine(_dir, "web.json")))
        {
            BindAddress = IPAddress.Loopback,
            PortOverride = 0,
        };
        try
        {
            server.Start();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (server.BoundPort == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

            var page = await http.GetStringAsync("/");
            Assert.Contains("action=\"/bugreport\"", page);

            var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["note"] = "tickets missing since lunch" });
            var first = await (await http.PostAsync("/bugreport", form)).Content.ReadAsStringAsync();
            Assert.Contains("Sent to the developer", first);
            var json = JsonNode.Parse(handler.Seen.Single().Body)!;
            Assert.Equal("tickets missing since lunch", (string?)json["note"]);
            Assert.Equal("web", (string?)json["source"]);

            var second = await (await http.PostAsync("/bugreport", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["note"] = "again" }))).Content.ReadAsStringAsync();
            Assert.Contains("wait a minute", second);
            Assert.Single(handler.Seen);
        }
        finally { server.Stop(); BugReports.Current = old; }
    }

    // ── Settings screen ────────────────────────────────────────────────────────

    [Fact]
    public void AutoCrashUpload_SurvivesSaveAndReload_AndCountsAsAnUnsavedChange()
    {
        var path = Path.Combine(_dir, "settings.json");
        var vm = new SettingsViewModel(new SettingsService(path));
        Assert.True(vm.AutoCrashUpload);           // on by default
        vm.AutoCrashUpload = false;
        Assert.True(vm.HasUnsavedChanges);
        vm.Save();

        var reloaded = new SettingsViewModel(new SettingsService(path));
        Assert.False(reloaded.AutoCrashUpload);
    }
}
