using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// Crash reports + "Send bug report": a crash is captured to a local outbox and sent
// automatically on the next launch; the Settings screen can also send one on demand.
//
//   crash  ─► BugReports.CaptureCrash  (static, synchronous, no DI: works before BuildServices)
//          ─► %APPDATA%/LineBoard/reports/<ticks>-<id>.json      (the OUTBOX)
//   launch ─► BugReportService.StartBackground  ─► POST each pending report to the endpoint
//             with the kds.log tail + a REDACTED settings snapshot; 2xx deletes it, an
//             offline kiosk keeps it and retries.
//
// The receiving end is a hosted reports endpoint (not included).
// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Where crash reports go. Persisted in settings.json under "BugReports".</summary>
public class BugReportSettings
{
    public const string DefaultEndpoint = "https://reports.invalid/api/report";

    /// <summary>Upload crash reports automatically on the next launch. A manual
    /// "Send bug report" always uploads (a person asked for it).</summary>
    public bool AutoUpload { get; set; } = true;

    /// <summary>Endpoint URL; empty or invalid falls back to <see cref="DefaultEndpoint"/>.</summary>
    public string Endpoint { get; set; } = DefaultEndpoint;

    public static string ResolveEndpoint(string? configured)
        => Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")
            ? u.ToString() : DefaultEndpoint;
}

/// <summary>Wire + outbox format. Matches validateReport() in server/lineboard-reports/lib/core.js.</summary>
public sealed class BugReport
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>crash (process died), ui-error (caught on the UI thread; board kept running) or manual.</summary>
    public string Kind { get; set; } = "manual";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? Source { get; set; }
    public string? AppVersion { get; set; }
    public string? Commit { get; set; }
    public string? Os { get; set; }
    public string? Machine { get; set; }
    public string? Customer { get; set; }
    public double? UptimeSeconds { get; set; }
    public string? Note { get; set; }
    public BugReportException? Exception { get; set; }
    /// <summary>Filled at upload time (the log tail must include the moments after the crash
    /// was written, and the settings are redacted fresh each time).</summary>
    public string? LogTail { get; set; }
    public JsonNode? Settings { get; set; }
}

public sealed class BugReportException
{
    public string? Type { get; set; }
    public string? Message { get; set; }
    public string? Stack { get; set; }

    public static BugReportException From(Exception ex) => new()
    {
        Type = ex.GetType().FullName,
        Message = ex.Message,
        Stack = ex.ToString(),   // includes inner exceptions and their stacks
    };
}

internal static class BugReportJson
{
    // Relaxed escaping: the default encoder turns < > & ' and every non-ASCII char into \uXXXX,
    // which can inflate a log tail several-fold past the size cap.
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// The on-disk queue of reports not yet delivered. Every method is best-effort and never
/// throws: a full disk or a locked file must not take the display down with it.
/// </summary>
public sealed class BugReportOutbox
{
    public const int MaxReports = 20;
    public const long MaxTotalBytes = 4 * 1024 * 1024;
    public const long MaxFileBytes = 1024 * 1024;

    public string Dir { get; }

    public BugReportOutbox(string? dir = null)
        => Dir = dir ?? Path.Combine(DiagnosticsLog.LogDir, "reports");

    /// <summary>Synchronous write (temp file + rename, so a half-written report is never read).</summary>
    public string? Write(BugReport report)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var path = Path.Combine(Dir, $"{report.CreatedUtc.Ticks:D19}-{report.Id}.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(report, BugReportJson.Options), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            Enforce();
            return path;
        }
        catch { return null; }
    }

    /// <summary>Pending report files, oldest first.</summary>
    public IReadOnlyList<string> Pending()
    {
        try
        {
            if (!Directory.Exists(Dir)) return [];
            return Directory.GetFiles(Dir, "*.json").OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();
        }
        catch { return []; }
    }

    public int Count => Pending().Count;

    public BugReport? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes) return null;
            return JsonSerializer.Deserialize<BugReport>(File.ReadAllText(path), BugReportJson.Options);
        }
        catch { return null; }
    }

    public void Delete(string path)
    {
        try { File.Delete(path); } catch { /* retried on the next pass */ }
    }

    /// <summary>Cap the outbox: newest <see cref="MaxReports"/> and <see cref="MaxTotalBytes"/> win;
    /// a crash loop evicts its own oldest reports rather than filling the kiosk's disk.</summary>
    public void Enforce()
    {
        try
        {
            foreach (var tmp in Directory.GetFiles(Dir, "*.tmp"))
                if (File.GetLastWriteTimeUtc(tmp) < DateTime.UtcNow.AddMinutes(-5)) Delete(tmp);

            var files = Pending().Select(p => new FileInfo(p)).Reverse().ToList();   // newest first
            long total = 0;
            for (int i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i >= MaxReports || total > MaxTotalBytes || files[i].Length > MaxFileBytes)
                    Delete(files[i].FullName);
            }
        }
        catch { /* best effort */ }
    }
}

/// <summary>Strips anything secret-shaped from the settings before they leave the kiosk.</summary>
public static class SettingsRedactor
{
    public const string Redacted = "[redacted]";

    // Any key NAME containing one of these, anywhere in the tree (case-insensitive).
    private static readonly Regex SecretWord = new(
        "password|passwd|secret|token|apikey|api_key|hash|salt|credential|connectionstring|ingest|license|privatekey",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A PIN as its own word: BoardPin, PinHash, Pin, pin_code, ADMIN_PIN - but not Pinned/Spinner.
    private static readonly Regex PinWord = new(
        "(?:^|(?<=[a-z_]))(?:Pin|PIN|pin)(?=$|[A-Z_0-9]|Code|code)", RegexOptions.Compiled);

    public static bool IsSecretKey(string name) => SecretWord.IsMatch(name) || PinWord.IsMatch(name);

    public static JsonNode? Redact(KdsSettings settings)
    {
        try { return Redact(JsonSerializer.SerializeToNode(settings)); }
        catch { return null; }
    }

    /// <summary>Recursively replaces the value of every secret-named key. Mutates and returns <paramref name="node"/>.</summary>
    public static JsonNode? Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (IsSecretKey(key))
                    {
                        // Keep "was it set at all" - often the useful bit when diagnosing.
                        var v = obj[key];
                        bool empty = v is null || (v is JsonValue jv && jv.TryGetValue<string>(out var s) && string.IsNullOrEmpty(s));
                        obj[key] = empty ? "" : Redacted;
                    }
                    else Redact(obj[key]);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) Redact(item);
                break;
        }
        return node;
    }
}

/// <summary>
/// Static, DI-free crash capture. Safe to call from AppDomain.UnhandledException before the
/// service provider exists. Never throws.
/// </summary>
public static class BugReports
{
    /// <summary>The running service (null on heads that don't register one: browser board, tests).</summary>
    public static BugReportService? Current { get; set; }

    /// <summary>Licensed customer name, set once the licence has been read.</summary>
    public static Func<string?>? CustomerProvider { get; set; }

    /// <summary>Outbox used by the static capture paths (tests redirect it).</summary>
    public static BugReportOutbox Outbox { get; set; } = new();

    private static readonly DateTime StartedUtc = SafeProcessStartUtc();
    private static int _uiErrors;
    private static readonly HashSet<string> UiSignatures = [];

    public const int MaxUiErrorsPerSession = 3;

    /// <summary>Fatal crash: write the report synchronously, right now.</summary>
    public static string? CaptureCrash(Exception ex, string source)
    {
        try { return Outbox.Write(Create("crash", source, null, ex)); }
        catch { return null; }
    }

    /// <summary>
    /// A UI-thread exception the dispatcher hook swallowed to keep the board alive. Worth knowing
    /// about, but a binding glitch on every refresh tick must not flood the outbox: at most
    /// <see cref="MaxUiErrorsPerSession"/> a session, one per distinct type + top frame.
    /// </summary>
    public static string? CaptureNonFatal(Exception ex, string source)
    {
        if (OperatingSystem.IsBrowser()) return null;   // the browser board has no disk outbox
        try
        {
            var sig = $"{ex.GetType().FullName}|{TopFrame(ex)}";
            lock (UiSignatures)
            {
                if (_uiErrors >= MaxUiErrorsPerSession || !UiSignatures.Add(sig)) return null;
                _uiErrors++;
            }
            var path = Outbox.Write(Create("ui-error", source, null, ex));
            Current?.Kick();
            return path;
        }
        catch { return null; }
    }

    /// <summary>Forget the per-session UI-error cap (tests).</summary>
    public static void ResetSession()
    {
        lock (UiSignatures) { UiSignatures.Clear(); _uiErrors = 0; }
    }

    public static BugReport Create(string kind, string source, string? note, Exception? ex)
    {
        var (version, commit) = AppVersion();
        string? customer = null;
        try { customer = CustomerProvider?.Invoke(); } catch { /* best effort */ }
        return new BugReport
        {
            Kind = kind,
            Source = source,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            AppVersion = version,
            Commit = commit,
            Os = SafeOs(),
            Machine = SafeMachine(),
            Customer = customer,
            UptimeSeconds = Math.Round((DateTime.UtcNow - StartedUtc).TotalSeconds, 1),
            Exception = ex is null ? null : BugReportException.From(ex),
        };
    }

    /// <summary>"1.0.0+abc123" (the SDK stamps the git commit into InformationalVersion) split in two.</summary>
    public static (string? Version, string? Commit) AppVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(BugReports).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?? asm.GetName().Version?.ToString();
            if (info is null) return (null, null);
            int plus = info.IndexOf('+');
            return plus < 0 ? (info, null) : (info[..plus], info[(plus + 1)..]);
        }
        catch { return (null, null); }
    }

    private static string? TopFrame(Exception ex)
        => ex.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("at "));

    private static string SafeOs()
    {
        try { return $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture} / .NET {Environment.Version}"; }
        catch { return "unknown"; }
    }

    private static string SafeMachine()
    {
        try { return Environment.MachineName; } catch { return "unknown"; }
    }

    private static DateTime SafeProcessStartUtc()
    {
        try { using var p = Process.GetCurrentProcess(); return p.StartTime.ToUniversalTime(); }
        catch { return DateTime.UtcNow; }
    }
}

public enum BugReportOutcome { Sent, Queued, Failed, Dropped }

public sealed record BugReportUploadResult(int Sent, int Dropped, int Remaining, string? LastError)
{
    public bool AllSent => Remaining == 0 && LastError is null;
}

/// <summary>Uploads the outbox. One instance per process (see <see cref="BugReports.Current"/>).</summary>
public sealed class BugReportService : IDisposable
{
    /// <summary>Shared ingest key for the endpoint. Ships in every binary, so it is deliberately
    /// LOW value: it keeps junk out; the server rate-limits per IP and caps body size.</summary>
    public const string IngestKey = "replace-with-your-collector-key";
    public const string IngestHeader = "x-kds-key";

    public const int MaxLogTailBytes = 256 * 1024;
    public const int MaxPayloadBytes = 900 * 1024;

    private readonly BugReportOutbox _outbox;
    private readonly Func<KdsSettings> _settings;
    private readonly HttpClient _http;
    private readonly string _logPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private CancellationTokenSource? _cts;

    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Raised (on a background thread) after any upload pass.</summary>
    public event Action<BugReportUploadResult>? Uploaded;

    public BugReportService(Func<KdsSettings> settings, BugReportOutbox? outbox = null,
        HttpMessageHandler? handler = null, string? logPath = null)
    {
        _settings = settings;
        _outbox = outbox ?? BugReports.Outbox;
        _logPath = logPath ?? DiagnosticsLog.LogPath;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public int PendingCount => _outbox.Count;

    /// <summary>Background loop: shortly after launch, then every <see cref="RetryInterval"/> or
    /// when <see cref="Kick"/> is called. Never touches the UI thread.</summary>
    public void StartBackground()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(StartupDelay, ct); } catch { return; }
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (AutoUpload && _outbox.Count > 0) await UploadPendingAsync(ct);
                }
                catch (Exception ex) { DiagnosticsLog.Error("bugreport", "upload loop: " + ex.Message); }
                try { await _wake.WaitAsync(RetryInterval, ct); } catch { return; }
            }
        });
    }

    /// <summary>Ask the background loop to try now (new report, or network came back).</summary>
    public void Kick() { try { _wake.Release(); } catch { /* disposed */ } }

    private bool AutoUpload
    {
        get { try { return _settings().BugReports?.AutoUpload ?? true; } catch { return true; } }
    }

    /// <summary>"Send bug report": queue a manual report, then deliver it (and anything else
    /// waiting) right away, regardless of <see cref="BugReportSettings.AutoUpload"/>.</summary>
    public async Task<BugReportUploadResult> SendManualAsync(string? note, string source, CancellationToken ct = default)
    {
        DiagnosticsLog.Info("bugreport", $"manual report from {source}: {note}");
        DiagnosticsLog.Flush(1000);
        if (_outbox.Write(BugReports.Create("manual", source, note, null)) is null)
            return new BugReportUploadResult(0, 0, _outbox.Count, "could not write the report to disk");
        return await UploadPendingAsync(ct);
    }

    /// <summary>Upload every pending report, oldest first. Stops at the first retryable failure
    /// (the network is probably down; the rest would fail the same way).</summary>
    public async Task<BugReportUploadResult> UploadPendingAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            int sent = 0, dropped = 0;
            string? lastError = null;
            var endpoint = BugReportSettings.ResolveEndpoint(SafeSettings()?.BugReports?.Endpoint);
            foreach (var path in _outbox.Pending())
            {
                var report = _outbox.Read(path);
                if (report is null) { _outbox.Delete(path); dropped++; continue; }   // corrupt

                var outcome = await SendOneAsync(endpoint, report, ct);
                if (outcome.Outcome == BugReportOutcome.Sent) { _outbox.Delete(path); sent++; }
                else if (outcome.Outcome == BugReportOutcome.Dropped)
                {
                    _outbox.Delete(path); dropped++;
                    DiagnosticsLog.Error("bugreport", $"report {report.Id} rejected permanently: {outcome.Error}");
                }
                else { lastError = outcome.Error; break; }
            }
            var result = new BugReportUploadResult(sent, dropped, _outbox.Count, lastError);
            if (sent + dropped > 0 || lastError is not null)
                DiagnosticsLog.Info("bugreport", $"upload pass: sent={sent} dropped={dropped} remaining={result.Remaining}" +
                                                 (lastError is null ? "" : $" error={lastError}"));
            try { Uploaded?.Invoke(result); } catch { /* subscriber bug must not break uploads */ }
            return result;
        }
        finally { _gate.Release(); }
    }

    private KdsSettings? SafeSettings() { try { return _settings(); } catch { return null; } }

    private async Task<(BugReportOutcome Outcome, string? Error)> SendOneAsync(string endpoint, BugReport report, CancellationToken ct)
    {
        try
        {
            var bytes = BuildPayload(report, ReadLogTail(_logPath, MaxLogTailBytes), SafeSettings());
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new ByteArrayContent(bytes),
            };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            req.Headers.TryAddWithoutValidation(IngestHeader, IngestKey);
            req.Headers.TryAddWithoutValidation("User-Agent", $"LineBoard/{report.AppVersion ?? "?"}");
            using var resp = await _http.SendAsync(req, ct);
            return Classify((int)resp.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (BugReportOutcome.Queued, ex.Message); }
    }

    /// <summary>Server contract: 2xx delivered; 400/413/422 never will be (drop); anything else retry.</summary>
    public static (BugReportOutcome, string?) Classify(int status) => status switch
    {
        >= 200 and < 300 => (BugReportOutcome.Sent, null),
        400 or 413 or 422 => (BugReportOutcome.Dropped, $"HTTP {status}"),
        _ => (BugReportOutcome.Queued, $"HTTP {status}"),
    };

    /// <summary>Serialize with the log tail + redacted settings, halving the tail until it fits.</summary>
    public static byte[] BuildPayload(BugReport report, string? logTail, KdsSettings? settings, int maxBytes = MaxPayloadBytes)
    {
        report.Settings = settings is null ? null : SettingsRedactor.Redact(settings);
        report.LogTail = logTail;
        while (true)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(report, BugReportJson.Options);
            if (bytes.Length <= maxBytes) return bytes;
            if (string.IsNullOrEmpty(report.LogTail))
            {
                // Still too big without a log: trim the stack, then give up on settings.
                if (report.Exception?.Stack is { Length: > 16_000 } st) { report.Exception.Stack = st[..16_000]; continue; }
                if (report.Settings is not null) { report.Settings = null; continue; }
                if (report.Note is { Length: > 2000 } n) { report.Note = n[..2000]; continue; }
                return bytes;   // let the server answer 413; the report is then dropped
            }
            var t = report.LogTail;
            report.LogTail = t.Length < 64 ? null : "[...]" + t[(t.Length / 2)..];
        }
    }

    /// <summary>Last <paramref name="maxBytes"/> of the log, from a line boundary. Shares the file
    /// with the log pump, which appends and trims it concurrently.</summary>
    public static string? ReadLogTail(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[fs.Length - start];
            int read = 0;
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n == 0) break;
                read += n;
            }
            int from = 0;
            if (start > 0)
            {
                while (from < read && buf[from] != (byte)'\n') from++;
                if (from < read) from++;
            }
            return Encoding.UTF8.GetString(buf, from, read - from);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { } // already disposed; nothing to cancel
        _http.Dispose();
    }
}
