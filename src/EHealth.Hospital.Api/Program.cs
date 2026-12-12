using EHealth.Hospital;
using EHealth.Hospital.Data;
using EHealth.Hospital.Endpoints;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(opt =>
    // ConnectionStrings:Default points the database elsewhere, e.g. at a file seeded for the evaluation.
    opt.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=data.db"));

builder.Services.AddHttpClient();
builder.Services.AddSingleton(SourceKey.FromConfig(builder.Configuration));
builder.Services.AddMfssiaAccess();
builder.Services.AddSingleton<AbsenceStatements>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
    c.SwaggerDoc("v1", new() { Title = "eHealth Hospital Service", Version = "v1" }));

builder.Services.AddCors(opt =>
    opt.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    Seeder.Seed(db);
}

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Hospital API v1"));
DoctorEndpoints.Map(app);
AllergyEndpoints.Map(app);
PrescriptionEndpoints.Map(app);
ExternalAccessEndpoints.Map(app);

MfssiaRegistrationService.RegisterOnStart(app);

app.Run();

public partial class Program { }
