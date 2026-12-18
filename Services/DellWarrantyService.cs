using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// Dell TechDirect warranty API (v5 asset-entitlements). Talks to Dell from this workstation;
/// nothing is sent to or run on the targets, which is why lookups sit outside the job engine
/// and never take a target gate.
///
/// Needs a TechDirect API key (client ID + secret, OAuth2 client credentials). The token lasts
/// an hour and is reused across batches and lookups for as long as this instance lives.
/// </summary>
public sealed class DellWarrantyService
{
    private const string TokenUrl = "https://apigtwb2c.us.dell.com/auth/oauth/v2/token";
    private const string EntitlementsUrl = "https://apigtwb2c.us.dell.com/PROD/sbil/eapi/v5/asset-entitlements";

    /// <summary>Dell's per-request limit on service tags.</summary>
    public const int BatchSize = 100;

    // HttpClient.Timeout cannot change after the first request, and the timeout is a setting, so
    // the limit is applied per request (Limited) and the client's own is switched off.
    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly string _clientId;
    private readonly string _secret;
    private string? _token;
    private DateTime _tokenExpires;

    public DellWarrantyService(string clientId, string secret)
    {
        _clientId = clientId;
        _secret = secret;
    }

    /// <summary>
    /// One answer per distinct tag asked about. A tag Dell leaves out of its reply comes back
    /// as not found rather than missing, so "asked, nothing there" is recorded and not re-asked
    /// by every full scan.
    /// </summary>
    public async Task<Dictionary<string, WarrantyInfo>> LookupAsync(IEnumerable<string> tags, CancellationToken ct)
    {
        var result = new Dictionary<string, WarrantyInfo>(StringComparer.OrdinalIgnoreCase);
        await foreach (var batch in LookupBatchesAsync(tags, ct).ConfigureAwait(false))
            foreach (var (tag, w) in batch) result[tag] = w;
        return result;
    }

    /// <summary>
    /// The same answers, one request's worth at a time, so the caller can show them as they
    /// arrive. Dell can take many seconds per request; waiting for every batch before showing
    /// anything made a working lookup look like one that had only been given one machine.
    /// </summary>
    public async IAsyncEnumerable<Dictionary<string, WarrantyInfo>> LookupBatchesAsync(
        IEnumerable<string> tags, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var batch in tags.Select(t => t.ToUpperInvariant()).Distinct().Chunk(BatchSize))
        {
            var json = await GetBatchAsync(batch, ct).ConfigureAwait(false);
            var now = DateTime.Now;
            var result = new Dictionary<string, WarrantyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in Parse(json, now)) result[w.ServiceTag] = w;
            foreach (var t in batch)
                if (!result.ContainsKey(t)) result[t] = new WarrantyInfo(t, false, null, null, "", "", now);
            yield return result;
        }
    }

    private async Task<string> GetBatchAsync(string[] tags, CancellationToken ct)
    {
        var url = BatchUrl(tags);
        for (int attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var (resp, body) = await Limited(t => Http.SendAsync(req, t), ct).ConfigureAwait(false);
            using var _ = resp;

            // A token can be revoked or expire early on Dell's side; fetch a fresh one once.
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) { _token = null; continue; }
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"Dell warranty API returned {(int)resp.StatusCode} {resp.ReasonPhrase}. {Short(body)}");
            return body;
        }
    }

    /// <summary>
    /// Plain commas between tags, as Dell's own examples send them. Escaping the whole list turned
    /// each comma into %2C, which a gateway is free to read as part of one long tag. Each tag is still
    /// escaped on its own, though IsServiceTag only lets letters and digits through anyway.
    /// </summary>
    public static string BatchUrl(IEnumerable<string> tags) =>
        $"{EntitlementsUrl}?servicetags={string.Join(',', tags.Select(Uri.EscapeDataString))}";

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTime.UtcNow < _tokenExpires) return _token;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = _clientId,
            ["client_secret"] = _secret
        });
        var (resp, body) = await Limited(t => Http.PostAsync(TokenUrl, form, t), ct).ConfigureAwait(false);
        using var _ = resp;
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest
                ? "Dell rejected the TechDirect client ID or secret. Check them under Settings."
                : $"Dell token request returned {(int)resp.StatusCode} {resp.ReasonPhrase}. {Short(body)}");

        using var doc = JsonDocument.Parse(body);
        _token = doc.RootElement.GetProperty("access_token").GetString()
                 ?? throw new HttpRequestException("Dell's token response had no access_token.");
        int life = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        // A minute's margin so a token does not expire between this check and Dell reading it.
        _tokenExpires = DateTime.UtcNow.AddSeconds(Math.Max(60, life - 60));
        return _token;
    }

    /// <summary>Sends and reads the body under the configured timeout. A timeout surfaces as a
    /// TimeoutException that says how long it waited; a caller's own cancellation stays a cancel.</summary>
    private static async Task<(HttpResponseMessage, string)> Limited(Func<CancellationToken, Task<HttpResponseMessage>> send,
                                                                    CancellationToken ct)
    {
        int seconds = Timing.Current.DellApiTimeoutSeconds;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var resp = await send(limit.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            return (resp, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Dell's warranty API did not answer within {seconds} seconds.");
        }
    }

    /// <summary>
    /// Platform-independent so it can be checked against canned replies. The end date is the
    /// latest across all entitlements: Dell lists the base warranty and each extension as
    /// separate rows, and the one that runs longest is the one that decides whether the machine
    /// is still covered.
    /// </summary>
    public static List<WarrantyInfo> Parse(string json, DateTime now)
    {
        var list = new List<WarrantyInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var a in doc.RootElement.EnumerateArray())
        {
            var tag = Str(a, "serviceTag").ToUpperInvariant();
            if (tag.Length == 0) continue;
            bool invalid = a.TryGetProperty("invalid", out var inv) && inv.ValueKind == JsonValueKind.True;

            DateTime? end = null;
            string level = "";
            if (a.TryGetProperty("entitlements", out var ents) && ents.ValueKind == JsonValueKind.Array)
            {
                foreach (var en in ents.EnumerateArray())
                {
                    if (Date(en, "endDate") is not { } d || (end is { } best && d <= best)) continue;
                    end = d;
                    level = Str(en, "serviceLevelDescription");
                }
            }

            list.Add(new WarrantyInfo(tag, !invalid, Date(a, "shipDate"), end, level,
                                      Str(a, "productLineDescription"), now));
        }
        return list;
    }

    /// <summary>
    /// Only machines whose own firmware says Dell are looked up. A VM or another vendor's
    /// serial sent to Dell would at best come back invalid and at worst match an unrelated
    /// Dell machine's tag.
    /// </summary>
    public static bool IsDell(string? model) =>
        model is not null && (model.StartsWith("Dell", StringComparison.OrdinalIgnoreCase)
                           || model.StartsWith("Alienware", StringComparison.OrdinalIgnoreCase));

    /// <summary>Dell tags are 7 alphanumerics; some older machines have 5.</summary>
    public static bool IsServiceTag(string? s) =>
        s is { Length: >= 5 and <= 7 } && s.All(char.IsAsciiLetterOrDigit);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";

    private static DateTime? Date(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.LocalDateTime.Date : null;

    private static string Short(string body)
    {
        body = body.Replace("\r", " ").Replace("\n", " ").Trim();
        return body.Length > 200 ? body[..200] + "…" : body;
    }
}
