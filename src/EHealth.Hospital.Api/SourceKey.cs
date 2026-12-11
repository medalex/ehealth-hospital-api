using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace EHealth.Hospital;

// Signing key of this data source: ECDSA P-256 with SHA-256 (ES256). The source signs its absence
// statements and the registration nonce (C-SRC-2) with it; MFSSIA holds only the public part, registered
// as a JSON Web Key (C-SRC-1). The private key never leaves the service.
// SourceKeyPath set: the key is read from that file (PKCS#8 PEM) or, on first start, generated and written
// there, readable by the service user only; keep the file on a volume. Not set: a new key is generated at
// every start and registered anew, which suits a clean bring-up of the evaluation stack.
public sealed class SourceKey : IDisposable
{
    public const string PathConfigKey = "SourceKeyPath";
    public const string Algorithm = "ES256";
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private readonly ECDsa _key;
    private readonly string _x;
    private readonly string _y;

    // Key id: the JWK thumbprint (RFC 7638) of the public key.
    public string KeyId { get; }

    private SourceKey(ECDsa key)
    {
        var p = key.ExportParameters(includePrivateParameters: false);
        if (p.Curve.Oid?.Value != P256Oid)
            throw new InvalidOperationException("The source key must be an ECDSA P-256 key (ES256).");

        _key = key;
        _x = Base64Url.EncodeToString(p.Q.X);
        _y = Base64Url.EncodeToString(p.Q.Y);
        KeyId = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $$"""{"crv":"P-256","kty":"EC","x":"{{_x}}","y":"{{_y}}"}""")));
    }

    public static SourceKey FromConfig(IConfiguration config) => Load(config[PathConfigKey]);

    public static SourceKey Load(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return new SourceKey(ECDsa.Create(ECCurve.NamedCurves.nistP256));

        if (File.Exists(path))
        {
            var pem = File.ReadAllText(path);
            if (!pem.Contains("PRIVATE KEY"))
                throw new InvalidOperationException($"{path} holds no private key.");
            var key = ECDsa.Create();
            key.ImportFromPem(pem);
            return new SourceKey(key);
        }

        var created = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // CreateNew: never overwrites a key file that appeared in the meantime.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(path, options))
            writer.Write(created.ExportPkcs8PrivateKeyPem());
        return new SourceKey(created);
    }

    // The public key as a JSON Web Key (RFC 7517), as registered with MFSSIA. No private parameters.
    public PublicJwk PublicJwk() => new("EC", "P-256", _x, _y, KeyId, "sig", Algorithm);

    // ES256 signature as in JWS (RFC 7518): SHA-256, the 64-byte r||s, not DER.
    public byte[] Sign(byte[] data) =>
        _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public void Dispose() => _key.Dispose();
}

public sealed record PublicJwk(
    [property: JsonPropertyName("kty")] string Kty,
    [property: JsonPropertyName("crv")] string Crv,
    [property: JsonPropertyName("x")] string X,
    [property: JsonPropertyName("y")] string Y,
    [property: JsonPropertyName("kid")] string Kid,
    [property: JsonPropertyName("use")] string Use,
    [property: JsonPropertyName("alg")] string Alg);
