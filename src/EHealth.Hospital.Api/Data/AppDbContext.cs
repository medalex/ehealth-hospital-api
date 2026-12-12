using EHealth.Hospital.Models;
using Microsoft.EntityFrameworkCore;

namespace EHealth.Hospital.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Doctor> Doctors => Set<Doctor>();
    public DbSet<AllergyRecord> AllergyRecords => Set<AllergyRecord>();
    public DbSet<LabResult> LabResults => Set<LabResult>();
    public DbSet<Prescription> Prescriptions => Set<Prescription>();
    public DbSet<DoctorCredential> DoctorCredentials => Set<DoctorCredential>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // One credential per doctor, one doctor per login; a doctor removed takes the credential along.
        b.Entity<DoctorCredential>(c =>
        {
            c.HasIndex(x => x.Login).IsUnique();
            c.HasIndex(x => x.DoctorId).IsUnique();
            c.HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
