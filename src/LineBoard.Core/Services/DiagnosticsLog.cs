using System.Collections.Concurrent;
using System.Text;

namespace LineBoard.Core.Services;

/// <summary>
/// Process-wide diagnostics log for a field beta: app lifecycle + crashes land here so a
/// problem on a remote kiosk can be diagnosed after the fact. Best-effort and never throws —
/// logging must never be the thing that takes down the display.
///
/// Written to <c>%APPDATA%/LineBoard/kds.log</c>, dated, and size-capped (keeps the most recent
/// ~<see cref="MaxBytes"/>) so it can't grow without bound over a multi-week beta.
///
/// Writes are QUEUED and drained by one background thread. Callers never touch the disk: the UI
/// thread, the printer listener and the DB poll loop all logged synchronously under one lock
/// before, and <see cref="Trim"/> rewrites the whole file - so on a busy or paged-out disk a log
/// line could block the display for hundreds of milliseconds. The starvation warning was itself
/// making the starvation worse (live evidence, kiosk 2026-08-27). If the queue backs up, the
/// OLDEST entries are dropped: a kitchen display must shed logging, never stall for it.
/// </summary>
public static class DiagnosticsLog
{
    private const long MaxBytes = 1_000_000;   // ~1 MB; trimmed to the last half when exceeded

    private const int MaxQueued = 2000;        // ~a minute of heavy logging; beyond this, shed

    private static readonly object Gate = new();
    private static readonly BlockingCollection<string> Queue =
        new(new ConcurrentQueue<string>(), MaxQueued);
    private static long _dropped;

    static DiagnosticsLog()
    {
        // The browser board (LineBoard.Browser) is single-threaded WebAssembly on net8: starting a
        // Thread throws PlatformNotSupportedException, which would poison this type and make
        // EVERY later log call throw TypeInitializationException - including the UI-thread crash
        // hook. In the browser there is no disk worth writing to anyway, so lines go to the
        // browser console instead (see Write).
        if (OperatingSystem.IsBrowser()) return;
        var pump = new Thread(Pump)
        {
            IsBackground = true,          // never keeps the process alive
            Name = "kds-diagnostics-log",
            Priority = ThreadPriority.BelowNormal,
        };
        pump.Start();
    }

    private static void Pump()
    {
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(LogPath, line);
                    Trim();
                }
            }
            catch { /* never crash on logging */ }
        }
    }

    public static string LogDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LineBoard");

    public static string LogPath { get; } = Path.Combine(LogDir, "kds.log");

    public static void Info(string tag, string message) => Write("INFO", tag, message);

    public static void Error(string tag, string message) => Write("ERROR", tag, message);

    /// <summary>Log an exception (with stack) under the given tag.</summary>
    public static void Error(string tag, Exception ex) => Write("ERROR", tag, ex.ToString());

    private static void Write(string level, string tag, string message)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] [{tag}] {message}{Environment.NewLine}";

            if (OperatingSystem.IsBrowser()) { Console.Write(line); return; }
            // Android: also mirror to logcat (tag DOTNET). An unrooted Fire TV runs a release build
            // that `run-as` cannot open, so logcat is the only way to read the KDS log there.
            if (OperatingSystem.IsAndroid()) Console.Write(line);

            // Never block the caller. A full queue means the disk cannot keep up; drop the oldest
            // line and carry on rather than making the display wait on I/O.
            while (!Queue.TryAdd(line))
            {
                if (!Queue.TryTake(out _)) break;
                Interlocked.Increment(ref _dropped);
            }
        }
        catch { /* never crash on logging */ }
    }

    /// <summary>How many lines were shed because the disk could not keep up (0 in normal service).</summary>
    public static long DroppedLines => Interlocked.Read(ref _dropped);

    /// <summary>Block until queued lines are on disk. For shutdown and for tests.</summary>
    public static void Flush(int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (Queue.Count > 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
        lock (Gate) { /* wait for the in-flight write to finish */ }
    }

    // Cap the file: once it passes MaxBytes, keep the most recent half (from a line boundary).
    // Only stat the file every so often - the rewrite is the expensive part, and checking its size
    // on every single line was pure overhead on a slow disk.
    private static int _sinceSizeCheck;

    private static void Trim()
    {
        try
        {
            if (++_sinceSizeCheck < 50) return;
            _sinceSizeCheck = 0;

            var info = new FileInfo(LogPath);
            if (info.Length <= MaxBytes) return;

            var bytes = File.ReadAllBytes(LogPath);
            int start = bytes.Length - (int)(MaxBytes / 2);
            while (start < bytes.Length && bytes[start] != (byte)'\n') start++;  // advance to next line
            if (start < bytes.Length) start++;
            File.WriteAllBytes(LogPath, bytes[start..]);
        }
        catch { /* best effort */ }
    }
}
