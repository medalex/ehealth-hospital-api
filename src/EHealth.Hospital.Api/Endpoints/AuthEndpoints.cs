using EHealth.Hospital.Data;
using EHealth.Hospital.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

// Sign-in of a doctor to the hospital's own application: POST /auth/login {login, password} gives the access
// token for the /api endpoints (see UiAccessToken). An unknown login and a wrong password get the same 401.
public static class AuthEndpoints
{
    private static readonly PasswordHasher<DoctorCredential> Hasher = new();

    // Checked when the login is unknown, so that the answer takes as long as for a known one.
    private static readonly string NoSuchPasswordHash = Hasher.HashPassword(new DoctorCredential(), Guid.NewGuid().ToString());

    public static void Map(WebApplication app)
    {
        app.MapPost("/auth/login", async (LoginRequest req, AppDbContext db, UiSigningKey key, IConfiguration config) =>
            {
                var credential = string.IsNullOrEmpty(req.Login)
                    ? null
                    : await db.DoctorCredentials.FirstOrDefaultAsync(c => c.Login == req.Login);
                var verified = Hasher.VerifyHashedPassword(credential ?? new DoctorCredential(),
                    credential?.PasswordHash ?? NoSuchPasswordHash, req.Password ?? "");
                var doctor = credential is not null && verified != PasswordVerificationResult.Failed
                    ? await db.Doctors.FindAsync(credential.DoctorId)
                    : null;
                if (doctor is null)
                    return Results.Json(new { error = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized);

                var (token, expiresIn) = UiAccessToken.Issue(key, doctor.Id, $"{doctor.FirstName} {doctor.LastName}", config);
                return Results.Ok(new
                {
                    accessToken = token,
                    tokenType = "Bearer",
                    expiresIn,
                    doctor = new { doctor.Id, doctor.FirstName, doctor.LastName },
                });
            })
            .WithTags("Sign-in");
    }

    public record LoginRequest(string? Login, string? Password);
}
