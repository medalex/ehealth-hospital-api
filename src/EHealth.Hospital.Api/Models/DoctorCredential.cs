namespace EHealth.Hospital.Models;

// Sign-in credentials of a doctor, kept apart from the doctor record and linked to it by DoctorId: the login
// and the password hash (PBKDF2, as PasswordHasher makes it). No endpoint returns them.
public class DoctorCredential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DoctorId { get; set; }
    public string Login { get; set; } = default!;
    public string PasswordHash { get; set; } = default!;
}
