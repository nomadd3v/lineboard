using System.Text;
using LineBoard.Core.Services;

namespace LineBoard.Tests;

/// <summary>
/// Robustness + correctness for EscPosParser — the field-critical path: every raw ticket
/// from the POS spooler hits Parse(). It must never throw, whatever bytes arrive.
/// </summary>
public class ParserFuzzTests
{
    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    // Byte-faithful (0x00-0xFF) — matches how EscPosParser reads bytes via (char)b.
    // Needed for the middle-dot price separator '·' (0xB7), which is NOT ASCII.
    private static byte[] Latin1(string s) => Encoding.Latin1.GetBytes(s);

    // ── Never throws on garbage ────────────────────────────────────────────────
    public static IEnumerable<object[]> Garbage()
    {
        yield return new object[] { Array.Empty<byte>() };
        yield return new object[] { new byte[] { 0 } };
        yield return new object[] { new byte[1024] };                       // all zeros
        yield return new object[] { Enumerable.Repeat((byte)0xFF, 1024).ToArray() };
        yield return new object[] { new byte[] { 0x1B } };                  // dangling ESC
        yield return new object[] { new byte[] { 0x1D } };                  // dangling GS
        yield return new object[] { new byte[] { 0x1B, 0x40 } };            // truncated ESC seq
        yield return new object[] { new byte[] { 0x1D, (byte)'B' } };       // truncated GS B
        yield return new object[] { Ascii("no structure at all just text") };
        yield return new object[] { Ascii("Order:") };                      // header, no server
        yield return new object[] { Ascii("Order: 1 Server: X\r\n999999999 x\r\n") };
    }

    [Theory]
    [MemberData(nameof(Garbage))]
    public void Parse_NeverThrows_OnGarbage(byte[] data)
    {
        var ex = Record.Exception(() => EscPosParser.Parse(data));
        Assert.Null(ex);            // no exception, whatever it returns
    }

    [Fact]
    public void Parse_HugeInput_DoesNotThrow()
    {
        var sb = new StringBuilder("Order: 900  Server: Stress\r\n");
        for (int i = 0; i < 5000; i++) sb.Append($"{i % 9 + 1} Item{i}\r\n      mod{i}\r\n");
        var ex = Record.Exception(() => EscPosParser.Parse(Ascii(sb.ToString())));
        Assert.Null(ex);
    }

    // ── Caps on adversarial input (the one-ticket DoS: a ~1 MB line without a newline
    //    hung a wrapping TextBlock on the UI thread permanently). The parser must cap
    //    line length so no monster string ever reaches the display. ──────────────────
    [Fact]
    public void Parse_MillionCharLine_TruncatesNameAndCompletesFast()
    {
        var raw = "Order: 1  Server: X\r\n1  " + new string('Z', 1_000_000) + "\r\n";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var order = EscPosParser.Parse(Ascii(raw));
        sw.Stop();

        Assert.NotNull(order);
        Assert.Single(order!.Items);
        Assert.True(order.Items[0].Name.Length <= 256,
            $"item name should be capped, was {order.Items[0].Name.Length}");
        Assert.True(sw.ElapsedMilliseconds < 500, $"parse should be fast, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void Parse_MillionCharServerName_IsCapped()
    {
        // ServerName derives from the header line, so the line cap must bound it too (it feeds a
        // TextBlock). A huge order NUMBER instead would truncate the line before "Server:" and fail
        // to parse (null) — also safe; here we keep the order # small so it parses with a capped server.
        var raw = "Order: 42  Server: " + new string('S', 500_000) + "\r\n1 Fries\r\n";
        var order = EscPosParser.Parse(Ascii(raw));
        Assert.NotNull(order);
        Assert.Equal("42", order!.OrderNumber);
        Assert.True((order.ServerName?.Length ?? 0) <= 256, $"server name should be capped, was {order.ServerName?.Length}");
    }

    [Fact]
    public void Parse_RunawayItemCount_IsCapped()
    {
        var sb = new StringBuilder("Order: 7  Server: Flood\r\n");
        for (int i = 0; i < 20_000; i++) sb.Append($"1 Item{i}\r\n");
        var order = EscPosParser.Parse(Ascii(sb.ToString()));
        Assert.NotNull(order);
        Assert.True(order!.Items.Count <= 1000, $"items should be capped, was {order.Items.Count}");
    }

    [Fact]
    public void Parse_FloodOfNewlines_IsBoundedAndDoesNotThrow()
    {
        var raw = "Order: 1  Server: X\r\n" + new string('\n', 500_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Record.Exception(() => EscPosParser.Parse(Ascii(raw)));
        sw.Stop();
        Assert.Null(ex);
        Assert.True(sw.ElapsedMilliseconds < 500, $"parse should be fast, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void Parse_ReDoS_InteriorWhitespaceModifier_CompletesFast()
    {
        // Modifier line with a long interior-whitespace run and NO middle-dot: the old price-strip
        // regex backtracked O(n^2) here (measured 50k spaces = 33s = a full listener lockup). The
        // fast-path (skip regex when no '·') plus the line cap must make this near-instant.
        var raw = "Order: 1  Server: X\r\n1 Item\r\n    a" + new string(' ', 100_000) + "b\r\n";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var order = EscPosParser.Parse(Latin1(raw));
        sw.Stop();
        Assert.NotNull(order);
        Assert.True(sw.ElapsedMilliseconds < 500, $"parse should be fast, took {sw.ElapsedMilliseconds}ms");
    }

    // ── Correctness: Indent-style (indentation modifiers, no GS B, price suffix) ─
    [Fact]
    public void Parse_IndentStyle_IndentModifiers_StripsPrice()
    {
        var raw = "Order: 500  Server: Bob\r\n" +
                  "Table 5\r\n" +
                  "1 Pizza\r\n" +
                  "       Pepperoni · $2.50\r\n" +     // indent 7 + price
                  "       Extra Cheese · $1.00\r\n" +
                  "2 Wings\r\n";
        var order = EscPosParser.Parse(Latin1(raw));   // 0xB7 middle-dot preserved

        Assert.NotNull(order);
        Assert.Equal("500", order!.OrderNumber);
        Assert.Equal("Bob", order.ServerName);
        Assert.Equal(2, order.Items.Count);
        Assert.Equal("Pizza", order.Items[0].Name);
        Assert.Contains("Pepperoni", order.Items[0].Modifiers);
        Assert.DoesNotContain("$", order.Items[0].Modifiers!);      // price stripped
        Assert.DoesNotContain("2.50", order.Items[0].Modifiers!);
    }

    // ── Correctness: '=' FIRE banner skipped, dash header kept ──────────────────
    [Fact]
    public void Parse_SkipsEqualsBanner_KeepsDashHeader()
    {
        var raw = "Order: 600  Server: Amy\r\n" +
                  "==============\r\n" +                 // FIRE banner — skipped
                  "1 Combo\r\n" +
                  "    --- Whole ---\r\n" +              // section header — kept
                  "    no salt\r\n";
        var order = EscPosParser.Parse(Ascii(raw));

        Assert.NotNull(order);
        Assert.Single(order!.Items);
        Assert.Contains("--- Whole ---", order.Items[0].Modifiers);
        Assert.Contains("no salt", order.Items[0].Modifiers);
    }

    // ── Correctness: GS B explicit modifier markers ─────────────────────────────
    [Fact]
    public void Parse_GsB_Modifiers()
    {
        var bytes = new List<byte>();
        bytes.AddRange(Ascii("Order: 700  Server: Cy\r\n"));
        bytes.AddRange(Ascii("1 Burger\r\n"));
        bytes.AddRange(new byte[] { 0x1D, (byte)'B', 1 });   // GS B on
        bytes.AddRange(Ascii("no onion\r\n"));
        bytes.AddRange(new byte[] { 0x1D, (byte)'B', 0 });   // GS B off
        var order = EscPosParser.Parse(bytes.ToArray());

        Assert.NotNull(order);
        Assert.Equal("Burger", order!.Items[0].Name);
        Assert.Contains("no onion", order.Items[0].Modifiers);
    }

    // Every built-in diagnostic test ticket must parse into a valid order with items.
    [Fact]
    public void TestTickets_AllScenarios_ParseWithItems()
    {
        foreach (var s in TestTickets.All)
        {
            var order = EscPosParser.Parse(s.Data);
            Assert.NotNull(order);
            Assert.NotEmpty(order!.Items);
        }
    }

    // The diagnostic tickets exercise the tag surface: cook time, round, and one-per-line
    // modifiers all survive the round-trip through the real parser.
    [Fact]
    public void TestTickets_CookTimeAndRound_Parse()
    {
        var cook = TestTickets.All.First(s => s.Name == "Cook time + round");
        var order = EscPosParser.Parse(cook.Data)!;
        Assert.Equal(12, order.CookTimeMinutes);
        Assert.Equal(2, order.RoundNumber);
        Assert.Equal(new[] { "Med Rare", "Add Mushrooms" }, order.Items[0].ModifierList);
    }

    // Distinct short modifiers in one GS B block must stay on separate lines (one per
    // ModifierList entry) — they used to get false-merged onto a single line.
    [Fact]
    public void Parse_GsB_MultipleModifiers_OnePerLine()
    {
        var bytes = new List<byte>();
        bytes.AddRange(Ascii("Order: 701  Server: Cy\r\n"));
        bytes.AddRange(Ascii("1 Ribeye Steak\r\n"));
        bytes.AddRange(new byte[] { 0x1D, (byte)'B', 1 });
        bytes.AddRange(Ascii("Med Rare\r\n"));
        bytes.AddRange(Ascii("Add Mushrooms\r\n"));
        bytes.AddRange(Ascii("No Salt\r\n"));
        bytes.AddRange(new byte[] { 0x1D, (byte)'B', 0 });
        var order = EscPosParser.Parse(bytes.ToArray());

        Assert.NotNull(order);
        var mods = order!.Items[0].ModifierList;
        Assert.Equal(new[] { "Med Rare", "Add Mushrooms", "No Salt" }, mods);
    }

    // ── Every real capture on this machine parses without throwing ──────────────
    [Fact]
    public void Parse_AllRealCaptures_NeverThrow()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LineBoard", "captures");
        if (!Directory.Exists(dir)) return;   // nothing to sweep on a clean box

        var files = Directory.GetFiles(dir, "ticket_*.bin");
        int parsed = 0, threw = 0;
        foreach (var f in files)
        {
            try
            {
                var order = EscPosParser.Parse(File.ReadAllBytes(f));
                if (order != null) parsed++;
            }
            catch { threw++; }
        }

        Assert.Equal(0, threw);               // HARD: not one capture may throw
        Assert.True(files.Length == 0 || parsed > 0, "expected at least some captures to parse");
    }
}
