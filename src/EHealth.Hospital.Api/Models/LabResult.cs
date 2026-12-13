namespace EHealth.Hospital.Models;

// A lab result the hospital measured itself and a doctor entered, e.g. an eGFR from the hospital's own lab.
public class LabResult
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string PatientId { get; set; } = default!;

    public string LoincCode { get; set; } = default!;   // e.g. "33914-3" (eGFR CKD-EPI)
    public string Metric { get; set; } = default!;      // human-readable: "eGFR"
    public decimal Value { get; set; }
    public string Unit { get; set; } = default!;        // e.g. "mL/min/1.73m²"
    public DateTime MeasuredAt { get; set; } = DateTime.UtcNow;

    // SHA-256(Id || PatientId || LoincCode || Value || Unit), as the lab computes it: the Merkle leaf
    // commitment published to the DKG instead of the patient.
    public string? LeafHash { get; set; }

    // DKG UAL set after publishing the anonymised record entry
    public string? DkgUal { get; set; }

    public static string ComputeLeafHash(Guid id, string patientId, string loincCode, decimal value, string unit)
    {
        var input = $"{id}|{patientId}|{loincCode}|{value}|{unit}";
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
