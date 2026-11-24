using System.Security.Cryptography;
using System.Text;

namespace LineBoard.Core.Security;

public enum ResetCodeResult { Ok, NotConfigured, Invalid, AlreadyUsed }

/// <summary>
/// "Forgot admin PIN?" support codes. A licence tool (not included in this repository) is expected to run
/// <c>LineBoard.LicenseGen reset-code --machine &lt;id&gt;</c> and reads ten characters over the
/// phone ("7K2QD-M9XHA"); typing them at the kiosk clears the admin PIN.
///
/// SCHEME AND TRADE-OFF. A real signature (the license's ECDSA P-256) is 64 bytes, about 103
/// base32 characters: nobody can read that over a phone. So the code is a TRUNCATED HMAC-SHA256
/// (50 bits, 10 Crockford base32 characters) over the machine id and the UTC hour it was issued.
/// The HMAC key is derived from the license private key (<see cref="DeriveKey"/>), so only the
/// license tool can produce it - but a symmetric verify key must ship inside the app, and the
/// key that verifies a code can also mint one. Someone who decompiles LineBoard.Core.dll can
/// therefore make reset codes. That is accepted: the person this guards against is someone at
/// the kiosk guessing, and anyone who can pull the DLL off the kiosk can just as easily edit
/// settings.json and delete the PIN hash. 50 bits behind the kiosk's lockout cannot be guessed.
///
/// A code is bound to one machine id, accepted from 12 hours before to 24 hours after its issue
/// hour on the kiosk's clock (kiosk clocks drift and get the time zone wrong), and is single-use:
/// once a code works, codes from that hour or earlier are refused.
/// </summary>
public static class AdminResetCode
{
    /// <summary>
    /// The derived reset key (base64), pasted in from <c>LineBoard.LicenseGen reset-key</c> on the
    /// machine that holds the license private key. EMPTY = support reset is not configured in this
    /// build: every code is refused with a visible message, never silently accepted.
    /// </summary>
    public const string EmbeddedKeyB64 = "";

    public static byte[] EmbeddedKey => string.IsNullOrEmpty(EmbeddedKeyB64) ? [] : Convert.FromBase64String(EmbeddedKeyB64);

    public const int HoursBefore = 12;
    public const int HoursAfter = 24;
    private const int CodeChars = 10;
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";   // Crockford: no I, L, O, U

    /// <summary>The reset key, derived one-way from the license private key (PKCS#8 bytes).</summary>
    public static byte[] DeriveKey(byte[] pkcs8PrivateKey)
        => HMACSHA256.HashData(SHA256.HashData(pkcs8PrivateKey), Encoding.ASCII.GetBytes("lineboard-admin-reset-v1"));

    public static long HourBucket(DateTime utc) => (long)Math.Floor((utc.ToUniversalTime() - DateTime.UnixEpoch).TotalHours);

    /// <summary>"XXXXX-XXXXX" for this machine and the hour of <paramref name="nowUtc"/>.</summary>
    public static string Generate(byte[] key, string machineId, DateTime nowUtc)
    {
        if (key.Length == 0) throw new InvalidOperationException("no reset key");
        var raw = Raw(key, machineId, HourBucket(nowUtc));
        return raw[..5] + "-" + raw[5..];
    }

    /// <summary>
    /// Check a code typed at the kiosk. On <see cref="ResetCodeResult.Ok"/>, <paramref name="bucket"/>
    /// is the code's issue hour; store it so the code cannot be used again.
    /// </summary>
    public static ResetCodeResult Verify(string? code, byte[] key, string machineId, DateTime nowUtc,
        long lastUsedBucket, out long bucket)
    {
        bucket = 0;
        if (key.Length == 0) return ResetCodeResult.NotConfigured;
        var typed = Normalize(code);
        if (typed.Length != CodeChars) return ResetCodeResult.Invalid;

        var now = HourBucket(nowUtc);
        var typedBytes = Encoding.ASCII.GetBytes(typed);
        bool used = false;
        // Every candidate hour is checked (no early exit), so timing says nothing about which.
        for (long b = now - HoursAfter; b <= now + HoursBefore; b++)
        {
            if (CryptographicOperations.FixedTimeEquals(typedBytes, Encoding.ASCII.GetBytes(Raw(key, machineId, b))))
            {
                if (b <= lastUsedBucket) used = true;
                else if (bucket == 0 || b > bucket) bucket = b;
            }
        }
        if (bucket != 0) return ResetCodeResult.Ok;
        return used ? ResetCodeResult.AlreadyUsed : ResetCodeResult.Invalid;
    }

    /// <summary>Upper-case, drop spaces and dashes, and read the look-alikes (O=0, I/L=1).</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        var sb = new StringBuilder();
        foreach (var ch in code.ToUpperInvariant())
        {
            var c = ch switch { 'O' => '0', 'I' or 'L' => '1', _ => ch };
            if (Alphabet.Contains(c)) sb.Append(c);
            else if (c is ' ' or '-') continue;
            else return "";   // anything else is not a code
        }
        return sb.ToString();
    }

    private static string Raw(byte[] key, string machineId, long bucket)
    {
        var mac = HMACSHA256.HashData(key,
            Encoding.ASCII.GetBytes($"lineboard-admin-reset|{machineId.Trim().ToUpperInvariant()}|{bucket}"));
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | mac[i];
        var sb = new StringBuilder(CodeChars);
        for (int i = 0; i < CodeChars; i++)
            sb.Append(Alphabet[(int)((v >> (64 - 5 * (i + 1))) & 31)]);   // the top 50 bits
        return sb.ToString();
    }

    /// <summary>The machine id as shown to the operator: 16 hex in groups of four.</summary>
    public static string GroupMachineId(string id)
        => id.Length == 16 ? $"{id[..4]}-{id[4..8]}-{id[8..12]}-{id[12..]}".ToUpperInvariant() : id.ToUpperInvariant();
}
