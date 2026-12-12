using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EHealth.Hospital.Api.Tests.Helpers;
using EHealth.Hospital.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace EHealth.Hospital.Api.Tests;

public class AuthEndpointsTests : IDisposable
{
    private readonly TestFactory _factory = new();
    private readonly HttpClient _client;

    public AuthEndpointsTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    private Task<HttpResponseMessage> Login(string? login, string? password) =>
        _client.PostAsJsonAsync("/auth/login", new { login, password });

    [Fact]
    public async Task RightCredentials_GiveATokenForTheDoctor()
    {
        var response = await Login("s.chen", "demo");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Bearer", body.GetProperty("tokenType").GetString());
        Assert.Equal(30 * 60, body.GetProperty("expiresIn").GetInt32());
        Assert.Equal("Chen", body.GetProperty("doctor").GetProperty("lastName").GetString());
        var token = new JsonWebToken(body.GetProperty("accessToken").GetString());
        Assert.Equal("00000000-0000-0000-0002-000000000002", token.Subject);
        Assert.Equal(UiAccessToken.Issuer, token.Issuer);
        Assert.Equal([UiAccessToken.Audience], token.Audiences);
        Assert.Equal("at+jwt", token.Typ);
        Assert.Equal("ES256", token.Alg);
    }

    [Fact]
    public async Task WrongPassword_IsUnauthorized()
    {
        var response = await Login("s.chen", "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_credentials",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task UnknownLogin_IsUnauthorized()
    {
        var response = await Login("nobody", "demo");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MissingCredentials_AreUnauthorized()
    {
        var response = await Login(null, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void CredentialsAreKeptApartFromTheDoctor_OnePerSeededDoctor()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var credentials = db.DoctorCredentials.ToList();
        Assert.Equal(db.Doctors.Count(), credentials.Count);
        Assert.All(credentials, c => Assert.NotEqual("demo", c.PasswordHash));
    }

    [Fact]
    public async Task InternalEndpoints_WithoutToken_AreUnauthorized()
    {
        foreach (var path in new[] { "/api/doctors", "/api/allergies", "/api/prescriptions" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task InternalEndpoints_WithAForgedToken_AreUnauthorized()
    {
        var token = (await (await Login("j.wilson", "demo")).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString()!;
        var forged = token[..token.LastIndexOf('.')] + "." + Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(new byte[64]);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/doctors");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", forged);

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task InternalEndpoints_WithTheToken_Work()
    {
        var response = await _factory.CreateSignedInClient("a.turner").GetAsync("/api/doctors");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DoctorList_DoesNotCarryCredentials()
    {
        var body = await _factory.CreateSignedInClient().GetStringAsync("/api/doctors");

        Assert.DoesNotContain("passwordHash", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("j.wilson", body);
    }
}
