using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EHealth.Hospital.Api.Tests;

public class SourceKeyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"source-key-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static ECDsa FromJwk(PublicJwk jwk) => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = Base64Url.DecodeFromChars(jwk.X), Y = Base64Url.DecodeFromChars(jwk.Y) },
    });

    [Fact]
    public void PublicJwk_IsAnEs256KeyWithItsThumbprintAsKid()
    {
        using var key = SourceKey.Load(null);
        var jwk = key.PublicJwk();

        Assert.Equal(("EC", "P-256", "sig", "ES256"), (jwk.Kty, jwk.Crv, jwk.Use, jwk.Alg));
        var thumbprint = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $$"""{"crv":"P-256","kty":"EC","x":"{{jwk.X}}","y":"{{jwk.Y}}"}""")));
        Assert.Equal(thumbprint, jwk.Kid);
        Assert.DoesNotContain("\"d\"", JsonSerializer.Serialize(jwk));
    }

    [Fact]
    public void Signature_VerifiesWithThePublicJwk()
    {
        using var key = SourceKey.Load(null);
        using var publicKey = FromJwk(key.PublicJwk());
        var data = "nonce"u8.ToArray();

        Assert.True(publicKey.VerifyData(data, key.Sign(data), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void NoPath_EveryLoadGeneratesANewKey()
    {
        using var first = SourceKey.Load(null);
        using var second = SourceKey.Load(null);

        Assert.NotEqual(first.KeyId, second.KeyId);
    }

    [Fact]
    public void Path_KeyIsWrittenOnFirstLoadAndReadBackLater()
    {
        var path = Path.Combine(_dir, "source-key.pem");
        string keyId;
        using (var first = SourceKey.Load(path)) keyId = first.KeyId;
        using var second = SourceKey.Load(path);

        Assert.Equal(keyId, second.KeyId);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void KeyOnAnotherCurve_IsRejected()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "p384.pem");
        using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
            File.WriteAllText(path, p384.ExportPkcs8PrivateKeyPem());

        Assert.Throws<InvalidOperationException>(() => SourceKey.Load(path));
    }
}
