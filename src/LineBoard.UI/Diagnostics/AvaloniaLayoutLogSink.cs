using Avalonia.Logging;
using LineBoard.Core.Services;

namespace LineBoard.UI.Diagnostics;

/// <summary>
/// Routes Avalonia's own layout-pass log lines ("Started layout pass. To measure: N ...",
/// "Layout pass finished in Xms") into the KDS log, so a slow frame on a low-end TV box can be read as
/// "one huge pass" vs "many passes" without a profiler. Installed by the Android head only.
/// </summary>
public sealed class AvaloniaLayoutLogSink : ILogSink
{
    /// <summary>Perf-dig switch: also mirror every per-control "Measure requested" line (floods).</summary>
    public static bool Verbose;

    /// <summary>
    /// Perf-dig switch that does not flood: per-control lines are buffered and written ONLY when
    /// the layout pass they belong to took longer than this (ms); a fast pass discards them.
    /// 0 = off. Explains "To measure: 1 ... 500 ms" without a 16 MB logcat.
    /// </summary>
    public static int SlowPassMs;
    private static readonly List<string> _buffer = new();
    private const int BufferCap = 600;

    public bool IsEnabled(LogEventLevel level, string area)
        => area == LogArea.Layout && (Verbose || SlowPassMs > 0 || level >= LogEventLevel.Information);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        => Emit(level, source, messageTemplate);

    private static void Emit(LogEventLevel level, object? source, string msg)
    {
        if (level < LogEventLevel.Information && !Verbose)
        {
            if (SlowPassMs <= 0) return;
            lock (_buffer) { if (_buffer.Count < BufferCap) _buffer.Add(DescribeAlways(source) + msg); }
            return;
        }
        DiagnosticsLog.Info("avalonia", Describe(source) + msg);
        if (SlowPassMs > 0 && msg.StartsWith("Layout pass finished in ", StringComparison.Ordinal))
        {
            List<string> lines;
            lock (_buffer) { lines = new List<string>(_buffer); _buffer.Clear(); }
            if (TimeSpan.TryParse(msg["Layout pass finished in ".Length..].Trim(), out var took) && took.TotalMilliseconds >= SlowPassMs)
            {
                var groups = lines.GroupBy(l => l).OrderByDescending(g => g.Count()).Take(30);
                DiagnosticsLog.Info("avalonia", $"slow pass {took.TotalMilliseconds:0}ms: {lines.Count} control events, top: "
                    + string.Join(" | ", groups.Select(g => $"{g.Count()}x {g.Key}")));
            }
        }
    }

    private static string DescribeAlways(object? source)
    {
        bool v = Verbose; Verbose = true;
        try { return Describe(source); } finally { Verbose = v; }
    }

    private static string Describe(object? source)
    {
        if (!Verbose || source is null) return "";
        var t = source.GetType().Name;
        if (source is Avalonia.Controls.Control c)
        {
            var dc = c.DataContext;
            var dcs = dc is LineBoard.Core.ViewModels.OrderCardViewModel card ? $"card{card.CardKey[..4]}p{card.PartIndex}{(card.IsSpacer ? "S" : "")}"
                : dc is LineBoard.Core.ViewModels.ItemLineViewModel line ? $"line{line.Index}"
                : dc?.GetType().Name ?? "-";
            return $"{t}#{c.Name ?? ""}@{dcs} ";
        }
        return t + " ";
    }

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        var msg = messageTemplate;
        foreach (var v in propertyValues)
        {
            int a = msg.IndexOf('{'); int b = a >= 0 ? msg.IndexOf('}', a) : -1;
            if (a < 0 || b < 0) break;
            msg = msg[..a] + v + msg[(b + 1)..];
        }
        Emit(level, source, msg);
    }
}
