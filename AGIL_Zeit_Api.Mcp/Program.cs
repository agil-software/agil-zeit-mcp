using AGIL_Zeit_Api.Mcp;

// Config via environment:
//   AGIL_API_BASEURL  base URL of the REST API (default http://localhost:5179)
//   AGIL_API_KEY      bearer key sent on every call (required)
//   AGIL_MANDANT_ID   optional: act as this Mandant on every call (X-Mandant-Id; key must be granted it)
//   AGIL_MCP_BEREICHE optional: offer only the tools of these Bereiche, e.g. "personal,auftraege"
//                     (see McpToolKatalog.Bereiche; empty/"alle" = every Bereich)
var baseUrl = Environment.GetEnvironmentVariable("AGIL_API_BASEURL") ?? "http://localhost:5179";
var apiKey = Environment.GetEnvironmentVariable("AGIL_API_KEY");
var mandantenId = Environment.GetEnvironmentVariable("AGIL_MANDANT_ID");
var bereiche = McpToolKatalog.BereicheLesen(Environment.GetEnvironmentVariable("AGIL_MCP_BEREICHE"), out var unbekannteBereiche);
if (unbekannteBereiche.Count > 0)
    Console.Error.WriteLine($"[agil-zeit-mcp] AGIL_MCP_BEREICHE: unknown Bereich(e) ignored: {string.Join(", ", unbekannteBereiche)}. "
        + $"Known: {string.Join(", ", McpToolKatalog.Bereiche.Keys)}.");

if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine("[agil-zeit-mcp] AGIL_API_KEY environment variable is required.");
    return 1;
}

// The base URL must be an absolute http(s) URI — anything else would only fail later, on the
// first tool call, with an opaque "request failed".
if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri)
    || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
{
    Console.Error.WriteLine($"[agil-zeit-mcp] AGIL_API_BASEURL is not an absolute http/https URL: '{baseUrl}'. "
        + "Example: https://api.example.com or http://localhost:5179");
    return 2;
}

if (baseUri.Scheme == Uri.UriSchemeHttp && !baseUri.IsLoopback)
{
    Console.Error.WriteLine("[agil-zeit-mcp] *** WARNING: AGIL_API_BASEURL uses plain HTTP to a non-local host. ***");
    Console.Error.WriteLine("[agil-zeit-mcp] *** The API key (and all data) travel in CLEARTEXT over the network.  ***");
    Console.Error.WriteLine("[agil-zeit-mcp] *** Use an https:// URL to the API (TLS on the API host / reverse proxy). ***");
}

Console.Error.WriteLine($"[agil-zeit-mcp] forwarding to {baseUri}"
    + (string.IsNullOrWhiteSpace(mandantenId) ? "" : $" as Mandant {mandantenId}")
    + (bereiche is null ? "" : $", Bereiche {string.Join(",", bereiche)}"));

using var api = new AgilApiClient(baseUri.ToString(), apiKey, mandantenId);
var server = new McpServer(api, bereiche);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    await server.RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
    // graceful shutdown
}

return 0;
