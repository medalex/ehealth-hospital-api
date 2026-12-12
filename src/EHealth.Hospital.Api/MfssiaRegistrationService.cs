using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace EHealth.Hospital;

// Registers this data source with MFSSIA (DataSourceRegistrationSet) once the service has started:
//   C-SRC-1  POST /source-registration/challenge with the DID (SourceDid), the name (SourceName, default
//            CustodianId) and the public key of SourceKey; the name is the one the source is mentioned by in
//            records (e.g. "Lab B"), which MFSSIA keeps in its directory of sources
//   C-SRC-2  POST /source-registration/response with the ES256 signature of the nonce MFSSIA answered with
// Runs only when SourceDid is set. MFSSIA may still be starting, so a failed attempt is retried a few times;
// if all fail, the error is logged and the service keeps running unregistered.
public static class MfssiaRegistrationService
{
    public const string DidConfigKey = "SourceDid";
    public const string NameConfigKey = "SourceName";
    private const int Attempts = 5;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);

    public static void RegisterOnStart(WebApplication app)
    {
        var did = app.Configuration[DidConfigKey];
        if (string.IsNullOrEmpty(did)) return;
        var name = app.Configuration[NameConfigKey] ?? app.Configuration[MfssiaAccessToken.CustodianConfigKey] ?? did;
        app.Lifetime.ApplicationStarted.Register(() =>
            _ = Task.Run(() => RegisterWithRetries(app.Services, did, name, app.Lifetime.ApplicationStopping)));
    }

    private static async Task RegisterWithRetries(IServiceProvider services, string did, string name, CancellationToken ct)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(MfssiaRegistrationService));
        var mfssiaUrl = Mfssia.BaseUrl(services.GetRequiredService<IConfiguration>());
        var key = services.GetRequiredService<SourceKey>();

        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                var http = services.GetRequiredService<IHttpClientFactory>().CreateClient();
                var kid = await RegisterAsync(http, mfssiaUrl, did, name, key, ct);
                logger.LogInformation("Registered with MFSSIA as {Did}, key {Kid}", did, kid);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning("MFSSIA registration attempt {Attempt}/{Attempts} failed: {Error}",
                    attempt, Attempts, e.Message);
                if (attempt == Attempts) break;
                try { await Task.Delay(Pause, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
        logger.LogError("Not registered with MFSSIA as {Did}: signatures of this source cannot be verified", did);
    }

    // Runs C-SRC-1 and C-SRC-2. Returns the kid of the registered key; throws with MFSSIA's answer otherwise.
    public static async Task<string> RegisterAsync(
        HttpClient http, string mfssiaUrl, string did, string name, SourceKey key, CancellationToken ct = default)
    {
        var challenge = await Post(http, $"{mfssiaUrl}/source-registration/challenge",
            new { did, name, jwk = key.PublicJwk() }, "C-SRC-1", ct);
        var challengeId = challenge.GetProperty("challengeId").GetString();
        var nonce = challenge.GetProperty("nonce").GetString()!;

        // The signed content is the UTF-8 bytes of the nonce string as MFSSIA sent it.
        var signature = Base64Url.EncodeToString(key.Sign(Encoding.UTF8.GetBytes(nonce)));
        var decision = await Post(http, $"{mfssiaUrl}/source-registration/response",
            new { challengeId, signature }, "C-SRC-2", ct);

        if (!decision.TryGetProperty("registered", out var registered) || registered.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException($"C-SRC-2 refused: {decision}");
        return decision.GetProperty("kid").GetString()!;
    }

    private static async Task<JsonElement> Post(
        HttpClient http, string url, object body, string step, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(url, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{step}: MFSSIA answered {(int)response.StatusCode}: {text}");
        if (!Mfssia.TryUnwrap(JsonDocument.Parse(text).RootElement, out var data))
            throw new InvalidOperationException($"{step}: unexpected MFSSIA response: {text}");
        return data;
    }
}
