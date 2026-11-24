namespace LineBoard.Core.ViewModels;

/// <summary>Single source of operator-facing station copy used by every skin.</summary>
public static class StationRoleLabels
{
    public static bool IsExpo(string? role) =>
        string.Equals(role?.Trim(), "Expo", StringComparison.OrdinalIgnoreCase);

    public static string Name(string? role) => IsExpo(role) ? "EXPO" : "KITCHEN";
    public static string Header(string? role) => $"STATION: {Name(role)}";
    public static string ServiceSummary(string? role, int openOrders) =>
        $"{Name(role)} • SERVICE ONLINE • {openOrders} OPEN";
}
