using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EHealth.Hospital.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EHealth.Hospital.Api.Tests.Helpers;

public class TestFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public TestFactory()
    {
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Allergies and lab results are recorded with the hospital as their source, by its custodian id.
        builder.UseSetting(MfssiaAccessToken.CustodianConfigKey, "hospital-test");

        builder.ConfigureServices(services =>
        {
            var toRemove = services
                .Where(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>))
                .ToList();
            foreach (var d in toRemove)
                services.Remove(d);

            // Reuse the same open connection so :memory: DB persists across requests
            services.AddDbContext<AppDbContext>(opt =>
                opt.UseSqlite(_connection));
        });
    }

    // A client signed in as a seeded doctor (demo password), sending its access token with every request.
    public HttpClient CreateSignedInClient(string login = "j.wilson")
    {
        var client = CreateClient();
        var response = client.PostAsJsonAsync("/auth/login", new { login, password = "demo" }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var token = response.Content.ReadFromJsonAsync<JsonElement>().GetAwaiter().GetResult()
            .GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _connection.Dispose();
    }
}
