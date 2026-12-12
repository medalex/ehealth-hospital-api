using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EHealth.Hospital.Api.Tests;

public class MfssiaRegistrationServiceTests
{
    private const string MfssiaUrl = "http://mfssia.test/api";
    private const string Did = "did:mfssia:source:lab-a";
    private const string Name = "Lab A";

    [Fact]
    public async Task RegisterAsync_StatesDidNameAndKey_AndSignsTheNonce()
    {
        using var key = SourceKey.Load(null);
        var mfssia = new MfssiaStub();

        var kid = await MfssiaRegistrationService.RegisterAsync(new HttpClient(mfssia), MfssiaUrl, Did, Name, key);

        Assert.Equal(key.KeyId, kid);
        Assert.Equal(Did, mfssia.Did);
        Assert.Equal(Name, mfssia.Name);
        Assert.Equal(key.KeyId, mfssia.Jwk!["kid"]!.GetValue<string>());
        Assert.Null(mfssia.Jwk["d"]);
        Assert.True(mfssia.SignatureVerified);
    }

    [Fact]
    public async Task RegisterAsync_Throws_WhenMfssiaRefusesTheSignature()
    {
        using var key = SourceKey.Load(null);
        var mfssia = new MfssiaStub { Refuse = true };

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MfssiaRegistrationService.RegisterAsync(new HttpClient(mfssia), MfssiaUrl, Did, Name, key));
        Assert.Contains("C-SRC-2", e.Message);
    }

    [Fact]
    public async Task RegisterAsync_Throws_WhenMfssiaRejectsTheKey()
    {
        using var key = SourceKey.Load(null);
        var mfssia = new MfssiaStub { RejectChallenge = true };

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MfssiaRegistrationService.RegisterAsync(new HttpClient(mfssia), MfssiaUrl, Did, Name, key));
        Assert.Contains("C-SRC-1", e.Message);
    }

    // Answers like the MFSSIA registration API (responses in the { success, message, data } envelope) and
    // checks the signature of its nonce with the JWK it was given.
    private sealed class MfssiaStub : HttpMessageHandler
    {
        private const string Nonce = "0x00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        public bool Refuse { get; init; }
        public bool RejectChallenge { get; init; }
        public string? Did { get; private set; }
        public string? Name { get; private set; }
        public JsonObject? Jwk { get; private set; }
        public bool SignatureVerified { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/source-registration/challenge":
                    if (RejectChallenge)
                        return Json(HttpStatusCode.BadRequest, new { error = "invalid_registration", failedChallenge = "C-SRC-1" });
                    Did = body["did"]!.GetValue<string>();
                    Name = body["name"]!.GetValue<string>();
                    Jwk = body["jwk"]!.AsObject();
                    return Json(HttpStatusCode.Created, Envelope(new
                    {
                        challengeId = "challenge-1", challengeSet = "DataSourceRegistrationSet", nonce = Nonce,
                        kid = Jwk["kid"]!.GetValue<string>(),
                    }));

                case "/api/source-registration/response":
                    SignatureVerified = Verifies(Jwk!, Nonce, body["signature"]!.GetValue<string>());
                    var registered = SignatureVerified && !Refuse;
                    return Json(HttpStatusCode.OK, Envelope(new
                    {
                        registered, failedChallenge = registered ? null : "C-SRC-2", did = Did,
                        kid = Jwk!["kid"]!.GetValue<string>(),
                    }));

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static bool Verifies(JsonObject jwk, string nonce, string signature)
        {
            using var publicKey = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Base64Url.DecodeFromChars(jwk["x"]!.GetValue<string>()),
                    Y = Base64Url.DecodeFromChars(jwk["y"]!.GetValue<string>()),
                },
            });
            return publicKey.VerifyData(Encoding.UTF8.GetBytes(nonce), Base64Url.DecodeFromChars(signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        private static object Envelope(object data) => new { success = true, message = "OK", data };

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }
}
