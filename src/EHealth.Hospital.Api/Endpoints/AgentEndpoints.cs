using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;

namespace EHealth.Hospital.Endpoints;

// The review agent: a service of its own (another vendor's), which the hospital calls with its key. Switched on and
// off by configuration (ReviewAgent:Enabled). Switched off, a prescription is checked by the ZKP rules alone;
// switched on, the physician can have it reviewed before issuing it, on the agent profile the hospital chose
// (ReviewAgent:Profile; not set: the agent's default).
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
        group.MapGet("/agent", async (IConfiguration config, IHttpClientFactory http, CancellationToken ct) =>
        {
            if (!Enabled(config)) return Results.Ok(new { enabled = false });
            return await Call(() => http.CreateClient("review-agent").GetAsync("api/agent", ct), ct);
        });

        // Review a prescription before it is issued, in the name of the signed-in doctor. Issuing it stays
        // POST /api/prescriptions. The agent answers as the review runs (application/x-ndjson, one event per line);
        // the events are passed on to the page line by line, so that the doctor sees the review as it happens.
        group.MapPost("/prescriptions/review", async (ReviewRequest req, ClaimsPrincipal user, IConfiguration config,
            IHttpClientFactory http, HttpContext context, CancellationToken ct) =>
        {
            if (!Enabled(config)) return Results.Ok(new { enabled = false });
            if (!PatientDid.IsValid(req.PatientId))
                return Results.BadRequest(new { error = $"PatientId must be a DID {PatientDid.Prefix}<uuid>" });
            if (!Medications.TryGetValue(req.DrugId, out var medication))
                return Results.BadRequest(new { error = $"Unknown drug id {req.DrugId}" });

            using var request = new HttpRequestMessage(HttpMethod.Post, "api/reviews")
            {
                Content = JsonContent.Create(new
                {
                    doctorId = UiAccessToken.DoctorId(user).ToString(),
                    patientId = req.PatientId,
                    medication,
                    dosage = req.Dosage,
                    profile = config["ReviewAgent:Profile"] is { Length: > 0 } profile ? profile : null,
                }),
            };
            return await Call(() => http.CreateClient("review-agent").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct),
                ct, context);
        });
    }

    // Registers the HTTP client of the agent: its URL and the hospital's key (ReviewAgent:Url, ReviewAgent:Key).
    public static void AddReviewAgent(this IServiceCollection services, IConfiguration config)
    {
        services.AddHttpClient("review-agent", c =>
        {
            if (config["ReviewAgent:Url"] is { Length: > 0 } url) c.BaseAddress = new Uri(url.TrimEnd('/') + "/");
            if (config["ReviewAgent:Key"] is { Length: > 0 } key) c.DefaultRequestHeaders.Authorization = new("Bearer", key);
            // A review is many model calls.
            c.Timeout = TimeSpan.FromMinutes(10);
        });
    }

    private static bool Enabled(IConfiguration config) =>
        config.GetValue<bool>("ReviewAgent:Enabled") && !string.IsNullOrEmpty(config["ReviewAgent:Url"]);

    // The agent's answer with enabled: true; an error of the agent, or no answer, as 502 with its message.
    // A stream of events (application/x-ndjson) is passed on to context line by line as it comes.
    private static async Task<IResult> Call(Func<Task<HttpResponseMessage>> send, CancellationToken ct,
        HttpContext? context = null)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await send();
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return Results.Json(new { error = $"Review agent unreachable: {e.Message}" }, statusCode: StatusCodes.Status502BadGateway);
        }
        using var _ = resp;
        if (context is not null && resp.IsSuccessStatusCode && resp.Content.Headers.ContentType?.MediaType == "application/x-ndjson")
        {
            context.Response.ContentType = "application/x-ndjson; charset=utf-8";
            context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            try
            {
                using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    await context.Response.WriteAsync(line + "\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException && !ct.IsCancellationRequested)
            {
                var error = new JsonObject { ["type"] = "error", ["summary"] = $"connection to the review agent lost: {e.Message}", ["error"] = e.Message };
                await context.Response.WriteAsync(error.ToJsonString() + "\n", CancellationToken.None);
            }
            return Results.Empty;
        }
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? body = null;
        try { body = string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
        if (!resp.IsSuccessStatusCode)
            return Results.Json(new { error = $"Review agent: {body?["error"]?.ToString() ?? (string.IsNullOrEmpty(text) ? $"HTTP {(int)resp.StatusCode}" : text)}" },
                statusCode: StatusCodes.Status502BadGateway);
        if (body is not JsonObject answer)
            return Results.Json(new { error = "Review agent: the answer is not a JSON object" }, statusCode: StatusCodes.Status502BadGateway);
        answer["enabled"] = true;
        return Results.Json(answer);
    }

    private record ReviewRequest(string PatientId, int DrugId, string Dosage);
}
