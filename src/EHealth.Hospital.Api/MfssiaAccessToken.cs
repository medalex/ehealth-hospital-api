using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace EHealth.Hospital;

// Access of outside requesters (a physician of another organization, the review agent) to patient data held
// here. MFSSIA decides it (ConsentAccessSet) and hands a granted decision over as a short-lived JWT access
// token (RFC 9068, ES256) for this custodian. The external endpoints accept only such a token:
//   - signature, issuer, expiry: checked with the keys MFSSIA publishes (Authority = MfssiaIssuer, default
//     MfssiaUrl; it must equal the iss MFSSIA puts into its tokens, ACCESS_TOKEN_ISSUER)
//   - aud = CustodianId (not set: every token is refused), typ = at+jwt, alg = ES256
//   - the patientDid of the token is the patient asked for, and the token is used once (jti)
// The endpoints the organization's own applications use are not affected.
public static class MfssiaAccessToken
{
    public const string IssuerConfigKey = "MfssiaIssuer";
    public const string CustodianConfigKey = "CustodianId";
    public const string Policy = "MfssiaAccessToken";

    // Patients are known to MFSSIA by DID and kept here by id. Until patients carry a DID of their own,
    // the DID of a patient is did:mfssia:patient:<patient id>.
    public const string PatientDidPrefix = "did:mfssia:patient:";

    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    // Ids (jti) of the tokens already used, until they expire; per process.
    private static readonly ConcurrentDictionary<string, DateTime> UsedTokenIds = new();

    public static void AddMfssiaAccess(this IServiceCollection services)
    {
        services.AddAuthentication().AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IConfiguration>((o, config) =>
            {
                o.Authority = config[IssuerConfigKey] ?? Mfssia.BaseUrl(config);
                o.RequireHttpsMetadata = false; // the local stack reaches MFSSIA over http
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidAudience = config[CustodianConfigKey],
                    ValidTypes = ["at+jwt"],
                    ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                    ClockSkew = ClockSkew,
                };
            });
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClaim("patientDid")
            .RequireClaim("jti"));
    }

    // 403 when the token was issued for another patient or was used before; null when access holds.
    public static IResult? Refuse(HttpContext http, string patientDid)
    {
        var user = http.User;
        if (user.FindFirst("patientDid")?.Value != patientDid)
            return Refused("the access token is for another patient");

        var now = DateTime.UtcNow;
        var expires = long.TryParse(user.FindFirst("exp")?.Value, out var exp)
            ? DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime
            : now.AddMinutes(5);
        foreach (var (id, until) in UsedTokenIds)
            if (until < now) UsedTokenIds.TryRemove(id, out _);
        if (!UsedTokenIds.TryAdd(user.FindFirst("jti")!.Value, expires + ClockSkew))
            return Refused("the access token was already used");

        return null;
    }

    public static bool TryPatientId(string patientDid, out Guid patientId)
    {
        patientId = default;
        return patientDid.StartsWith(PatientDidPrefix, StringComparison.Ordinal)
            && Guid.TryParse(patientDid.AsSpan(PatientDidPrefix.Length), out patientId);
    }

    // The answer to an outside requester; the same shape as the source mocks of the agent evaluation.
    // Signed absence statements are not given yet.
    public static object Response(IConfiguration config, string patientDid, IEnumerable<object> records) => new
    {
        source = config[CustodianConfigKey],
        patientDid,
        respondedAt = Iso(DateTime.UtcNow),
        records,
        absenceStatements = Array.Empty<object>(),
    };

    public static string Iso(DateTime t) =>
        DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static IResult Refused(string reason) =>
        Results.Json(new { error = "access_not_granted", reason }, statusCode: StatusCodes.Status403Forbidden);
}
