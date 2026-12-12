using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace EHealth.Hospital;

// Signed absence statements (rs:SignedAbsenceStatement): the source states that it holds no record of a type
// for a patient in a period. Signed with SourceKey (ES256, the 64-byte r||s as base64url) over the UTF-8 JSON
// object {patientDid, periodEnd, periodStart, recordType, source}, keys in this order, no whitespace.
// keyId is the DID URL of the key (<SourceDid>#<kid>): a verifier takes the key from the source's registration
// with MFSSIA (GET /source-registration/keys?did=<SourceDid>), not from the response.
// Only a registered source (SourceDid set) gives statements. The period is the one asked for; without a start,
// it starts at RecordsSince, the time from which the source keeps records (not set: no statement), and without
// an end it ends now.
public sealed class AbsenceStatements(SourceKey key, IConfiguration config)
{
    public const string RecordsSinceConfigKey = "RecordsSince";

    // The statement for a type of record the source holds none of in the period, if the source can give one.
    public IReadOnlyList<JsonObject> For(string patientDid, string recordType, DateTime? start, DateTime? end)
    {
        var did = config[MfssiaRegistrationService.DidConfigKey];
        var periodStart = start ?? ParseTime(config[RecordsSinceConfigKey]);
        if (string.IsNullOrEmpty(did) || periodStart is null) return [];
        return [Sign(did, patientDid, recordType, periodStart.Value, end ?? DateTime.UtcNow)];
    }

    // The period of a request (from, to: ISO 8601, UTC unless an offset is given); false with the reason when
    // a bound cannot be read or the period ends before it starts.
    public static bool TryPeriod(string? from, string? to, out DateTime? start, out DateTime? end, out string? error)
    {
        start = ParseTime(from);
        end = ParseTime(to);
        error = (from is not null && start is null) || (to is not null && end is null)
            ? "from and to must be ISO 8601 times"
            : start > end ? "from must not be after to" : null;
        return error is null;
    }

    private JsonObject Sign(string did, string patientDid, string recordType, DateTime start, DateTime end)
    {
        var content = new JsonObject
        {
            ["patientDid"] = patientDid,
            ["periodEnd"] = MfssiaAccessToken.Iso(end),
            ["periodStart"] = MfssiaAccessToken.Iso(start),
            ["recordType"] = recordType,
            ["source"] = config[MfssiaAccessToken.CustodianConfigKey],
        };
        var statement = content.DeepClone().AsObject();
        statement["signature"] = Base64Url.EncodeToString(key.Sign(Encoding.UTF8.GetBytes(content.ToJsonString())));
        statement["keyId"] = $"{did}#{key.KeyId}";
        return statement;
    }

    private static DateTime? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.UtcDateTime
            : null;
}
