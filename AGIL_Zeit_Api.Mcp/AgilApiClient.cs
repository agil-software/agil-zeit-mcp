using System.Net.Http.Headers;
using System.Text;

namespace AGIL_Zeit_Api.Mcp;

/// <summary>The outcome of one REST call: success flag, raw body and the response ETag (when the API sent one).</summary>
public sealed record ApiResult(bool Ok, string Body, string? ETag);

/// <summary>
/// Thin HTTP client over the AGIL_Zeit REST API. Sends the configured API key as
/// a bearer token, so the API's auth, per-key scopes and rate limits apply to
/// every MCP tool call automatically. Returns the raw response body verbatim.
/// </summary>
public sealed class AgilApiClient : IDisposable
{
    /// <summary>Upper bound for one REST round-trip (booking a 200-line batch runs the app's payroll chain).</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseAddress;
    private readonly string _apiKey;
    private readonly string? _defaultMandant;
    private readonly IReadOnlyList<KeyValuePair<string, string>> _extraHeaders;

    /// <summary>The stdio host's client: owns its connection for the life of the process.</summary>
    public AgilApiClient(string baseUrl, string apiKey, string? mandantenId = null)
        : this(new HttpClient { Timeout = RequestTimeout }, baseUrl, apiKey, mandantenId)
    {
        _ownsHttp = true;
    }

    /// <summary>
    /// A client over a <b>shared</b> <see cref="HttpClient"/> (the HTTP host creates one instance per
    /// request, for the calling key). Key and Mandant travel per request, never as default headers,
    /// so the shared connection never carries one caller's identity into another caller's call.
    /// </summary>
    public AgilApiClient(HttpClient http, string baseUrl, string apiKey, string? mandantenId = null,
        IReadOnlyList<KeyValuePair<string, string>>? extraHeaders = null)
    {
        _http = http;
        _baseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _apiKey = apiKey;
        // Optionally act as a specific Mandant on every call (the key must be granted it).
        // A per-call mandantId on the individual methods overrides this default.
        _defaultMandant = string.IsNullOrWhiteSpace(mandantenId) ? null : mandantenId.Trim();
        _extraHeaders = extraHeaders ?? Array.Empty<KeyValuePair<string, string>>();
    }

    private static readonly AsyncLocal<bool> _probelauf = new();

    /// <summary>
    /// Whether the writes of the current tool call are a dry run (F-035b): <see cref="SendJsonAsync"/> then adds
    /// <c>dryRun=true</c>, the API runs the step and rolls it back. Flows with the call (AsyncLocal), so concurrent
    /// tool calls never see each other's value; the reads of the call (ETag lookups) are unaffected.
    /// </summary>
    public static bool Probelauf
    {
        get => _probelauf.Value;
        set => _probelauf.Value = value;
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string relativeUrl, string? mandantId)
    {
        var req = new HttpRequestMessage(method, new Uri(_baseAddress, relativeUrl));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var mandant = string.IsNullOrWhiteSpace(mandantId) ? _defaultMandant : mandantId.Trim();
        if (mandant is not null)
            req.Headers.Add("X-Mandant-Id", mandant);
        foreach (var (name, value) in _extraHeaders)
            req.Headers.TryAddWithoutValidation(name, value);
        return req;
    }

    /// <summary>
    /// GETs a relative URL; returns whether it succeeded, the body and the response ETag
    /// (single-record reads carry one, for the read-then-write <c>If-Match</c> flow).
    /// <paramref name="mandantId"/> optionally targets one Mandant for this call
    /// (sent as <c>X-Mandant-Id</c>; the key must be granted it, else the API returns 403).
    /// </summary>
    public async Task<ApiResult> GetAsync(string relativeUrl, string? mandantId, CancellationToken ct)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Get, relativeUrl, mandantId);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new ApiResult(resp.IsSuccessStatusCode, body, resp.Headers.ETag?.Tag);
        }
        catch (Exception ex)
        {
            return new ApiResult(false, RequestFailed(ex), null);
        }
    }

    /// <summary>
    /// Sends a JSON body (POST/PUT) to a write endpoint. The API requires an
    /// <c>Idempotency-Key</c> on every write; <paramref name="ifMatch"/> carries the ETag for
    /// optimistic concurrency (the full-replace PUTs REQUIRE a concrete one — missing → 428,
    /// stale → 412). Returns the body plus the response ETag (when present), so a follow-up
    /// update can use the read-then-write flow.
    /// <paramref name="mandantId"/> optionally targets one Mandant for this call (as in GetAsync).
    /// </summary>
    public async Task<ApiResult> SendJsonAsync(
        HttpMethod method, string relativeUrl, string jsonBody,
        string idempotencyKey, string? ifMatch, string? mandantId, CancellationToken ct)
    {
        try
        {
            if (Probelauf)
                relativeUrl += (relativeUrl.Contains('?') ? "&" : "?") + "dryRun=true";
            using var req = NewRequest(method, relativeUrl, mandantId);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            req.Headers.Add("Idempotency-Key", idempotencyKey);
            if (!string.IsNullOrWhiteSpace(ifMatch))
                req.Headers.TryAddWithoutValidation("If-Match", ifMatch.Trim());

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new ApiResult(resp.IsSuccessStatusCode, body, resp.Headers.ETag?.Tag);
        }
        catch (Exception ex)
        {
            return new ApiResult(false, RequestFailed(ex), null);
        }
    }

    private static string RequestFailed(Exception ex) =>
        $"{{\"error\":\"request failed\",\"detail\":{System.Text.Json.JsonSerializer.Serialize(ex.Message)}}}";

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
