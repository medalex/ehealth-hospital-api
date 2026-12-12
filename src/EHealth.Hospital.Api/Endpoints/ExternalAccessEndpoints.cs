using EHealth.Hospital.Data;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

// GET /records for outside requesters (see ExternalRecords). The hospital keeps allergies; of any other
// record type it holds none here, so it states their absence.
public static class ExternalAccessEndpoints
{
    public static void Map(WebApplication app) => ExternalRecords.Map(app, async (services, type, patientId, metric, start, end) =>
    {
        if (type != "allergy") return [];

        var query = services.GetRequiredService<AppDbContext>().AllergyRecords.Where(a => a.PatientId == patientId);
        if (start is { } s) query = query.Where(a => a.RecordedAt >= s);
        if (end is { } e) query = query.Where(a => a.RecordedAt <= e);

        return (await query.ToListAsync())
            .Select(a => (a.RecordedAt, (object)new
            {
                type = "allergy",
                substance = a.Substance,
                code = a.SnomedCode,
                codeSystem = a.CodeSystem,
                recordTime = MfssiaAccessToken.Iso(a.RecordedAt),
            }))
            .ToList();
    });
}
