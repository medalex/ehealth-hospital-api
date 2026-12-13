using System.Globalization;
using EHealth.Hospital.Data;
using EHealth.Hospital.Models;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

// Lab results measured at the hospital, entered by a signed-in doctor for one patient at a time. Published to
// the DKG like the lab's results (rx:LabResult, the hospital as its source by its custodian id), so that they
// take part in the check of a prescription as the results of any lab do.
public static class LabResultEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/lab-results").WithTags("Lab Results")
            .RequireAuthorization(UiAccessToken.Policy);

        group.MapGet("/patient/{patientId}", async (string patientId, AppDbContext db) =>
            await db.LabResults
                .Where(r => r.PatientId == patientId)
                .OrderByDescending(r => r.MeasuredAt)
                .ToListAsync());

        group.MapPost("/", async (LabResult result, AppDbContext db, IHttpClientFactory http, IConfiguration config) =>
        {
            if (!PatientDid.IsValid(result.PatientId))
                return Results.BadRequest(new { error = $"PatientId must be a DID {PatientDid.Prefix}<uuid>" });
            if (string.IsNullOrWhiteSpace(result.LoincCode) || string.IsNullOrWhiteSpace(result.Metric))
                return Results.BadRequest(new { error = "LoincCode and Metric are required" });
            if (string.IsNullOrWhiteSpace(result.Unit))
                return Results.BadRequest(new { error = "Unit is required" });
            if (config[MfssiaAccessToken.CustodianConfigKey] is not { Length: > 0 } custodianId)
                return Results.Json(new { error = "The hospital has no CustodianId configured" }, statusCode: 503);

            result.Id = Guid.NewGuid();
            result.MeasuredAt = DateTime.UtcNow;
            result.LeafHash = LabResult.ComputeLeafHash(
                result.Id, result.PatientId, result.LoincCode, result.Value, result.Unit);
            result.DkgUal = null;

            db.LabResults.Add(result);
            await db.SaveChangesAsync();

            var ual = await PublishToDkg(result, custodianId, http, config);
            if (ual is not null)
            {
                result.DkgUal = ual;
                await db.SaveChangesAsync();
            }

            return Results.Created($"/api/lab-results/{result.Id}", result);
        });

        group.MapDelete("/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var result = await db.LabResults.FindAsync(id);
            if (result is null) return Results.NotFound();
            db.LabResults.Remove(result);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    // The same JSON-LD as the lab publishes (rx:LabResult: hasPatient/hasSource as IRIs, hasMetric, hasUnit,
    // leafHash, hasValue, hasTimestamp). A DKG error does not block keeping the result.
    private static async Task<string?> PublishToDkg(
        LabResult result, string custodianId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var response = await http.CreateClient().PostAsJsonAsync($"{Mfssia.BaseUrl(config)}/rdf/jsonld", new
            {
                id = $"urn:hospital:lab-result:{result.Id}",
                type = "LabResult",
                iris = new Dictionary<string, string>
                {
                    ["hasPatient"] = result.PatientId,
                    ["hasSource"] = $"urn:org:{custodianId}",
                },
                literals = new Dictionary<string, string>
                {
                    ["hasMetric"] = result.Metric,
                    ["hasUnit"] = result.Unit,
                    ["leafHash"] = result.LeafHash!,
                },
                decimals = new Dictionary<string, string>
                {
                    ["hasValue"] = result.Value.ToString(CultureInfo.InvariantCulture),
                },
                dateTimes = new Dictionary<string, string>
                {
                    ["hasTimestamp"] = result.MeasuredAt.ToUniversalTime().ToString("O"),
                },
            });

            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadFromJsonAsync<DkgResponse>();
            return json?.Data?.UAL ?? json?.UAL;
        }
        catch { return null; }
    }

    private record DkgData(string? UAL);
    private record DkgResponse(string? UAL, DkgData? Data);
}
