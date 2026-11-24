using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LineBoard.Core.Licensing;

/// <summary>
/// A license payload. Signed by the vendor's private key (offline, ECDSA P-256) and verified
/// in-app with the embedded public key. Kept deliberately small.
/// </summary>
public sealed record License
{
    public string Customer { get; init; } = "";
    public DateOnly Issued { get; init; }
    /// <summary>Null = perpetual. Otherwise the app watermarks once the date has passed.</summary>
    public DateOnly? Expires { get; init; }
    /// <summary>
    /// Days after <see cref="Expires"/> during which the app only watermarks (grace) before it
    /// blocks the display. Signed here so it's vendor-controlled per license and tamper-proof.
    /// </summary>
    public int GraceDays { get; init; }
    /// <summary>Optional device binding (a <see cref="LicenseCodec.MachineFingerprint()"/>). Null = any device.</summary>
    public string? MachineId { get; init; }
    public string Edition { get; init; } = "beta";
}

/// <summary>
/// Shared encode/decode used by BOTH the in-app verifier and the vendor keygen tool, so the
/// exact same bytes are signed and verified — never re-serialize a parsed object to reconstruct
/// "the bytes to sign" (JSON ordering/whitespace would drift and break verification).
/// </summary>
public static class LicenseCodec
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>Canonical UTF-8 JSON bytes for a license — this is what gets signed and verified.</summary>
    public static byte[] PayloadBytes(License license)
        => JsonSerializer.SerializeToUtf8Bytes(license, Json);

    public static License? FromPayload(byte[] payload)
        => JsonSerializer.Deserialize<License>(payload, Json);

    public static string ToB64Url(byte[] b)
        => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64Url(string s)
    {
        string t = s.Replace('-', '+').Replace('_', '/');
        t += (t.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(t);
    }

    /// <summary>
    /// Per-device identity for heads where the machine name is useless (Android: every device
    /// reports the same name). The Android head sets this in AndroidBootstrap, before anything
    /// reads the fingerprint, to <c>Settings.Secure.ANDROID_ID</c> (or a persisted random install
    /// id when that is missing). The provider should cache its own answer. Null, or a provider
    /// returning null/empty, means "use the machine name", which is what Windows always does, so
    /// every existing machine-bound Windows licence (Windows kiosks included) keeps verifying.
    /// </summary>
    public static Func<string?>? DeviceIdProvider { get; set; }

    /// <summary>Where the current fingerprint comes from, for the Settings / LAN licence card.</summary>
    public static string MachineFingerprintSource => DeviceId() is null ? "machine name" : "device id";

    /// <summary>
    /// A stable-per-install device id: 16 upper-case hex characters. Windows / Linux / macOS: a
    /// hash of the machine name (unchanged since the first release - existing licences depend on the
    /// exact formula). When <see cref="DeviceIdProvider"/> supplies an id (Android), a hash of that.
    /// </summary>
    public static string MachineFingerprint()
    {
        try
        {
            var id = DeviceId();
            return id is null ? FingerprintFromMachineName(Environment.MachineName) : FingerprintFromDeviceId(id);
        }
        catch { return "unknown"; }
    }

    /// <summary>The Windows formula. Pinned by a test: changing it orphans every bound licence.</summary>
    public static string FingerprintFromMachineName(string machineName)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lineboard:" + machineName)))[..16];

    /// <summary>The device-id formula (Android). A distinct prefix, so it never equals a machine-name id.</summary>
    public static string FingerprintFromDeviceId(string deviceId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lineboard:device:" + deviceId.Trim())))[..16];

    private static string? DeviceId()
    {
        try
        {
            var id = DeviceIdProvider?.Invoke()?.Trim();
            return string.IsNullOrEmpty(id) ? null : id;
        }
        catch { return null; }
    }

    /// <summary>
    /// A random id made once and kept in <paramref name="path"/>: the fallback when the platform
    /// gives no usable device id. Never the machine name (identical on every Android device).
    /// Null if the file can be neither read nor written.
    /// </summary>
    public static string? PersistedInstallId(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var cur = File.ReadAllText(path).Trim();
                if (cur.Length >= 16) return cur;
            }
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, id);
            return id;
        }
        catch { return null; }
    }
}
