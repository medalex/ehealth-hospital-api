using System.Net;
using System.Net.Http.Json;
using EHealth.Hospital.Models;
using EHealth.Hospital.Api.Tests.Helpers;

namespace EHealth.Hospital.Api.Tests;

public class PrescriptionEndpointsTests : IDisposable
{
    private readonly TestFactory _factory = new();
    private readonly HttpClient _client;

    // j.wilson, the doctor the client signs in as.
    private static readonly Guid SignedInDoctorId = Guid.Parse("00000000-0000-0000-0002-000000000001");

    public PrescriptionEndpointsTests()
    {
        _client = _factory.CreateSignedInClient();
    }

    [Fact]
    public async Task GetPrescriptions_InitiallyEmpty()
    {
        var response = await _client.GetAsync("/api/prescriptions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<List<Prescription>>();
        Assert.Empty(list!);
    }

    [Fact]
    public async Task GetPrescription_UnknownId_ReturnsNotFound()
    {
        var response = await _client.GetAsync($"/api/prescriptions/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PostPrescription_DoctorRemovedAfterSignIn_ReturnsBadRequest()
    {
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.DeleteAsync($"/api/doctors/{SignedInDoctorId}")).StatusCode);
        var request = new
        {
            PatientId = PatientDid.New(),
            DrugId = 1,
            Dosage = "500mg",
            PatientAge = 30,
            WorkflowId = 1
        };

        var response = await _client.PostAsJsonAsync("/api/prescriptions", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostPrescription_InTheNameOfAnotherDoctor_ReturnsForbidden()
    {
        var request = new
        {
            DoctorId = Guid.Parse("00000000-0000-0000-0002-000000000002"),
            PatientId = PatientDid.New(),
            DrugId = 1,
            Dosage = "500mg",
            PatientAge = 30,
            WorkflowId = 1
        };

        var response = await _client.PostAsJsonAsync("/api/prescriptions", request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty((await _client.GetFromJsonAsync<List<Prescription>>("/api/prescriptions"))!);
    }

    [Fact]
    public async Task PostPrescription_WithoutSignIn_IsUnauthorized()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/prescriptions",
            new { PatientId = PatientDid.New(), DrugId = 1, Dosage = "500mg", WorkflowId = 1 });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostPrescription_DoctorNotInMfssiaRegistry_ReturnsForbidden()
    {
        var request = new
        {
            DoctorId = SignedInDoctorId,
            PatientId = PatientDid.New(),
            DrugId = 1,
            Dosage = "500mg",
            PatientAge = 30,
            WorkflowId = 1
        };

        var response = await _client.PostAsJsonAsync("/api/prescriptions", request);

        // MFSSIA unreachable in tests → FetchCredentialProofFromMfssia returns null → 403
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DeletePrescription_UnknownId_ReturnsNotFound()
    {
        var response = await _client.DeleteAsync($"/api/prescriptions/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    public void Dispose() => _factory.Dispose();
}
