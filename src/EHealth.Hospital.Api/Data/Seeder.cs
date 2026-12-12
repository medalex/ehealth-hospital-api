using EHealth.Hospital.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Data;

public static class Seeder
{
    private static readonly Guid Pat1 = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public static void Seed(AppDbContext db)
    {
        if (db.Doctors.Any()) return;

        db.Doctors.AddRange(
            new Doctor
            {
                Id = Guid.Parse("00000000-0000-0000-0002-000000000001"),
                FirstName = "James",
                LastName = "Wilson",
                Specialty = "General Practitioner",
                LicenseNumber = "MED-LIC-2024-001",
                CredentialUal = Environment.GetEnvironmentVariable("SEED_DOCTOR_UAL")
            },
            new Doctor
            {
                Id = Guid.Parse("00000000-0000-0000-0002-000000000002"),
                FirstName = "Sarah",
                LastName = "Chen",
                Specialty = "Endocrinologist",
                LicenseNumber = "MED-LIC-2024-002",
                CredentialUal = null
            },
            new Doctor
            {
                Id = Guid.Parse("00000000-0000-0000-0002-000000000003"),
                FirstName = "Michael",
                LastName = "Roberts",
                Specialty = "Pulmonologist",
                LicenseNumber = "MED-LIC-2024-003",
                CredentialUal = null
            },
            // Doctor exists in hospital DB but NOT in MFSSIA registry — for blocking demo
            new Doctor
            {
                Id = Guid.Parse("00000000-0000-0000-0002-000000000099"),
                FirstName = "Alex",
                LastName = "Turner",
                Specialty = "Intern",
                LicenseNumber = "MED-LIC-2024-999",
                CredentialUal = null
            }
        );

        // Only doctors are seeded. Allergies are recorded live during the demo.

        db.SaveChanges();
    }

    public const string PasswordConfigKey = "SeedDoctorPassword";

    // Sign-in credentials of the seeded doctors, every one with the same demo password (SeedDoctorPassword,
    // default "demo"). Alex Turner signs in too: the MFSSIA access gate, not the hospital, refuses him.
    public static void SeedCredentials(AppDbContext db, IConfiguration config)
    {
        CreateCredentialTable(db);
        if (db.DoctorCredentials.Any()) return;

        var password = config[PasswordConfigKey] ?? "demo";
        var hasher = new PasswordHasher<DoctorCredential>();
        (string Login, string DoctorId)[] logins =
        [
            ("j.wilson", "00000000-0000-0000-0002-000000000001"),
            ("s.chen", "00000000-0000-0000-0002-000000000002"),
            ("m.roberts", "00000000-0000-0000-0002-000000000003"),
            ("a.turner", "00000000-0000-0000-0002-000000000099"),
        ];
        foreach (var (login, id) in logins)
        {
            var doctorId = Guid.Parse(id);
            if (!db.Doctors.Any(d => d.Id == doctorId)) continue;
            var credential = new DoctorCredential { DoctorId = doctorId, Login = login };
            credential.PasswordHash = hasher.HashPassword(credential, password);
            db.DoctorCredentials.Add(credential);
        }
        db.SaveChanges();
    }

    // EnsureCreated makes the tables only in a new database file; in a file made before the credentials
    // came, their table is made here, as EnsureCreated makes it (see AppDbContext).
    private static void CreateCredentialTable(AppDbContext db) => db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS "DoctorCredentials" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_DoctorCredentials" PRIMARY KEY,
            "DoctorId" TEXT NOT NULL,
            "Login" TEXT NOT NULL,
            "PasswordHash" TEXT NOT NULL,
            CONSTRAINT "FK_DoctorCredentials_Doctors_DoctorId" FOREIGN KEY ("DoctorId") REFERENCES "Doctors" ("Id") ON DELETE CASCADE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_DoctorCredentials_DoctorId" ON "DoctorCredentials" ("DoctorId");
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_DoctorCredentials_Login" ON "DoctorCredentials" ("Login");
        """);
}
