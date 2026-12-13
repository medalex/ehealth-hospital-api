using EHealth.Hospital;
using EHealth.Hospital.Data;
using EHealth.Hospital.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(opt =>
    // ConnectionStrings:Default points the database elsewhere, e.g. at a file seeded for the evaluation.
    opt.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=data.db"));

builder.Services.AddHttpClient();
builder.Services.AddSingleton(SourceKey.FromConfig(builder.Configuration));
builder.Services.AddMfssiaAccess();
builder.Services.AddUiAccess();
builder.Services.AddSingleton<AbsenceStatements>();
builder.Services.AddReviewAgent(builder.Configuration);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "eHealth Hospital Service", Version = "v1" });
    // The Authorize button: the bearer token sent with every request tried out.
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "/api: the accessToken of POST /auth/login. /records: an MFSSIA access token.",
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = [],
    });
});

builder.Services.AddCors(opt =>
    opt.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    Seeder.Seed(db);
    Seeder.SeedCredentials(db, app.Configuration);
}

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Hospital API v1"));
AuthEndpoints.Map(app);
DoctorEndpoints.Map(app);
AllergyEndpoints.Map(app);
LabResultEndpoints.Map(app);
PrescriptionEndpoints.Map(app);
AgentEndpoints.Map(app);
ExternalAccessEndpoints.Map(app);

// Liveness for the demo monitor: open, says only that the service answers.
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).WithTags("Health");

MfssiaRegistrationService.RegisterOnStart(app);

app.Run();

public partial class Program { }
