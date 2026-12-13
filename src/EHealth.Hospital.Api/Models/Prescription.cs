using System.ComponentModel.DataAnnotations.Schema;

namespace EHealth.Hospital.Models;

public class Prescription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DoctorId { get; set; }
    public string PatientId { get; set; } = default!;
    public int DrugId { get; set; }
    public string Dosage { get; set; } = default!;
    public bool? Outcome { get; set; }           // ZKP result: true=accept, false=reject
    public string? StmtHash { get; set; }        // Poseidon commitment
    public string? ProofJson { get; set; }       // serialised Groth16 proof
    public string? PublicSignalsJson { get; set; } // serialised public signals array
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Prescribing-side diagnostic: WHY a proof was rejected. Returned with the create
    // response only (not persisted, not in the proof/public signals).
    [NotMapped]
    public string[]? Reasons { get; set; }
}
