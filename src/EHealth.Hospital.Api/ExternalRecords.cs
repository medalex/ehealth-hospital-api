using System.Text.Json.Nodes;

namespace EHealth.Hospital;

// Patient records given out to outside requesters, only with an MFSSIA access token (see MfssiaAccessToken).
// Every source answers the same request, whatever it holds:
//   GET /records?patientDid=...[&type=allergy|lab_result|note|document][&metric=...][&from=...][&to=...]
// type narrows to one record type (default: all of them), metric narrows lab_result to one metric (and implies
// type lab_result), from and to (ISO 8601) narrow the period. For every type asked for of which the source
// finds no record, the answer carries a signed absence statement (see AbsenceStatements): allergy, note,
// document, lab_result, or lab_result:<metric> when a metric was asked for. A type the source does not keep is
// one it holds no record of.
public static class ExternalRecords
{
    public static readonly string[] Types = ["allergy", "lab_result", "note", "document"];

    // The records of one type of a patient held by the source, with their times; empty for a type it does not keep.
    public delegate Task<IReadOnlyList<(DateTime Time, object Record)>> Fetch(
        IServiceProvider services, string type, Guid patientId, string? metric, DateTime? start, DateTime? end);

    // patientKnown: whether the source knows the patient (default: any patient id is accepted).
    public static void Map(WebApplication app, Fetch fetch, Func<IServiceProvider, Guid, Task<bool>>? patientKnown = null)
    {
        app.MapGet("/records", async (string patientDid, string? type, string? metric, string? from, string? to,
                HttpContext http, IConfiguration config, AbsenceStatements absence) =>
            {
                if (MfssiaAccessToken.Refuse(http, patientDid) is { } refused) return refused;
                if (type is not null && !Types.Contains(type))
                    return Results.BadRequest(new { error = "invalid_type", reason = $"type must be one of {string.Join(", ", Types)}" });
                if (metric is not null && type is not (null or "lab_result"))
                    return Results.BadRequest(new { error = "invalid_metric", reason = "metric narrows lab_result only" });
                if (!AbsenceStatements.TryPeriod(from, to, out var start, out var end, out var error))
                    return Results.BadRequest(new { error = "invalid_period", reason = error });
                if (!MfssiaAccessToken.TryPatientId(patientDid, out var patientId)
                    || (patientKnown is not null && !await patientKnown(http.RequestServices, patientId)))
                    return Results.NotFound(new { error = "unknown_patient", patientDid });

                string[] types = type is not null ? [type] : metric is not null ? ["lab_result"] : Types;
                var found = new List<(DateTime Time, object Record)>();
                var absent = new List<JsonObject>();
                foreach (var t in types)
                {
                    var records = await fetch(http.RequestServices, t, patientId, metric, start, end);
                    found.AddRange(records);
                    if (records.Count == 0)
                        absent.AddRange(absence.For(patientDid, t == "lab_result" && metric is not null ? $"lab_result:{metric}" : t, start, end));
                }

                var ordered = found.OrderByDescending(r => r.Time).Select(r => r.Record);
                return Results.Ok(MfssiaAccessToken.Response(config, patientDid, ordered, absent));
            })
            .RequireAuthorization(MfssiaAccessToken.Policy)
            .WithTags("External access (MFSSIA access token)");
    }
}
