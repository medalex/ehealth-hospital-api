using EHealth.Hospital.Data;
using EHealth.Hospital.Models;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Endpoints;

public static class AllergyEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/allergies").WithTags("Allergies")
            .RequireAuthorization(UiAccessToken.Policy);

        group.MapGet("/", async (AppDbContext db) =>
            await db.AllergyRecords.OrderByDescending(a => a.RecordedAt).ToListAsync());

        group.MapGet("/patient/{patientId}", async (string patientId, AppDbContext db) =>
            await db.AllergyRecords
                .Where(a => a.PatientId == patientId)
                .OrderByDescending(a => a.RecordedAt)
                .ToListAsync());

        group.MapPost("/", async (AllergyRecord allergy, AppDbContext db,
            IHttpClientFactory http, IConfiguration config) =>
        {
            if (!PatientDid.IsValid(allergy.PatientId))
                return Results.BadRequest(new { error = $"PatientId must be a DID {PatientDid.Prefix}<uuid>" });
            if (string.IsNullOrWhiteSpace(allergy.Substance))
                return Results.BadRequest(new { error = "Substance is required" });
            if (string.IsNullOrWhiteSpace(allergy.SnomedCode))
                return Results.BadRequest(new { error = "SnomedCode is required" });
            // The hospital is the source of what its doctors record, known by its custodian id.
            if (config[MfssiaAccessToken.CustodianConfigKey] is not { Length: > 0 } custodianId)
                return Results.Json(new { error = "The hospital has no CustodianId configured" }, statusCode: 503);

            allergy.Id = Guid.NewGuid();
            allergy.RecordedAt = DateTime.UtcNow;

            db.AllergyRecords.Add(allergy);
            await db.SaveChangesAsync();

            // Publish Turtle RDF commitment to DKG
            var ual = await PublishToDkg(allergy, custodianId, http, config);
            if (ual is not null)
            {
                allergy.DkgUal = ual;
                await db.SaveChangesAsync();
            }

            return Results.Created($"/api/allergies/{allergy.Id}", allergy);
        });

        group.MapDelete("/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var allergy = await db.AllergyRecords.FindAsync(id);
            if (allergy is null) return Results.NotFound();
            db.AllergyRecords.Remove(allergy);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    private static async Task<string?> PublishToDkg(
        AllergyRecord allergy, string custodianId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();

            // JSON-LD aligned to the rx: ontology TBox (rx:Allergy: hasPatient/hasSubstance
            // as IRIs, snomedCode literal, hasSource/hasTimestamp).
            var response = await client.PostAsJsonAsync($"{mfssiaUrl}/rdf/jsonld", new
            {
                id = $"urn:hospital:allergy:{allergy.Id}",
                type = "Allergy",
                iris = new Dictionary<string, string>
                {
                    ["hasPatient"] = allergy.PatientId,
                    ["hasSubstance"] = $"rx:{allergy.Substance}",
                    ["hasSource"] = $"urn:org:{custodianId}",
                },
                literals = new Dictionary<string, string>
                {
                    ["snomedCode"] = allergy.SnomedCode,
                    ["codeSystem"] = allergy.CodeSystem,
                },
                dateTimes = new Dictionary<string, string>
                {
                    ["hasTimestamp"] = allergy.RecordedAt.ToUniversalTime().ToString("O"),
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
