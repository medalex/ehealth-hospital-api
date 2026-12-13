using System.Security.Claims;
using EHealth.Hospital.Agent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace EHealth.Hospital.Endpoints;

// The review agent, switched on and off by configuration (Agent:Enabled). Switched off, a prescription is
// checked by the ZKP rules alone; switched on, the physician can have it reviewed before issuing it.
public static class AgentEndpoints
{
    // The medications of the demo by drug id, as the policies name them.
    private static readonly Dictionary<int, string> Medications = new()
    {
        [103] = "Penicillin", [105] = "Metformin", [107] = "Amoxicillin",
    };

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api").WithTags("Review agent").RequireAuthorization(UiAccessToken.Policy);

        // Whether the agent is on, and on which provider and model.
        group.MapGet("/agent", (IOptions<AgentOptions> options) =>
        {
            var o = options.Value;
            return o.Enabled
                ? Results.Ok(new { enabled = true, provider = o.Provider, model = ChatClientFactory.ModelOf(o), condition = o.Condition.ToString() })
                : Results.Ok(new { enabled = false });
        });

        // Review a prescription before it is issued. Issuing it stays POST /api/prescriptions.
        group.MapPost("/prescriptions/review", async (ReviewRequest req, ClaimsPrincipal user,
            IOptions<AgentOptions> options, IHttpClientFactory http, IConfiguration config, CancellationToken ct) =>
        {
            var o = options.Value;
            if (!o.Enabled) return Results.Ok(new { enabled = false });
            if (!PatientDid.IsValid(req.PatientId))
                return Results.BadRequest(new { error = $"PatientId must be a DID {PatientDid.Prefix}<uuid>" });
            if (!Medications.TryGetValue(req.DrugId, out var medication))
                return Results.BadRequest(new { error = $"Unknown drug id {req.DrugId}" });

            IChatClient chat;
            try
            {
                chat = ChatClientFactory.Create(o);
            }
            catch (InvalidOperationException e)
            {
                return Results.Json(new { error = e.Message }, statusCode: 503);
            }

            using (chat)
            {
                var mfssia = new MfssiaClient(http.CreateClient("agent-mfssia"));
                var agent = new ReviewAgent(chat, o, mfssia, http.CreateClient("agent-sources"));
                var result = await agent.ReviewAsync(UiAccessToken.DoctorId(user), req.PatientId, medication, req.Dosage, ct);
                return Results.Ok(new
                {
                    enabled = true,
                    provider = o.Provider,
                    model = ChatClientFactory.ModelOf(o),
                    condition = o.Condition.ToString(),
                    result.Finished,
                    result.Answer,
                    result.FinishReason,
                    result.Steps,
                });
            }
        });
    }

    // Registers the agent's configuration and the HTTP clients of its tools.
    public static void AddReviewAgent(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AgentOptions>(config.GetSection(AgentOptions.Section));
        services.AddHttpClient("agent-mfssia", c =>
        {
            c.BaseAddress = new Uri((config["MfssiaUrl"] ?? MfssiaClient.DefaultBaseUrl).TrimEnd('/') + "/");
            c.Timeout = TimeSpan.FromSeconds(120);
        });
        services.AddHttpClient("agent-sources");
    }

    private record ReviewRequest(string PatientId, int DrugId, string Dosage);
}
