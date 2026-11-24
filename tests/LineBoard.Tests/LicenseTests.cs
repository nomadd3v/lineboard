using System.Security.Cryptography;
using LineBoard.Core.Licensing;

namespace LineBoard.Tests;

/// <summary>
/// License verification is security-critical: the whole point is that a license can't be forged
/// or tampered without the vendor private key, and that ANY failure denies (never silently grants).
/// </summary>
public class LicenseTests
{
    private static readonly DateOnly Today = new(2026, 7, 3);

    // Fresh keypair per call; returns a signer bound to its own public key.
    private static (Func<License, string> sign, string pub) NewKey()
    {
        var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo());
        string Sign(License lic)
        {
            var payload = LicenseCodec.PayloadBytes(lic);
            var sig = ec.SignData(payload, HashAlgorithmName.SHA256);
            return LicenseCodec.ToB64Url(payload) + "." + LicenseCodec.ToB64Url(sig);
        }
        return (Sign, pub);
    }

    // ── Affirmative success is the ONLY path that grants a license ──────────────
    [Fact]
    public void Valid_PerpetualLicense_IsLicensed()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today });
        var info = LicenseVerifier.Verify(token, pub, Today);

        Assert.Equal(LicenseState.Licensed, info.State);
        Assert.True(info.Ok);
        Assert.Equal("", info.Watermark);          // no watermark only when licensed
        Assert.Equal("Acme", info.Customer);
    }

    [Fact]
    public void Valid_FutureExpiry_IsLicensed()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today, Expires = Today.AddDays(90) });
        Assert.True(LicenseVerifier.Verify(token, pub, Today).Ok);
    }

    // ── DEFAULT-DENY: every failure mode must NOT be Ok ─────────────────────────
    [Fact]
    public void Missing_License_Denies()
    {
        foreach (var t in new[] { null, "", "   " })
        {
            var info = LicenseVerifier.Verify(t, NewKey().pub, Today);
            Assert.False(info.Ok);
            Assert.Equal(LicenseState.Unlicensed, info.State);
            Assert.NotEqual("", info.Watermark);
        }
    }

    [Fact]
    public void Tampered_Payload_Denies()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today });
        // Flip a character in the payload segment — signature must no longer validate.
        var parts = token.Split('.');
        var chars = parts[0].ToCharArray();
        chars[5] = chars[5] == 'A' ? 'B' : 'A';
        var tampered = new string(chars) + "." + parts[1];

        var info = LicenseVerifier.Verify(tampered, pub, Today);
        Assert.False(info.Ok);                      // the landmine: a tamper must never pass
    }

    [Fact]
    public void SignedByDifferentKey_Denies()
    {
        var (sign, _) = NewKey();                    // signed by key A
        var (_, otherPub) = NewKey();                // verified against key B
        var token = sign(new License { Customer = "Acme", Issued = Today });

        var info = LicenseVerifier.Verify(token, otherPub, Today);
        Assert.Equal(LicenseState.Invalid, info.State);
        Assert.False(info.Ok);
    }

    [Fact]
    public void Malformed_Token_Denies()
    {
        var pub = NewKey().pub;
        Assert.False(LicenseVerifier.Verify("no-dot-here", pub, Today).Ok);
        Assert.False(LicenseVerifier.Verify("a.b.c", pub, Today).Ok);
        Assert.False(LicenseVerifier.Verify("!!!.@@@", pub, Today).Ok);
    }

    // ── Expiry ──────────────────────────────────────────────────────────────────
    [Fact]
    public void Expired_WithinGrace_Watermarks_ButNotBlocked()
    {
        var (sign, pub) = NewKey();
        var exp = Today.AddDays(-3);          // expired 3 days ago, 14-day grace
        var token = sign(new License { Customer = "Acme", Issued = Today.AddDays(-30), Expires = exp, GraceDays = 14 });

        var info = LicenseVerifier.Verify(token, pub, Today);
        Assert.Equal(LicenseState.Expired, info.State);
        Assert.False(info.Ok);
        Assert.False(info.Blocked);           // still in grace — display keeps working
        Assert.Contains(exp.ToString("yyyy-MM-dd"), info.Watermark);
    }

    [Fact]
    public void Expired_PastGrace_Blocks()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today.AddDays(-60), Expires = Today.AddDays(-20), GraceDays = 14 });

        var info = LicenseVerifier.Verify(token, pub, Today);
        Assert.Equal(LicenseState.Expired, info.State);
        Assert.False(info.Ok);
        Assert.True(info.Blocked);            // 20 days > 14-day grace -> locked
    }

    [Fact]
    public void Expired_GraceBoundary_IsInclusive()
    {
        var (sign, pub) = NewKey();
        var exp = Today.AddDays(-14);         // grace = 14, so block date is exactly Today
        var token = sign(new License { Customer = "Acme", Issued = Today.AddDays(-30), Expires = exp, GraceDays = 14 });

        Assert.False(LicenseVerifier.Verify(token, pub, Today).Blocked);              // last grace day
        Assert.True(LicenseVerifier.Verify(token, pub, Today.AddDays(1)).Blocked);    // block the next day
    }

    [Fact]
    public void Licensed_IsNeverBlocked()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today, Expires = Today.AddDays(90), GraceDays = 14 });
        var info = LicenseVerifier.Verify(token, pub, Today);
        Assert.True(info.Ok);
        Assert.False(info.Blocked);
    }

    [Fact]
    public void Expiry_IsInclusive_OfTheExpiryDay()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today, Expires = Today });
        Assert.True(LicenseVerifier.Verify(token, pub, Today).Ok);          // still valid ON the day
        Assert.False(LicenseVerifier.Verify(token, pub, Today.AddDays(1)).Ok); // expired the next day
    }

    // ── Optional device binding ─────────────────────────────────────────────────
    [Fact]
    public void MachineBinding_MatchingFingerprint_IsLicensed()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today, MachineId = LicenseCodec.MachineFingerprint() });
        Assert.True(LicenseVerifier.Verify(token, pub, Today).Ok);
    }

    [Fact]
    public void MachineBinding_WrongFingerprint_Denies()
    {
        var (sign, pub) = NewKey();
        var token = sign(new License { Customer = "Acme", Issued = Today, MachineId = "deadbeefdeadbeef" });
        var info = LicenseVerifier.Verify(token, pub, Today);
        Assert.Equal(LicenseState.MachineMismatch, info.State);
        Assert.False(info.Ok);
    }

    // ── Guard against the placeholder public key ever shipping ──────────────────
    [Fact]
    public void EmbeddedPublicKey_IsRealAndRejectsGarbage()
    {
        // The embedded key must import as a real ECDSA SPKI (the "_REPLACE_" placeholder is not
        // valid base64, so this fails loudly if the key was never filled in) ...
        using var ec = ECDsa.Create();
        var ex = Record.Exception(() =>
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicenseService.PublicKeyB64), out _));
        Assert.Null(ex);

        // ... and default-deny holds against it for a garbage token.
        Assert.False(LicenseVerifier.Verify("garbage.token", LicenseService.PublicKeyB64, Today).Ok);
    }
}
