using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EHealth.Hospital;

// Access of the hospital's own application (the UI) to the /api endpoints. A doctor signs in at
// POST /auth/login with login and password (see AuthEndpoints); the API answers with a short-lived JWT access
// token (RFC 9068, ES256) that it signs itself, and the UI sends it as a bearer token with every /api request.
//   - iss = Issuer, aud = Audience, typ = at+jwt, alg = ES256, signed with the key of this API
//   - sub = the id of the doctor; the API acts in the name of that doctor only
// Kept apart from MFSSIA access tokens (see MfssiaAccessToken): another issuer, audience and key, so a token
// of one kind opens no endpoint of the other. The signing key is made at start and kept in memory only: a
// restart ends every session, and the UI signs in again.
public static class UiAccessToken
{
    public const string Scheme = "UiAccessToken";
    public const string Policy = "UiAccessToken";
    public const string Issuer = "ehealth-hospital-api";
    public const string Audience = "ehealth-hospital-app";
    public const string TtlConfigKey = "UiTokenTtlMinutes";

    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    public static void AddUiAccess(this IServiceCollection services)
    {
        var key = new UiSigningKey(new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            KeyId = Guid.NewGuid().ToString("N"),
        });
        services.AddSingleton(key);
        services.AddAuthentication().AddJwtBearer(Scheme, o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                IssuerSigningKey = key.Key,
                ValidTypes = ["at+jwt"],
                ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                ClockSkew = ClockSkew,
            };
        });
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(JwtRegisteredClaimNames.Sub));
    }

    // A token for the doctor signed in, and its lifetime in seconds.
    public static (string Token, int ExpiresIn) Issue(UiSigningKey key, Guid doctorId, string name, IConfiguration config)
    {
        var ttl = TimeSpan.FromMinutes(int.TryParse(config[TtlConfigKey], out var minutes) && minutes > 0 ? minutes : 30);
        var now = DateTime.UtcNow;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            TokenType = "at+jwt",
            IssuedAt = now,
            NotBefore = now,
            Expires = now + ttl,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = doctorId.ToString(),
                ["name"] = name,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
            },
            SigningCredentials = new SigningCredentials(key.Key, SecurityAlgorithms.EcdsaSha256),
        });
        return (token, (int)ttl.TotalSeconds);
    }

    // The id of the doctor the token was issued to.
    public static Guid DoctorId(ClaimsPrincipal user) => Guid.Parse(user.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);
}

public sealed record UiSigningKey(ECDsaSecurityKey Key);
