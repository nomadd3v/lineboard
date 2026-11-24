using System.Text;

namespace LineBoard.Core.Services;

/// <summary>
/// Synthetic ESC/POS kitchen tickets for field diagnostics. The Settings screen fires
/// these at the local printer listener (127.0.0.1:&lt;PrinterPort&gt;) so a technician can
/// exercise the full listener → parser → render pipeline on-site — every supported tag and
/// the tricky layout cases (long/scrolling, heavy modifiers) — without any external tooling.
/// </summary>
public static class TestTickets
{
    public record Scenario(string Name, string Description, byte[] Data);

    private const byte GS = 0x1D;

    private static void Line(StringBuilder sb, string text) => sb.Append(text).Append("\r\n");

    /// <summary>Build one ticket. Each item: (qty, name, modifiers[]). Modifiers use GS B
    /// markers so the parser tags them explicitly. Extra lines (tags) go before the footer.</summary>
    private static byte[] Build(string order, string server, string dest,
        (int qty, string name, string[] mods)[] items, params string[] extra)
    {
        var sb = new StringBuilder();
        Line(sb, $"Order: {order}  Server: {server}");
        Line(sb, dest);
        Line(sb, new string('-', 40));

        var buf = new List<byte>(Encoding.ASCII.GetBytes(sb.ToString()));
        foreach (var (qty, name, mods) in items)
        {
            buf.AddRange(Encoding.ASCII.GetBytes($"{qty} {name}\r\n"));
            if (mods.Length > 0)
            {
                buf.AddRange(new byte[] { GS, (byte)'B', 1 });
                foreach (var m in mods) buf.AddRange(Encoding.ASCII.GetBytes(m + "\r\n"));
                buf.AddRange(new byte[] { GS, (byte)'B', 0 });
            }
        }

        var tail = new StringBuilder();
        foreach (var e in extra) Line(tail, e);
        Line(tail, $"Ticket: {order}");
        buf.AddRange(Encoding.ASCII.GetBytes(tail.ToString()));
        return buf.ToArray();
    }

    // POS indent-style ticket (no GS B): modifiers marked purely by indentation, with
    // price suffixes and a section header — exercises the other modifier-parsing path.
    private static byte[] BuildIndent(string order, string server, string dest)
    {
        var sb = new StringBuilder();
        Line(sb, $"Order: {order}  Server: {server}");
        Line(sb, dest);
        Line(sb, new string('-', 40));
        Line(sb, "1 Large Pizza");
        Line(sb, "       --- Whole ---");
        Line(sb, "       Pepperoni · $2.50");
        Line(sb, "       Extra Cheese · $1.00");
        Line(sb, "1 Caesar Salad");
        Line(sb, "       Dressing on Side");
        Line(sb, "Ticket: " + order);
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static IReadOnlyList<Scenario> All { get; } = new List<Scenario>
    {
        new("Sample order", "3 items, a few modifiers each",
            Build("T-1001", "Test", "Dine In - Table 1", new[]
            {
                (1, "Cheeseburger",  new[] { "Med Well", "No Pickles", "Add Bacon" }),
                (1, "Onion Rings",   new[] { "Extra Crispy", "Ranch on Side" }),
                (2, "Soft Drink",    new[] { "No Ice" }),
            })),

        new("Cook time + round", "Header badges: <cooktime 12> and <ROUND 2>",
            Build("T-1002", "Test", "Dine In - Table 5", new[]
            {
                (1, "Ribeye Steak",  new[] { "Med Rare", "Add Mushrooms" }),
                (1, "Grilled Salmon",new[] { "Lemon Butter" }),
            }, "<cooktime 12>", "<ROUND 2>")),

        new("Heavy modifiers", "Allergy ticket: 5 items x 6 modifiers (scroll + no clip)",
            Build("T-1003", "Test", "Dine In - Table 2", new[]
            {
                (1, "Grilled Chicken", new[] { "GF Confirmed", "No Seasoning", "Plain", "Allergen: Tree Nuts", "Extra Lemon", "No Cross Contamination" }),
                (1, "House Salad",     new[] { "No Dressing", "No Croutons", "No Cheese", "No Tomato", "Extra Cucumber", "Allergen: Dairy" }),
                (1, "Pasta Primavera", new[] { "GF Pasta", "No Butter", "Olive Oil Only", "No Parmesan", "Extra Veg", "Allergen: Gluten" }),
                (1, "Salmon Fillet",   new[] { "GF Confirmed", "No Seasoning", "Plain", "Allergen: Tree Nuts", "Extra Lemon", "No Cross Contamination" }),
                (1, "Veggie Burger",   new[] { "No Onion", "Add Avocado", "Sub GF Bun", "Extra Pickle", "No Mayo", "Side Salad" }),
            })),

        new("Long ticket", "12 items — exercises item scrolling / follow-focus",
            Build("T-1004", "Test", "Dine In - Table 9", Enumerable.Range(1, 12)
                .Select(i => (1, $"Menu Item {i}", new[] { $"Modifier {i}A", $"Modifier {i}B" }))
                .ToArray(), "<cooktime 25>")),

        new("Indent + prices", "Indent-style: indented modifiers, price stripping, section header",
            BuildIndent("T-1005", "Test", "Dine In - Table 7")),
    };
}
