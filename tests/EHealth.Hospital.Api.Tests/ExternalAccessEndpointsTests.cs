using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private const string SourceDid = "did:mfssia:source:hospital";
    private const string RecordsSince = "2000-01-01T00:00:00Z";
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

    private Task<HttpResponseMessage> Get(string patientDid, string? token, string query = "", HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/records?patientDid={Uri.EscapeDataString(patientDid)}{query}");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client ?? _client).SendAsync(request);
    }

    private async Task CreateAllergy()
    {
        var response = await _factory.CreateSignedInClient().PostAsJsonAsync("/api/allergies", new AllergyRecord
        {
            PatientId = PatientId,
            Substance = "Penicillin",
            SnomedCode = "372687004",
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ValidToken_ReturnsTheRecordsOfThePatient()
    {
        await CreateAllergy();

        var response = await Get(PatientDid, Token(PatientDid), "&type=allergy");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Custodian, body.GetProperty("source").GetString());
        Assert.Equal(PatientDid, body.GetProperty("patientDid").GetString());
        Assert.Empty(body.GetProperty("absenceStatements").EnumerateArray());
        var record = Assert.Single(body.GetProperty("records").EnumerateArray());
        Assert.True(Guid.TryParse(record.GetProperty("id").GetString(), out _));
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
    public async Task OwnEndpoints_RefuseAnMfssiaToken()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/allergies");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(PatientDid));

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenOfTheOwnApplication_IsUnauthorized()
    {
        var response = await Get(PatientDid, null, client: _factory.CreateSignedInClient());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Checks a signed absence statement: its scope and its signature, verified with the public key of the
    // source over {patientDid, periodEnd, periodStart, recordType, source} in this order.
    private void AssertSignedAbsence(JsonElement statement, string recordType, string periodStart, string? periodEnd = null)
    {
        Assert.Equal(PatientDid, statement.GetProperty("patientDid").GetString());
        Assert.Equal(recordType, statement.GetProperty("recordType").GetString());
        Assert.Equal(Custodian, statement.GetProperty("source").GetString());
        Assert.Equal(periodStart, statement.GetProperty("periodStart").GetString());
        if (periodEnd is not null) Assert.Equal(periodEnd, statement.GetProperty("periodEnd").GetString());

        var key = _factory.Services.GetRequiredService<SourceKey>();
        Assert.Equal($"{SourceDid}#{key.KeyId}", statement.GetProperty("keyId").GetString());
        var content = new JsonObject
        {
            ["patientDid"] = statement.GetProperty("patientDid").GetString(),
            ["periodEnd"] = statement.GetProperty("periodEnd").GetString(),
            ["periodStart"] = statement.GetProperty("periodStart").GetString(),
            ["recordType"] = statement.GetProperty("recordType").GetString(),
            ["source"] = statement.GetProperty("source").GetString(),
        }.ToJsonString();
        var jwk = key.PublicJwk();
        using var publicKey = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Base64Url.DecodeFromChars(jwk.X), Y = Base64Url.DecodeFromChars(jwk.Y) },
        });
        Assert.True(publicKey.VerifyData(Encoding.UTF8.GetBytes(content),
            Base64Url.DecodeFromChars(statement.GetProperty("signature").GetString()),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task NoRecords_GiveASignedAbsenceStatement_SinceRecordsSince()
    {
        var body = await Body(await Get(PatientDid, Token(PatientDid), "&type=allergy"));

        Assert.Empty(body.GetProperty("records").EnumerateArray());
        AssertSignedAbsence(Assert.Single(body.GetProperty("absenceStatements").EnumerateArray()),
            "allergy", RecordsSince);
    }

    [Fact]
    public async Task NoRecordsInThePeriodAskedFor_GiveAnAbsenceStatementForThatPeriod()
    {
        await CreateAllergy();

        var body = await Body(await Get(PatientDid, Token(PatientDid),
            "&type=allergy&from=2020-01-01T00:00:00Z&to=2020-02-01T00:00:00Z"));

        Assert.Empty(body.GetProperty("records").EnumerateArray());
        AssertSignedAbsence(Assert.Single(body.GetProperty("absenceStatements").EnumerateArray()),
            "allergy", "2020-01-01T00:00:00Z", "2020-02-01T00:00:00Z");
    }

    [Fact]
    public async Task NoTypeAskedFor_GivesTheRecords_AndAnAbsenceStatementForEveryTypeNotHeld()
    {
        await CreateAllergy();

        var body = await Body(await Get(PatientDid, Token(PatientDid)));

        Assert.Equal("allergy", Assert.Single(body.GetProperty("records").EnumerateArray()).GetProperty("type").GetString());
        var statements = body.GetProperty("absenceStatements").EnumerateArray().ToList();
        Assert.Equal(3, statements.Count);
        AssertSignedAbsence(statements[0], "lab_result", RecordsSince);
        AssertSignedAbsence(statements[1], "note", RecordsSince);
        AssertSignedAbsence(statements[2], "document", RecordsSince);
    }

    [Fact]
    public async Task MetricAskedFor_GivesAnAbsenceStatementForThatMetric()
    {
        var body = await Body(await Get(PatientDid, Token(PatientDid), "&metric=HbA1c"));

        Assert.Empty(body.GetProperty("records").EnumerateArray());
        AssertSignedAbsence(Assert.Single(body.GetProperty("absenceStatements").EnumerateArray()),
            "lab_result:HbA1c", RecordsSince);
    }

    [Fact]
    public async Task UnknownType_IsABadRequest()
    {
        var response = await Get(PatientDid, Token(PatientDid), "&type=x-ray");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PeriodEndingBeforeItStarts_IsABadRequest()
    {
        var response = await Get(PatientDid, Token(PatientDid), "&from=2020-02-01&to=2020-01-01");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UnregisteredSource_GivesNoAbsenceStatement()
    {
        using var factory = new ExternalAccessFactory(registered: false);

        var body = await Body(await Get(PatientDid, Token(PatientDid), client: factory.CreateClient()));

        Assert.Empty(body.GetProperty("absenceStatements").EnumerateArray());
    }
    // The test factory with the keys of a test MFSSIA in place of its discovery document.
    // registered: the source has a SourceDid, so it signs absence statements (and tries to register at start).
    private sealed class ExternalAccessFactory(bool registered = true) : TestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(MfssiaAccessToken.CustodianConfigKey, Custodian);
            builder.UseSetting(AbsenceStatements.RecordsSinceConfigKey, RecordsSince);
            if (registered) builder.UseSetting(MfssiaRegistrationService.DidConfigKey, SourceDid);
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
