using EHealth.Hospital.Data;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

// GET /records for outside requesters (see ExternalRecords). The hospital keeps allergies and the lab results
// it measured; of any other record type it holds none here, so it states their absence.
public static class ExternalAccessEndpoints
{
    public static void Map(WebApplication app) => ExternalRecords.Map(app, async (services, type, patientId, metric, start, end) =>
    {
        if (type == "lab_result") return await LabResults(services, patientId, metric, start, end);
        if (type != "allergy") return [];

        var query = services.GetRequiredService<AppDbContext>().AllergyRecords.Where(a => a.PatientId == patientId);
        if (start is { } s) query = query.Where(a => a.RecordedAt >= s);
        if (end is { } e) query = query.Where(a => a.RecordedAt <= e);

        return (await query.ToListAsync())
            .Select(a => (a.RecordedAt, (object)new
            {
                id = a.Id,
                type = "allergy",
                substance = a.Substance,
                code = a.SnomedCode,
                codeSystem = a.CodeSystem,
                recordTime = MfssiaAccessToken.Iso(a.RecordedAt),
            }))
            .ToList();
    });

    private static async Task<IReadOnlyList<(DateTime Time, object Record)>> LabResults(
        IServiceProvider services, string patientId, string? metric, DateTime? start, DateTime? end)
    {
        var query = services.GetRequiredService<AppDbContext>().LabResults.Where(r => r.PatientId == patientId);
        if (metric is not null) query = query.Where(r => r.Metric == metric);
        if (start is { } s) query = query.Where(r => r.MeasuredAt >= s);
        if (end is { } e) query = query.Where(r => r.MeasuredAt <= e);

        return (await query.ToListAsync())
            .Select(r => (r.MeasuredAt, (object)new
            {
                id = r.Id,
                type = "lab_result",
                metric = r.Metric,
                value = r.Value,
                unit = r.Unit,
                loincCode = r.LoincCode,
                recordTime = MfssiaAccessToken.Iso(r.MeasuredAt),
            }))
            .ToList();
    }
}
