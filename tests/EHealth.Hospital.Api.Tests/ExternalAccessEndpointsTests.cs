using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using EHealth.Hospital.Api.Tests.Helpers;
using EHealth.Hospital.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace EHealth.Hospital.Api.Tests;

public class ExternalAccessEndpointsTests : IDisposable
{
    private const string Issuer = "http://mfssia.test/api";
    private const string Custodian = "hospital";
    private static readonly ECDsa MfssiaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly Guid PatientId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly string PatientDid = MfssiaAccessToken.PatientDidPrefix + PatientId;

    private readonly ExternalAccessFactory _factory = new();
    private readonly HttpClient _client;

    public ExternalAccessEndpointsTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    // An access token as MFSSIA issues it for a granted decision, signed with the test MFSSIA key.
    private static string Token(string patientDid, string audience = Custodian, string type = "at+jwt",
        DateTime? expires = null)
    {
        var exp = expires ?? DateTime.UtcNow.AddSeconds(60);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            TokenType = type,
            IssuedAt = exp.AddSeconds(-60),
            NotBefore = exp.AddSeconds(-60),
            Expires = exp,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "00000000-0000-0000-0002-000000000001",
                ["patientDid"] = patientDid,
                ["organizationId"] = "hospital-1",
                ["jti"] = $"0x{Guid.NewGuid():N}",
            },
            SigningCredentials = new SigningCredentials(
                new ECDsaSecurityKey(MfssiaKey) { KeyId = "mfssia-test" }, SecurityAlgorithms.EcdsaSha256),
        });
    }

    private Task<HttpResponseMessage> Get(string patientDid, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/allergies?patientDid={Uri.EscapeDataString(patientDid)}");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private async Task CreateAllergy()
    {
        var response = await _client.PostAsJsonAsync("/api/allergies", new AllergyRecord
        {
            PatientId = PatientId,
            Substance = "Penicillin",
            SnomedCode = "372687004",
            Source = "Test",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ValidToken_ReturnsTheRecordsOfThePatient()
    {
        await CreateAllergy();

        var response = await Get(PatientDid, Token(PatientDid));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Custodian, body.GetProperty("source").GetString());
        Assert.Equal(PatientDid, body.GetProperty("patientDid").GetString());
        var record = Assert.Single(body.GetProperty("records").EnumerateArray());
        Assert.Equal("allergy", record.GetProperty("type").GetString());
        Assert.Equal("Penicillin", record.GetProperty("substance").GetString());
        Assert.Equal("372687004", record.GetProperty("code").GetString());
    }

    [Fact]
    public async Task NoToken_IsUnauthorized()
    {
        var response = await Get(PatientDid, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenForAnotherCustodian_IsUnauthorized()
    {
        var response = await Get(PatientDid, Token(PatientDid, audience: "lab-a"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ExpiredToken_IsUnauthorized()
    {
        var response = await Get(PatientDid, Token(PatientDid, expires: DateTime.UtcNow.AddMinutes(-5)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenThatIsNotAnAccessToken_IsUnauthorized()
    {
        var response = await Get(PatientDid, Token(PatientDid, type: "JWT"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenSignedWithAnotherKey_IsUnauthorized()
    {
        var token = Token(PatientDid);
        var forged = token[..token.LastIndexOf('.')] + "." + Base64UrlEncoder.Encode(new byte[64]);

        var response = await Get(PatientDid, forged);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenForAnotherPatient_IsForbidden()
    {
        var other = MfssiaAccessToken.PatientDidPrefix + Guid.NewGuid();

        var response = await Get(PatientDid, Token(other));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TokenUsedTwice_IsForbiddenTheSecondTime()
    {
        var token = Token(PatientDid);

        Assert.Equal(HttpStatusCode.OK, (await Get(PatientDid, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(PatientDid, token)).StatusCode);
    }

    [Fact]
    public async Task OwnEndpoints_StillWorkWithoutToken()
    {
        var response = await _client.GetAsync("/api/allergies");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The test factory with the keys of a test MFSSIA in place of its discovery document.
    private sealed class ExternalAccessFactory : TestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(MfssiaAccessToken.CustodianConfigKey, Custodian);
            builder.ConfigureServices(services =>
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.Authority = null;
                    o.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    o.Configuration.SigningKeys.Add(new ECDsaSecurityKey(MfssiaKey) { KeyId = "mfssia-test" });
                }));
        }
    }
}
