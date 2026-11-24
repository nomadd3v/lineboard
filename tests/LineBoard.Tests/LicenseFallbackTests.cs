using System.Security.Cryptography;
using LineBoard.Core.Licensing;

namespace LineBoard.Tests;

/// <summary>
/// License fallback (the owner, 2026-10-05). When the current Windows user has no %APPDATA% license,
/// the KDS also uses the install-folder backup (C:\KDS\license.key). The user's license comes
/// first, but the BEST valid result wins, so an expired per-user license can never hide a valid
/// install-folder one.
/// </summary>
public class LicenseFallbackTests
{
    private static readonly DateOnly Today = new(2026, 10, 5);
    private const string User = @"C:\Users\kiosk\AppData\Roaming\LineBoard\license.key";
    private const string Install = @"C:\KDS\license.key";

    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Pub = Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());

    private static string Sign(License lic)
    {
        var payload = LicenseCodec.PayloadBytes(lic);
        return LicenseCodec.ToB64Url(payload) + "." + LicenseCodec.ToB64Url(Key.SignData(payload, HashAlgorithmName.SHA256));
    }

    private static string Valid(string customer) => Sign(new License { Customer = customer, Issued = Today, Expires = Today.AddDays(365) });
    private static string ExpiredBlocked() => Sign(new License { Customer = "Old", Issued = Today.AddDays(-400), Expires = Today.AddDays(-30), GraceDays = 7 });
    private static string ExpiredInGrace() => Sign(new License { Customer = "Grace", Issued = Today.AddDays(-400), Expires = Today.AddDays(-2), GraceDays = 14 });

    private static (LicenseInfo Info, string? Path) Choose(params LicenseCandidate[] c) => LicenseSelector.Choose(c, Pub, Today);

    [Fact]
    public void NoUserLicense_UsesTheInstallFolderBackup()
    {
        var (info, path) = Choose(new LicenseCandidate(Install, Valid("Maya")));
        Assert.True(info.Ok);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void BothValid_TheUsersLicenseWins()
    {
        var (info, path) = Choose(new LicenseCandidate(User, Valid("User")), new LicenseCandidate(Install, Valid("Install")));
        Assert.Equal(User, path);
        Assert.Equal("User", info.Customer);
    }

    [Fact]
    public void ExpiredUserLicense_DoesNotBeatAValidInstallLicense()
    {
        var (info, path) = Choose(new LicenseCandidate(User, ExpiredBlocked()), new LicenseCandidate(Install, Valid("Install")));
        Assert.True(info.Ok);
        Assert.False(info.Blocked);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void ExpiredInGraceUserLicense_DoesNotBeatAValidInstallLicense()
    {
        var (info, path) = Choose(new LicenseCandidate(User, ExpiredInGrace()), new LicenseCandidate(Install, Valid("Install")));
        Assert.True(info.Ok);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void TamperedUserLicense_FallsBackToTheInstallLicense()
    {
        var bad = Valid("User");
        bad = bad[..^4] + (bad[^4] == 'A' ? "B" : "A") + bad[^3..];
        var (info, path) = Choose(new LicenseCandidate(User, bad), new LicenseCandidate(Install, Valid("Install")));
        Assert.True(info.Ok);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void BothExpired_GraceBeatsBlocked_SoTheDisplayKeepsRunning()
    {
        var (info, path) = Choose(new LicenseCandidate(User, ExpiredBlocked()), new LicenseCandidate(Install, ExpiredInGrace()));
        Assert.Equal(LicenseState.Expired, info.State);
        Assert.False(info.Blocked);
        Assert.Equal(Install, path);
    }

    [Fact]
    public void NoFilesAtAll_IsUnlicensed_NotGranted()
    {
        var (info, path) = Choose();
        Assert.Equal(LicenseState.Unlicensed, info.State);
        Assert.False(info.Ok);
        Assert.Null(path);
    }

    [Fact]
    public void InvalidEverywhere_StaysDenied()
    {
        var (info, _) = Choose(new LicenseCandidate(User, "garbage.token"), new LicenseCandidate(Install, ""));
        Assert.False(info.Ok);
    }

    [Fact]
    public void InstallPath_IsBesideTheExe()
        => Assert.Equal(Path.Combine(AppContext.BaseDirectory, "license.key"), LicenseService.InstallLicensePath);
}
