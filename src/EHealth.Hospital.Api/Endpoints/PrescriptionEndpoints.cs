using EHealth.Hospital.Data;
using EHealth.Hospital.Models;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;

namespace EHealth.Hospital.Endpoints;

public static class PrescriptionEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/prescriptions").WithTags("Prescriptions")
            .RequireAuthorization(UiAccessToken.Policy);

        group.MapGet("/", async (AppDbContext db) =>
            await db.Prescriptions.OrderByDescending(p => p.CreatedAt).ToListAsync());

        group.MapGet("/patient/{patientId}", async (string patientId, AppDbContext db) =>
            await db.Prescriptions
                .Where(p => p.PatientId == patientId)
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync());

        group.MapGet("/{id:guid}", async (Guid id, AppDbContext db) =>
            await db.Prescriptions.FindAsync(id) is { } p
                ? Results.Ok(p)
                : Results.NotFound());

        group.MapDelete("/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var prescription = await db.Prescriptions.FindAsync(id);
            if (prescription is null) return Results.NotFound();
            db.Prescriptions.Remove(prescription);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // Main endpoint: create prescription → triggers ZKP proof generation
        group.MapPost("/", async (CreatePrescriptionRequest req, ClaimsPrincipal user, AppDbContext db,
            IHttpClientFactory http, IConfiguration config) =>
        {
            // The doctor is the one signed in (the access token): a doctor prescribes in their own name only.
            var doctorId = UiAccessToken.DoctorId(user);
            if (req.DoctorId != Guid.Empty && req.DoctorId != doctorId)
                return Results.Json(new { error = "A doctor prescribes in their own name only" }, statusCode: 403);

            var doctor = await db.Doctors.FindAsync(doctorId);
            if (doctor is null)
                return Results.BadRequest(new { error = "Doctor not found" });
            if (!PatientDid.IsValid(req.PatientId))
                return Results.BadRequest(new { error = $"PatientId must be a DID {PatientDid.Prefix}<uuid>" });

            // MFSSIA physician-access gate (ConsentAccessSet, ALL_MANDATORY):
            //   C-DOC-AUTH  — physician authenticated (in registry)
            //   C-DOC-AUTHZ — patient consent in DKG covers physician's organization and, as custodian, this
            //                 hospital: the prescription reads the patient's records the hospital holds
            var access = await CheckPhysicianAccess(doctorId, req.PatientId, http, config);
            if (!access.Access)
                return Results.Json(new { error = access.Reason }, statusCode: 403);

            // Fetch patient allergies from local DB
            var allergies = await db.AllergyRecords
                .Where(a => a.PatientId == req.PatientId)
                .ToListAsync();

            // Semantic-interoperability gate (terminology): an allergy coded in a lab's local
            // vocabulary cannot be matched to a governed rx concept without an rx:alignsTo axiom
            // in theory T. Resolve each non-canonical code via mfssia; a missing alignment is
            // auto-escalated to the DAO and blocks the prescription until it is voted in.
            var termConflict = await CheckTerminologyConflicts(allergies, http, config);
            if (termConflict is not null)
                return Results.Json(termConflict, statusCode: 409);

            // Fetch lab record (root + membership proofs) from the MFSSIA lab-record registry.
            var lab = await FetchLabResults(doctorId, req.PatientId, http, config);
            if (lab is null)
                return Results.Json(
                    new { error = "MFSSIA lab-record registry unavailable" },
                    statusCode: 503);

            // Semantic-interoperability gate: the two labs may report the same metric on
            // different unit scales. Normalise every measurement onto the governed scale
            // (theory T). If a unit has no numeric bridge, mfssia auto-escalates it to the
            // DAO and we block the prescription until the bridge is voted in and published.
            var conflict = await CheckLabConflicts(lab.Results, http, config);
            if (conflict is not null)
                return Results.Json(conflict, statusCode: 409);

            // Fetch ZKP public params (clinical policies) from mfssia-ehealth
            var policies = await FetchPolicies(http, config);

            // Fetch physician Merkle proof from MFSSIA registry (credential hash + siblings + pathBits + root)
            var credProof = await FetchCredentialProofFromMfssia(doctorId, http, config);
            if (credProof is null)
                return Results.Json(
                    new { error = $"Doctor {doctorId} not found in MFSSIA physician registry" },
                    statusCode: 403);

            // Fetch the patient-record Merkle proof from MFSSIA (allergy tree built from DKG,
            // leaf bound to patientId). MFSSIA is authoritative — required, no local fallback.
            var recordProof = await FetchPatientRecordProof(doctorId, req.PatientId, http, config);
            if (recordProof is null)
                return Results.Json(
                    new { error = "MFSSIA patient-record registry unavailable — cannot anchor patient allergies" },
                    statusCode: 503);

            // Fetch the committed contraindication closure proof from MFSSIA (root +
            // per-allergy membership for the prescribed drug). Required — the circuit binds
            // P2 to this root, so the prover cannot fabricate the contraindication.
            var contra = await FetchContraindicationProofs(recordProof.SubstanceIds, req.DrugId, http, config);
            if (contra is null)
                return Results.Json(
                    new { error = "MFSSIA contraindication registry unavailable" },
                    statusCode: 503);

            // Build ZKP proof request
            var proofRequest = new ZkpProveRequest(
                DoctorCredentialUal: doctor.CredentialUal ?? string.Empty,
                DoctorCredentialHash: credProof.CredentialHash,
                ValidCredentialRoot: credProof.ValidCredentialRoot,
                CredentialSiblings: credProof.Siblings,
                CredentialPathBits: credProof.PathBits,
                PatientId: req.PatientId,
                DrugIds: [req.DrugId],
                Dosages: [req.Dosage],
                // The proof's nonce is Poseidon(workflowId): one number per issuance binds the proof to
                // it. A caller may give its own; otherwise a fresh random one is taken.
                WorkflowId: req.WorkflowId ?? RandomNumberGenerator.GetInt32(1, int.MaxValue),
                PrescriptionIssuedAt: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Allergies: allergies.Select(a => a.Substance).ToArray(),
                Substances: recordProof.Substances,
                PatientRecordRoot: recordProof.PatientRecordRoot,
                RefLeaf: recordProof.RefLeaf,
                RefSiblings: recordProof.RefSiblings,
                RefPathBits: recordProof.RefPathBits,
                RefIsActive: recordProof.RefIsActive,
                AllergyCount: recordProof.AllergyCount,
                PaddingSiblings: recordProof.PaddingSiblings,
                PaddingPathBits: recordProof.PaddingPathBits,
                ContraindicationRoot: contra.ContraindicationRoot,
                ContraProofs: contra.ContraProofs,
                LabRecordRoot: lab.LabRecordRoot,
                LabResults: lab.Results,
                Policies: policies
            );

            // Call ZKP prover service
            var zkpResult = await CallZkpProver(proofRequest, http, config);

            var prescription = new Prescription
            {
                Id = Guid.NewGuid(),
                DoctorId = doctorId,
                PatientId = req.PatientId,
                DrugId = req.DrugId,
                Dosage = req.Dosage,
                Outcome = zkpResult?.Outcome,
                StmtHash = zkpResult?.StmtHash,
                ProofJson = zkpResult is not null ? JsonSerializer.Serialize(zkpResult.Proof) : null,
                PublicSignalsJson = zkpResult?.PublicSignals is not null ? JsonSerializer.Serialize(zkpResult.PublicSignals) : null,
                CreatedAt = DateTime.UtcNow,
                Reasons = zkpResult?.Reasons
            };

            db.Prescriptions.Add(prescription);
            await db.SaveChangesAsync();

            // ZKP acceptance gate. Only an accepted proof yields an *issued* prescription that
            // may be forwarded to the pharmacy. A rejected decision is still persisted as a
            // local audit record (its outcome + reasons), but it is NOT issued and must never
            // reach the pharmacy — the response is 422 so the UI shows it as rejected rather
            // than as a dispensable prescription.
            if (prescription.Outcome == true)
                return Results.Created($"/api/prescriptions/{prescription.Id}", prescription);

            return Results.UnprocessableEntity(new
            {
                id = prescription.Id,
                outcome = false,
                issued = false,
                reasons = prescription.Reasons,
                error = "Prescription rejected by ZKP verification — not issued, not sent to pharmacy.",
            });
        });
    }

    // Runs the MFSSIA ConsentAccessSet gate for the physician↔patient pair, on the records this hospital holds
    // (custodian = CustodianId). Returns access=false (with a reason) when the hospital has no custodian id,
    // MFSSIA is unreachable or either challenge fails.
    private static async Task<AccessDecision> CheckPhysicianAccess(
        Guid doctorId, string patientId, IHttpClientFactory http, IConfiguration config)
    {
        var custodianId = config[MfssiaAccessToken.CustodianConfigKey];
        if (string.IsNullOrWhiteSpace(custodianId))
            return new AccessDecision(false, $"The hospital has no {MfssiaAccessToken.CustodianConfigKey}: access cannot be checked");
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();
            var resp = await client.PostAsJsonAsync(
                $"{mfssiaUrl}/physician-access/check",
                new { doctorId = doctorId.ToString(), patientId, custodianId });

            if (!resp.IsSuccessStatusCode)
                return new AccessDecision(false, $"MFSSIA access check unavailable (HTTP {(int)resp.StatusCode})");

            // The decision itself: { access, authz, reason, ... }
            var root = await resp.Content.ReadFromJsonAsync<JsonElement>();
            if (!Mfssia.TryUnwrap(root, out var data))
                return new AccessDecision(false, "MFSSIA returned no access decision");

            var access = data.TryGetProperty("access", out var a) && a.ValueKind == JsonValueKind.True;
            var reason = data.TryGetProperty("reason", out var r) ? r.GetString() : null;
            return new AccessDecision(access, reason ?? (access ? "" : "access denied by MFSSIA gate"));
        }
        catch (Exception e)
        {
            return new AccessDecision(false, $"MFSSIA access gate unreachable: {e.Message}");
        }
    }

    private record AccessDecision(bool Access, string Reason);

    // Lab measurements + Merkle proofs are read from the DKG-backed MFSSIA lab-record
    // registry, so the value the ZKP uses is bound to the committed lab record.
    // Null → MFSSIA unavailable. Returns a valid (possibly empty) record otherwise.
    // MFSSIA gives it only to the doctor, on a consent that covers this hospital (see RecordReadQuery).
    private static async Task<LabRecordBundle?> FetchLabResults(
        Guid doctorId, string patientId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();
            var root = await client.GetFromJsonAsync<JsonElement>(
                $"{mfssiaUrl}/lab-record/{patientId}{RecordReadQuery(doctorId, config)}");

            // The payload is { labRecordRoot, measurements: [...] }.
            if (!Mfssia.TryUnwrap(root, out var data)) return null;
            if (!data.TryGetProperty("labRecordRoot", out var rootEl)) return null;

            var measurements = data.TryGetProperty("measurements", out var ms) && ms.ValueKind == JsonValueKind.Array
                ? ms.EnumerateArray().Select(m => new LabResultDto(
                    Metric: m.TryGetProperty("metric", out var me) ? me.GetString() ?? "" : "",
                    MetricId: m.TryGetProperty("metricId", out var mi) ? mi.GetString() ?? "0" : "0",
                    Value: m.TryGetProperty("value", out var va) && va.TryGetDecimal(out var dec) ? dec : 0m,
                    MeasuredAt: m.TryGetProperty("measuredAt", out var ma)
                        && ma.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(ma.GetString(), out var dt) ? dt : default,
                    Siblings: m.TryGetProperty("siblings", out var sb) && sb.ValueKind == JsonValueKind.Array
                        ? sb.EnumerateArray().Select(x => x.GetString()!).ToArray() : Array.Empty<string>(),
                    PathBits: m.TryGetProperty("pathBits", out var pb) && pb.ValueKind == JsonValueKind.Array
                        ? pb.EnumerateArray().Select(x => x.GetInt32()).ToArray() : Array.Empty<int>(),
                    Unit: m.TryGetProperty("unit", out var un) ? un.GetString() ?? "" : "",
                    MeasuredBy: m.TryGetProperty("measuredBy", out var mb) ? mb.GetString() ?? "" : ""
                )).ToArray()
                : Array.Empty<LabResultDto>();

            return new LabRecordBundle(rootEl.GetString() ?? "", measurements);
        }
        catch { return null; }
    }

    // Resolves each allergy coded in a non-canonical vocabulary to a governed rx concept via
    // mfssia. Returns null when all codes align; otherwise returns a conflict payload (the
    // unaligned code + the DAO proposal mfssia opened) to surface as HTTP 409. SNOMED-CT is
    // treated as canonical and skipped.
    private static async Task<TerminologyConflict?> CheckTerminologyConflicts(
        List<AllergyRecord> allergies, IHttpClientFactory http, IConfiguration config)
    {
        var mfssiaUrl = Mfssia.BaseUrl(config);
        var client = http.CreateClient();

        foreach (var a in allergies.Where(x =>
                     !string.IsNullOrWhiteSpace(x.CodeSystem) &&
                     !string.Equals(x.CodeSystem, "SNOMED-CT", StringComparison.OrdinalIgnoreCase)))
        {
            JsonElement root;
            try
            {
                var resp = await client.PostAsJsonAsync(
                    $"{mfssiaUrl}/rx-governance/terminology/align",
                    new { system = a.CodeSystem, code = a.SnomedCode, term = a.Substance });
                if (resp.IsSuccessStatusCode) continue; // aligns to a governed concept
                if (resp.StatusCode != System.Net.HttpStatusCode.Conflict) continue;
                root = await resp.Content.ReadFromJsonAsync<JsonElement>();
            }
            catch { continue; } // mfssia hiccup must not spuriously block

            var body = root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object
                ? msg : root;

            int? proposalId = null;
            if (body.TryGetProperty("escalation", out var esc) && esc.ValueKind == JsonValueKind.Object
                && esc.TryGetProperty("proposalId", out var pid) && pid.ValueKind == JsonValueKind.Number)
                proposalId = pid.GetInt32();

            return new TerminologyConflict(
                Error: $"Terminological conflict on allergy '{a.Substance}': code '{a.CodeSystem}:{a.SnomedCode}' has no alignment to a governed concept.",
                Substance: a.Substance,
                CodeSystem: a.CodeSystem,
                Code: a.SnomedCode,
                ProposalId: proposalId);
        }

        return null;
    }

    // Normalises each lab measurement onto the governed scale via mfssia. Returns null when
    // every value reconciles; otherwise returns a conflict payload (the metric, the two
    // reporting labs + units, and the DAO proposal mfssia opened) to surface as HTTP 409.
    private static async Task<LabUnitConflict?> CheckLabConflicts(
        LabResultDto[] results, IHttpClientFactory http, IConfiguration config)
    {
        var mfssiaUrl = Mfssia.BaseUrl(config);
        var client = http.CreateClient();

        foreach (var m in results.Where(r => !string.IsNullOrWhiteSpace(r.Unit)))
        {
            JsonElement root;
            try
            {
                var resp = await client.PostAsJsonAsync(
                    $"{mfssiaUrl}/rx-governance/bridges/normalize",
                    new { metric = m.Metric, value = m.Value, unit = m.Unit });
                if (resp.IsSuccessStatusCode) continue; // reconciles onto the governed scale
                if (resp.StatusCode != System.Net.HttpStatusCode.Conflict) continue; // other errors don't gate
                root = await resp.Content.ReadFromJsonAsync<JsonElement>();
            }
            catch { continue; } // mfssia hiccup must not spuriously block

            // NestJS ConflictException payload may sit at the top level or under "message".
            var body = root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object
                ? msg : root;

            int? proposalId = null;
            string? governedUnit = null;
            if (body.TryGetProperty("escalation", out var esc) && esc.ValueKind == JsonValueKind.Object
                && esc.TryGetProperty("proposalId", out var pid) && pid.ValueKind == JsonValueKind.Number)
                proposalId = pid.GetInt32();
            if (body.TryGetProperty("toUnit", out var tu)) governedUnit = tu.GetString();

            // Name every lab that reported this metric — that is the "two labs disagree" story.
            var sources = results
                .Where(r => r.Metric == m.Metric)
                .Select(r => new LabReading(r.MeasuredBy, r.Value, r.Unit))
                .ToArray();

            return new LabUnitConflict(
                Error: $"Semantic conflict on '{m.Metric}': '{m.Unit}' has no numeric bridge to the governed scale '{governedUnit}'.",
                Metric: m.Metric,
                GovernedUnit: governedUnit,
                ReportedBy: sources,
                ProposalId: proposalId);
        }

        return null;
    }

    private static async Task<PolicyDto[]> FetchPolicies(
        IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();

            // The policy list sits one level deeper than the usual envelope: data: { data: [...] }
            var root = await client.GetFromJsonAsync<JsonElement>(
                $"{mfssiaUrl}/rx-governance/policies");

            if (!Mfssia.TryUnwrap(root, out var outer) ||
                !outer.TryGetProperty("data", out var inner) ||
                inner.ValueKind != JsonValueKind.Array)
                return [];

            return inner.EnumerateArray()
                .Select(p =>
                {
                    // medication has no dedicated field — extracted from id: "urn:rx:policy:pol:metformin-egfr"
                    var id = GetStr(p, "id").ToLowerInvariant();
                    var med = id.Contains("metformin") ? "metformin"
                            : id.Contains("amoxicillin") ? "amoxicillin"
                            : id.Contains("penicillin") ? "penicillin"
                            : "";

                    return new PolicyDto(
                        MedicationCode: med,
                        ClinicalCondition: CleanRdf(GetStr(p, "clinicalCondition")),
                        ComparisonOperator: CleanRdf(GetStr(p, "comparisonOperator")),
                        Threshold: decimal.TryParse(
                            CleanRdf(GetStr(p, "threshold")),
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var t) ? t : 0m,
                        DeltaMax: decimal.TryParse(
                            CleanRdf(GetStr(p, "deltaMax")),
                            System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var dm) ? dm : 0m
                    );
                })
                .Where(p => !string.IsNullOrEmpty(p.MedicationCode))
                .ToArray();
        }
        catch { return []; }
    }

    // Returns string value of a JsonElement property, or ""
    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) ? v.GetString() ?? "" : "";

    // Strips RDF-typed literals: "\"30\"^^xsd:decimal" → "30", "\"eGFR\"" → "eGFR"
    private static string CleanRdf(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var idx = s.IndexOf("^^", StringComparison.Ordinal);
        if (idx >= 0) s = s[..idx];
        return s.Trim('"');
    }

    // Fetches physician Merkle proof from MFSSIA registry:
    // credential hash + siblings + pathBits for the ZKP circuit + tree root
    private static async Task<CredentialProof?> FetchCredentialProofFromMfssia(
        Guid doctorId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();

            var proofResp = await client.GetFromJsonAsync<JsonElement>(
                $"{mfssiaUrl}/physician-registry/{doctorId}/merkle-proof");
            var rootResp = await client.GetFromJsonAsync<JsonElement>(
                $"{mfssiaUrl}/physician-registry/merkle-root");

            if (!Mfssia.TryUnwrap(proofResp, out var proof)) return null;
            if (!Mfssia.TryUnwrap(rootResp, out var rootData)) return null;

            if (!proof.TryGetProperty("credentialHash", out var hash)) return null;
            if (!proof.TryGetProperty("siblings", out var sibs)) return null;
            if (!proof.TryGetProperty("pathBits", out var bits)) return null;
            if (!rootData.TryGetProperty("root", out var root)) return null;

            return new CredentialProof(
                CredentialHash: hash.GetString()!,
                ValidCredentialRoot: root.GetString()!,
                Siblings: sibs.EnumerateArray().Select(s => s.GetString()!).ToArray(),
                PathBits: bits.EnumerateArray().Select(b => b.GetInt32()).ToArray()
            );
        }
        catch { return null; }
    }

    // MFSSIA gives a patient's record proofs only to a doctor whose access it grants: the doctor, and the
    // custodian the consent must cover, this hospital (CustodianId), as in CheckPhysicianAccess.
    private static string RecordReadQuery(Guid doctorId, IConfiguration config) =>
        $"?doctorId={doctorId}&custodianId={Uri.EscapeDataString(config[MfssiaAccessToken.CustodianConfigKey] ?? "")}";

    // Fetches the patient allergy Merkle proof from MFSSIA (built from DKG allergies,
    // leaf bound to patientId). Null → prover falls back to the local allergy list.
    private static async Task<PatientRecordProof?> FetchPatientRecordProof(
        Guid doctorId, string patientId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();
            var env = await client.GetFromJsonAsync<PatientRecordEnvelope>(
                $"{mfssiaUrl}/patient-record/{patientId}/proof{RecordReadQuery(doctorId, config)}");
            return env?.Data;
        }
        catch { return null; }
    }

    // Fetches the contraindication-closure root plus a membership proof for each allergy
    // substance against the prescribed drug, from the MFSSIA contraindication registry.
    private static async Task<ContraindicationBundle?> FetchContraindicationProofs(
        int[] substanceIds, int drugId, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var mfssiaUrl = Mfssia.BaseUrl(config);
            var client = http.CreateClient();

            var rootResp = await client.GetFromJsonAsync<JsonElement>($"{mfssiaUrl}/contraindication/root");
            if (!Mfssia.TryUnwrap(rootResp, out var rootData) ||
                !rootData.TryGetProperty("contraindicationRoot", out var rootEl))
                return null;
            var root = rootEl.GetString()!;

            var proofs = new List<ContraProof>();
            foreach (var s in substanceIds)
            {
                var resp = await client.GetFromJsonAsync<JsonElement>(
                    $"{mfssiaUrl}/contraindication/proof?substance={s}&drug={drugId}");
                if (!Mfssia.TryUnwrap(resp, out var d)) return null;
                proofs.Add(new ContraProof(
                    Value: d.GetProperty("value").GetInt32(),
                    Siblings: d.GetProperty("siblings").EnumerateArray().Select(x => x.GetString()!).ToArray(),
                    PathBits: d.GetProperty("pathBits").EnumerateArray().Select(x => x.GetInt32()).ToArray()
                ));
            }
            return new ContraindicationBundle(root, proofs.ToArray());
        }
        catch { return null; }
    }

    private static async Task<ZkpResult?> CallZkpProver(
        ZkpProveRequest req, IHttpClientFactory http, IConfiguration config)
    {
        try
        {
            var zkpUrl = config["ZkpProverUrl"] ?? "http://zkp-prover:3005";
            var client = http.CreateClient();
            var res = await client.PostAsJsonAsync($"{zkpUrl}/prove", req);
            return res.IsSuccessStatusCode
                ? await res.Content.ReadFromJsonAsync<ZkpResult>()
                : null;
        }
        catch { return null; }
    }

    // A semantic-interoperability conflict, returned as 409. Both shapes are consumed by the
    // hospital app's conflictHtml(), which reads error/substance/metric/proposalId.
    private record TerminologyConflict(
        string Error, string Substance, string CodeSystem, string Code, int? ProposalId)
    {
        public bool Conflict => true;
        public string ConflictType => "terminology";
        public bool EscalatedToDao => ProposalId is not null;
        public string Resolution =>
            "Approve the auto-created alignment proposal in the DAO, publish it, then re-issue the prescription.";
    }

    private record LabUnitConflict(
        string Error, string Metric, string? GovernedUnit, LabReading[] ReportedBy, int? ProposalId)
    {
        public bool Conflict => true;
        public bool EscalatedToDao => ProposalId is not null;
        public string Resolution =>
            "Approve the auto-created bridge proposal in the DAO, publish it, then re-issue the prescription.";
    }

    // One lab's reading of a metric — named so the "two labs disagree" story is legible.
    private record LabReading(string Lab, decimal Value, string Unit);

    // DTOs for inter-service communication
    private record CreatePrescriptionRequest(
        Guid DoctorId, string PatientId,
        int DrugId, string Dosage,
        int? WorkflowId);

    // Lab measurement + lab-record membership proof from the MFSSIA lab-record registry.
    public record LabResultDto(
        string Metric, string MetricId, decimal Value, DateTime MeasuredAt,
        string[] Siblings, int[] PathBits, string Unit = "", string MeasuredBy = "");

    private record LabRecordBundle(string LabRecordRoot, LabResultDto[] Results);

    private record PolicyDto(
        string MedicationCode, string ClinicalCondition,
        string ComparisonOperator, decimal Threshold, decimal DeltaMax);

    private record CredentialProof(
        string CredentialHash, string ValidCredentialRoot,
        string[] Siblings, int[] PathBits);

    private record ZkpProveRequest(
        string DoctorCredentialUal, string? DoctorCredentialHash,
        string? ValidCredentialRoot, string[]? CredentialSiblings, int[]? CredentialPathBits,
        string PatientId, int[] DrugIds, string[] Dosages, int WorkflowId,
        long PrescriptionIssuedAt,
        string[] Allergies,
        string[]? Substances, string? PatientRecordRoot,
        string[]? RefLeaf, string[][]? RefSiblings, int[][]? RefPathBits, int[]? RefIsActive,
        // Allergy-count commitment: the circuit derives slot activation from AllergyCount and
        // proves the zero leaf sits at that index, so these must reach the prover or Policy 2
        // cannot be enforced at all.
        int AllergyCount, string[]? PaddingSiblings, int[]? PaddingPathBits,
        string? ContraindicationRoot, ContraProof[]? ContraProofs,
        string? LabRecordRoot, LabResultDto[] LabResults, PolicyDto[] Policies);

    private record PatientRecordProof(
        string[] Substances, int[] SubstanceIds, string PatientRecordRoot,
        string[] RefLeaf, string[][] RefSiblings, int[][] RefPathBits, int[] RefIsActive,
        int AllergyCount, string[] PaddingSiblings, int[] PaddingPathBits);

    private record PatientRecordEnvelope(PatientRecordProof? Data);

    // Per-allergy contraindication membership proof (aligned with patient-record substances).
    private record ContraProof(int Value, string[] Siblings, int[] PathBits);

    private record ContraindicationBundle(string ContraindicationRoot, ContraProof[] ContraProofs);

    private record ZkpResult(bool Outcome, string StmtHash, object Proof, string[]? PublicSignals, string[]? Reasons);
}
