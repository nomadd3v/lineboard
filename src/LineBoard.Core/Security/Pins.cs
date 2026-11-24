using System.Security.Cryptography;
using System.Text;

namespace LineBoard.Core.Security;

/// <summary>
/// Salted PIN hashing. Settings store "pbkdf2-sha256$iterations$salt$hash", never the PIN.
///
/// Honest limit: a 4-6 digit PIN has at most a million values, so anyone who can read
/// settings.json could brute-force the hash offline in minutes whatever the iteration count.
/// The hash keeps the PIN off disk and out of logs and screens; the real protection over the
/// network is the per-IP lockout (<see cref="PinRateLimiter"/>).
/// </summary>
public static class PinHasher
{
    public const int MinLength = 4;
    public const int MaxLength = 6;
    private const int Iterations = 60_000;   // ~50 ms on the Celeron J3455 kiosks; login only
    private const string Scheme = "pbkdf2-sha256";

    /// <summary>4-6 ASCII digits, nothing else.</summary>
    public static bool IsValidPin(string? pin)
        => pin is { Length: >= MinLength and <= MaxLength } && pin.All(c => c is >= '0' and <= '9');

    public static string Hash(string pin)
    {
        if (!IsValidPin(pin)) throw new ArgumentException("PIN must be 4-6 digits", nameof(pin));
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Constant-time check of a PIN against a stored hash. False for any malformed input.</summary>
    public static bool Verify(string? pin, string? stored)
    {
        if (string.IsNullOrEmpty(pin) || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme) return false;
        if (!int.TryParse(parts[1], out var iterations) || iterations is < 1000 or > 5_000_000) return false;
        byte[] salt, expected;
        try { salt = Convert.FromBase64String(parts[2]); expected = Convert.FromBase64String(parts[3]); }
        catch { return false; }
        if (expected.Length != 32) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool IsSet(string? stored) => !string.IsNullOrEmpty(stored);
}

/// <summary>
/// Per-key (per-IP) brute-force guard. Five wrong tries lock the key out for 30 s; each lockout
/// after that doubles (30 s, 1 min, 2 min ... capped at 15 min). A right PIN clears the key, and a
/// key that stays quiet for an hour starts again from zero. Pure: the clock is injected so the
/// schedule is tested without sleeping.
/// </summary>
public sealed class PinRateLimiter
{
    public const int FreeTries = 5;
    public static readonly TimeSpan FirstLockout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxLockout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Forget = TimeSpan.FromHours(1);

    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public int Failures;
        public int Lockouts;
        public DateTime LockedUntil;
        public DateTime LastSeen;
    }

    public PinRateLimiter(Func<DateTime>? clock = null) => _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>True (with the time left) while <paramref name="key"/> is locked out.</summary>
    public bool IsLockedOut(string key, out TimeSpan remaining)
    {
        lock (_gate)
        {
            remaining = TimeSpan.Zero;
            if (!_entries.TryGetValue(key, out var e)) return false;
            var now = _clock();
            if (e.LockedUntil > now) { remaining = e.LockedUntil - now; return true; }
            return false;
        }
    }

    /// <summary>Count a wrong try. Returns the lockout it triggered (zero when none).</summary>
    public TimeSpan RecordFailure(string key)
    {
        lock (_gate)
        {
            var now = _clock();
            if (!_entries.TryGetValue(key, out var e) || now - e.LastSeen > Forget)
                _entries[key] = e = new Entry();
            e.LastSeen = now;
            e.Failures++;
            if (e.Failures < FreeTries) return TimeSpan.Zero;

            var seconds = FirstLockout.TotalSeconds * Math.Pow(2, Math.Min(e.Lockouts, 10));
            var lockout = TimeSpan.FromSeconds(Math.Min(seconds, MaxLockout.TotalSeconds));
            e.Lockouts++;
            e.Failures = 0;
            e.LockedUntil = now + lockout;
            if (_entries.Count > 4096) Prune(now);
            return lockout;
        }
    }

    public void RecordSuccess(string key)
    {
        lock (_gate) _entries.Remove(key);
    }

    private void Prune(DateTime now)
    {
        foreach (var k in _entries.Where(kv => now - kv.Value.LastSeen > Forget && kv.Value.LockedUntil < now)
                                  .Select(kv => kv.Key).ToList())
            _entries.Remove(k);
    }
}

/// <summary>
/// Signed session tokens for the LAN pages (board and admin). Stateless: a token is a random
/// nonce plus its issue time, MACed with a per-KDS secret over the scope, a revocation epoch and
/// the CURRENT PIN hash. So a token survives a KDS restart, and dies the moment the PIN changes
/// (a new hash, freshly salted even for the same digits) or the epoch moves (the board was
/// turned off). Nothing is kept per session, so there is nothing to clean up.
/// </summary>
public static class WebSessionTokens
{
    public static string Issue(byte[] secret, string scope, string epoch, string pinHash, DateTime nowUtc)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var issued = BitConverter.GetBytes(nowUtc.Ticks);
        var body = nonce.Concat(issued).ToArray();
        return B64Url(body) + "." + B64Url(Mac(secret, scope, epoch, pinHash, body));
    }

    /// <summary>
    /// True when <paramref name="token"/> was issued by this KDS for this scope, epoch and PIN
    /// hash, and (when <paramref name="maxAge"/> is set) is not older than that.
    /// </summary>
    public static bool Validate(string? token, byte[] secret, string scope, string epoch, string pinHash,
        DateTime nowUtc, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrEmpty(token) || secret.Length == 0) return false;
        var parts = token.Split('.');
        if (parts.Length != 2) return false;
        byte[] body, mac;
        try { body = FromB64Url(parts[0]); mac = FromB64Url(parts[1]); }
        catch { return false; }
        if (body.Length != 24) return false;
        if (!CryptographicOperations.FixedTimeEquals(mac, Mac(secret, scope, epoch, pinHash, body))) return false;
        if (maxAge is { } age)
        {
            var issued = new DateTime(BitConverter.ToInt64(body, 16), DateTimeKind.Utc);
            if (nowUtc - issued > age || issued - nowUtc > TimeSpan.FromMinutes(5)) return false;
        }
        return true;
    }

    private static byte[] Mac(byte[] secret, string scope, string epoch, string pinHash, byte[] body)
    {
        var head = Encoding.UTF8.GetBytes($"lineboard-session|{scope}|{epoch}|{pinHash}|");
        return HMACSHA256.HashData(secret, head.Concat(body).ToArray());
    }

    internal static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromB64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    /// <summary>
    /// The per-KDS secret behind every session token: 32 random bytes in web-session.key beside
    /// settings.json, created on first use. Deliberately NOT in settings.json, so it never rides
    /// a settings snapshot, a backup or the browser board's sanitized settings. Deleting the
    /// file signs every browser out.
    /// </summary>
    public static byte[] LoadOrCreateSecret(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var existing = Convert.FromBase64String(File.ReadAllText(path).Trim());
                if (existing.Length >= 32) return existing;
            }
        }
        catch { /* unreadable or corrupt: replace it (signs everyone out, which is safe) */ }

        var secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Convert.ToBase64String(secret));
        }
        catch { /* in-memory only: tokens just won't survive a restart */ }
        return secret;
    }
}
