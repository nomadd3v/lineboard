using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LineBoard.PrinterInstaller;

public class InstallerForm : Form
{
    // ── Controls ─────────────────────────────────────────────────────────────

    private readonly TextBox _txtIp;
    private readonly TextBox _txtPort;
    private readonly TextBox _txtName;
    private readonly Button  _btnInstall;
    private readonly Button  _btnRemove;
    private readonly Label   _lblStatus;
    private readonly RichTextBox _log;

    // ── Colors ───────────────────────────────────────────────────────────────

    private static readonly Color BgDark    = Color.FromArgb(26, 26, 46);
    private static readonly Color BgPanel   = Color.FromArgb(13, 13, 30);
    private static readonly Color Accent    = Color.FromArgb(0, 170, 68);
    private static readonly Color AccentRed = Color.FromArgb(180, 40, 40);
    private static readonly Color TextLight = Color.FromArgb(220, 220, 240);
    private static readonly Color TextDim   = Color.FromArgb(150, 150, 180);

    public InstallerForm()
    {
        Text            = "LineBoard — Printer Installer";
        Size            = new Size(560, 540);
        MinimumSize     = new Size(560, 540);
        BackColor       = BgDark;
        ForeColor       = TextLight;
        Font            = new Font("Segoe UI", 11f);
        StartPosition   = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox     = false;
        // Titlebar/taskbar icon = the exe's own icon (set via <ApplicationIcon>).
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // ── Header ──────────────────────────────────────────────────────────

        var header = new Label
        {
            Text      = "LineBoard Printer Installer",
            Font      = new Font("Segoe UI", 16f, FontStyle.Bold),
            ForeColor = TextLight,
            AutoSize  = false,
            Bounds    = new Rectangle(20, 16, 520, 36),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        var sub = new Label
        {
            Text      = "Installs a RAW TCP/IP printer port so the POS can send tickets to the KDS.",
            ForeColor = TextDim,
            AutoSize  = false,
            Bounds    = new Rectangle(20, 52, 520, 22),
        };

        // ── Fields ──────────────────────────────────────────────────────────

        var fields = new Panel
        {
            BackColor = BgPanel,
            Bounds    = new Rectangle(20, 84, 516, 130),
            Padding   = new Padding(14, 10, 14, 10),
        };

        Label MakeLabel(string text, int y) => new()
        {
            Text      = text,
            ForeColor = TextDim,
            Bounds    = new Rectangle(14, y, 150, 26),
            TextAlign = ContentAlignment.MiddleLeft,
        };

        TextBox MakeBox(string value, int y, int width = 200) => new()
        {
            Text          = value,
            Bounds        = new Rectangle(170, y, width, 28),
            BackColor     = BgDark,
            ForeColor     = TextLight,
            BorderStyle   = BorderStyle.FixedSingle,
            Font          = new Font("Segoe UI", 11f),
        };

        fields.Controls.Add(MakeLabel("KDS Machine IP",  12));
        fields.Controls.Add(MakeLabel("Port",            48));
        fields.Controls.Add(MakeLabel("Printer Name",    84));

        _txtIp   = MakeBox("10.0.0.",  12, 220);
        _txtPort = MakeBox("9100",        48, 80);
        _txtName = MakeBox("LineBoard",     84, 200);

        fields.Controls.Add(_txtIp);
        fields.Controls.Add(_txtPort);
        fields.Controls.Add(_txtName);

        // ── Buttons ─────────────────────────────────────────────────────────

        _btnInstall = MakeButton("Install Printer", Accent, new Rectangle(20, 228, 200, 42));
        _btnRemove  = MakeButton("Remove Printer",  AccentRed, new Rectangle(230, 228, 200, 42));

        _btnInstall.Click += (_, _) => Run(install: true);
        _btnRemove.Click  += (_, _) => Run(install: false);

        // ── Status label ────────────────────────────────────────────────────

        _lblStatus = new Label
        {
            Text      = "Ready.",
            ForeColor = TextDim,
            AutoSize  = false,
            Bounds    = new Rectangle(20, 278, 516, 22),
        };

        // ── Log ─────────────────────────────────────────────────────────────

        _log = new RichTextBox
        {
            Bounds       = new Rectangle(20, 306, 516, 170),
            BackColor    = BgPanel,
            ForeColor    = TextLight,
            Font         = new Font("Consolas", 9.5f),
            ReadOnly     = true,
            BorderStyle  = BorderStyle.None,
            ScrollBars   = RichTextBoxScrollBars.Vertical,
        };

        Controls.AddRange([header, sub, fields, _btnInstall, _btnRemove, _lblStatus, _log]);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Button MakeButton(string text, Color bg, Rectangle bounds)
    {
        var btn = new Button
        {
            Text      = text,
            Bounds    = bounds,
            BackColor = bg,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font      = new Font("Segoe UI", 11f, FontStyle.Bold),
            Cursor    = Cursors.Hand,
        };
        btn.FlatAppearance.BorderSize = 0;
        return btn;
    }

    // ── Core install / remove logic ──────────────────────────────────────────

    private void Run(bool install)
    {
        var ip          = _txtIp.Text.Trim();
        var printerName = _txtName.Text.Trim();

        if (!int.TryParse(_txtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
        {
            Status("Invalid port number.", Color.FromArgb(220, 80, 80));
            return;
        }

        // A RAW port's host field must be a BARE address. "10.0.0.65:9100" (address AND port)
        // makes Windows try to resolve a host literally called "10.0.0.65:9100", so jobs leave
        // the queue and vanish - it looks exactly like "the POS prints but the KDS shows
        // nothing" (kitchen tablet, 2026-08-26). Split the port off rather than baking it in.
        var hostPort = System.Text.RegularExpressions.Regex.Match(ip, @"^(?<host>[^:\s]+):(?<port>\d{1,5})$");
        if (hostPort.Success && int.TryParse(hostPort.Groups["port"].Value, out int inlinePort)
            && inlinePort >= 1 && inlinePort <= 65535)
        {
            ip   = hostPort.Groups["host"].Value;
            port = inlinePort;
            _txtIp.Text   = ip;
            _txtPort.Text = port.ToString();
        }
        if (ip.Length == 0 || ip.IndexOfAny([':', ' ', '/', '\\']) >= 0)
        {
            Status("Enter the KDS address only (no port, e.g. 10.0.0.65).", Color.FromArgb(220, 80, 80));
            return;
        }

        var portName = $"KDS_{ip}";

        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(printerName))
        {
            Status("IP and printer name are required.", Color.FromArgb(220, 80, 80));
            return;
        }

        _btnInstall.Enabled = false;
        _btnRemove.Enabled  = false;
        _log.Clear();

        var script = install
            ? BuildInstallScript(ip, port, portName, printerName)
            : BuildRemoveScript(portName, printerName);

        Status(install ? "Installing..." : "Removing...", TextLight);
        Task.Run(() => RunPowerShell(script, install));
    }

    private static string BuildInstallScript(string ip, int port, string portName, string printerName)
    {
        var lines = new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "",
            $"Write-Host 'Opening firewall port {port}...'",
            $"netsh advfirewall firewall delete rule name='KDS Listener {port}' | Out-Null",
            $"netsh advfirewall firewall add rule name='KDS Listener {port}' protocol=TCP dir=in localport={port} action=allow profile=any",
            "Write-Host '  Done.'",
            "",
            $"Write-Host 'Creating printer port {portName} -> {ip}:{port}...'",
            $"$existing = Get-PrinterPort -Name '{portName}' -ErrorAction SilentlyContinue",
            $"if ($existing) {{ Remove-PrinterPort -Name '{portName}' -ErrorAction SilentlyContinue }}",
            $"Add-PrinterPort -Name '{portName}' -PrinterHostAddress '{ip}' -PortNumber {port}",
            "Write-Host '  Done.'",
            "",
            "Write-Host 'Setting RAW protocol on port...'",
            $"$wmiPort = Get-WmiObject -Class Win32_TCPIPPrinterPort -Filter \"Name='{portName}'\"",
            "$wmiPort.Protocol = 1",
            "$wmiPort.Put() | Out-Null",
            "Write-Host '  Done.'",
            "",
            "Write-Host 'Installing Generic/Text Only driver...'",
            "$driver = Get-PrinterDriver -Name 'Generic / Text Only' -ErrorAction SilentlyContinue",
            "if (-not $driver) { Add-PrinterDriver -Name 'Generic / Text Only' }",
            "Write-Host '  Done.'",
            "",
            $"Write-Host 'Creating printer {printerName}...'",
            $"$existing = Get-Printer -Name '{printerName}' -ErrorAction SilentlyContinue",
            $"if ($existing) {{ Remove-Printer -Name '{printerName}' -ErrorAction SilentlyContinue }}",
            $"Add-Printer -Name '{printerName}' -DriverName 'Generic / Text Only' -PortName '{portName}'",
            "Write-Host '  Done.'",
            "",
            $"Write-Host 'SUCCESS: Printer {printerName} installed.'",
        };
        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildRemoveScript(string portName, string printerName)
    {
        var lines = new[]
        {
            "$ErrorActionPreference = 'SilentlyContinue'",
            $"Write-Host 'Removing printer {printerName}...'",
            $"Remove-Printer -Name '{printerName}'",
            $"Write-Host 'Removing port {portName}...'",
            $"Remove-PrinterPort -Name '{portName}'",
            "Write-Host 'Done.'",
        };
        return string.Join(Environment.NewLine, lines);
    }

    private void RunPowerShell(string script, bool install)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName               = "powershell.exe",
                Arguments              = $"-NoProfile -NonInteractive -Command \"{script.Replace("\"", "\\\"")}\"",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };

            // Write script to temp file to avoid quoting issues
            var tmp = Path.Combine(Path.GetTempPath(), "kds_install.ps1");
            File.WriteAllText(tmp, script);

            psi = new ProcessStartInfo
            {
                FileName               = "powershell.exe",
                Arguments              = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{tmp}\"",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };

            using var proc = Process.Start(psi)!;

            proc.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data, TextLight); };
            proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) AppendLog(e.Data, Color.FromArgb(220, 100, 100)); };

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            proc.WaitForExit();

            bool ok = proc.ExitCode == 0;
            Invoke(() =>
            {
                Status(ok
                    ? (install ? "Printer installed successfully." : "Printer removed.")
                    : "Finished with errors — see log above.",
                    ok ? Color.FromArgb(0, 200, 80) : Color.FromArgb(220, 80, 80));
                _btnInstall.Enabled = true;
                _btnRemove.Enabled  = true;
            });
        }
        catch (Exception ex)
        {
            Invoke(() =>
            {
                AppendLog($"Exception: {ex.Message}", Color.FromArgb(220, 80, 80));
                Status("Failed — see log.", Color.FromArgb(220, 80, 80));
                _btnInstall.Enabled = true;
                _btnRemove.Enabled  = true;
            });
        }
    }

    private void Status(string text, Color color) =>
        Invoke(() => { _lblStatus.Text = text; _lblStatus.ForeColor = color; });

    private void AppendLog(string text, Color color) =>
        Invoke(() =>
        {
            _log.SelectionStart  = _log.TextLength;
            _log.SelectionLength = 0;
            _log.SelectionColor  = color;
            _log.AppendText(text + "\n");
            _log.ScrollToCaret();
        });
}
