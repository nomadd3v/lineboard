using LineBoard.Core.Licensing;

namespace LineBoard.UI.ViewModels;

/// <summary>
/// LICENSE card on Settings > PRINTER: read-only, so a tech can read this device's
/// machine ID off a TV with a remote and get a licence issued against it. Installing a licence
/// happens on the LAN settings page (paste), never here - there is no keyboard on a TV box.
/// Read once when Settings opens (a new SettingsViewModel per open).
/// </summary>
public partial class SettingsViewModel
{
    public bool HasLicenseInfo { get; private set; }
    public string LicenseStateText { get; private set; } = "";
    public string LicenseDetailText { get; private set; } = "";
    public string MachineIdText { get; private set; } = "";
    public string LicenseHint { get; private set; } = "";

    private void LoadLicenseInfo(ILicenseService? license)
    {
        if (license is null) return;
        LicenseStatus s;
        try { s = license.Status; }
        catch { return; } // license read failed: leave the card hidden
        HasLicenseInfo = true;
        LicenseStateText = s.StateText;
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(s.Edition)) parts.Add("Edition " + s.Edition);
        if (!string.IsNullOrEmpty(s.Customer)) parts.Add(s.Customer!);
        parts.Add("Expires " + s.ExpiresText);
        if (s.DevNote is not null) parts.Add(s.DevNote);
        LicenseDetailText = string.Join("  ·  ", parts);
        MachineIdText = s.MachineId;
        var ip = LanAddress();
        var url = ip is null ? $"port {_settings.Current.WebSettingsPort} of this device" : $"http://{ip}:{_settings.Current.WebSettingsPort}/";
        LicenseHint = $"This device's ID ({s.MachineIdSource}): licenses bound to a device are issued against it. " +
                      $"To install one, open the LAN settings page ({url}) on a phone or laptop and paste it under License.";
    }

    /// <summary>
    /// The address other machines reach this one on: the source address the OS would pick for an
    /// outbound route. A UDP "connect" sends nothing. Null when there is no network.
    /// </summary>
    private static string? LanAddress()
    {
        try
        {
            using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            s.Connect("10.255.255.255", 9);
            return (s.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString() is { } a && a != "0.0.0.0" ? a : null;
        }
        catch { return null; } // no route / no network: no LAN address to show
    }
}
