using EHealth.Hospital.Data;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

// Allergies given out to outside requesters, only with an MFSSIA access token (see MfssiaAccessToken).
// Same contract as the Hospital mock of the agent evaluation: GET /allergies?patientDid=...
public static class ExternalAccessEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/allergies", async (string patientDid, HttpContext http, AppDbContext db, IConfiguration config) =>
            {
                if (MfssiaAccessToken.Refuse(http, patientDid) is { } refused) return refused;
                if (!MfssiaAccessToken.TryPatientId(patientDid, out var patientId))
                    return Results.NotFound(new { error = "unknown_patient", patientDid });

                var allergies = await db.AllergyRecords
                    .Where(a => a.PatientId == patientId)
                    .OrderByDescending(a => a.RecordedAt)
                    .ToListAsync();

                return Results.Ok(MfssiaAccessToken.Response(config, patientDid, allergies.Select(a => (object)new
                {
                    type = "allergy",
                    substance = a.Substance,
                    code = a.SnomedCode,
                    codeSystem = a.CodeSystem,
                    recordTime = MfssiaAccessToken.Iso(a.RecordedAt),
                })));
            })
            .RequireAuthorization(MfssiaAccessToken.Policy)
            .WithTags("External access (MFSSIA access token)");
    }
}
