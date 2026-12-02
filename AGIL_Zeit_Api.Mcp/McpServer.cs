using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AGIL_Zeit_Api.Mcp;

/// <summary>
/// Minimal Model Context Protocol server (JSON-RPC 2.0). Each tool forwards to a REST endpoint
/// via <see cref="AgilApiClient"/>. The message handling (<see cref="HandleMessageAsync"/>) is
/// separate from the transport: stdio here (<see cref="RunAsync"/>: newline-delimited, only
/// stdout carries protocol messages, diagnostics go to stderr); the AGIL Zeit API serves the
/// same handler over HTTP at <c>POST /mcp</c>.
/// </summary>
public sealed class McpServer
{
    /// <summary>Protocol revisions this server speaks; the newest is the default when the client asks for something else.</summary>
    private static readonly string[] SupportedProtocolVersions = { "2024-11-05", "2025-03-26", "2025-06-18" };
    private const string DefaultProtocolVersion = "2025-06-18";

    /// <summary>Version of the tool surface (kept in step with the stdio package's version).</summary>
    public const string ServerVersion = "1.2.0";

    private readonly AgilApiClient _api;
    private readonly IReadOnlySet<string>? _bereiche;

    /// <param name="api">The REST client (carries the caller's key and default Mandant).</param>
    /// <param name="bereiche">
    /// F-037: the Bereiche the user chose (<see cref="McpToolKatalog.Bereiche"/>); null = all. Independently of
    /// it, tools/list and prompts/list only offer what the key may use right now (<c>GET /api/v1/meta/operationen</c>).
    /// </param>
    public McpServer(AgilApiClient api, IReadOnlySet<string>? bereiche = null)
    {
        _api = api;
        _bereiche = bereiche;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        await using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        Console.Error.WriteLine($"[agil-zeit-mcp] stdio server {ServerVersion} started.");

        string? line;
        while (!ct.IsCancellationRequested && (line = await stdin.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (Exception ex) { Console.Error.WriteLine($"[mcp] parse error: {ex.Message}"); continue; }

            using (doc)
            {
                var response = await HandleMessageAsync(doc.RootElement, ct).ConfigureAwait(false);
                if (response is not null)
                {
                    stdout.Write(response);
                    stdout.Write('\n');
                }
            }
        }
    }

    /// <summary>
    /// Handles one JSON-RPC message and returns the response as a single JSON line — or
    /// <c>null</c> when none is due (a notification, or a message without a method).
    /// </summary>
    public async Task<string?> HandleMessageAsync(JsonElement root, CancellationToken ct)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var method = root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        var id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : (JsonElement?)null;
        if (method is null) return null;

        using var stdout = new StringWriter();
        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var negotiated = NegotiateProtocolVersion(root);
                    Write(stdout, id, w =>
                    {
                        w.WriteString("protocolVersion", negotiated);
                        w.WritePropertyName("capabilities");
                        w.WriteStartObject();
                        w.WritePropertyName("tools"); w.WriteStartObject(); w.WriteEndObject();
                        w.WritePropertyName("prompts"); w.WriteStartObject(); w.WriteEndObject();
                        w.WriteEndObject();
                        w.WritePropertyName("serverInfo");
                        w.WriteStartObject();
                        w.WriteString("name", "agil-zeit-mcp");
                        w.WriteString("version", ServerVersion);
                        w.WriteEndObject();
                    });
                    break;
                }

                case "notifications/initialized":
                case "notifications/cancelled":
                    break;

                case "ping":
                    Write(stdout, id, _ => { });
                    break;

                case "tools/list":
                {
                    var sichtbar = await SichtbareToolsAsync(ct).ConfigureAwait(false);
                    Write(stdout, id, w =>
                    {
                        w.WritePropertyName("tools");
                        w.WriteStartArray();
                        foreach (var tool in AlleTools.RootElement.GetProperty("tools").EnumerateArray())
                            if (sichtbar.Contains(tool.GetProperty("name").GetString()!))
                                tool.WriteTo(w);
                        w.WriteEndArray();
                    });
                    break;
                }

                case "prompts/list":
                {
                    var sichtbar = await SichtbareToolsAsync(ct).ConfigureAwait(false);
                    Write(stdout, id, w =>
                    {
                        w.WritePropertyName("prompts");
                        w.WriteStartArray();
                        foreach (var v in McpVorlagen.Alle.Where(v => v.Tools.All(sichtbar.Contains)))
                        {
                            w.WriteStartObject();
                            w.WriteString("name", v.Name);
                            w.WriteString("title", v.Titel);
                            w.WriteString("description", v.Beschreibung);
                            w.WritePropertyName("arguments");
                            w.WriteStartArray();
                            foreach (var a in v.Argumente)
                            {
                                w.WriteStartObject();
                                w.WriteString("name", a.Name);
                                w.WriteString("description", a.Beschreibung);
                                w.WriteBoolean("required", a.Pflicht);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    });
                    break;
                }

                case "prompts/get":
                    VorlageHolen(stdout, id, root);
                    break;

                case "tools/call":
                    await HandleToolCallAsync(stdout, id, root, ct).ConfigureAwait(false);
                    break;

                default:
                    WriteError(stdout, id, -32601, $"Method not found: {method}");
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mcp] handler error: {ex}");
            stdout.GetStringBuilder().Clear();
            WriteError(stdout, id, -32603, $"Internal error: {ex.Message}");
        }

        var text = stdout.ToString().TrimEnd('\n');
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Echoes the client's requested protocol revision when we support it, otherwise answers with
    /// the newest one we speak (the client then decides whether it can work with that).
    /// </summary>
    private static string NegotiateProtocolVersion(JsonElement root)
    {
        if (root.TryGetProperty("params", out var prms)
            && prms.ValueKind == JsonValueKind.Object
            && prms.TryGetProperty("protocolVersion", out var pv)
            && pv.ValueKind == JsonValueKind.String
            && pv.GetString() is string requested
            && Array.IndexOf(SupportedProtocolVersions, requested) >= 0)
        {
            return requested;
        }
        return DefaultProtocolVersion;
    }

    private async Task HandleToolCallAsync(TextWriter stdout, JsonElement? id, JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var prms))
        {
            WriteError(stdout, id, -32602, "Missing params");
            return;
        }

        var name = prms.TryGetProperty("name", out var n) ? n.GetString() : null;
        var args = prms.TryGetProperty("arguments", out var a) ? a : default;

        // Every tool accepts an optional 'mandantId' that targets one Mandant for this call
        // (sent as X-Mandant-Id; overrides the server-wide AGIL_MANDANT_ID default).
        var mandant = Arg(args, "mandantId");

        // F-035b: the heavy write tools take 'dryRun' — the API runs the step and rolls it back.
        var dryRun = name is not null && ProbelaufTools.Contains(name)
            && string.Equals(Arg(args, "dryRun"), "true", StringComparison.OrdinalIgnoreCase);
        AgilApiClient.Probelauf = dryRun;

        ApiResult result;
        switch (name)
        {
            case "whoami":
                result = await _api.GetAsync("api/v1/me", mandant, ct).ConfigureAwait(false);
                break;
            case "list_schreibfunktionen":
                result = await _api.GetAsync("api/v1/meta/schreibfunktionen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_domains":
                result = await _api.GetAsync("api/v1/meta/domains", mandant, ct).ConfigureAwait(false);
                break;
            case "list_zeiterfassung":
                result = await _api.GetAsync("api/v1/zeiterfassung" + Query(
                    ("cursor", Arg(args, "cursor")),
                    ("employeeId", Arg(args, "employeeId")),
                    ("from", Arg(args, "from")),
                    ("to", Arg(args, "to")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize")),
                    ("lohnartId", Arg(args, "lohnartId")),
                    ("artikelId", Arg(args, "artikelId")),
                    ("auftragId", Arg(args, "auftragId")),
                    ("gebucht", Arg(args, "gebucht")),
                    ("nurZuschlaege", Arg(args, "nurZuschlaege"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_zeiterfassung":
                if (Arg(args, "id") is not string zid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/zeiterfassung/{Uri.EscapeDataString(zid)}", mandant, ct).ConfigureAwait(false);
                break;
            case "list_erfassungsartikel":
                result = await _api.GetAsync("api/v1/zeiterfassung/artikel" + Query(
                    ("auftragId", Arg(args, "auftragId")),
                    ("datum", Arg(args, "datum")),
                    ("search", Arg(args, "search"))), mandant, ct).ConfigureAwait(false);
                break;
            case "create_time_entries":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung",
                    BuildJsonBody(args, TimeEntryFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "book_time_entries":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/buchen",
                    BuildJsonBody(args, BookingFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "update_time_entry":
            {
                if (Arg(args, "id") is not string utid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var url = $"api/v1/zeiterfassung/{Uri.EscapeDataString(utid)}";
                var current = await _api.GetAsync(url, mandant, ct).ConfigureAwait(false);
                if (!current.Ok) { result = current; break; }
                var r = await _api.SendJsonAsync(HttpMethod.Put, url, MergeTimeEntryBody(current.Body, args),
                    IdempotencyKey(name, args), Arg(args, "ifMatch") ?? current.ETag, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "delete_time_entry":
            {
                if (Arg(args, "id") is not string dtid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var url = $"api/v1/zeiterfassung/{Uri.EscapeDataString(dtid)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(url, mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                result = await _api.SendJsonAsync(HttpMethod.Delete, url, "{}", IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "correct_time_entries":
            {
                if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("korrekturen", out var items)
                    || items.ValueKind != JsonValueKind.Array)
                { WriteError(stdout, id, -32602, "Missing 'korrekturen'"); return; }

                // Every correction is read first (its ETag; a change also merges the fields not passed),
                // then the whole batch goes to the API in one call — all or nothing.
                using var ms = new MemoryStream();
                ApiResult? lesefehler = null;
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteStartArray("korrekturen");
                    foreach (var item in items.EnumerateArray())
                    {
                        if (Arg(item, "id") is not string kid) { WriteError(stdout, id, -32602, "Every correction needs an 'id'"); return; }
                        var loeschen = string.Equals(Arg(item, "aktion"), "loeschen", StringComparison.OrdinalIgnoreCase);
                        var ifMatch = Arg(item, "ifMatch");
                        string? merged = null;
                        if (!loeschen || ifMatch is null)
                        {
                            var current = await _api.GetAsync($"api/v1/zeiterfassung/{Uri.EscapeDataString(kid)}", mandant, ct).ConfigureAwait(false);
                            if (!current.Ok) { lesefehler = current; break; }
                            ifMatch ??= current.ETag;
                            if (!loeschen) merged = MergeTimeEntryBody(current.Body, item);
                        }
                        w.WriteStartObject();
                        w.WriteNumber("id", int.Parse(kid, System.Globalization.CultureInfo.InvariantCulture));
                        w.WriteString("aktion", loeschen ? "loeschen" : "aendern");
                        w.WriteString("ifMatch", ifMatch);
                        if (merged is not null)
                        {
                            using var doc = JsonDocument.Parse(merged);
                            foreach (var p in doc.RootElement.EnumerateObject()) p.WriteTo(w);
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                if (lesefehler is not null) { result = lesefehler; break; }
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/korrekturen",
                    Encoding.UTF8.GetString(ms.ToArray()), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_personal":
                result = await _api.GetAsync("api/v1/personal" + Query(
                    ("search", Arg(args, "search")),
                    ("activeOnly", Arg(args, "activeOnly")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_personal":
            {
                if (Arg(args, "id") is not string pid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var g = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(pid)}", mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "create_applicant":
            {
                var r = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/personal",
                    BuildJsonBody(args, ApplicantFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "update_applicant":
            {
                if (Arg(args, "id") is not string upid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await ReadMergeWriteAsync(name, $"api/v1/personal/{Uri.EscapeDataString(upid)}",
                    args, ApplicantFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "hire_applicant":
            {
                if (Arg(args, "id") is not string hpid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/personal/{Uri.EscapeDataString(hpid)}/einstellen",
                    BuildJsonBody(args, HireFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "list_adressen":
                result = await _api.GetAsync("api/v1/adressen" + Query(
                    ("search", Arg(args, "search")),
                    ("cursor", Arg(args, "cursor")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_adresse":
            {
                if (Arg(args, "id") is not string aid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var g = await _api.GetAsync($"api/v1/adressen/{Uri.EscapeDataString(aid)}", mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "create_adresse":
            {
                var r = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/adressen",
                    BuildJsonBody(args, AddressFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "update_adresse":
            {
                if (Arg(args, "id") is not string uadid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await ReadMergeWriteAsync(name, $"api/v1/adressen/{Uri.EscapeDataString(uadid)}",
                    args, AddressFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "get_adresse_kommission":
            {
                if (Arg(args, "id") is not string gkaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                if (Arg(args, "kommissionId") is not string gkid) { WriteError(stdout, id, -32602, "Missing 'kommissionId'"); return; }
                var g = await _api.GetAsync(
                    $"api/v1/adressen/{Uri.EscapeDataString(gkaid)}/kommissionen/{Uri.EscapeDataString(gkid)}", mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "create_adresse_kommission":
            {
                if (Arg(args, "id") is not string ckaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/adressen/{Uri.EscapeDataString(ckaid)}/kommissionen",
                    BuildJsonBody(args, KommissionFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "update_adresse_kommission":
            {
                if (Arg(args, "id") is not string ukaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                if (Arg(args, "kommissionId") is not string ukid) { WriteError(stdout, id, -32602, "Missing 'kommissionId'"); return; }
                result = await ReadMergeWriteAsync(name,
                    $"api/v1/adressen/{Uri.EscapeDataString(ukaid)}/kommissionen/{Uri.EscapeDataString(ukid)}",
                    args, KommissionFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_auftraege":
                result = await _api.GetAsync("api/v1/auftraege" + Query(
                    ("search", Arg(args, "search")),
                    ("customerId", Arg(args, "customerId")),
                    ("employeeId", Arg(args, "employeeId")),
                    ("openOnly", Arg(args, "openOnly")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_auftrag":
            {
                if (Arg(args, "id") is not string oid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var g = await _api.GetAsync($"api/v1/auftraege/{Uri.EscapeDataString(oid)}", mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "close_auftrag":
            case "reopen_auftrag":
            {
                if (Arg(args, "id") is not string caid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var action = name == "close_auftrag" ? "abschliessen" : "wiedereroeffnen";
                var r = await _api.SendJsonAsync(HttpMethod.Post,
                    $"api/v1/auftraege/{Uri.EscapeDataString(caid)}/{action}",
                    "{}", IdempotencyKey(name, args), Arg(args, "ifMatch"), mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "set_auftrag_einsatzende":
            {
                if (Arg(args, "id") is not string seid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var baseUrl = $"api/v1/auftraege/{Uri.EscapeDataString(seid)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(baseUrl, mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                var r = await _api.SendJsonAsync(HttpMethod.Post, baseUrl + "/einsatzende",
                    BuildJsonBody(args, EinsatzendeFields), IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "create_verrechnungssatz":
            case "update_verrechnungssatz":
            case "delete_verrechnungssatz":
            case "recalculate_verrechnungssaetze":
            {
                if (Arg(args, "id") is not string vaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var listUrl = $"api/v1/auftraege/{Uri.EscapeDataString(vaid)}/verrechnungssaetze";
                var vsId = Arg(args, "verrechnungssatzId");
                if (name is "update_verrechnungssatz" or "delete_verrechnungssatz" && vsId is null)
                {
                    WriteError(stdout, id, -32602, "Missing 'verrechnungssatzId'");
                    return;
                }

                // The rates' ETag (and, for an update, the current row) come from the list.
                var current = await _api.GetAsync(listUrl, mandant, ct).ConfigureAwait(false);
                if (!current.Ok) { result = current; break; }
                var ifMatch = Arg(args, "ifMatch") ?? current.ETag;
                var key = IdempotencyKey(name, args);
                switch (name)
                {
                    case "create_verrechnungssatz":
                        result = Wrapped(await _api.SendJsonAsync(HttpMethod.Post, listUrl, BuildJsonBody(args, RateFields),
                            key, ifMatch, mandant, ct).ConfigureAwait(false));
                        break;
                    case "update_verrechnungssatz":
                        if (FindById(current.Body, vsId!) is not string row)
                        {
                            result = new ApiResult(false, $"Billing rate {vsId} does not belong to assignment {vaid} (see list_auftrag_verrechnungssaetze).", null);
                            break;
                        }
                        result = Wrapped(await _api.SendJsonAsync(HttpMethod.Put, $"{listUrl}/{Uri.EscapeDataString(vsId!)}",
                            MergeJsonBody(row, args, RateFields), key, ifMatch, mandant, ct).ConfigureAwait(false));
                        break;
                    case "delete_verrechnungssatz":
                        result = Wrapped(await _api.SendJsonAsync(HttpMethod.Delete, $"{listUrl}/{Uri.EscapeDataString(vsId!)}",
                            "{}", key, ifMatch, mandant, ct).ConfigureAwait(false));
                        break;
                    default:
                        result = Wrapped(await _api.SendJsonAsync(HttpMethod.Post, listUrl + "/berechnen",
                            BuildJsonBody(args, RecalculateRateFields), key, ifMatch, mandant, ct).ConfigureAwait(false));
                        break;
                }
                break;
            }
            case "update_auftrag":
            {
                if (Arg(args, "id") is not string uaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await ReadMergeWriteAsync(name, $"api/v1/auftraege/{Uri.EscapeDataString(uaid)}",
                    args, AuftragUpdateFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "create_anfrage":
            {
                var r = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/auftraege/anfragen",
                    BuildJsonBody(args, AnfrageFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "assign_auftrag":
            {
                if (Arg(args, "id") is not string zaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/auftraege/{Uri.EscapeDataString(zaid)}/zuteilen",
                    BuildJsonBody(args, AssignFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "list_adresse_kommissionen":
                if (Arg(args, "id") is not string akid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/adressen/{Uri.EscapeDataString(akid)}/kommissionen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_auftrag_pausen":
            case "list_auftrag_zeiten":
            case "list_auftrag_untersuchungen":
            case "list_auftrag_unterweisungen":
            case "list_auftrag_schutzkleidung":
            case "list_auftrag_artikel":
            case "list_auftrag_verrechnungssaetze":
            case "list_auftrag_vergleichslohn":
            {
                if (Arg(args, "id") is not string said) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var sub = name["list_auftrag_".Length..]; // e.g. "pausen", "verrechnungssaetze"
                result = await _api.GetAsync($"api/v1/auftraege/{Uri.EscapeDataString(said)}/{sub}", mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_rechnungen":
                result = await _api.GetAsync("api/v1/rechnungen" + Query(
                    ("search", Arg(args, "search")),
                    ("customerId", Arg(args, "customerId")),
                    ("unpaidOnly", Arg(args, "unpaidOnly")),
                    ("draftsOnly", Arg(args, "draftsOnly")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_abrechnungsvorschau":
                result = await _api.GetAsync("api/v1/rechnungen/vorschau" + Query(
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis")),
                    ("kundeId", Arg(args, "kundeId")),
                    ("auftragId", Arg(args, "auftragId"))), mandant, ct).ConfigureAwait(false);
                break;
            case "create_rechnungsentwurf":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/rechnungen/entwuerfe",
                    BuildJsonBody(args, RechnungsentwurfFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "discard_rechnungsentwurf":
            {
                if (Arg(args, "id") is not string reid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var url = $"api/v1/rechnungen/{Uri.EscapeDataString(reid)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(url, mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                result = await _api.SendJsonAsync(HttpMethod.Delete, url, "{}", IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "get_rechnung":
                if (Arg(args, "id") is not string rid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/rechnungen/{Uri.EscapeDataString(rid)}", mandant, ct).ConfigureAwait(false);
                break;
            case "list_rechnung_zeilen":
                if (Arg(args, "id") is not string rzid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/rechnungen/{Uri.EscapeDataString(rzid)}/zeilen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_rechnung_zahlungseingaenge":
                if (Arg(args, "id") is not string rpid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/rechnungen/{Uri.EscapeDataString(rpid)}/zahlungseingaenge", mandant, ct).ConfigureAwait(false);
                break;
            case "list_rechnungsarten":
                result = await _api.GetAsync("api/v1/meta/rechnungsarten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_zahlungsarten":
                result = await _api.GetAsync("api/v1/meta/zahlungsarten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_rechnungsbedingungen":
                result = await _api.GetAsync("api/v1/meta/rechnungsbedingungen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_mandanten":
                result = await _api.GetAsync("api/v1/meta/mandanten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_lohnarten":
                result = await _api.GetAsync("api/v1/meta/lohnarten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_adressenarten":
                result = await _api.GetAsync("api/v1/meta/adressenarten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_berufe":
                result = await _api.GetAsync("api/v1/meta/berufe" + Query(
                    ("search", Arg(args, "search"))), mandant, ct).ConfigureAwait(false);
                break;
            case "list_tarifvertraege":
                result = await _api.GetAsync("api/v1/meta/tarifvertraege", mandant, ct).ConfigureAwait(false);
                break;
            case "list_kostenstellen":
                result = await _api.GetAsync("api/v1/meta/kostenstellen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_kostentraeger":
                result = await _api.GetAsync("api/v1/meta/kostentraeger", mandant, ct).ConfigureAwait(false);
                break;
            case "list_schichtplaene":
                result = await _api.GetAsync("api/v1/meta/schichtplaene", mandant, ct).ConfigureAwait(false);
                break;
            // ---- overview ----
            case "get_kennzahlen":
                result = await _api.GetAsync("api/v1/uebersicht/kennzahlen" + Query(("tage", Arg(args, "tage"))), mandant, ct).ConfigureAwait(false);
                break;
            case "list_abwesenheiten":
                result = await _api.GetAsync("api/v1/uebersicht/abwesenheiten", mandant, ct).ConfigureAwait(false);
                break;
            case "list_auslaufende_einsaetze":
                result = await _api.GetAsync("api/v1/uebersicht/auslaufende-einsaetze" + Query(("tage", Arg(args, "tage"))), mandant, ct).ConfigureAwait(false);
                break;
            case "list_erinnerungen":
                result = await _api.GetAsync("api/v1/uebersicht/erinnerungen" + Query(
                    ("artId", Arg(args, "artId")),
                    ("maxTageUeberfaellig", Arg(args, "maxTageUeberfaellig")),
                    ("erstelltVon", Arg(args, "erstelltVon")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;

            // ---- contact persons ----
            case "list_adresse_ansprechpartner":
                if (Arg(args, "id") is not string apl) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/adressen/{Uri.EscapeDataString(apl)}/ansprechpartner", mandant, ct).ConfigureAwait(false);
                break;
            case "get_adresse_ansprechpartner":
            {
                if (SubUrl(args, "adressen", "ansprechpartner", "ansprechpartnerId") is not string url) { WriteError(stdout, id, -32602, "Missing 'id' or 'ansprechpartnerId'"); return; }
                var g = await _api.GetAsync(url, mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "create_adresse_ansprechpartner":
            {
                if (Arg(args, "id") is not string apc) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/adressen/{Uri.EscapeDataString(apc)}/ansprechpartner",
                    BuildJsonBody(args, AnsprechpartnerFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "update_adresse_ansprechpartner":
            {
                if (SubUrl(args, "adressen", "ansprechpartner", "ansprechpartnerId") is not string url) { WriteError(stdout, id, -32602, "Missing 'id' or 'ansprechpartnerId'"); return; }
                result = await ReadMergeWriteAsync(name, url, args, AnsprechpartnerFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_adresse_arbeitsplaetze":
                if (Arg(args, "id") is not string awl) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/adressen/{Uri.EscapeDataString(awl)}/arbeitsplaetze", mandant, ct).ConfigureAwait(false);
                break;
            case "create_arbeitsplatz":
                if (Arg(args, "id") is not string awc) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/adressen/{Uri.EscapeDataString(awc)}/arbeitsplaetze",
                    BuildJsonBody(args, ArbeitsplatzCreateFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;

            // ---- contact history (of an address or of a person) ----
            case "list_kontakte":
            {
                if (KontaktBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                result = await _api.GetAsync(url + Query(
                    ("nurWiedervorlagen", Arg(args, "nurWiedervorlagen")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            }
            case "get_kontakt":
            {
                if (KontaktBase(args) is not string url || Arg(args, "kontaktId") is not string kid) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'kontaktId'"); return; }
                var g = await _api.GetAsync($"{url}/{Uri.EscapeDataString(kid)}", mandant, ct).ConfigureAwait(false);
                result = Wrapped(g);
                break;
            }
            case "create_kontakt":
            {
                if (KontaktBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, url,
                    BuildJsonBody(args, KontaktFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "update_kontakt":
            {
                if (KontaktBase(args) is not string url || Arg(args, "kontaktId") is not string kid) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'kontaktId'"); return; }
                result = await ReadMergeWriteAsync(name, $"{url}/{Uri.EscapeDataString(kid)}", args, KontaktFields, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_kontaktarten":
                result = await _api.GetAsync("api/v1/meta/kontaktarten", mandant, ct).ConfigureAwait(false);
                break;

            // ---- e-mail drafts (sending stays in the program) ----
            case "create_email_entwurf":
            {
                if (EmailEntwurfBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, url,
                    BuildJsonBody(args, EmailEntwurfFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "get_email_entwurf":
            {
                if (EmailEntwurfBase(args) is not string url || Arg(args, "kontaktId") is not string kid) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'kontaktId'"); return; }
                result = Wrapped(await _api.GetAsync($"{url}/{Uri.EscapeDataString(kid)}", mandant, ct).ConfigureAwait(false));
                break;
            }
            case "discard_email_entwurf":
            {
                if (EmailEntwurfBase(args) is not string url || Arg(args, "kontaktId") is not string kid) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'kontaktId'"); return; }
                var mailUrl = $"{url}/{Uri.EscapeDataString(kid)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(mailUrl, mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                result = await _api.SendJsonAsync(HttpMethod.Delete, mailUrl, "{}", IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                break;
            }

            // ---- documents (of an address, a person or an assignment) ----
            case "list_dokumente":
            {
                if (DokumentBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                result = await _api.GetAsync(url + Query(
                    ("search", Arg(args, "search")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            }
            case "get_dokument":
            {
                if (DokumentBase(args) is not string url || Arg(args, "dokumentId") is not string did) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'dokumentId'"); return; }
                result = await _api.GetAsync($"{url}/{Uri.EscapeDataString(did)}", mandant, ct).ConfigureAwait(false);
                break;
            }
            case "get_dokument_inhalt":
            {
                if (DokumentBase(args) is not string url || Arg(args, "dokumentId") is not string did) { WriteError(stdout, id, -32602, "Missing 'parent', 'parentId' or 'dokumentId'"); return; }
                var dokUrl = $"{url}/{Uri.EscapeDataString(did)}";
                var meta = await _api.GetAsync(dokUrl, mandant, ct).ConfigureAwait(false);
                if (!meta.Ok) { result = meta; break; }
                using (var m = JsonDocument.Parse(meta.Body))
                {
                    if (m.RootElement.TryGetProperty("groesse", out var g) && g.TryGetInt64(out var bytes) && bytes > MaxInhaltBytes)
                    {
                        result = new ApiResult(false, JsonSerializer.Serialize(new
                        {
                            error = $"The file has {bytes} bytes; this tool hands out at most {MaxInhaltBytes} bytes. "
                                + $"Download it over REST: GET /{dokUrl}/inhalt.",
                        }), null);
                        break;
                    }
                }
                var inhalt = await _api.GetAsync(dokUrl + "/inhalt?format=base64", mandant, ct).ConfigureAwait(false);
                result = inhalt.Ok ? inhalt with { Body = TextInhalt(inhalt.Body) } : inhalt;
                break;
            }
            case "upload_dokument":
            {
                if (DokumentBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, url,
                    BuildJsonBody(args, DokumentFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            }
            case "list_dokumentvorlagen":
            {
                var bereich = Arg(args, "parent")?.Trim().ToLowerInvariant() switch
                {
                    "adresse" => "adressen",
                    "personal" => "personal",
                    "auftrag" => "auftraege",
                    _ => null,
                };
                if (bereich is null) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' ('adresse', 'personal' or 'auftrag')"); return; }
                result = await _api.GetAsync("api/v1/meta/dokumentvorlagen" + Query(
                    ("bereich", bereich),
                    ("search", Arg(args, "search"))), mandant, ct).ConfigureAwait(false);
                break;
            }
            case "create_dokument_aus_vorlage":
            {
                if (DokumentBase(args) is not string url) { WriteError(stdout, id, -32602, "Missing or invalid 'parent' / 'parentId'"); return; }
                if (Arg(args, "vorlageId") is null) { WriteError(stdout, id, -32602, "Missing 'vorlageId'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, url + "/aus-vorlage",
                    BuildJsonBody(args, AusVorlageFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            }

            // ---- absences / vacation ----
            case "list_fehlzeitenartikel":
                result = await _api.GetAsync("api/v1/zeiterfassung/fehlzeitenartikel", mandant, ct).ConfigureAwait(false);
                break;
            case "create_fehlzeit":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/fehlzeiten",
                    BuildJsonBody(args, FehlzeitFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "remove_fehlzeiten":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/fehlzeiten/entfernen",
                    BuildJsonBody(args, FehlzeitEntfernenFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "rebook_fehlzeiten":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/fehlzeiten/umbuchen",
                    BuildJsonBody(args, FehlzeitUmbuchenFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "get_urlaub":
                if (Arg(args, "id") is not string uid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(uid)}/urlaub", mandant, ct).ConfigureAwait(false);
                break;
            case "list_beschaeftigungen":
                if (Arg(args, "id") is not string bid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(bid)}/beschaeftigungen", mandant, ct).ConfigureAwait(false);
                break;
            case "set_austritt":
            {
                if (Arg(args, "id") is not string aid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var baseUrl = $"api/v1/personal/{Uri.EscapeDataString(aid)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(baseUrl + "/beschaeftigungen", mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                var r = await _api.SendJsonAsync(HttpMethod.Post, baseUrl + "/austritt",
                    BuildJsonBody(args, AustrittFields), IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "list_lohnvorgaben":
                if (Arg(args, "id") is not string lvid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(lvid)}/lohnvorgaben", mandant, ct).ConfigureAwait(false);
                break;
            case "set_umstufung":
            {
                if (Arg(args, "id") is not string uid2) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var baseUrl = $"api/v1/personal/{Uri.EscapeDataString(uid2)}";
                var ifMatch = Arg(args, "ifMatch");
                if (ifMatch is null)
                {
                    var current = await _api.GetAsync(baseUrl + "/lohnvorgaben", mandant, ct).ConfigureAwait(false);
                    if (!current.Ok) { result = current; break; }
                    ifMatch = current.ETag;
                }
                var r = await _api.SendJsonAsync(HttpMethod.Post, baseUrl + "/umstufung",
                    BuildJsonBody(args, UmstufungFields), IdempotencyKey(name, args), ifMatch, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }

            // ---- qualifications (skills, occupations) and "Wer passt?" ----
            case "get_qualifikationen":
                if (Arg(args, "id") is not string gqid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(gqid)}/qualifikationen", mandant, ct).ConfigureAwait(false);
                break;
            case "add_kenntnis":
            case "update_kenntnis":
            case "remove_kenntnis":
            case "add_beruf":
            case "update_beruf":
            case "remove_beruf":
            {
                if (Arg(args, "id") is not string qid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var personUrl = $"api/v1/personal/{Uri.EscapeDataString(qid)}";
                var isBeruf = name.EndsWith("_beruf", StringComparison.Ordinal);
                var rowArg = isBeruf ? "berufId" : "kenntnisId";
                var rowId = Arg(args, rowArg);
                if (!name.StartsWith("add_", StringComparison.Ordinal) && rowId is null)
                {
                    WriteError(stdout, id, -32602, $"Missing '{rowArg}'");
                    return;
                }

                // The ETag (and, for an update, the current row) come from the person's qualifications.
                var current = await _api.GetAsync(personUrl + "/qualifikationen", mandant, ct).ConfigureAwait(false);
                if (!current.Ok) { result = current; break; }
                var ifMatch = Arg(args, "ifMatch") ?? current.ETag;
                var key = IdempotencyKey(name, args);
                var listUrl = personUrl + (isBeruf ? "/berufe" : "/kenntnisse");
                var fields = isBeruf ? BerufFields : KenntnisFields;
                if (name.StartsWith("add_", StringComparison.Ordinal))
                {
                    result = Wrapped(await _api.SendJsonAsync(HttpMethod.Post, listUrl, BuildJsonBody(args, fields),
                        key, ifMatch, mandant, ct).ConfigureAwait(false));
                    break;
                }
                if (FindInList(current.Body, isBeruf ? "berufe" : "kenntnisse", rowId!) is not string row)
                {
                    result = new ApiResult(false, $"{(isBeruf ? "Occupation" : "Skill")} {rowId} does not belong to person {qid} (see get_qualifikationen).", null);
                    break;
                }
                var rowUrl = $"{listUrl}/{Uri.EscapeDataString(rowId!)}";
                if (name.StartsWith("remove_", StringComparison.Ordinal))
                {
                    result = Wrapped(await _api.SendJsonAsync(HttpMethod.Delete, rowUrl, "{}", key, ifMatch, mandant, ct).ConfigureAwait(false));
                    break;
                }
                // A new occupation text without an id must not keep the old id (the id wins on the API side).
                if (isBeruf && args.TryGetProperty("beruf", out _) && !args.TryGetProperty("berufsId", out _))
                    row = WithoutProperty(row, "berufsId");
                result = Wrapped(await _api.SendJsonAsync(HttpMethod.Put, rowUrl, MergeJsonBody(row, args, fields),
                    key, ifMatch, mandant, ct).ConfigureAwait(false));
                break;
            }
            case "list_kenntnisse":
                result = await _api.GetAsync("api/v1/meta/kenntnisse" + Query(("search", Arg(args, "search"))), mandant, ct).ConfigureAwait(false);
                break;
            case "list_kenntnisbewertungen":
                result = await _api.GetAsync("api/v1/meta/kenntnisbewertungen", mandant, ct).ConfigureAwait(false);
                break;
            case "list_bewerber_suchprofile":
                result = await _api.GetAsync("api/v1/meta/bewerber-suchprofile" + Query(("nurAktive", Arg(args, "nurAktive"))), mandant, ct).ConfigureAwait(false);
                break;
            case "find_passende_bewerber":
                if (Arg(args, "id") is not string pbid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/auftraege/{Uri.EscapeDataString(pbid)}/passende-bewerber" + Query(
                    ("vorlageId", Arg(args, "vorlageId")),
                    ("vorlageAutomatisch", Arg(args, "vorlageAutomatisch")),
                    ("mindestProzent", Arg(args, "mindestProzent")),
                    ("mitKo", Arg(args, "mitKo")),
                    ("max", Arg(args, "max"))), mandant, ct).ConfigureAwait(false);
                break;

            // ---- applicant pipeline ----
            case "list_bewerberstufen":
                result = await _api.GetAsync("api/v1/meta/bewerberstufen", mandant, ct).ConfigureAwait(false);
                break;
            case "get_bewerber_pipeline":
                if (Arg(args, "id") is not string bpid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(bpid)}/pipeline", mandant, ct).ConfigureAwait(false);
                break;
            case "move_bewerber_stufe":
                if (Arg(args, "id") is not string bmid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/personal/{Uri.EscapeDataString(bmid)}/pipeline/stufe",
                    BuildJsonBody(args, StageFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "set_bewerber_wiedervorlage":
                if (Arg(args, "id") is not string bwid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Put, $"api/v1/personal/{Uri.EscapeDataString(bwid)}/pipeline/wiedervorlage",
                    BuildJsonBody(args, FollowUpFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "list_gespraechsnotizen":
                if (Arg(args, "id") is not string gnid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.GetAsync($"api/v1/personal/{Uri.EscapeDataString(gnid)}/gespraechsnotizen", mandant, ct).ConfigureAwait(false);
                break;
            case "create_gespraechsnotiz":
                if (Arg(args, "id") is not string gcid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/personal/{Uri.EscapeDataString(gcid)}/gespraechsnotizen",
                    BuildJsonBody(args, NoteFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "propose_absage":
                if (Arg(args, "id") is not string paid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/personal/{Uri.EscapeDataString(paid)}/absage-vorschlag",
                    BuildJsonBody(args, ReasonFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "list_stellenanzeigen":
                result = await _api.GetAsync("api/v1/stellenanzeigen" + Query(
                    ("search", Arg(args, "search")),
                    ("activeOnly", Arg(args, "activeOnly")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;

            // ---- employee contact data / workplace ----
            case "update_personal_kontaktdaten":
            {
                if (Arg(args, "id") is not string pkid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                result = await ReadMergeWriteAsync(name, $"api/v1/personal/{Uri.EscapeDataString(pkid)}/kontaktdaten",
                    args, KontaktdatenFields, mandant, ct, readUrl: $"api/v1/personal/{Uri.EscapeDataString(pkid)}").ConfigureAwait(false);
                break;
            }
            case "apply_arbeitsplatz":
            {
                if (Arg(args, "id") is not string aaid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/auftraege/{Uri.EscapeDataString(aaid)}/arbeitsplatz",
                    BuildJsonBody(args, ArbeitsplatzFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }

            // ---- planning ----
            case "list_planung":
                result = await _api.GetAsync("api/v1/planung" + Query(
                    ("auftragId", Arg(args, "auftragId")),
                    ("mitarbeiterId", Arg(args, "mitarbeiterId")),
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis"))), mandant, ct).ConfigureAwait(false);
                break;
            case "plan_tage":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/planung/tage",
                    BuildJsonBody(args, PlanFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "remove_planung":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/planung/tage/entfernen",
                    BuildJsonBody(args, PlanRemoveFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "book_planung":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/planung/uebernehmen",
                    BuildJsonBody(args, PlanRemoveFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;

            // ---- assignment create ----
            case "create_auftrag":
            {
                var r = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/auftraege",
                    BuildJsonBody(args, AuftragCreateFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }
            case "create_folgeauftrag":
            {
                if (Arg(args, "id") is not string faid) { WriteError(stdout, id, -32602, "Missing 'id'"); return; }
                var r = await _api.SendJsonAsync(HttpMethod.Post, $"api/v1/auftraege/{Uri.EscapeDataString(faid)}/folgeauftrag",
                    BuildJsonBody(args, FolgeauftragFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                result = Wrapped(r);
                break;
            }

            // ---- evaluations (read-only) ----
            case "get_lohnjournal":
                if (Arg(args, "monat") is not string ljm) { WriteError(stdout, id, -32602, "Missing 'monat'"); return; }
                result = await _api.GetAsync("api/v1/zeiterfassung/lohnjournal" + Query(
                    ("monat", ljm),
                    ("mitarbeiterId", Arg(args, "mitarbeiterId")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_monatsabschluss":
                if (Arg(args, "monat") is not string mam) { WriteError(stdout, id, -32602, "Missing 'monat'"); return; }
                result = await _api.GetAsync("api/v1/zeiterfassung/monatsabschluss" + Query(
                    ("monat", mam),
                    ("mitarbeiterId", Arg(args, "mitarbeiterId")),
                    ("abgeschlossen", Arg(args, "abgeschlossen")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_lohnexport_pruefung":
                if (Arg(args, "monat") is not string lem) { WriteError(stdout, id, -32602, "Missing 'monat'"); return; }
                result = await _api.GetAsync("api/v1/zeiterfassung/lohnexport" + Query(
                    ("monat", lem),
                    ("nurAuffaellige", Arg(args, "nurAuffaellige")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_fibu_export_pruefung":
                if (Arg(args, "von") is not string fev || Arg(args, "bis") is not string feb) { WriteError(stdout, id, -32602, "Missing 'von' or 'bis'"); return; }
                result = await _api.GetAsync("api/v1/rechnungen/fibu-export" + Query(
                    ("von", fev),
                    ("bis", feb),
                    ("nurAuffaellige", Arg(args, "nurAuffaellige")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "set_monatsabschluss":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/monatsabschluss",
                    BuildJsonBody(args, MonatsabschlussFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "list_verfuegbare_mitarbeiter":
                result = await _api.GetAsync("api/v1/personal/verfuegbar" + Query(
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis")),
                    ("search", Arg(args, "search")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "get_statistik_mitarbeiter":
            case "get_statistik_kunden":
            case "get_statistik_kostenstellen":
            case "get_statistik_mandanten":
                result = await _api.GetAsync("api/v1/kennzahlen/" + name["get_statistik_".Length..] + Query(
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis"))), mandant, ct).ConfigureAwait(false);
                break;

            // ---- payroll information (read-only) ----
            case "list_abschlaege":
                result = await _api.GetAsync("api/v1/zeiterfassung/abschlaege" + Query(
                    ("mitarbeiterId", Arg(args, "mitarbeiterId")),
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis")),
                    ("page", Arg(args, "page")),
                    ("pageSize", Arg(args, "pageSize"))), mandant, ct).ConfigureAwait(false);
                break;
            case "list_freigaben":
                result = await _api.GetAsync("api/v1/zeiterfassung/freigaben" + Query(
                    ("von", Arg(args, "von")),
                    ("bis", Arg(args, "bis")),
                    ("status", Arg(args, "status"))), mandant, ct).ConfigureAwait(false);
                break;

            case "create_abschlag":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/abschlaege",
                    BuildJsonBody(args, AbschlagFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;
            case "decide_freigaben":
                result = await _api.SendJsonAsync(HttpMethod.Post, "api/v1/zeiterfassung/freigaben/entscheiden",
                    BuildJsonBody(args, FreigabeFields), IdempotencyKey(name, args), ifMatch: null, mandant, ct).ConfigureAwait(false);
                break;

            default:
                WriteError(stdout, id, -32602, $"Unknown tool: {name}");
                return;
        }

        if (dryRun && result.Ok)
            result = result with { Body = ProbelaufBody(result.Body) };

        Write(stdout, id, w =>
        {
            w.WritePropertyName("content");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", result.Body);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", !result.Ok);
        });
    }

    /// <summary>
    /// Read-merge-write for the full-replace PUTs: GET the current record (with its ETag), build the
    /// complete PUT body from the current values of every allowlisted field, overlay only the
    /// arguments the caller supplied (an explicit null / empty string CLEARS a field), and send
    /// <c>If-Match</c> = the ETag just read — or the caller's own <c>ifMatch</c> when given, so a
    /// deliberately stale value still yields 412. A failed GET (e.g. 404) is returned as-is, so it
    /// surfaces as the tool error.
    /// </summary>
    private async Task<ApiResult> ReadMergeWriteAsync(string tool, string relativeUrl, JsonElement args,
        string[] fields, string? mandant, CancellationToken ct, string? readUrl = null)
    {
        // readUrl: where the current record is read when the PUT addresses a sub-resource of it.
        var current = await _api.GetAsync(readUrl ?? relativeUrl, mandant, ct).ConfigureAwait(false);
        if (!current.Ok)
            return current;

        var ifMatch = Arg(args, "ifMatch") ?? current.ETag;
        var r = await _api.SendJsonAsync(HttpMethod.Put, relativeUrl,
            MergeJsonBody(current.Body, args, fields), IdempotencyKey(tool, args), ifMatch, mandant, ct).ConfigureAwait(false);
        return Wrapped(r);
    }

    /// <summary>
    /// The writable applicant fields (Phase 19d allowlist), in the REST contract's camelCase names.
    /// Tool arguments outside this list (id, ifMatch, idempotencyKey) never reach the request body.
    /// The names are identical on the GET detail (PersonalDetailResponse) and the PUT request
    /// (UpdateApplicantRequest), which is what the read-merge-write relies on.
    /// </summary>
    private static readonly string[] ApplicantFields =
    {
        "name", "vorname", "salutation", "birthDate", "birthPlace",
        "street", "postalCode", "city", "country", "phone1", "phone2", "email",
        "applicationDate", "applicantStatusId", "applicantRating", "applicantNote",
        "desiredLocation", "salaryExpectation", "trainedAs", "remarks",
    };

    private static readonly string[] HireFields =
    {
        "eintrittAm", "tarifvertragId", "entgeltgruppe", "bundesland", "vorlagePersonalId",
        "wochenstunden", "arbeitstageProWoche",
    };

    /// <summary>Identical on AuftragDetailResponse (GET) and UpdateAuftragRequest (PUT) — see read-merge-write.</summary>
    private static readonly string[] AuftragUpdateFields =
    {
        "description", "jobDescription", "specialAgreements", "requiredSkills",
        "customerEmployeeNumber", "kommissionId",
    };

    private static readonly string[] EinsatzendeFields = { "einsatzBis", "ohneEnde", "unproduktiveTrennen" };
    private static readonly string[] AustrittFields =
    {
        "ausgeschiedenAm", "austrittAufheben", "beschaeftigungId", "einsaetzeBeenden", "grund", "kuendigungDurch",
        "kuendigungAusgesprochenAm", "kuendigungZum", "kuendigungSchriftlich",
    };
    private static readonly string[] UmstufungFields = { "gueltigAb", "tarifvertragId", "entgeltgruppe", "uebertariflicheZulage" };
    // Same names as list_auftrag_verrechnungssaetze returns, so an update can merge over the row read.
    private static readonly string[] RateFields =
        { "validFrom", "price", "basis", "employeeWage", "assignmentBonus", "aboveScaleBonus", "sectorBonus" };
    private static readonly string[] RecalculateRateFields = { "preiseBehalten" };

    /// <summary>The element of a JSON array whose <c>id</c> equals <paramref name="id"/>, as JSON text.</summary>
    private static string? FindById(string arrayJson, string id)
    {
        using var doc = JsonDocument.Parse(arrayJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        foreach (var e in doc.RootElement.EnumerateArray())
            if (e.TryGetProperty("id", out var v) && v.ToString() == id)
                return e.GetRawText();
        return null;
    }

    // Same names as get_qualifikationen returns, so an update can merge over the row read.
    private static readonly string[] KenntnisFields = { "kenntnisart", "kenntnis", "bewertungId", "berufserfahrung" };
    private static readonly string[] BerufFields = { "berufsId", "beruf", "bezeichnung", "aktiv" };

    /// <summary>The element of the array property <paramref name="arrayProperty"/> whose <c>id</c> equals <paramref name="id"/>.</summary>
    private static string? FindInList(string objectJson, string arrayProperty, string id)
    {
        using var doc = JsonDocument.Parse(objectJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty(arrayProperty, out var list) || list.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var e in list.EnumerateArray())
            if (e.TryGetProperty("id", out var v) && v.ToString() == id)
                return e.GetRawText();
        return null;
    }

    /// <summary>The JSON object without one property.</summary>
    private static string WithoutProperty(string objectJson, string property)
    {
        using var doc = JsonDocument.Parse(objectJson);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name != property)
                    p.WriteTo(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static readonly string[] AnfrageFields =
    {
        "customerId", "berufsId", "deployedFrom", "deployedTo",
        "description", "jobDescription", "specialAgreements", "hourlyRate", "basis",
    };

    private static readonly string[] AssignFields = { "personalId", "einsatzAb" };

    /// <summary>Identical on AdresseResponse (GET) and Create/UpdateAddressRequest — see read-merge-write.</summary>
    private static readonly string[] AddressFields =
    {
        "customerNumber", "name1", "name2", "fullName", "addressType", "country",
        "postalCode", "city", "phone", "email", "customerSince", "active",
    };

    /// <summary>Identical on AdresseKommissionResponse (GET) and Create/UpdateKommissionRequest.</summary>
    private static readonly string[] KommissionFields =
    {
        "commission", "teamNumber", "active", "isProjectNumber",
        "projectAttempt", "projectNumberNumeric", "validFrom", "validTo",
    };

    /// <summary>The batch of day lines is passed through verbatim (the API validates each line).</summary>
    private static readonly string[] TimeEntryFields = { "entries" };

    private static readonly string[] BookingFields = { "ids" };
    private static readonly string[] RechnungsentwurfFields = { "kundeId", "von", "bis", "auftragId", "rechnungsdatum" };

    /// <summary>Identical on AnsprechpartnerResponse (GET) and Create/UpdateAnsprechpartnerRequest.</summary>
    private static readonly string[] AnsprechpartnerFields =
    {
        "salutation", "title", "firstName", "lastName", "position", "department",
        "phone1", "phone2", "mobile", "fax", "email", "note",
    };

    /// <summary>CreateArbeitsplatzRequest.</summary>
    private static readonly string[] ArbeitsplatzCreateFields =
    {
        "name", "vorlageArbeitsplatzId", "isDefault", "validFrom", "validTo", "costCenter", "costBearer",
    };

    /// <summary>Identical on KontaktResponse (GET) and Create/UpdateKontaktRequest.</summary>
    private static readonly string[] KontaktFields =
    {
        "note", "subject", "contactType", "contactType2", "contactPersonId", "followUpOn", "rating",
    };

    /// <summary>EmailEntwurfRequest.</summary>
    private static readonly string[] EmailEntwurfFields =
    {
        "betreff", "text", "an", "cc", "bcc", "ansprechpartnerId", "wiedervorlageAm",
    };

    /// <summary>The contact fields of PersonalDetailResponse that UpdateKontaktdatenRequest replaces.</summary>
    private static readonly string[] KontaktdatenFields =
    {
        "street", "postalCode", "city", "country", "phone1", "phone2", "email", "remarks",
    };

    private static readonly string[] FehlzeitFields =
    {
        "mitarbeiterId", "artikelId", "von", "bis", "auftragId", "bemerkung", "mitWochenenden",
    };

    private static readonly string[] FehlzeitEntfernenFields = { "mitarbeiterId", "von", "bis", "artikelId" };
    private static readonly string[] MonatsabschlussFields = { "monat", "abschliessen", "mitarbeiterIds", "ungebuchteIgnorieren" };

    private static readonly string[] FehlzeitUmbuchenFields =
    {
        "mitarbeiterId", "von", "bis", "artikelId", "bisherigerArtikelId", "bemerkung",
    };

    private static readonly string[] StageFields = { "stage", "reason" };
    private static readonly string[] FollowUpFields = { "on", "reason" };
    private static readonly string[] NoteFields = { "text" };
    private static readonly string[] ReasonFields = { "reason" };
    private static readonly string[] ArbeitsplatzFields = { "arbeitsplatzId" };

    private static readonly string[] PlanFields =
    {
        "auftragId", "von", "bis", "stunden", "artikelId", "beginn", "ende", "pause", "mitWochenenden",
    };

    private static readonly string[] PlanRemoveFields = { "auftragId", "von", "bis" };

    private static readonly string[] AuftragCreateFields =
    {
        "customerId", "berufsId", "deployedFrom", "deployedTo", "description", "jobDescription",
        "specialAgreements", "hourlyRate", "basis", "arbeitsplatzId", "contactPersonId", "personalId",
    };

    private static readonly string[] FolgeauftragFields = { "deployedFrom", "deployedTo", "personalId" };

    private static readonly string[] AbschlagFields = { "mitarbeiterId", "betrag", "datum" };

    private static readonly string[] FreigabeFields = { "freigeben", "ablehnen", "notiz", "zuruecknehmen" };

    /// <summary>URL of a sub-resource record: api/v1/{parent}/{id}/{resource}/{subId}; null when an id is missing.</summary>
    private static string? SubUrl(JsonElement args, string parent, string resource, string subIdArg) =>
        Arg(args, "id") is string parentId && Arg(args, subIdArg) is string subId
            ? $"api/v1/{parent}/{Uri.EscapeDataString(parentId)}/{resource}/{Uri.EscapeDataString(subId)}"
            : null;

    /// <summary>
    /// Base URL of a contact history: 'parent' says whose ("adresse" or "personal"), 'parentId' which one.
    /// </summary>
    /// <summary>The largest file get_dokument_inhalt hands to an agent (base64 grows it by a third).</summary>
    private const long MaxInhaltBytes = 3 * 1024 * 1024;

    private static readonly string[] DokumentFields = { "dateiname", "inhaltBase64", "inhaltText", "betreff" };

    private static readonly string[] AusVorlageFields = { "vorlageId", "ansprechpartnerId", "betreff" };

    private static string? DokumentBase(JsonElement args)
    {
        if (Arg(args, "parentId") is not string parentId)
            return null;
        return Arg(args, "parent")?.Trim().ToLowerInvariant() switch
        {
            "adresse" => $"api/v1/adressen/{Uri.EscapeDataString(parentId)}/dokumente",
            "personal" => $"api/v1/personal/{Uri.EscapeDataString(parentId)}/dokumente",
            "auftrag" => $"api/v1/auftraege/{Uri.EscapeDataString(parentId)}/dokumente",
            _ => null,
        };
    }

    /// <summary>
    /// Text files (text/*, JSON, XML) come back as 'inhaltText' instead of base64, so the agent can read them
    /// directly; everything else keeps 'inhaltBase64'.
    /// </summary>
    private static string TextInhalt(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var type = root.TryGetProperty("contentType", out var t) ? t.GetString() ?? "" : "";
        var text = type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || type.Contains("json", StringComparison.OrdinalIgnoreCase)
            || type.Contains("xml", StringComparison.OrdinalIgnoreCase);
        if (!text || !root.TryGetProperty("inhaltBase64", out var b64) || b64.GetString() is not string s)
            return body;
        string inhalt;
        try { inhalt = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(s)); }
        catch (Exception) { return body; }   // not UTF-8: leave it as base64
        if (inhalt.Length > 0 && inhalt[0] == '﻿') inhalt = inhalt[1..];
        var copy = new Dictionary<string, object?>();
        foreach (var p in root.EnumerateObject())
            if (p.Name != "inhaltBase64")
                copy[p.Name] = p.Value.Clone();
        copy["inhaltText"] = inhalt;
        return JsonSerializer.Serialize(copy);
    }

    private static string? KontaktBase(JsonElement args)
    {
        if (Arg(args, "parentId") is not string parentId)
            return null;
        return Arg(args, "parent")?.Trim().ToLowerInvariant() switch
        {
            "adresse" => $"api/v1/adressen/{Uri.EscapeDataString(parentId)}/kontakte",
            "personal" => $"api/v1/personal/{Uri.EscapeDataString(parentId)}/kontakte",
            _ => null,
        };
    }

    private static string? EmailEntwurfBase(JsonElement args)
    {
        if (Arg(args, "parentId") is not string parentId)
            return null;
        return Arg(args, "parent")?.Trim().ToLowerInvariant() switch
        {
            "adresse" => $"api/v1/adressen/{Uri.EscapeDataString(parentId)}/email-entwuerfe",
            "personal" => $"api/v1/personal/{Uri.EscapeDataString(parentId)}/email-entwuerfe",
            _ => null,
        };
    }

    /// <summary>Builds a JSON request body from the allowlisted tool arguments, verbatim.</summary>
    private static string BuildJsonBody(JsonElement args, string[] fields)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (args.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in fields)
                {
                    if (args.TryGetProperty(field, out var v)
                        && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        w.WritePropertyName(field);
                        v.WriteTo(w);
                    }
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Builds the full PUT body: for each allowlisted field, the caller's argument when supplied
    /// (null / empty string = clear, i.e. the field is omitted and the API nulls it), otherwise the
    /// value from the current record (<paramref name="currentJson"/>, the GET response).
    /// </summary>
    private static string MergeJsonBody(string currentJson, JsonElement args, string[] fields)
    {
        using var current = JsonDocument.Parse(currentJson);
        var cur = current.RootElement;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var field in fields)
            {
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(field, out var supplied))
                {
                    if (IsClear(supplied)) continue;      // explicit clear → omitted → null on the API side
                    w.WritePropertyName(field);
                    supplied.WriteTo(w);
                }
                else if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(field, out var existing)
                         && existing.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    w.WritePropertyName(field);
                    existing.WriteTo(w);
                }
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// The PUT body of a time-entry correction from the current line (GET) and the caller's arguments.
    /// The GET carries <c>datum</c> as a timestamp and the note as <c>bemerkungFehlzeit</c>; the PUT wants
    /// a plain date and <c>bemerkung</c>. Hours follow the program's rule: new times without
    /// <c>stunden</c> → the hours are derived from them again; new <c>stunden</c> without times → the old
    /// times are dropped (the program clears them when hours are typed).
    /// </summary>
    private static string MergeTimeEntryBody(string currentJson, JsonElement args)
    {
        using var current = JsonDocument.Parse(currentJson);
        var cur = current.RootElement;
        bool Supplied(string f) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(f, out _);
        var neueZeiten = Supplied("von") || Supplied("bis") || Supplied("pause");
        var neueStunden = Supplied("stunden");

        (string Put, string Get)[] fields =
        {
            ("datum", "datum"), ("stunden", "stunden"), ("von", "von"), ("bis", "bis"), ("pause", "pause"),
            ("auftragId", "auftragId"), ("artikelId", "artikelId"), ("lohnartId", "lohnartId"),
            ("costCenter", "costCenter"), ("costBearer", "costBearer"), ("bemerkung", "bemerkungFehlzeit"),
        };

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var (put, get) in fields)
            {
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(put, out var supplied))
                {
                    if (IsClear(supplied)) continue;
                    w.WritePropertyName(put);
                    supplied.WriteTo(w);
                    continue;
                }
                if (put == "stunden" && neueZeiten) continue;
                if (put is "von" or "bis" or "pause" && neueStunden && !neueZeiten) continue;
                if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(get, out var existing)
                    || existing.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    continue;
                w.WritePropertyName(put);
                if (put == "datum" && existing.ValueKind == JsonValueKind.String && existing.GetString() is { Length: >= 10 } d)
                    w.WriteStringValue(d[..10]);
                else
                    existing.WriteTo(w);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>An argument the caller passed as null or "" means "clear this field".</summary>
    private static bool IsClear(JsonElement v) =>
        v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || (v.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetString()));

    /// <summary>
    /// The Idempotency-Key for a write: the caller's <c>idempotencyKey</c> when supplied, otherwise a
    /// DETERMINISTIC hash of tool name + canonical arguments — so a retried call with the same
    /// arguments carries the same key and the API replays the first result instead of creating a
    /// second record. Format: "mcp-" + first 48 hex chars of SHA-256(tool + "\n" + canonical JSON of
    /// the arguments with keys sorted, idempotencyKey excluded).
    /// </summary>
    private static string IdempotencyKey(string tool, JsonElement args)
    {
        if (Arg(args, "idempotencyKey") is string explicitKey && !string.IsNullOrWhiteSpace(explicitKey))
            return explicitKey.Trim();

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            WriteCanonical(w, args, excludeTopLevel: "idempotencyKey");
        }
        var material = Encoding.UTF8.GetBytes(tool + "\n").Concat(ms.ToArray()).ToArray();
        var hex = Convert.ToHexString(SHA256.HashData(material)).ToLowerInvariant();
        return "mcp-" + hex[..48];
    }

    /// <summary>Canonical JSON: object keys sorted ordinally (recursively), everything else verbatim.</summary>
    private static void WriteCanonical(Utf8JsonWriter w, JsonElement e, string? excludeTopLevel = null)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (excludeTopLevel is not null && p.Name == excludeTopLevel) continue;
                    w.WritePropertyName(p.Name);
                    WriteCanonical(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) WriteCanonical(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                w.WriteStartObject(); w.WriteEndObject();   // no arguments at all
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    /// <summary>
    /// Wraps a successful single-record response as {"etag", "data"} so the ETag (for If-Match on a
    /// later update) travels with it. The shape is the same whether or not the API sent an ETag — an
    /// idempotent replay carries none, and then "etag" is null. A failure is passed on as it is.
    /// </summary>
    private static ApiResult Wrapped(ApiResult r) =>
        r.Ok ? r with { Body = $"{{\"etag\":{JsonSerializer.Serialize(r.ETag)},\"data\":{r.Body}}}" } : r;

    /// <summary>The write tools that take <c>dryRun</c> (F-035b) — their REST actions carry <c>[ProbelaufMoeglich]</c>.</summary>
    internal static readonly HashSet<string> ProbelaufTools = new(StringComparer.Ordinal)
    {
        "hire_applicant", "assign_auftrag", "set_auftrag_einsatzende", "set_austritt", "set_umstufung",
        "create_time_entries", "book_time_entries", "update_time_entry", "delete_time_entry", "correct_time_entries",
        "create_fehlzeit", "remove_fehlzeiten", "rebook_fehlzeiten", "set_monatsabschluss", "book_planung",
        "create_rechnungsentwurf", "discard_rechnungsentwurf",
    };

    private const string ProbelaufHinweis =
        "Probelauf: der Schritt wurde vollständig ausgeführt und danach zurückgerollt – es wurde nichts gespeichert. "
        + "So sähe das Ergebnis aus; zum Ausführen denselben Aufruf ohne dryRun wiederholen.";

    /// <summary>Marks the answer of a dry run so it is never mistaken for a saved change.</summary>
    private static string ProbelaufBody(string body)
    {
        try
        {
            using var _ = JsonDocument.Parse(body);
            return $"{{\"dryRun\":true,\"hinweis\":{JsonSerializer.Serialize(ProbelaufHinweis)},\"ergebnis\":{body}}}";
        }
        catch (JsonException)
        {
            return $"{{\"dryRun\":true,\"hinweis\":{JsonSerializer.Serialize(ProbelaufHinweis)},\"ergebnis\":{JsonSerializer.Serialize(body)}}}";
        }
    }

    /// <summary>Reads an argument as its string form (string value or raw JSON for numbers/bools).</summary>
    private static string? Arg(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v))
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => v.GetString(),
            _ => v.GetRawText(),
        };
    }

    private static string Query(params (string Key, string? Val)[] parts)
    {
        var pairs = parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Val))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Val!)}");
        var q = string.Join("&", pairs);
        return q.Length == 0 ? string.Empty : "?" + q;
    }

    private const string RetryNote =
        " Retrying with the same arguments is safe (the server replays the first result — a replayed result "
        + "carries \"etag\": null, read the record again if you need its ETag); pass a different "
        + "idempotencyKey only if you really want a second, identical record.";

    private const string IdempotencyArg =
        "Optional idempotency key. When omitted it is DERIVED from the arguments (same arguments → same key → "
        + "the API replays the first result instead of writing twice). Only pass your own value if you "
        + "deliberately want a second, identical write.";

    private const string MandantRequiredNote =
        " Every write needs an active Mandant: when whoami shows no 'mandantenStammId', pass 'mandantId' (or set "
        + "AGIL_MANDANT_ID), else the API answers 400 MANDANT_REQUIRED.";

    private static void WriteToolList(Utf8JsonWriter w)
    {
        w.WritePropertyName("tools");
        w.WriteStartArray();

        SimpleTool(w, "whoami", "Who am I",
            "Returns the calling API key's Mandanten and scopes, and under which name it writes ('writtenBy' — the AGIL "
            + "program user the key is bound to, 'benutzer', or else the key's description) (GET /api/v1/me). "
            + "'mandantenStammId' = the Mandant this call runs as (empty = all combined). 'alleMandanten' true = the key "
            + "may use EVERY Mandant (then 'accessibleMandanten' is empty — that does not mean none); otherwise "
            + "'accessibleMandanten' lists the allowed ids. Names: list_mandanten. No required arguments.");
        SimpleTool(w, "list_schreibfunktionen", "List write functions",
            "Lists the write functions and whether the active Mandant allows them ('aktiv'), plus whether writes are "
            + "enabled on the API at all ('schreibenAktiviert'). The customer switches functions off in the AGIL program's "
            + "options; a write tool of a switched-off function fails with 403 WRITE_FUNCTION_DISABLED (its 'funktion' is "
            + "the 'name' here) — then tell the user, do not retry. You cannot change these switches. Needs a Mandant "
            + "('mandantId' for an all-access key). No scope required.");
        SimpleTool(w, "list_domains", "List data domains", "Lists the data domains the API exposes with their list URLs and required scopes (GET /api/v1/meta/domains). No required arguments.");

        PagedTool(w, "list_zeiterfassung", "List time entries",
            "Lists time/wage entries (Zeiterfassung), tenant-scoped and paginated. Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                IntProp(w2, "employeeId", "Filter by employee id (Personal_ID).");
                StrProp(w2, "from", "Earliest date (ISO yyyy-MM-dd), inclusive.");
                StrProp(w2, "to", "Latest date (ISO yyyy-MM-dd), inclusive.");
                StrProp(w2, "cursor", "Cursor pagination for large sets: pass empty for the first page, then echo the response's nextCursor. Ignores 'page'.");
                StrProp(w2, "lohnartId", "Only these wage categories, comma-separated (list_lohnarten): e.g. '2' sick, '3' vacation, '8' unpaid vacation (uU), '6' excused absence, '60' unexcused absence (FU).");
                IntProp(w2, "artikelId", "Only this booking article (list_erfassungsartikel).");
                IntProp(w2, "auftragId", "Only this assignment.");
                BoolProp(w2, "gebucht", "true = only booked lines, false = only lines not booked yet.");
                BoolProp(w2, "nurZuschlaege", "true = only lines whose article is a surcharge (night, Sunday, overtime …).");
            });
        IdTool(w, "get_zeiterfassung", "Get time entry", "Reads a single time entry by id. Requires scope zeiterfassung:read.");

        SimpleTool(w, "list_erfassungsartikel", "List booking articles",
            "Lists the Erfassungsartikel (booking articles: Normalstunden, Überstunden, Krank, …) that may be booked. "
            + "With 'auftragId' (and optionally 'datum') it returns exactly the list the AGIL app offers for that "
            + "assignment on that day; without an assignment, the articles bookable without one. ALWAYS use this to "
            + "pick the artikelId before create_time_entries — without an article a line can never be booked. "
            + "The full list is long (often 100+ articles): pass 'search' (e.g. 'Arbeitsstunden', 'Nacht', 'Krank') "
            + "to get only the matching ones. 'bezeichnung' is the article name, 'lohnart' its wage-type category. "
            + "Prices/rates are only filled with scope financials:read. Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                IntProp(w2, "auftragId", "Assignment (Auftrag) the hours belong to — resolve via list_auftraege.");
                StrProp(w2, "datum", "Day the article must be valid on (ISO yyyy-MM-dd, default today). Conditions are time-versioned.");
                StrProp(w2, "search", "Optional filter: article name, article number or wage-type category contains this text (case-insensitive).");
            });

        // Time-entry writes. Both need writes enabled on the API (Writes:Enabled) and the key to
        // hold zeiterfassung:write. Handing over and booking are deliberately separate steps.
        WriteTool(w, "create_time_entries", "Hand over time entries", destructive: false,
            "Hands recorded working times over to AGIL Zeit: creates one time entry per day line and wires it to the "
            + "employee's employment month and calendar day, exactly like the application does — e.g. when transcribing "
            + "a Stundenzettel. The lines are RECORDED BUT NOT BOOKED: wage amount, surcharges and monthly values only "
            + "appear after booking (book_time_entries, or a human in the app). Set 'artikelId' (from "
            + "list_erfassungsartikel) if the lines should be bookable at all. The batch is all-or-nothing: if one line "
            + "fails, nothing is written and the error lists the offending line index in 'entryErrors'. Rejected: closed "
            + "payroll months, days that already carry billed times, months without employment, applicants, and unknown "
            + "employee/assignment/article references. Max 500 lines. Requires scope zeiterfassung:write."
            + RetryNote + MandantRequiredNote,
            required: new[] { "entries" },
            props: w2 =>
            {
                ObjArrProp(w2, "entries",
                    "The day lines to hand over (1-500).",
                    itemRequired: new[] { "mitarbeiterId", "datum" },
                    itemProps: w3 =>
                    {
                        IntProp(w3, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal. Required.");
                        StrProp(w3, "datum", "The day worked (ISO yyyy-MM-dd). Required.");
                        NumProp(w3, "stunden", "Hours worked (0-24). Required unless 'von' and 'bis' are both given.");
                        StrProp(w3, "von", "Start time as recorded, e.g. '07:00'.");
                        StrProp(w3, "bis", "End time as recorded, e.g. '16:00'.");
                        StrProp(w3, "pause", "Break as recorded, e.g. '0:30'.");
                        IntProp(w3, "auftragId", "Assignment the hours belong to — resolve via list_auftraege. Without it the line cannot be billed.");
                        IntProp(w3, "artikelId", "Erfassungsartikel — resolve via list_erfassungsartikel. Needed to book the line later.");
                        IntProp(w3, "lohnartId", "Wage type (default 1 = Normalstunden, or the article's own) — see list_lohnarten.");
                        StrProp(w3, "costCenter", "Kostenstelle.");
                        StrProp(w3, "costBearer", "Kostenträger.");
                        StrProp(w3, "bemerkung", "Free-text note kept with the line.");
                    });
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        WriteTool(w, "book_time_entries", "Book time entries", destructive: true,
            "BOOKS handed-over times by calling the AGIL application's own booking chain — the same operation as pressing "
            + "'Buchen' in the app: wage amount per line, surcharges via the Vorschlagswesen (a Sunday shift for instance "
            + "creates its surcharge line automatically), monthly and travel-cost calculation, 50-day frist and monthly "
            + "hours. This is PAYROLL-RELEVANT and IRREVERSIBLE via the API — confirm with the user before calling; "
            + "only book times that were confirmed. Expects the ids returned by "
            + "create_time_entries; every line needs an article and an hour count. The whole batch is checked first and "
            + "only booked when everything is bookable; already booked or already billed lines, closed payroll months and "
            + "other tenants' lines are refused. A booked line cannot be booked twice; corrections go through "
            + "update_time_entry / delete_time_entry. Max 200 ids. Amounts in the response need scope financials:read. "
            + "Requires scope zeiterfassung:write." + RetryNote + MandantRequiredNote,
            required: new[] { "ids" },
            props: w2 =>
            {
                IntArrProp(w2, "ids", "Ids of the time entries to book (1-200), as returned by create_time_entries.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        WriteTool(w, "update_time_entry", "Correct a time entry", destructive: true,
            "Corrects ONE time entry (find it with list_zeiterfassung). Only the fields you pass change; the tool reads "
            + "the line first and writes it back with its ETag (concurrent edit → 412: re-read and retry). New 'von'/'bis' "
            + "without 'stunden' → the hours are derived again by the program's calculation; new 'stunden' without times "
            + "→ the old times are dropped. A line that is NOT BOOKED yet (handed over) can change everything incl. day, "
            + "assignment, article and wage type. A BOOKED line (wage type 1, working hours) can change times, hours, "
            + "article, cost centre/bearer and note — the AGIL application then RECALCULATES THE DAY (surcharges, monthly "
            + "hours, monthly values, travel costs, hour accounts); the answer lists surcharge lines it created or "
            + "removed. This is PAYROLL-RELEVANT — confirm with the user first. Refused (409 TIME_ENTRY_REJECTED): "
            + "invoiced lines, closed payroll months, lines the program generated itself (surcharges — correct the base "
            + "line instead), booked absences, and a new day/assignment/wage type on a booked line (delete it and hand "
            + "it over again). Returns {\"etag\", \"data\"}. Requires scope zeiterfassung:write." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The time entry id (from list_zeiterfassung / create_time_entries).");
                StrProp(w2, "datum", "New day (ISO yyyy-MM-dd) — unbooked lines only.");
                NumProp(w2, "stunden", "Hours (0-24).");
                StrProp(w2, "von", "Start time, e.g. '07:00'. Empty string clears it.");
                StrProp(w2, "bis", "End time, e.g. '16:00'. Empty string clears it.");
                StrProp(w2, "pause", "Break, e.g. '0:30'. Empty string clears it.");
                IntProp(w2, "auftragId", "Assignment — unbooked lines only (pass null to remove it).");
                IntProp(w2, "artikelId", "Erfassungsartikel — resolve via list_erfassungsartikel.");
                IntProp(w2, "lohnartId", "Wage type — unbooked lines only.");
                StrProp(w2, "costCenter", "Kostenstelle. Empty string clears it.");
                StrProp(w2, "costBearer", "Kostenträger. Empty string clears it.");
                StrProp(w2, "bemerkung", "Note kept with the line. Empty string clears it.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        WriteTool(w, "delete_time_entry", "Delete a time entry", destructive: true,
            "Deletes ONE time entry. A line that is not booked yet is simply removed. A BOOKED line (wage type 1) is "
            + "removed and the AGIL application recalculates the day: its surcharge lines disappear with it, monthly "
            + "hours and hour accounts follow, an empty calendar day is removed. The program has no 'storno' for time "
            + "entries — this is the correction. PAYROLL-RELEVANT and not undoable — confirm with the user first. "
            + "A booked ABSENCE line (vacation, sickness …) is removed the same way and the vacation account is "
            + "updated; for a whole period use remove_fehlzeiten. "
            + "Refused (409 TIME_ENTRY_REJECTED): invoiced lines (cancel the invoice in the app first), closed payroll "
            + "months, lines the program generated itself, other special wage types (e.g. flexitime). Requires scope zeiterfassung:write."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The time entry id.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        WriteTool(w, "correct_time_entries", "Correct several time entries at once", destructive: true,
            "Corrects up to 200 time entries in ONE call, ALL OR NOTHING: each correction changes (aktion 'aendern', "
            + "default) or deletes (aktion 'loeschen') one line exactly like update_time_entry / delete_time_entry — same "
            + "fields, same refusals, same recalculation of the day for booked lines — in the order given, in one "
            + "transaction. The tool reads every line first (its ETag; for a change only the fields you pass change). If "
            + "one correction fails NOTHING is changed and 'entryErrors' lists each failed one (index, id, grund "
            + "ungueltig|nicht_gefunden|veraltet|abgelehnt, error). Two booked lines of the same day: the first one's "
            + "recalculation may change the second one's version → 412; correct those one by one. PAYROLL-RELEVANT — "
            + "confirm with the user first (try dryRun first for a large batch). Requires scope zeiterfassung:write."
            + RetryNote + MandantRequiredNote,
            required: new[] { "korrekturen" },
            props: w2 =>
            {
                ObjArrProp(w2, "korrekturen",
                    "The corrections (1-200, every line at most once), processed in this order.",
                    itemRequired: new[] { "id" },
                    itemProps: w3 =>
                    {
                        IntProp(w3, "id", "The time entry id (from list_zeiterfassung).");
                        StrProp(w3, "aktion", "'aendern' (default) or 'loeschen'.");
                        StrProp(w3, "datum", "New day (ISO yyyy-MM-dd) — unbooked lines only.");
                        NumProp(w3, "stunden", "Hours (0-24).");
                        StrProp(w3, "von", "Start time, e.g. '07:00'. Empty string clears it.");
                        StrProp(w3, "bis", "End time, e.g. '16:00'. Empty string clears it.");
                        StrProp(w3, "pause", "Break, e.g. '0:30'. Empty string clears it.");
                        IntProp(w3, "auftragId", "Assignment — unbooked lines only.");
                        IntProp(w3, "artikelId", "Erfassungsartikel — resolve via list_erfassungsartikel.");
                        IntProp(w3, "lohnartId", "Wage type — unbooked lines only.");
                        StrProp(w3, "costCenter", "Kostenstelle. Empty string clears it.");
                        StrProp(w3, "costBearer", "Kostenträger. Empty string clears it.");
                        StrProp(w3, "bemerkung", "Note kept with the line. Empty string clears it.");
                        StrProp(w3, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                    });
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        PagedTool(w, "list_personal", "List employees",
            "Lists employees (Personal), tenant-scoped and paginated; each record carries its mandantId. "
            + "Pass 'mandantId' to list/count a single Mandant (totalCount is then that Mandant's total). "
            + "Requires scope personal:read.",
            extra: w2 =>
            {
                StrProp(w2, "search", "Filter by name (Nachname/Vorname contains).");
                StrProp(w2, "activeOnly", "Set to true to return only active employees.");
            });
        IdTool(w, "get_personal", "Get employee / applicant",
            "Reads a single employee or applicant by id (full detail incl. isApplicant, hiredAs — the job title the "
            + "person was hired as ('eingestellt als') — and the applicant fields). Returns {\"etag\": ..., \"data\": {...}}: "
            + "the 'etag' is the record's current version for update_applicant's 'ifMatch'. Requires scope personal:read.");

        // Applicant (Bewerber) writes. All need the API deployment to have writes enabled
        // (Writes:Enabled) and the key to hold personal:write.
        WriteTool(w, "create_applicant", "Create applicant", destructive: false,
            "Creates an APPLICANT (Bewerber) in the Personal master data — e.g. from a parsed CV. The row is created "
            + "as an applicant (no hire date); the applicant number is assigned by the AGIL app. Hire the applicant "
            + "later with hire_applicant; payroll/tax/bank data remain app-only (exit: set_austritt, regrading: set_umstufung). The tenant "
            + "comes from the key's active Mandant. Returns the created record plus its 'etag'. "
            + "Requires scope personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "name" },
            props: w2 =>
            {
                ApplicantProps(w2, forCreate: true);
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_applicant", "Update applicant", destructive: true,
            "Changes fields of an APPLICANT (Bewerber). Only the fields you pass are changed; the tool reads the "
            + "current record first and writes it back with its ETag (concurrent edits → 412, then re-read and retry). "
            + "To CLEAR a field pass an empty string. Only applicants can be updated; a hired employee returns 409 "
            + "NOT_APPLICANT (use hire_applicant to hire, everything after hiring is app-side). Optionally pass "
            + "'ifMatch' (the 'etag' from get_personal/create_applicant) to insist on that exact version — it is sent "
            + "instead of the freshly read one, so a stale value yields 412. "
            + "Requires scope personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant.");
                ApplicantProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_personal or a previous create/update result); mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "hire_applicant", "Hire applicant", destructive: true,
            "HIRES an applicant (Bewerber → Mitarbeiter). IRREVERSIBLE via the API — confirm with the user before "
            + "calling (there is no un-hire; an exit is entered with set_austritt). This calls the AGIL app's OWN hire sequence: "
            + "the Personal number is allocated from the number circle, the employment record (Personal_Historie), the "
            + "tariff grading (Personal_Umstufungen with the real Tariflöhne), the probation deadline and the vacation "
            + "calculation are all created exactly like a manual hire in the program. Resolve 'tarifvertragId' and a "
            + "valid 'entgeltgruppe' via list_tarifvertraege first. Only applicants can be hired — a hired employee "
            + "returns 409 HIRE_REJECTED; an unknown tariff/pay group returns 400 with the reason. 'bundesland' "
            + "(West/Ost) is optional and defaults from the Mandant configuration; 'vorlagePersonalId' optionally "
            + "copies the payroll/contract defaults of a template person. 'wochenstunden' and 'arbeitstageProWoche' "
            + "(the contractual working time) are needed unless the applicant's record or the template already "
            + "carries them — without them the hire is refused with 400; ask the user for the weekly hours and "
            + "working days instead of guessing. The applicant "
            + "moves to the pipeline end stage 'eingestellt', like a hire on the program's pipeline board. "
            + "Payroll/tax/bank data remain app-only. "
            + "Returns the updated record plus its 'etag'. "
            + "Requires scope personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "eintrittAm", "tarifvertragId", "entgeltgruppe" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant to hire.");
                StrProp(w2, "eintrittAm", "Hire date (ISO yyyy-MM-dd) — required.");
                IntProp(w2, "tarifvertragId", "Collective agreement id (Tarifverträge_Stamm_ID) — see list_tarifvertraege.");
                StrProp(w2, "entgeltgruppe", "Tariff pay group (Eingruppierung), e.g. '1' — must exist in the tariff's pay table (see list_tarifvertraege).");
                StrProp(w2, "bundesland", "Optional 'West' or 'Ost'; defaults from the Mandant configuration like in the app.");
                IntProp(w2, "vorlagePersonalId", "Optional template person whose payroll/contract defaults are copied.");
                NumProp(w2, "wochenstunden", "Contractual weekly hours, e.g. 40 or 17.5 (> 0, ≤ 168). Needed unless the applicant or the template already has them.");
                NumProp(w2, "arbeitstageProWoche", "Working days per week, 1–7, e.g. 5 or 2.5. Needed unless the applicant or the template already has them.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        PagedTool(w, "list_adressen", "List addresses",
            "Lists addresses/customers (Adressen), tenant-scoped and paginated. Requires scope adressen:read.",
            extra: w2 =>
            {
                StrProp(w2, "search", "Filter by name or customer number (contains).");
                StrProp(w2, "cursor", "Cursor pagination for large sets: pass empty for the first page, then echo the response's nextCursor. Ignores 'page'.");
            });
        IdTool(w, "get_adresse", "Get address",
            "Reads a single address by id. Returns {\"etag\": ..., \"data\": {...}}: the 'etag' is the record's current "
            + "version for update_adresse's 'ifMatch'. Requires scope adressen:read.");
        IdTool(w, "list_adresse_kommissionen", "List address commissions", "Lists the commission / project labels (Kommissionen — PO / cost-center / project designations) attached to one address. 'id' = address id. Requires scope adressen:read.");
        SimpleTool(w, "get_adresse_kommission", "Get address commission",
            "Reads a single commission label of an address. Returns {\"etag\": ..., \"data\": {...}}: the 'etag' is the "
            + "record's current version for update_adresse_kommission's 'ifMatch'. Requires 'id' (address id) and "
            + "'kommissionId'. Requires scope adressen:read.",
            extra: w2 =>
            {
                IntProp(w2, "id", "The address id. Required.");
                IntProp(w2, "kommissionId", "The commission id (see list_adresse_kommissionen). Required.");
            });

        // Address writes. All need writes enabled on the API (Writes:Enabled) and the key to hold
        // adressen:write. There is no delete: deactivating (active=false) is the only removal.
        WriteTool(w, "create_adresse", "Create address", destructive: false,
            "Creates an ADDRESS (customer, supplier, other) in the address master data. Check with list_adressen "
            + "first that the company does not exist yet. Set 'addressType' (see list_adressenarten, e.g. 2 = Kunden) "
            + "— without it the address does not show up in the AGIL app's lists. The tenant comes from the key's "
            + "active Mandant. Returns the created record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "name1" },
            props: w2 =>
            {
                AddressProps(w2, forCreate: true);
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_adresse", "Update address", destructive: true,
            "Changes fields of an ADDRESS. Only the fields you pass are changed; the tool reads the current record "
            + "first and writes it back with its ETag (concurrent edits → 412, then re-read and retry). To CLEAR a "
            + "text field pass an empty string. There is no delete — pass active=false to deactivate an address "
            + "(confirm with the user first). Optionally pass 'ifMatch' (the 'etag' from get_adresse) to insist on "
            + "that exact version. Returns the updated record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The address id.");
                AddressProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_adresse or a previous write); mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "create_adresse_kommission", "Create address commission", destructive: false,
            "Creates a commission / project label (Kommission — the customer's PO number, cost center or project "
            + "designation) on an address. It can then be linked to an assignment via update_auftrag's 'kommissionId'. "
            + "Returns the created record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "commission" },
            props: w2 =>
            {
                IntProp(w2, "id", "The address id the label belongs to.");
                KommissionProps(w2, forCreate: true);
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_adresse_kommission", "Update address commission", destructive: true,
            "Changes fields of a commission label of an address. Only the fields you pass are changed; the tool reads "
            + "the current record first and writes it back with its ETag (concurrent edits → 412). There is no delete "
            + "— pass active=false to retire a label. Returns the updated record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "kommissionId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The address id.");
                IntProp(w2, "kommissionId", "The commission id (see list_adresse_kommissionen).");
                KommissionProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_adresse_kommission or a previous write); mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        PagedTool(w, "list_auftraege", "List assignments",
            "Lists assignments (Aufträge) — jobs linking customers, employees and time entries — tenant-scoped and paginated. Requires scope auftraege:read.",
            extra: w2 =>
            {
                StrProp(w2, "search", "Filter by assignment number (Nummer) or customer name (contains).");
                IntProp(w2, "customerId", "Filter by customer id (Adressen_ID).");
                IntProp(w2, "employeeId", "Filter by employee id (Personal_ID).");
                StrProp(w2, "openOnly", "Set to true to return only assignments that are not completed.");
            });
        IdTool(w, "get_auftrag", "Get assignment",
            "Reads a single assignment by id (full detail incl. the writable descriptive fields). Returns "
            + "{\"etag\": ..., \"data\": {...}}: the 'etag' is the record's current version for the 'ifMatch' of "
            + "update_auftrag/close_auftrag/reopen_auftrag. Requires scope auftraege:read.");

        // Assignment writes — create an Anfrage (inquiry), assign a person (assign_auftrag, via the
        // app's own logic), close/reopen, descriptive fields. Only the FULL Auftrag create (workplace
        // template copy etc.) still runs exclusively in the AGIL app. All need writes enabled
        // (Writes:Enabled) and the key to hold auftraege:write.
        WriteTool(w, "create_anfrage", "Create inquiry (Anfrage)", destructive: false,
            "Creates an ANFRAGE (customer inquiry) — a job/assignment precursor WITHOUT an assigned employee: "
            + "customer, job (Beruf), deployment window, description and offered hourly rate. Assign a person "
            + "afterwards with assign_auftrag (or a human does it in the AGIL app), which turns it into a real Auftrag "
            + "(real number + rates/conditions via the app's own logic). 'customerId' must be a customer visible to "
            + "the key's Mandant (else 400) and 'berufsId' must exist in the job master (else 400 — resolve a job name "
            + "to its id with list_berufe first, and a customer name to its id with list_adressen). 'hourlyRate' and "
            + "'basis' are monetary: the key additionally needs financials:read to pass them (else 403). One call = one "
            + "inquiry (no quantity field; repeat for N workers). Returns the created row plus its 'etag'. "
            + "Requires scope auftraege:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "customerId", "berufsId", "deployedFrom" },
            props: w2 =>
            {
                IntProp(w2, "customerId", "Customer address id (Adressen_ID) the inquiry is for.");
                IntProp(w2, "berufsId", "Job/occupation id (Berufs_ID) from the job master.");
                StrProp(w2, "deployedFrom", "Deployment start date (ISO yyyy-MM-dd) — required.");
                StrProp(w2, "deployedTo", "Deployment end date (ISO yyyy-MM-dd), optional.");
                StrProp(w2, "description", "Deployment description (Einsatzbeschreibung).");
                StrProp(w2, "jobDescription", "Job/activity description (Tätigkeitsbeschreibung).");
                StrProp(w2, "specialAgreements", "Special agreements (Besondere Vereinbarungen).");
                NumProp(w2, "hourlyRate", "Offered billing rate (Preis) for the inquiry; default 0. Needs scope financials:read.");
                NumProp(w2, "basis", "Rate basis (Basis); default 0. Needs scope financials:read.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "close_auftrag", "Close assignment", destructive: true,
            "Closes an assignment (Auftrag) — the same effect as the close action in the AGIL app: only the "
            + "'completed' flag is set, nothing else changes (no billing/payroll side effects). Idempotent: closing an "
            + "already-closed assignment is a no-op; reopen_auftrag undoes it. Optionally pass 'ifMatch' (the 'etag' from "
            + "get_auftrag) to fail with 412 if the record changed meanwhile. Returns the updated record plus its 'etag'. "
            + "Requires scope auftraege:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                StrProp(w2, "ifMatch", "Optional ETag for optimistic concurrency; mismatch returns 412.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "reopen_auftrag", "Reopen assignment", destructive: true,
            "Reopens a closed assignment (Auftrag) — clears the 'completed' flag, nothing else changes. Idempotent. "
            + "Optionally pass 'ifMatch' (the 'etag' from get_auftrag) to fail with 412 if the record changed meanwhile. "
            + "Returns the updated record plus its 'etag'. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                StrProp(w2, "ifMatch", "Optional ETag for optimistic concurrency; mismatch returns 412.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_auftrag", "Update assignment (descriptive)", destructive: true,
            "Changes the DESCRIPTIVE fields of an assignment (Auftrag): description (Einsatzbeschreibung), "
            + "jobDescription (Tätigkeitsbeschreibung), specialAgreements, requiredSkills, customerEmployeeNumber and "
            + "kommissionId (must be a commission label of the assignment's own customer address — see "
            + "list_adresse_kommissionen — else 400). Only the fields you pass are changed; the tool reads the current "
            + "record first and writes it back with its ETag (concurrent edits → 412, then re-read and retry). To CLEAR "
            + "a field pass an empty string (for kommissionId: null). Customer, employee, dates, numbers, rates and "
            + "tariff data cannot be changed through the API (the full Auftrag create stays app-side; assigning a "
            + "person is assign_auftrag). Optionally pass 'ifMatch' to insist on that exact version (stale → 412). "
            + "Returns the updated record plus its 'etag'. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                StrProp(w2, "description", "Deployment description (Einsatzbeschreibung). Empty string clears it.");
                StrProp(w2, "jobDescription", "Job/activity description (Tätigkeitsbeschreibung). Empty string clears it.");
                StrProp(w2, "specialAgreements", "Special agreements (Besondere Vereinbarungen). Empty string clears it.");
                StrProp(w2, "requiredSkills", "Required skills/knowledge (Mit folgenden Kenntnissen). Empty string clears it.");
                StrProp(w2, "customerEmployeeNumber", "The employee's personnel number at the customer (Kundenpersonalnummer). Empty string clears it.");
                IntProp(w2, "kommissionId", "Optional commission/PO label id of the SAME customer address (see list_adresse_kommissionen); pass null to clear the link.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_auftrag or a previous write); mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "set_auftrag_einsatzende", "Change assignment end date", destructive: true,
            "Extends an assignment, ends it early or removes its end date — like the 'Einsatz bis' field on the AGIL "
            + "program's assignment page, with the program's checks. Pass 'einsatzBis' (yyyy-MM-dd, the new LAST day) or "
            + "'ohneEnde': true. Refused (409 ASSIGNMENT_REJECTED) when working hours are already recorded on the "
            + "assignment after the new end (delete those times first). Other lines after the new end (absences, "
            + "surcharges) block the change unless 'unproduktiveTrennen': true — then they are detached from the "
            + "assignment, which is what the program asks; ask the user before setting it. The answer carries "
            + "'warnungen' (equal-pay settings, maximum leasing period, planned days left after the end) — tell the user. "
            + "Ending an assignment early affects the employee's deployment; confirm with the user first. The tool reads "
            + "the assignment's ETag itself. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                StrProp(w2, "einsatzBis", "New last day of the assignment, yyyy-MM-dd. Leave out with ohneEnde=true.");
                BoolProp(w2, "ohneEnde", "True removes the end date (open-ended assignment).");
                BoolProp(w2, "unproduktiveTrennen", "True detaches absences/surcharges recorded after the new end from the assignment (the program's question).");
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_auftrag); omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "set_austritt", "Enter or take back an employee's exit", destructive: true,
            "Enters an employee's exit (last working day) or takes it back — like the 'Ausgeschieden am' column of the "
            + "employment grid on the AGIL program's employee page, with the program's checks and follow-ups. Pass "
            + "'ausgeschiedenAm' (yyyy-MM-dd) or 'austrittAufheben': true. Refused (409 EXIT_REJECTED) when the date cuts "
            + "into another employment or times are already recorded after it (delete those first); a date before the "
            + "entry → 400. Afterwards the exit month's values and the vacation are recalculated, and the employee's "
            + "master record shows the exit when it is the current employment. 'einsaetzeBeenden': true also sets the "
            + "exit as end date of every open assignment running longer — the program asks this; ask the user. "
            + "Optional notice details: 'grund', 'kuendigungDurch' (1 employer, 2/3 employee, 4/5 termination agreement, "
            + "6 by law/tariff), 'kuendigungAusgesprochenAm', 'kuendigungZum', 'kuendigungSchriftlich'. The answer carries "
            + "'warnungen' (open assignments, planned days, vacation) — tell the user. An exit has payroll and legal "
            + "consequences: confirm date and details with the user first. Bank, tax and social-insurance data stay in "
            + "the program. The tool reads the employments' ETag itself. Requires scope personal:write and writes "
            + "enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The employee id (Personal_ID).");
                StrProp(w2, "ausgeschiedenAm", "Exit date = last working day, yyyy-MM-dd. Leave out with austrittAufheben=true.");
                BoolProp(w2, "austrittAufheben", "True takes the exit back (only on the current employment).");
                IntProp(w2, "beschaeftigungId", "Optional employment id (see list_beschaeftigungen); default the current one.");
                BoolProp(w2, "einsaetzeBeenden", "True sets the exit as end date of all open assignments that run longer (the program's question).");
                StrProp(w2, "grund", "Optional reason for leaving (max. 255 characters).");
                IntProp(w2, "kuendigungDurch", "Optional: who gave notice, 1–6 (see description).");
                StrProp(w2, "kuendigungAusgesprochenAm", "Optional date the notice was given, yyyy-MM-dd.");
                StrProp(w2, "kuendigungZum", "Optional date the notice takes effect, yyyy-MM-dd.");
                BoolProp(w2, "kuendigungSchriftlich", "Optional: notice given in writing.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from list_beschaeftigungen); omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "set_umstufung", "Regrade an employee / set the above-tariff bonus", destructive: true,
            "Regrades an employee — new collective agreement and/or pay group (Entgeltgruppe) from a date on — and/or sets "
            + "the above-tariff bonus (übertarifliche Zulage) from a date on, like a change in the 'Lohnvorgaben' grid of the "
            + "AGIL program's employee page, through the program's own recalculation: the wage defaults from 'gueltigAb' on "
            + "are deleted and rebuilt from the tariff pay table incl. later tariff raises. Pass 'gueltigAb' (yyyy-MM-dd) and "
            + "'tarifvertragId' + 'entgeltgruppe' (resolve both via list_tarifvertraege) and/or 'uebertariflicheZulage' "
            + "(euros per hour; later rows keep the hourly wage, the bonus melts by each raise — needs financials:read). As "
            + "in the program the previous bonus is NOT carried into the rebuilt rows; pass it again if it should stay. "
            + "Refused (409 REGRADE_REJECTED) when the pay table has no value at the date, the date lies after the exit or "
            + "outside any employment, or a payroll month from the date on is closed; a bonus-only change needs a wage "
            + "default starting on that date. Booked wages are NOT recalculated (the answer's 'warnungen' say how many lines "
            + "were booked with the old wage — tell the user). Wage changes have payroll consequences: confirm agreement, "
            + "pay group, date and bonus with the user first. The tool reads the wage defaults' ETag itself. Requires scope "
            + "personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "gueltigAb" },
            props: w2 =>
            {
                IntProp(w2, "id", "The employee id (Personal_ID).");
                StrProp(w2, "gueltigAb", "Date from which the change applies, yyyy-MM-dd.");
                IntProp(w2, "tarifvertragId", "New collective agreement id (list_tarifvertraege); together with entgeltgruppe.");
                StrProp(w2, "entgeltgruppe", "New pay group, e.g. \"3\" or \"2a\" (list_tarifvertraege); together with tarifvertragId.");
                NumProp(w2, "uebertariflicheZulage", "Optional above-tariff bonus in euros per hour from gueltigAb on (needs financials:read).");
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from list_lohnvorgaben); omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "create_verrechnungssatz", "Add billing rate from a date", destructive: false,
            "Adds a billing rate (Verrechnungssatz) to an assignment from a date on — e.g. a price increase from 1 January — "
            + "like a new row in the rate grid of the AGIL program's assignment page. 'validFrom' (yyyy-MM-dd) is required; "
            + "fields not passed (wage, bonuses, basis, price) are taken from the rate in force on that day. The program's "
            + "own logic recalculates the assignment factor; the assignment's price follows; the change is written to the "
            + "assignment's change log. Not yet invoiced time entries from that date on are invoiced at the new rate — the "
            + "answer's 'warnungen' say how many; tell the user and confirm before calling. A later 'Berechnen' "
            + "(recalculate_verrechnungssaetze) replaces hand-made rows. Same date as an existing rate → 400 (change that "
            + "one instead). Requires scopes auftraege:write AND financials:read and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id", "validFrom" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                RateProps(w2);
                StrProp(w2, "ifMatch", "Optional ETag of the rates (from list_auftrag_verrechnungssaetze); omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_verrechnungssatz", "Change a billing rate", destructive: true,
            "Changes one billing rate (Verrechnungssatz) of an assignment — price, basis, wage, bonuses or start date — like "
            + "editing the rate grid of the AGIL program's assignment page. Read-modify-write: only the fields you pass change "
            + "(empty string clears). The program's logic recalculates the assignment factor, the assignment's price follows, "
            + "every changed column goes to the change log. Not yet invoiced time entries in the rate's period are invoiced "
            + "at the new values ('warnungen'); invoiced ones stay. Equal-pay rows (type 2) → 409 RATE_REJECTED. Get the "
            + "row ids from list_auftrag_verrechnungssaetze. Confirm with the user first. Requires scopes auftraege:write "
            + "AND financials:read and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "verrechnungssatzId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                IntProp(w2, "verrechnungssatzId", "The rate row id (the 'id' from list_auftrag_verrechnungssaetze).");
                RateProps(w2);
                StrProp(w2, "ifMatch", "Optional ETag of the rates (from list_auftrag_verrechnungssaetze); omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "delete_verrechnungssatz", "Delete a billing rate", destructive: true,
            "Deletes one billing rate (Verrechnungssatz) of an assignment, like the delete in the program's rate grid (the "
            + "database keeps a copy). The previous rate applies again from that date. The only rate of an assignment and "
            + "equal-pay rows cannot be deleted (409 RATE_REJECTED). Confirm with the user first. Requires scopes "
            + "auftraege:write AND financials:read and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "verrechnungssatzId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                IntProp(w2, "verrechnungssatzId", "The rate row id (the 'id' from list_auftrag_verrechnungssaetze).");
                StrProp(w2, "ifMatch", "Optional ETag of the rates; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "recalculate_verrechnungssaetze", "Recalculate billing rates", destructive: true,
            "Recalculates all billing rates of an assignment — the 'Berechnen' button of the AGIL program's assignment page "
            + "(e.g. after a collective wage increase): the program's own calculation rebuilds them from the employee's wage "
            + "settings, sector surcharges, assignment bonus and comparison wage and keeps a backup of the previous rates "
            + "(number in 'sicherung'; restorable in the program). Hand-made rows are replaced. 'preiseBehalten': true puts "
            + "the previous prices back on the rows with the same start date (the program's follow-up question) — ask the "
            + "user which they want. Refused with the program's reason (409 RATE_REJECTED) e.g. without wage settings or "
            + "without any rate that has a price. Confirm with the user first. Requires scopes auftraege:write AND "
            + "financials:read and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                BoolProp(w2, "preiseBehalten", "True: keep the previous prices (only the other values are recalculated). Default false.");
                StrProp(w2, "ifMatch", "Optional ETag of the rates; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "assign_auftrag", "Assign person to assignment", destructive: true,
            "Assigns a person to an assignment/inquiry (BESETZEN) — turns an Anfrage into a real Auftrag. IRREVERSIBLE "
            + "via the API — confirm with the user before calling (the real Auftragsnummer is consumed and the person "
            + "cannot be un-assigned through the API). This calls the AGIL app's OWN write logic: it allocates the real "
            + "Auftragsnummer from the number circle and rebuilds the billing conditions (Verrechnungssätze/Kunden) in "
            + "the app's transaction, so the result is byte-identical to a manual besetzung in the program. 'id' = "
            + "assignment id, 'personalId' = the employee to assign (must be a hired Mitarbeiter/Freiberufler — NOT a "
            + "Bewerber — not ausgeschieden, and in the SAME Mandant as the assignment's customer, else 'not found'; find "
            + "one via list_personal). The assignment must be open, unassigned, have a deployment start (or pass "
            + "'einsatzAb'), and the customer must have a Kundennummer — otherwise 409 ASSIGNMENT_REJECTED with the "
            + "reason. Returns the now-real Auftrag (with its new number and the assigned employee). "
            + "Requires scope auftraege:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "personalId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment/inquiry id (Auftragsverwaltung_Stamm_ID).");
                IntProp(w2, "personalId", "The employee id (Personal_ID) to assign — a hired Mitarbeiter/Freiberufler of the same Mandant, not a Bewerber.");
                StrProp(w2, "einsatzAb", "Optional deployment start (ISO yyyy-MM-dd); defaults to the assignment's existing Einsatz ab.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // Assignment satellites — sub-resources of one assignment (arg 'id' = assignment id). Require scope auftraege:read.
        IdTool(w, "list_auftrag_pausen", "List assignment breaks", "Lists the break rules (Pausen) of one assignment. 'id' = assignment id. Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_zeiten", "List assignment working times", "Lists the weekly working-time template (Zeiten, hours per weekday) of one assignment. 'id' = assignment id. Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_untersuchungen", "List assignment examinations", "Lists the required medical examinations (Untersuchungen) of one assignment. 'id' = assignment id. Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_unterweisungen", "List assignment briefings", "Lists the required safety briefings (Unterweisungen) of one assignment. 'id' = assignment id. Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_schutzkleidung", "List assignment protective clothing", "Lists the protective clothing (Schutzkleidung) of one assignment. 'id' = assignment id. Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_artikel", "List assignment article lines", "Lists the per-assignment article/rate lines (table Auftragsverwaltung_Kunden — time-versioned billable article surcharges/rates, e.g. 'Auftragsbez. Zulage'). 'id' = assignment id. Monetary fields (price, rate) are redacted unless the key also holds financials:read (see financialsIncluded). Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_verrechnungssaetze", "List assignment billing rates", "Lists the billing/charge rates (Verrechnungssätze) of one assignment. 'id' = assignment id. Monetary fields are redacted unless the key also holds financials:read (see financialsIncluded). Requires scope auftraege:read.");
        IdTool(w, "list_auftrag_vergleichslohn", "List assignment equal-pay records", "Lists the comparison-wage / equal-pay records (Vergleichslohn) of one assignment. 'id' = assignment id. Wage/factor fields are redacted unless the key also holds financials:read. Requires scope auftraege:read.");

        PagedTool(w, "list_rechnungen", "List invoices",
            "Lists invoices (Rechnungen), tenant-scoped and paginated. Requires scope rechnungen:read. Monetary fields (totals, outstanding) are redacted unless the key also holds financials:read.",
            extra: w2 =>
            {
                StrProp(w2, "search", "Filter by invoice number (Rechnungsnummer) or customer name (contains).");
                IntProp(w2, "customerId", "Filter by customer id (address id).");
                StrProp(w2, "unpaidOnly", "Set to true to return only unpaid invoices.");
                StrProp(w2, "draftsOnly", "Set to true to return only invoice drafts (no invoice number yet, isDraft).");
            });
        WriteTool(w, "create_rechnungsentwurf", "Create invoice drafts", destructive: false,
            "Creates invoice DRAFTS for one customer and period through the AGIL program's own invoice creation "
            + "('Rechnungen erzeugen' without invoice number): the booked, not yet invoiced times (see get_abrechnungsvorschau) "
            + "become invoices with lines, rates, surcharges and totals — as drafts with invoice number '-1'. One customer "
            + "may get several drafts (per assignment, per commission, depending on the customer's invoicing mode). "
            + "The API NEVER assigns the invoice number, prints, sends or exports: the user checks the draft in the program "
            + "and assigns the number there, which also sets invoice date and due date. Until then the draft does not count "
            + "as revenue or open item. Its times are taken: discard_rechnungsentwurf makes them invoiceable again. "
            + "Refused (409 INVOICE_REJECTED, nothing written) when there is nothing to invoice or the program's invoice "
            + "creation stops (e.g. missing colli price); the program's notes come back as 'warnungen'. Tell the user which "
            + "drafts were created. Requires scopes rechnungen:write AND financials:read." + RetryNote + MandantRequiredNote,
            required: new[] { "kundeId", "von", "bis" },
            props: w2 =>
            {
                IntProp(w2, "kundeId", "The customer (address id) — resolve via list_adressen.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd; at most 366 days).");
                IntProp(w2, "auftragId", "Only this assignment of the customer.");
                StrProp(w2, "rechnungsdatum", "Date written on the draft (ISO yyyy-MM-dd, default today); the program sets the invoice date anew when the number is assigned.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "discard_rechnungsentwurf", "Discard an invoice draft", destructive: true,
            "Discards ONE invoice draft like 'Löschen' on the program's invoice page: lines and header are deleted, its "
            + "times become invoiceable again, advances are released. Only drafts (no invoice number) that are not printed, "
            + "exported, paid, dunned and have no documents; otherwise 409 INVOICE_REJECTED. Invoices WITH a number are "
            + "cancelled in the program, never through the API. Confirm with the user first. Requires scopes "
            + "rechnungen:write AND financials:read." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The invoice id of the draft.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        IdTool(w, "get_rechnung", "Get invoice", "Reads a single invoice by id. Requires scope rechnungen:read. Monetary fields are redacted unless the key also holds financials:read.");
        IdTool(w, "list_rechnung_zeilen", "List invoice lines", "Lists the lines (Positionen) of one invoice. 'id' = invoice id. Price fields are redacted unless the key also holds financials:read. Requires scope rechnungen:read.");
        SimpleTool(w, "get_abrechnungsvorschau", "Invoice preview",
            "What can be invoiced in a period: booked, not yet invoiced times with an invoiceable article, one line per "
            + "assignment and commission (customer, employee, first/last day, hours, number of entries, invoicing mode) — "
            + "the selection the AGIL program's 'Rechnungen erzeugen' starts from. Read-only: creates no invoice, draws no "
            + "number. No invoice amount (the program computes it from the billing rates only when it creates the invoice). "
            + "Drafts are created with create_rechnungsentwurf. 'von' and 'bis' are required. Requires scope rechnungen:read.",
            extra: w2 =>
            {
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd). Required.");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd; at most 366 days). Required.");
                IntProp(w2, "kundeId", "Only this customer (address id).");
                IntProp(w2, "auftragId", "Only this assignment.");
            });
        IdTool(w, "list_rechnung_zahlungseingaenge", "List invoice payments", "Lists the payments received (Zahlungseingänge) against one invoice. 'id' = invoice id. The amount is redacted unless the key also holds financials:read. Requires scope rechnungen:read.");

        // Lookup / master data — resolve the codes the data tools return. Requires scope lookups:read.
        SimpleTool(w, "list_mandanten", "List tenants (Mandanten)",
            "Lists the Mandanten (tenants, branches) this key may work in — pass one's 'id' as 'mandantId' to any tool. "
            + "'aktiv' marks the Mandant calls run as when no mandantId is given. Also resolves the mandantenId on data "
            + "records to a name (GET /api/v1/meta/mandanten). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_lohnarten", "List wage types", "Lists wage types (Lohnarten): resolves lohnartenArtenId on time entries to a name (GET /api/v1/meta/lohnarten). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_adressenarten", "List address categories", "Lists address categories: resolves the adressenart code on addresses to a name (GET /api/v1/meta/adressenarten). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_berufe", "List jobs (Berufe)",
            "Lists jobs/occupations (Berufe) — use this to resolve a job NAME to the 'berufsId' needed by create_anfrage "
            + "(e.g. search 'Staplerfahrer' → pick the matching id). Pass 'search' to filter by name; omit to list all "
            + "(~170). GET /api/v1/meta/berufe. Requires scope lookups:read.",
            extra: w2 => StrProp(w2, "search", "Optional name filter (Berufsbezeichnung contains), e.g. 'Stapler'."));
        SimpleTool(w, "list_tarifvertraege", "List collective agreements", "Lists the collective agreements (Tarifverträge) with their valid pay groups (entgeltgruppen) — use this to resolve the 'tarifvertragId' and a valid 'entgeltgruppe' for hire_applicant (GET /api/v1/meta/tarifvertraege). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_kostenstellen", "List cost centers", "Lists cost centers (Kostenstellen) actually present in the time-entry data, distinct (GET /api/v1/meta/kostenstellen). Tenant-scoped. No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_kostentraeger", "List cost bearers", "Lists cost bearers (Kostenträger) actually present in the time-entry data, distinct (GET /api/v1/meta/kostentraeger). Tenant-scoped. No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_schichtplaene", "List shift plans", "Lists shift plans (Schichtpläne) with their shifts nested, per customer (GET /api/v1/meta/schichtplaene). Tenant-scoped. Note: shift names (Früh/Spät/Nacht) repeat across plans — no global shift id→name map. No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_rechnungsarten", "List invoice types", "Lists invoice types (Rechnungsarten): resolves invoiceTypeId on invoices (GET /api/v1/meta/rechnungsarten). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_zahlungsarten", "List payment methods", "Lists payment methods (Zahlungseingangsarten): resolves paymentMethodId on invoice payments (GET /api/v1/meta/zahlungsarten). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_rechnungsbedingungen", "List invoice conditions", "Lists invoice-condition types (Rechnungsbedingungen), e.g. installment stages — a standalone list not referenced by the invoice header (GET /api/v1/meta/rechnungsbedingungen). No required arguments. Requires scope lookups:read.");
        SimpleTool(w, "list_kontaktarten", "List kinds of contact", "Lists the kinds of contact: level 1 = the values of 'contactType' (e.g. 'telefonisch', 'persönlich'), level 2 = the values of 'contactType2' (e.g. 'K Kundenbesuch'). Use the NAME, not the id. No required arguments. Requires scope lookups:read.");
        PagedTool(w, "list_dokumente", "List documents",
            "Lists the documents (letters, e-mails, attachments — the entries with a file of the 'Kontakte/Dokumente' tab of "
            + "the AGIL program) of a customer/address, an employee/applicant or an assignment, newest first: name, file "
            + "name, extension, subject, created at/by, 'geschuetzt' (document password in the program — content not handed "
            + "out). Plain contact notes are under list_kontakte. Requires scope adressen:read / personal:read / auftraege:read (by parent).",
            extra: w2 =>
            {
                DokumentParentProps(w2);
                StrProp(w2, "search", "Optional text searched in name, file name and subject.");
            });
        SimpleTool(w, "get_dokument", "Get document details",
            "Reads one document's details incl. its size in bytes ('groesse'). Requires 'parent', 'parentId' and 'dokumentId'.",
            extra: w2 =>
            {
                DokumentParentProps(w2);
                IntProp(w2, "dokumentId", "The document's id (from list_dokumente). Required.");
            });
        SimpleTool(w, "get_dokument_inhalt", "Read document content",
            "Reads a document's content: text files (txt, csv, html, xml, json …) come back as 'inhaltText', everything else "
            + "(PDF, Word, images) as 'inhaltBase64' with its 'contentType'. At most 3 MB — larger files only over REST "
            + "(GET …/dokumente/{id}/inhalt). Refused for documents protected by a document password (409 DOCUMENT_PROTECTED). "
            + "Requires 'parent', 'parentId' and 'dokumentId'.",
            extra: w2 =>
            {
                DokumentParentProps(w2);
                IntProp(w2, "dokumentId", "The document's id (from list_dokumente). Required.");
            });
        WriteTool(w, "upload_dokument", "Store a file as document", destructive: false,
            "Stores a file in the documents of a customer/address, an employee/applicant or an assignment, like dropping a "
            + "file onto the AGIL program's 'Kontakte/Dokumente' tab: kind 'Anhang', the file lands where the program stores "
            + "documents (database or its file store). Pass 'dateiname' WITH extension (e.g. 'Lebenslauf.pdf') and the content "
            + "as 'inhaltBase64' or — for text files — 'inhaltText' (stored UTF-8); at most 20 MB. Optional 'betreff' = the "
            + "subject column. The document cannot be changed or deleted through the API afterwards (only in the program), "
            + "so make sure it is the right file for the right record. Requires scope adressen:write / personal:write / "
            + "auftraege:write (by parent) and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "parent", "parentId", "dateiname" },
            props: w2 =>
            {
                DokumentParentProps(w2);
                StrProp(w2, "dateiname", "File name with extension, e.g. 'Arbeitsvertrag.pdf'.");
                StrProp(w2, "inhaltBase64", "The file's content, base64 — or use inhaltText.");
                StrProp(w2, "inhaltText", "The content of a text file (stored UTF-8) — or use inhaltBase64.");
                StrProp(w2, "betreff", "Optional subject shown in the program's list.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        SimpleTool(w, "list_dokumentvorlagen", "List letter templates",
            "Lists the AGIL program's letter templates for addresses ('adresse'), employees/applicants ('personal') or "
            + "assignments ('auftrag'): id, name, file name, category. 'fuellbar' = a Word template whose [Feld] placeholders "
            + "are filled by create_dokument_aus_vorlage; other files (PDF) are copied unchanged, as the program does. "
            + "'geschuetzt' templates (password) cannot be used. Requires scope lookups:read.",
            extra: w2 =>
            {
                StrProp(w2, "parent", "Which templates: 'adresse', 'personal' or 'auftrag'. Required.");
                StrProp(w2, "search", "Optional text searched in name, file name and note.");
            });
        WriteTool(w, "create_dokument_aus_vorlage", "Create a letter from a template", destructive: false,
            "Creates a letter from one of the AGIL program's templates for a customer/address, an employee/applicant or an "
            + "assignment, like 'Dokument erstellen' in the program: the [Feld] placeholders are filled with the data the "
            + "program uses (record, sender data of the Mandant, the API key's user, date) and the letter is stored in the "
            + "record's documents (kind 'schriftlich'). Pick 'vorlageId' with list_dokumentvorlagen (same 'parent'). For an "
            + "address or assignment, 'ansprechpartnerId' (list_adresse_ansprechpartner of the customer) addresses it to a contact "
            + "person. The answer names placeholders that stayed unfilled ('nichtGefuellt'); read the result with "
            + "get_dokument_inhalt. Nothing is sent — the letter is only stored. It cannot be changed or deleted through the "
            + "API afterwards. Requires scope adressen:write / personal:write / auftraege:write (by parent) and writes "
            + "enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "parent", "parentId", "vorlageId" },
            props: w2 =>
            {
                DokumentParentProps(w2);
                IntProp(w2, "vorlageId", "The template's id from list_dokumentvorlagen (same parent). Required.");
                IntProp(w2, "ansprechpartnerId", "Optional contact person of the address / the assignment's customer ('zu Händen').");
                StrProp(w2, "betreff", "Optional subject shown in the program's list.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        SimpleTool(w, "list_bewerberstufen", "List applicant pipeline stages", "Lists the stages of the applicant pipeline with the moves configured between them ('nextStages'). End stages (hired, rejected) cannot be set with move_bewerber_stufe. No required arguments. Requires scope lookups:read.");

        // ---- Overview: what the program's dashboard and reminder page show. Per Mandant. ----
        SimpleTool(w, "get_kennzahlen", "Get key figures",
            "Key figures of ONE Mandant, computed by the AGIL program's own dashboard logic: employees, running "
            + "assignments, new assignments this week, applicants and exits this month, assignments ending soon, and "
            + "who is absent today (sick / vacation / other). The month's gross revenue is only filled with scope "
            + "financials:read. Needs a Mandant: with an all-access key pass 'mandantId'. Requires scope uebersicht:read.",
            extra: w2 => IntProp(w2, "tage", "Look-ahead in days for the assignments ending soon (1-365, default 30)."));
        SimpleTool(w, "list_abwesenheiten", "List today's absences", "Lists the employees absent today with the kind of absence ('kind': sick, vacation or other). Needs a Mandant ('mandantId' for an all-access key). Requires scope uebersicht:read.");
        SimpleTool(w, "list_auslaufende_einsaetze", "List assignments ending soon",
            "Lists the open assignments whose deployment ends within the next days, with employee and customer — "
            + "the ones to extend or to re-staff. Needs a Mandant ('mandantId' for an all-access key). Requires scope uebersicht:read.",
            extra: w2 => IntProp(w2, "tage", "Look-ahead in days (1-365, default 30)."));
        PagedTool(w, "list_erinnerungen", "List due reminders",
            "Lists the due reminders — the same list as the page 'Erinnerungen' of the AGIL program: "
            + "follow-ups (Wiedervorlagen) of customers, employees and applicants, birthdays, deadlines. Each row names "
            + "the record it is about (one of employeeId / addressId / assignmentId …) and how many days it is overdue "
            + "('daysOverdue': 0 = due today; negative = not due yet — deadlines are announced some days ahead). "
            + "Paged, most recently due first; 'totalCount' is the number after the filters. Old installations carry "
            + "hundreds of long-overdue reminders — narrow with 'maxTageUeberfaellig' (0 = due today or announced ahead, 7 = also up to a week overdue) "
            + "or 'erstelltVon' (your own: see whoami 'writtenBy'). "
            + "Needs a Mandant ('mandantId' for an all-access key). Requires scope uebersicht:read.",
            extra: w2 =>
            {
                IntProp(w2, "artId", "Optional: only one reminder type (the 'typeId' of a row, e.g. 1 = Wiedervorlagen Kunden).");
                IntProp(w2, "maxTageUeberfaellig", "Optional: only reminders at most this many days overdue (0 = due today or announced ahead).");
                StrProp(w2, "erstelltVon", "Optional: only the reminders of this user (login name, the 'createdBy' of a row).");
            });

        // ---- Contact persons of an address ----
        IdTool(w, "list_adresse_ansprechpartner", "List contact persons", "Lists the contact persons (Ansprechpartner) of an address. 'id' = address id. Requires scope adressen:read.");
        SimpleTool(w, "get_adresse_ansprechpartner", "Get contact person",
            "Reads one contact person of an address. Returns {\"etag\": ..., \"data\": {...}}. Requires 'id' (address id) and 'ansprechpartnerId'. Requires scope adressen:read.",
            extra: w2 =>
            {
                IntProp(w2, "id", "The address id. Required.");
                IntProp(w2, "ansprechpartnerId", "The contact person's id. Required.");
            });
        WriteTool(w, "create_arbeitsplatz", "Create workplace of a customer", destructive: false,
            "Creates a workplace (Arbeitsplatz) at a customer address — the template assignments are built from. "
            + "Check list_adresse_arbeitsplaetze first that it does not exist yet (the same name is refused). Without "
            + "'vorlageArbeitsplatzId' the workplace starts empty like a new row in the program's workplace grid "
            + "(collective-agreement branch, maximum leasing period and works agreement from the address) and its "
            + "conditions are set up in the AGIL program. With 'vorlageArbeitsplatzId' an existing workplace is "
            + "duplicated like the program's 'Arbeitsplatz duplizieren': working times, breaks, surcharges, briefings, "
            + "protective clothing, examinations and every condition — the usual way to give a customer a ready "
            + "workplace. The template must belong to a customer of the same Mandant (or a template address). "
            + "Afterwards use apply_arbeitsplatz or create_auftrag with the new id. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "name" },
            props: w2 =>
            {
                IntProp(w2, "id", "The customer address id.");
                StrProp(w2, "name", "Designation of the workplace (max 150 characters), e.g. 'Lager Hochregal'.");
                IntProp(w2, "vorlageArbeitsplatzId", "Optional: a workplace to copy (see list_adresse_arbeitsplaetze of this or another customer).");
                BoolProp(w2, "isDefault", "Make it the customer's default workplace (the others lose the flag). Default false.");
                StrProp(w2, "validFrom", "Optional valid-from date (ISO, e.g. 2026-12-01). With a template: left out = the template's.");
                StrProp(w2, "validTo", "Optional valid-to date (ISO). With a template: left out = the template's.");
                StrProp(w2, "costCenter", "Optional cost centre (max 50). With a template: left out = the template's.");
                StrProp(w2, "costBearer", "Optional cost bearer (max 50). With a template: left out = the template's.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "create_adresse_ansprechpartner", "Create contact person", destructive: false,
            "Creates a contact person (Ansprechpartner) at an address. Check list_adresse_ansprechpartner first that "
            + "the person does not exist yet. The letter salutation and the sort position are set by the server like "
            + "the AGIL program does. Returns the created record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "lastName" },
            props: w2 =>
            {
                IntProp(w2, "id", "The address id the person belongs to.");
                AnsprechpartnerProps(w2, forCreate: true);
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_adresse_ansprechpartner", "Update contact person", destructive: true,
            "Changes fields of a contact person. Only the fields you pass are changed; the tool reads the current "
            + "record first and writes it back with its ETag (concurrent edits → 412). To CLEAR a field pass an empty "
            + "string. There is no delete. Returns the updated record plus its 'etag'. "
            + "Requires scope adressen:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "ansprechpartnerId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The address id.");
                IntProp(w2, "ansprechpartnerId", "The contact person's id (see list_adresse_ansprechpartner).");
                AnsprechpartnerProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on; mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        IdTool(w, "list_adresse_arbeitsplaetze", "List workplaces of a customer", "Lists the workplaces (Arbeitsplätze) of a customer — the templates an assignment is built from (working times, breaks, surcharges, briefings, protective clothing). 'id' = address id. Use the workplace id with apply_arbeitsplatz. Requires scope adressen:read.");

        // ---- Contact history of an address or a person ----
        PagedTool(w, "list_kontakte", "List contact history",
            "Lists the contact history of a customer/address or of an employee/applicant, newest first: notes about "
            + "calls, visits and e-mails, with their follow-up date. Letters, e-mails and attachments appear too "
            + "('hasFile': true) but are read-only. Requires scope adressen:read (parent 'adresse') or personal:read (parent 'personal').",
            extra: w2 =>
            {
                KontaktParentProps(w2);
                StrProp(w2, "nurWiedervorlagen", "Set to true to list only entries with a follow-up date.");
            });
        SimpleTool(w, "get_kontakt", "Get contact entry",
            "Reads one entry of a contact history. Returns {\"etag\": ..., \"data\": {...}}. Requires 'parent', 'parentId' and 'kontaktId'.",
            extra: w2 =>
            {
                KontaktParentProps(w2);
                IntProp(w2, "kontaktId", "The entry's id. Required.");
            });
        WriteTool(w, "create_kontakt", "Record a contact", destructive: false,
            "Records a contact in the history of a customer/address or of an employee/applicant: what was discussed, "
            + "how (contactType), with whom (contactPersonId, addresses only), and optionally a follow-up date. A "
            + "follow-up shows up in the AGIL program's reminders from that day on — under the user this key writes "
            + "as (see whoami 'writtenBy'). Returns the created entry plus its 'etag'. Requires scope adressen:write "
            + "or personal:write (by parent) and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "parent", "parentId", "note" },
            props: w2 =>
            {
                KontaktParentProps(w2);
                KontaktProps(w2, forCreate: true);
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_kontakt", "Update a contact note", destructive: true,
            "Changes a contact note. Only the fields you pass are changed; the tool reads the current entry first and "
            + "writes it back with its ETag (concurrent edits → 412). To mark a follow-up as DONE clear it: pass "
            + "followUpOn as an empty string. Letters, e-mails and attachments cannot be changed (409 NOT_A_NOTE). "
            + "There is no delete. Requires scope adressen:write or personal:write (by parent) and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "parent", "parentId", "kontaktId" },
            props: w2 =>
            {
                KontaktParentProps(w2);
                IntProp(w2, "kontaktId", "The entry's id (see list_kontakte).");
                KontaktProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on; mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- E-mail drafts (the program sends) ----
        WriteTool(w, "create_email_entwurf", "Store an e-mail draft", destructive: false,
            "Stores an e-mail to an employee/applicant or to a customer/address (or one of its contact persons) as a DRAFT "
            + "in their contact history. NOTHING IS SENT: the user opens the draft in the AGIL program (contact history, "
            + "e-mail entry), checks it and presses 'Senden' there. Recipient: 'an', else the e-mail address stored on the "
            + "person / contact person / address. The text is plain text; line breaks are kept. Sender and send path "
            + "(SMTP or Outlook) come from the program user this key is bound to. An optional follow-up date puts the draft "
            + "into that user's reminders. Returns {\"etag\", \"data\": {\"entwurf\", \"warnungen\"}}. Requires scope "
            + "personal:write (parent 'personal') or adressen:write (parent 'adresse') and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "parent", "parentId", "betreff", "text" },
            props: w2 =>
            {
                KontaktParentProps(w2);
                StrProp(w2, "betreff", "Subject. Required.");
                StrProp(w2, "text", "The mail text, plain text. Required.");
                StrProp(w2, "an", "Recipient(s), separated by ';'. Omit to use the stored e-mail address.");
                StrProp(w2, "cc", "Copy recipient(s), separated by ';'.");
                StrProp(w2, "bcc", "Blind copy recipient(s), separated by ';'.");
                IntProp(w2, "ansprechpartnerId", "Parent 'adresse' only: the contact person the mail is for (see list_adresse_ansprechpartner); their address is the default recipient.");
                StrProp(w2, "wiedervorlageAm", "Optional follow-up date (yyyy-MM-dd): the draft shows up in the reminders from that day on.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        SimpleTool(w, "get_email_entwurf", "Read an e-mail of the contact history",
            "Reads an e-mail entry (draft or sent) of a contact history with its text: subject, recipients, sender, "
            + "'entwurf' (true while not sent), sent date, follow-up. Returns {\"etag\": ..., \"data\": {...}}. Requires "
            + "'parent', 'parentId' and 'kontaktId' (the entry id from create_email_entwurf or list_kontakte) and scope "
            + "personal:read or adressen:read.",
            extra: w2 =>
            {
                KontaktParentProps(w2);
                IntProp(w2, "kontaktId", "The e-mail entry's id. Required.");
            });
        WriteTool(w, "discard_email_entwurf", "Discard an e-mail draft", destructive: true,
            "Deletes an e-mail draft that has NOT been sent (a sent mail stays in the history; a draft with attachments "
            + "added in the program is refused, 409 EMAIL_DRAFT_REJECTED). Confirm with the user first. The tool reads "
            + "the ETag itself. Requires scope personal:write or adressen:write and writes enabled on the API." + RetryNote,
            required: new[] { "parent", "parentId", "kontaktId" },
            props: w2 =>
            {
                KontaktParentProps(w2);
                IntProp(w2, "kontaktId", "The draft's id. Required.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- Absences and vacation ----
        SimpleTool(w, "list_fehlzeitenartikel", "List absence articles", "Lists the articles an absence is booked with (Urlaub, Krank, Fehlzeit, unbezahlter Urlaub …) — use the id as 'artikelId' of create_fehlzeit. 'countsAsVacation' tells whether booking it uses up vacation entitlement. No required arguments. Requires scope zeiterfassung:read.");
        IdTool(w, "list_beschaeftigungen", "List employments of an employee", "Lists an employee's employments (Beschäftigungsverhältnisse) as the AGIL program's employment grid shows them, current one first: entry, exit, reason, notice details, 'massgeblich' = the current one. 'id' = employee id (Personal_ID). Read it before set_austritt. Requires scope personal:read.");
        IdTool(w, "list_lohnvorgaben", "List wage defaults of an employee", "Lists an employee's wage defaults (Lohnvorgaben) as the AGIL program's grid shows them, by date: collective agreement, pay group (Entgeltgruppe), pay region, tariff wage, above-tariff bonus, hourly wage, daily working time, 'aktuellGueltig' = the row in force today. Wage amounts only with financials:read. 'id' = employee id (Personal_ID). Read it before set_umstufung. Requires scope personal:read.");
        // ---- Qualifications and "Wer passt?" ----
        IdTool(w, "get_qualifikationen", "Get skills and occupations of a person", "Reads the qualifications of an applicant or employee — the two grids of the AGIL program's 'Qualifikation' tab: 'kenntnisse' (skills: type, text, rating, years of experience) and 'berufe' (occupations, active flag; 'lohnsatz' only with financials:read). 'id' = person id (Personal_ID). Read it before changing or removing a row (the row ids are the 'id' fields). Requires scope personal:read.");
        WriteTool(w, "add_kenntnis", "Add a skill to a person", destructive: false,
            "Adds a skill (Kenntnis) to an applicant or employee, like a new row in the 'Kenntnisse' grid of the AGIL program. "
            + "'kenntnis' is required (e.g. \"Staplerschein\", \"Englisch\"); 'kenntnisart' optional (e.g. \"Fähigkeit\", "
            + "\"Sprachkenntnisse\" — use list_kenntnisse for the texts in use). A text from the program's skill list is linked "
            + "to it. 'bewertungId' from list_kenntnisbewertungen, 'berufserfahrung' in years. The same skill twice → 409 "
            + "QUALIFICATION_REJECTED. Requires scope personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id", "kenntnis" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                KenntnisProps(w2, forCreate: true);
                StrProp(w2, "ifMatch", "Optional ETag of the qualifications (from get_qualifikationen).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_kenntnis", "Change a skill of a person", destructive: true,
            "Changes one skill of an applicant or employee (type, text, rating, years of experience). Read-modify-write: "
            + "only the fields you pass change (empty string clears). Get the row id from get_qualifikationen. Requires "
            + "scope personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id", "kenntnisId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                IntProp(w2, "kenntnisId", "The skill row id (the 'id' in 'kenntnisse' of get_qualifikationen).");
                KenntnisProps(w2, forCreate: false);
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "remove_kenntnis", "Remove a skill of a person", destructive: true,
            "Removes one skill of an applicant or employee, like deleting the row in the program's 'Kenntnisse' grid. Confirm "
            + "with the user first. Requires scope personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id", "kenntnisId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                IntProp(w2, "kenntnisId", "The skill row id (see get_qualifikationen).");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "add_beruf", "Add an occupation to a person", destructive: false,
            "Adds an occupation (Beruf) to an applicant or employee, like a new row in the 'Berufe' grid of the AGIL program: "
            + "'berufsId' (resolve the name via list_berufe) or 'beruf' as text (an exact match of the occupation list is "
            + "linked, otherwise it stays free text). Optional 'bezeichnung', 'aktiv' (default true). The same occupation "
            + "twice → 409 QUALIFICATION_REJECTED. Requires scope personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                BerufProps(w2);
                StrProp(w2, "ifMatch", "Optional ETag of the qualifications (from get_qualifikationen).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "update_beruf", "Change an occupation of a person", destructive: true,
            "Changes one occupation of an applicant or employee (occupation, designation, active flag; the wage rate stays). "
            + "Read-modify-write: only the fields you pass change. Passing 'beruf' as text without 'berufsId' re-links it. "
            + "Get the row id from get_qualifikationen. Requires scope personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id", "berufId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                IntProp(w2, "berufId", "The occupation row id (the 'id' in 'berufe' of get_qualifikationen).");
                BerufProps(w2);
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "remove_beruf", "Remove an occupation of a person", destructive: true,
            "Removes one occupation of an applicant or employee, like deleting the row in the program's 'Berufe' grid "
            + "(setting aktiv=false via update_beruf keeps it as history). Confirm with the user first. Requires scope "
            + "personal:write and writes enabled on the API." + RetryNote,
            required: new[] { "id", "berufId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The person id (Personal_ID).");
                IntProp(w2, "berufId", "The occupation row id (see get_qualifikationen).");
                StrProp(w2, "ifMatch", "Optional ETag to insist on; omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        SimpleTool(w, "list_kenntnisse", "List skill suggestions",
            "Lists the skill suggestions of the AGIL program's 'Kenntnisse' grid: the skill list, the skill types and the texts "
            + "already in use ('stammdaten' = from the master lists, 'verwendet' = in use). Use the texts for add_kenntnis so the "
            + "same skill is written the same way. Requires scope lookups:read.",
            w2 => StrProp(w2, "search", "Optional text to find in type or skill."));
        SimpleTool(w, "list_kenntnisbewertungen", "List skill ratings",
            "Lists the ratings of a skill (e.g. 'Sehr gut', 'gut', 'mäßig') — use the id as 'bewertungId'. Requires scope lookups:read.");
        SimpleTool(w, "list_bewerber_suchprofile", "List applicant search templates",
            "Lists the search templates (Suchprofile/Vorlagen) of the program's applicant search, installation-wide: name, "
            + "occupation, place, 'istVorlage'. Use the id as 'vorlageId' of find_passende_bewerber. Requires scope lookups:read.",
            w2 => BoolProp(w2, "nurAktive", "Only active templates (default true)."));
        RequiredReadTool(w, "find_passende_bewerber", "Find applicants for an assignment",
            "'Wer passt?' — ranks the applicants of the active Mandant against an assignment, through the AGIL program's own "
            + "applicant search: the assignment's requirement profile (its occupations and skills) plus a search template — by "
            + "default the template matching the assignment's occupation, like the program ('vorlageAutomatisch'). Structured "
            + "only (the program's AI scorers are not used). Answer: criteria, and per applicant 'prozent', knock-out flag and "
            + "reason, distance, salary expectation, pipeline stage and per-criterion 'faktoren'. Read-only. Knock-out hits only "
            + "with mitKo=true. Requires scopes auftraege:read AND personal:read." + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment id (Auftragsverwaltung_Stamm_ID).");
                IntProp(w2, "vorlageId", "Optional search template id (list_bewerber_suchprofile).");
                BoolProp(w2, "vorlageAutomatisch", "Without vorlageId: take the template matching the assignment's occupation (default true).");
                IntProp(w2, "mindestProzent", "Minimum match in percent, 0–100 (default 0).");
                BoolProp(w2, "mitKo", "Also list applicants excluded by a knock-out criterion (default false).");
                IntProp(w2, "max", "Maximum number of applicants returned, 1–200 (default 50).");
            });

        IdTool(w, "get_urlaub", "Get vacation balance","Reads an employee's vacation balance as the AGIL program keeps it: entitlement, taken, remaining, carried over. 'id' = employee id (Personal_ID). Check it before booking vacation. Requires scope personal:read.");
        WriteTool(w, "create_fehlzeit", "Book an absence", destructive: true,
            "BOOKS an absence (vacation, sickness, other) for an employee over a period, through the AGIL program's "
            + "own routine behind its dialog 'Fehlzeiten buchen': one booked line per working day with the daily "
            + "target hours and the wage rate, and for vacation the vacation account is updated. PAYROLL-RELEVANT — "
            + "confirm employee, kind and period with the user before calling; corrections: remove_fehlzeiten, "
            + "rebook_fehlzeiten. Weekends are skipped unless 'mitWochenenden' is true. Days that "
            + "already carry booked times (e.g. a public holiday) are left unchanged and listed in "
            + "'nichtGeaenderteTage'. Refused as a whole (409 ABSENCE_REJECTED, nothing written): a closed payroll "
            + "month, a period outside the employment, or an employee without a weekly working time on record "
            + "(the day would be booked with 0 hours — only employees hired before hire_applicant took "
            + "the working time; it is entered in the AGIL program). "
            + "Max 62 days per call. Requires scope zeiterfassung:write "
            + "and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "mitarbeiterId", "artikelId", "von", "bis" },
            props: w2 =>
            {
                IntProp(w2, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal. Not an applicant.");
                IntProp(w2, "artikelId", "Absence article — resolve via list_fehlzeitenartikel.");
                StrProp(w2, "von", "First day of the absence (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day of the absence, inclusive (ISO yyyy-MM-dd).");
                IntProp(w2, "auftragId", "Optional assignment the absence is attributed to; must be staffed with this employee.");
                StrProp(w2, "bemerkung", "Optional remark kept with each day.");
                BoolProp(w2, "mitWochenenden", "Also book Saturdays and Sundays (default false).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "set_monatsabschluss", "Close or reopen a month", destructive: true,
            "CLOSES ('abschliessen': true) or REOPENS ('abschliessen': false) the payroll month of employees — the AGIL "
            + "program's checkbox 'Monat abgeschlossen'. In a closed month nothing can be booked, changed or deleted any "
            + "more (time entries, absences, advances, approvals). Closing without 'mitarbeiterIds' closes it for every "
            + "employee of the active Mandant with a payroll month; reopening needs 'mitarbeiterIds'. Check "
            + "get_monatsabschluss first. All or nothing — refused (409 MONTH_CLOSE_REJECTED, extension 'hindernisse' "
            + "names each blocking employee, nothing changed): closing while recorded, unbooked time entries lie in the "
            + "month (unless 'ungebuchteIgnorieren': they then stay outside payroll), an employee without a payroll month; "
            + "reopening a month whose movement data was already sent to payroll (that stays 'Bewegungsdaten zurück' in "
            + "the program). PAYROLL-RELEVANT — confirm month and employees with the user first. Requires scope "
            + "zeiterfassung:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "monat", "abschliessen" },
            props: w2 =>
            {
                StrProp(w2, "monat", "The month as yyyy-MM, e.g. 2026-10.");
                BoolProp(w2, "abschliessen", "true = close the month, false = reopen it.");
                IntArrProp(w2, "mitarbeiterIds", "Employee ids (Personal_ID), at most 500. Omit to close for all employees of the Mandant; required to reopen.");
                BoolProp(w2, "ungebuchteIgnorieren", "Close even though unbooked time entries lie in the month (default false).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "remove_fehlzeiten", "Remove booked absences", destructive: true,
            "REMOVES the booked absences (vacation, sickness, other) of an employee in a period — e.g. vacation booked "
            + "by mistake. As the AGIL program's day grid does after a delete, each day is recalculated with the "
            + "program's routines (surcharges, monthly hours, monthly calculation; a day left empty is removed), then "
            + "50-day period, hour accounts and the vacation account. One transaction. 'artikelId' narrows it to one "
            + "absence article (e.g. only vacation). The answer lists the removed lines, generated lines removed with "
            + "them, removed calendar days and the vacation balance. PAYROLL-RELEVANT and not undoable — confirm "
            + "employee and period with the user first. Refused as a whole (409 ABSENCE_REJECTED, nothing changed): "
            + "no booked absence in the period, an invoiced line, a closed payroll month. Max 62 days per call. "
            + "Requires scope zeiterfassung:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "mitarbeiterId", "von", "bis" },
            props: w2 =>
            {
                IntProp(w2, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd).");
                IntProp(w2, "artikelId", "Only absences booked with this article (list_fehlzeitenartikel); all absences when omitted.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "rebook_fehlzeiten", "Rebook absences as another kind", destructive: true,
            "Turns the booked absences of an employee in a period into ANOTHER KIND — typically vacation into "
            + "sickness when the employee fell ill during the vacation (the vacation days come back to the account). "
            + "Per day the old absence is removed and the day booked again with the new article through the AGIL "
            + "program's own absence routine (daily target hours and wage rate as if booked so in the first place; "
            + "assignment, cost centre and remark of the old day are kept). One transaction, then 50-day period, hour "
            + "accounts and the vacation account. Days that already have the new kind stay. PAYROLL-RELEVANT — "
            + "confirm employee, period and new kind with the user first. Refused as a whole (409 ABSENCE_REJECTED, "
            + "nothing changed): no booked absence to rebook, an invoiced line, a closed payroll month, a day that "
            + "carries other booked times besides the absence, an employee without weekly working time. Max 62 days. "
            + "Requires scope zeiterfassung:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "mitarbeiterId", "von", "bis", "artikelId" },
            props: w2 =>
            {
                IntProp(w2, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd).");
                IntProp(w2, "artikelId", "The NEW absence article — resolve via list_fehlzeitenartikel.");
                IntProp(w2, "bisherigerArtikelId", "Only absences booked with this article are rebooked; all absences when omitted.");
                StrProp(w2, "bemerkung", "Remark for the new days; the old day's remark when omitted.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- Applicant pipeline ----
        IdTool(w, "get_bewerber_pipeline", "Get applicant's pipeline stage", "Reads where an applicant stands in the pipeline: stage, since when, follow-up, and 'allowedStages' — the stages the applicant may be moved to now. 'id' = Personal record id. Requires scope personal:read.");
        WriteTool(w, "move_bewerber_stufe", "Move applicant to a stage", destructive: true,
            "Moves an APPLICANT to another pipeline stage and records the move in the pipeline history. Only the "
            + "stages in get_bewerber_pipeline's 'allowedStages' are possible: a move the pipeline does not provide "
            + "for is refused with 409 PIPELINE_REJECTED, an unknown, inactive or end stage with 400. The end "
            + "stages cannot be set: hiring is hire_applicant, a rejection is decided and sent by a human in the AGIL "
            + "program (propose one with propose_absage). Requires scope personal:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id", "stage" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant.");
                StrProp(w2, "stage", "Code of the target stage, e.g. 'termin', 'gespraech', 'entscheidung', 'pool' (see list_bewerberstufen).");
                StrProp(w2, "reason", "Why the applicant is moved — kept in the pipeline history.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "set_bewerber_wiedervorlage", "Set applicant follow-up", destructive: true,
            "Sets the follow-up of an applicant in the pipeline — or clears it when 'on' is omitted. Requires scope "
            + "personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant.");
                StrProp(w2, "on", "Follow-up date (ISO yyyy-MM-dd), not in the past. Omit to clear the follow-up.");
                StrProp(w2, "reason", "What the follow-up is about.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        IdTool(w, "list_gespraechsnotizen", "List interview notes", "Lists the interview notes on an applicant, newest first. 'id' = Personal record id. Requires scope personal:read.");
        WriteTool(w, "create_gespraechsnotiz", "Add interview note", destructive: false,
            "Adds an interview note to an applicant. Notes cannot be changed or deleted afterwards. "
            + "Requires scope personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id", "text" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant.");
                StrProp(w2, "text", "The note.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "propose_absage", "Propose a rejection", destructive: false,
            "PROPOSES rejecting an applicant. The proposal appears in the AGIL program for approval; a human decides "
            + "and the program sends the rejection — this tool sends nothing and does not change the stage. A second "
            + "proposal while one is open is refused (409). Requires scope personal:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id of the applicant.");
                StrProp(w2, "reason", "Why a rejection is proposed.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        PagedTool(w, "list_stellenanzeigen", "List job ads",
            "Lists the job ads (Stellenanzeigen), newest first. Read-only: creating and publishing ads stays in the AGIL program. Requires scope personal:read.",
            extra: w2 =>
            {
                StrProp(w2, "search", "Filter by title, job or city (contains).");
                StrProp(w2, "activeOnly", "Set to true to return only active ads.");
            });

        // ---- Employee contact data / workplace template ----
        WriteTool(w, "update_personal_kontaktdaten", "Update contact data of a person", destructive: true,
            "Changes the CONTACT DATA of an employee or applicant: address, phone numbers, e-mail, remarks. This is "
            + "the only thing of a HIRED employee the API can change — name, contract, tariff, tax, social insurance "
            + "and bank data stay with the AGIL program. Only the fields you pass are changed; the tool reads the "
            + "current record first and writes it back with its ETag (concurrent edits → 412). To CLEAR a field pass "
            + "an empty string. Requires scope personal:write and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "id" },
            props: w2 =>
            {
                IntProp(w2, "id", "The Personal record id.");
                StrProp(w2, "street", "Street and house number. Empty string clears it.");
                StrProp(w2, "postalCode", "Postal code (PLZ). Empty string clears it.");
                StrProp(w2, "city", "City (Ort). Empty string clears it.");
                StrProp(w2, "country", "Country code, e.g. 'D'. Empty string clears it.");
                StrProp(w2, "phone1", "Primary phone number. Empty string clears it.");
                StrProp(w2, "phone2", "Secondary phone number. Empty string clears it.");
                StrProp(w2, "email", "E-mail address. Empty string clears it.");
                StrProp(w2, "remarks", "General remarks (Bemerkungen). Empty string clears it.");
                StrProp(w2, "ifMatch", "Optional ETag to insist on (from get_personal); mismatch returns 412. Omit to use the version read by this call.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "apply_arbeitsplatz", "Apply workplace to an inquiry", destructive: true,
            "Sets the workplace (Arbeitsplatz) of an UNSTAFFED inquiry — like choosing it on the AGIL program's "
            + "inquiry page: the customer's template (working times, breaks, surcharges, briefings, protective "
            + "clothing, examinations, comparison wage, cost center, branch) is copied into the assignment by the "
            + "program's own logic, replacing what was there. Do this BEFORE assign_auftrag: a staffed or closed "
            + "assignment is refused (409). The workplace must belong to the assignment's customer (see "
            + "list_adresse_arbeitsplaetze), else 400. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id", "arbeitsplatzId" },
            props: w2 =>
            {
                IntProp(w2, "id", "The inquiry/assignment id (Auftragsverwaltung_Stamm_ID).");
                IntProp(w2, "arbeitsplatzId", "The workplace id — one of the assignment's customer (list_adresse_arbeitsplaetze).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- Planning (Disposition) ----
        SimpleTool(w, "list_planung", "List planned days",
            "Lists the PLANNED days of an assignment and/or an employee in a period — who is planned where, "
            + "with hours and times. Planned days are not recorded times: wages only arise from the time "
            + "recording. Pass 'auftragId' or 'mitarbeiterId' (at least one). Requires scope planung:read.",
            extra: w2 =>
            {
                IntProp(w2, "auftragId", "Assignment id — resolve via list_auftraege.");
                IntProp(w2, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd, default today).");
                StrProp(w2, "bis", "Last day (ISO yyyy-MM-dd, default 30 days after 'von'; at most 366 days).");
            });
        WriteTool(w, "plan_tage", "Plan days on an assignment", destructive: true,
            "PLANS the employee of a staffed assignment for a period, through the AGIL program's own planning "
            + "routine ('Stunden planen' of the Disposition). Days already planned are OVERWRITTEN with the new "
            + "values. Weekends are skipped unless 'mitWochenenden' is true. Refused (409 PLANNING_REJECTED, nothing "
            + "written): an unstaffed or closed assignment, a period outside the deployment, a period in which times "
            + "are already recorded for the employee. Planning does not book anything — undo it with remove_planung. "
            + "Max 62 days per call. Requires scope planung:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "auftragId", "von", "bis", "stunden", "artikelId" },
            props: w2 =>
            {
                IntProp(w2, "auftragId", "The staffed assignment — resolve via list_auftraege.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd).");
                NumProp(w2, "stunden", "Hours per day (more than 0, at most 24).");
                IntProp(w2, "artikelId", "The article to plan with — the working-time article of the assignment, see list_erfassungsartikel with 'auftragId'.");
                StrProp(w2, "beginn", "Start of work, 'HH:mm'.");
                StrProp(w2, "ende", "End of work, 'HH:mm'.");
                NumProp(w2, "pause", "Break in hours, e.g. 0.5.");
                BoolProp(w2, "mitWochenenden", "Also plan Saturdays and Sundays (default false).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "remove_planung", "Remove planned days", destructive: true,
            "Removes the planning of an assignment for a period — like 'Stunden löschen' in the AGIL program. "
            + "Refused (409) when times are already recorded in the period. Requires scope planung:write and "
            + "writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "auftragId", "von", "bis" },
            props: w2 =>
            {
                IntProp(w2, "auftragId", "The assignment.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        WriteTool(w, "book_planung", "Book planned days into the time recording", destructive: true,
            "Takes the planned days of an assignment in a period over into the time recording and BOOKS them — "
            + "'Planung buchen' in the AGIL program (assignment planning). Each planned day becomes a booked time entry; "
            + "the program computes wage amount, surcharges and monthly values. PAYROLL-RELEVANT and IRREVERSIBLE via "
            + "the API — confirm with the user before calling; check the days with list_planung first. Refused (409, "
            + "nothing written) when a day in the period has no article or hours, is already taken over, already has "
            + "recorded or invoiced times, the employee is not employed, or the payroll month is closed. Returns the "
            + "time-entry id per day (amount only with financials:read). Requires scope zeiterfassung:write and writes "
            + "enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "auftragId", "von", "bis" },
            props: w2 =>
            {
                IntProp(w2, "auftragId", "The assignment.");
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Last day, inclusive (ISO yyyy-MM-dd).");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- Assignment create in one call ----
        WriteTool(w, "create_auftrag", "Create assignment", destructive: true,
            "Creates an ASSIGNMENT in one call: the inquiry and — when given — the customer's workplace template, "
            + "the contact person and the employee, step by step through the AGIL program's own logic (the same as "
            + "create_anfrage, apply_arbeitsplatz, assign_auftrag one after the other). With 'personalId' the result is "
            + "a real, staffed Auftrag: the assignment number is consumed and the person cannot be un-assigned through "
            + "the API — confirm customer, job, employee and start date with the user first. Without 'personalId' it "
            + "is an inquiry. Everything that can be checked is checked before the first write (400). If the program "
            + "refuses a later step, the inquiry stays: 409 ASSIGNMENT_INCOMPLETE names it in 'auftragId' and the "
            + "refused step in 'step' — continue with that inquiry instead of creating another one. 'hourlyRate'/"
            + "'basis' need scope financials:read. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "customerId", "berufsId", "deployedFrom" },
            props: w2 =>
            {
                IntProp(w2, "customerId", "Customer address id — resolve via list_adressen.");
                IntProp(w2, "berufsId", "Job id — resolve via list_berufe.");
                StrProp(w2, "deployedFrom", "Deployment start (ISO yyyy-MM-dd).");
                StrProp(w2, "deployedTo", "Deployment end (ISO yyyy-MM-dd), optional.");
                StrProp(w2, "description", "Deployment description (Einsatzbeschreibung).");
                StrProp(w2, "jobDescription", "Job/activity description (Tätigkeitsbeschreibung).");
                StrProp(w2, "specialAgreements", "Special agreements (Besondere Vereinbarungen).");
                NumProp(w2, "hourlyRate", "Offered billing rate. Needs scope financials:read.");
                NumProp(w2, "basis", "Rate basis. Needs scope financials:read.");
                IntProp(w2, "arbeitsplatzId", "Workplace of this customer whose template is applied — see list_adresse_arbeitsplaetze.");
                IntProp(w2, "contactPersonId", "Contact person of this customer — see list_adresse_ansprechpartner.");
                IntProp(w2, "personalId", "The employee to staff it with (a hired Mitarbeiter/Freiberufler of the customer's Mandant, not an applicant). Omit for an unstaffed inquiry.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "create_folgeauftrag", "Create follow-up assignment", destructive: true,
            "Creates a FOLLOW-UP of an existing assignment: same customer, job, workplace, contact person, "
            + "descriptions and offered rate; new deployment period and — optionally — employee. It is built like a "
            + "new assignment (see create_auftrag): the conditions come fresh from the workplace template; what was "
            + "adjusted by hand on the source assignment is NOT carried over. With 'personalId' it is a real, staffed "
            + "Auftrag — confirm with the user first. Requires scope auftraege:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: new[] { "id", "deployedFrom" },
            props: w2 =>
            {
                IntProp(w2, "id", "The assignment to take as the model.");
                StrProp(w2, "deployedFrom", "Deployment start of the new assignment (ISO yyyy-MM-dd).");
                StrProp(w2, "deployedTo", "Deployment end of the new assignment (ISO yyyy-MM-dd), optional.");
                IntProp(w2, "personalId", "The employee to staff it with. Omit for an unstaffed inquiry.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        // ---- Evaluations, read-only ----
        PagedTool(w, "get_lohnjournal", "Payroll journal of a month",
            "The payroll journal of ONE month — the basis for checking the payroll (Lohnabrechnung): per employee the "
            + "BOOKED time entries summed per booking article (article number, wage-type number 'lohnartennummer', "
            + "wage category, unit, surcharge flag, quantity 'menge', days, lines; 'summe' = quantity x rate x the "
            + "article's percentage only with financials:read), target and worked hours, whether the month is closed, "
            + "absence days per kind ('fehltage': krank, krankOhneEntgeltfortzahlung, urlaub, urlaubUnbezahlt (uU), "
            + "fehltEntschuldigt, fehltUnentschuldigt (FU)) and the monthly values (allowances, advances). Paged by "
            + "employee. Lines not booked yet do not count. Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                StrProp(w2, "monat", "Required. The month as yyyy-MM, e.g. 2026-10.");
                IntProp(w2, "mitarbeiterId", "Only this employee (Personal_ID).");
            });
        PagedTool(w, "get_monatsabschluss", "Month-close state of a month",
            "The month close of ONE month per employee with a payroll month: whether the month is closed ('abgeschlossen', "
            + "the AGIL program's checkbox 'Monat abgeschlossen'), whether its movement data went to payroll already "
            + "('uebermittelt'), target and worked hours, and 'ungebuchteZeilen' = recorded time entries in the month that "
            + "are NOT booked yet (they would not reach payroll — book them with book_time_entries or delete them before "
            + "closing). Filter 'abgeschlossen' true/false. Use it before set_monatsabschluss. Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                StrProp(w2, "monat", "Required. The month as yyyy-MM, e.g. 2026-10.");
                IntProp(w2, "mitarbeiterId", "Only this employee (Personal_ID).");
                BoolProp(w2, "abgeschlossen", "true = only closed months, false = only open ones.");
            });
        PagedTool(w, "get_lohnexport_pruefung", "Check the payroll export of a month",
            "READ-ONLY check before the AGIL program's 'Lohn Export' (hand-over to the payroll program) of ONE month for "
            + "the active Mandant: new and changed employees whose master data would go over (the program's own "
            + "selection), and per employee with times in the month the booked lines of salary articles, existing "
            + "monthly values, unbooked lines, whether the movement data was transmitted already ('uebermittelt'), "
            + "'fehler' (no personnel number, unbooked lines, article without wage type in the master data) and "
            + "'hinweise' (wage type excluded from the hand-over, month not closed yet, payroll client/consultant "
            + "number missing). 'bereit' = no errors. The export itself (recomputing the monthly values, hand-over, "
            + "marking as transmitted) is done by the user IN THE PROGRAM — the API cannot run it. Requires scope "
            + "zeiterfassung:read and an active Mandant (pass 'mandantId' with an all-access key, else 400 MANDANT_REQUIRED).",
            extra: w2 =>
            {
                StrProp(w2, "monat", "Required. The month as yyyy-MM, e.g. 2026-10.");
                BoolProp(w2, "nurAuffaellige", "Only employees with errors or notes (default false).");
            });
        PagedTool(w, "get_fibu_export_pruefung", "Check the FiBu export of a period",
            "READ-ONLY check before the AGIL program's 'FiBu Export' (hand-over of invoices to accounting, e.g. DATEV) "
            + "for the active Mandant: the invoices, cancellations and credit notes it would hand over (not transmitted "
            + "yet, invoice date in the period, no drafts) with number, kind, date, customer, debtor account and gross "
            + "amount (cancellations/credit notes negative; amounts only with financials:read), 'fehler' (no debtor / "
            + "customer number, no invoice date) and 'hinweise' (no priced line, neither printed nor e-mailed, FiBu "
            + "consultant/client number missing, drafts in the period, customers that go over as new debtors). "
            + "'bereit' = no errors. The export itself is done by the user IN THE PROGRAM — the API cannot run it. "
            + "Requires scope rechnungen:read and an active Mandant (pass 'mandantId' with an all-access key).",
            extra: w2 =>
            {
                StrProp(w2, "von", "Required. First invoice day (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Required. Last invoice day, inclusive (ISO yyyy-MM-dd; at most 366 days).");
                BoolProp(w2, "nurAuffaellige", "Only invoices with errors or notes (default false).");
            });
        PagedTool(w, "list_verfuegbare_mitarbeiter","List available employees",
            "Lists the employees WITHOUT an assignment over the whole period (hired, employed throughout, no open "
            + "assignment touching the period) — who can be placed. Each row: city, 'eingestelltAls', qualification, end "
            + "and customer of the last assignment, start of the next one, and days with a recorded absence in the period. "
            + "Requires scope personal:read.",
            extra: w2 =>
            {
                StrProp(w2, "von", "First day (ISO yyyy-MM-dd, default today).");
                StrProp(w2, "bis", "Last day (ISO yyyy-MM-dd, default = von; at most 92 days).");
                StrProp(w2, "search", "Search in name, city and 'eingestelltAls' (e.g. 'Stapler').");
            });
        StatistikTool(w, "get_statistik_mitarbeiter", "Statistics per employee",
            "The AGIL program's employee statistics (Reporting > Statistiken > Mitarbeiter, same database procedure): "
            + "per employee target/paid/worked/invoiced/sick/vacation hours, utilisation ('auslastung' = worked / target "
            + "hours), invoiced share, excused/unexcused absence days; in 'geld' (only with financials:read) revenue, "
            + "expected revenue, wage, non-wage labour costs, contribution margins db1/db2, billing rate "
            + "('verrechnungssatz'), average wage and billing factor ('verrechnungsfaktor'). 'summe' totals all rows. "
            + "A row without mitarbeiterId is revenue the program could not assign. Requires scope kennzahlen:read.");
        StatistikTool(w, "get_statistik_kunden", "Statistics per customer",
            "The AGIL program's customer statistics: per customer hours, revenue, wage costs, contribution margins db1/db2, "
            + "billing rate and factor (money only with financials:read). Use it for customer revenue rankings. "
            + "Requires scope kennzahlen:read.");
        StatistikTool(w, "get_statistik_kostenstellen", "Statistics per cost centre",
            "The AGIL program's cost-centre statistics (cost centre of the time entries): hours, revenue, wage costs, "
            + "contribution margins (money only with financials:read). Use it per branch when the customer keeps branches "
            + "as cost centres. Requires scope kennzahlen:read.");
        StatistikTool(w, "get_statistik_mandanten", "Statistics per Mandant (branch)",
            "The employee statistics summed per Mandant (branch), ratios recomputed from the sums. All allowed Mandanten "
            + "side by side only when no Mandant is active (whoami 'mandantenStammId' empty); otherwise just the active "
            + "one — then compare branches by calling it once per 'mandantId' from list_mandanten. Requires scope kennzahlen:read.");

        // ---- Payroll information, read-only ----
        PagedTool(w, "list_abschlaege", "List advances",
            "Lists the advances (Abschläge / Vorschüsse) booked for employees, newest first. The amounts are only "
            + "filled with scope financials:read: 'betrag' is the amount paid out, positive (a counter-booking is "
            + "negative), 'gespeicherterBetrag' the value as stored — its sign is the customer database's convention. "
            + "Enter one with create_abschlag. "
            + "Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                IntProp(w2, "mitarbeiterId", "Only this employee (Personal_ID).");
                StrProp(w2, "von", "Earliest date (ISO yyyy-MM-dd).");
                StrProp(w2, "bis", "Latest date (ISO yyyy-MM-dd).");
            });
        SimpleTool(w, "list_freigaben", "List portal time reports",
            "Lists the time reports from the employee portal — by default those waiting for approval (the "
            + "'ausstehend' list of the AGIL program's page 'Freigaben'); status 'freigegeben' or 'abgelehnt' lists "
            + "the decided ones (e.g. to take a decision back). Decide on them with decide_freigaben. "
            + "Empty when the customer does not use the portal. Requires scope zeiterfassung:read.",
            extra: w2 =>
            {
                StrProp(w2, "von", "Earliest day (ISO yyyy-MM-dd, default 90 days back).");
                StrProp(w2, "bis", "Latest day (ISO yyyy-MM-dd, default today).");
                StrProp(w2, "status", "ausstehend (default), freigegeben or abgelehnt.");
            });

        WriteTool(w, "create_abschlag", "Enter an advance", destructive: true,
            "ENTERS an advance (Abschlag / Vorschuss) for an employee — the way it is entered in the AGIL program's "
            + "time recording under 'Monatswerte': one monthly value in the employee's payroll month. PAYROLL-RELEVANT: "
            + "the amount is deducted from the wage, and it cannot be changed or deleted through the API — confirm "
            + "employee, amount and date with the user before calling. Pass 'betrag' as a POSITIVE number (the amount "
            + "paid out); it is stored with the sign this database already books advances with (customer databases "
            + "differ). Refused, nothing written: 409 ADVANCE_SIGN_UNKNOWN when that sign cannot be told (fewer than "
            + "five advances or mixed signs — the user enters advances in the program first); 409 ADVANCE_REJECTED "
            + "for a closed payroll month or a day without employment. At most 5000 per advance. Requires scopes zeiterfassung:write AND "
            + "financials:read, and writes enabled on the API." + RetryNote + MandantRequiredNote,
            required: new[] { "mitarbeiterId", "betrag" },
            props: w2 =>
            {
                IntProp(w2, "mitarbeiterId", "Employee id (Personal_ID) — resolve via list_personal. Not an applicant.");
                NumProp(w2, "betrag", "Amount of the advance, positive, at most two decimals, at most 5000.");
                StrProp(w2, "datum", "Day the advance is booked for (ISO yyyy-MM-dd, default today) — decides the payroll month.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });
        WriteTool(w, "decide_freigaben", "Approve, reject or take back time reports", destructive: true,
            "APPROVES or REJECTS time reports from the employee portal, or TAKES A DECISION BACK, through the AGIL "
            + "program's own approval: an approved report becomes a time entry on the employee's month and day. "
            + "PAYROLL-RELEVANT — confirm with the user which reports to approve. Take the ids from list_freigaben. "
            + "Rejecting needs a reason in 'notiz'. 'zuruecknehmen' puts decided reports back to 'ausstehend': a "
            + "rejection always, an approval only while no time entry came from it (as in the program; otherwise 409 "
            + "naming the entry — an approval that produced a time entry is NOT reversible via the API). Refused as a "
            + "whole (409 APPROVAL_REJECTED, nothing written): a closed payroll month, a day without employment, a day "
            + "with billed times. Max 200 reports. Requires scope zeiterfassung:write and writes enabled on the API."
            + RetryNote + MandantRequiredNote,
            required: System.Array.Empty<string>(),
            props: w2 =>
            {
                IntArrProp(w2, "freigeben", "Ids of the reports to approve.");
                IntArrProp(w2, "ablehnen", "Ids of the reports to reject.");
                IntArrProp(w2, "zuruecknehmen", "Ids of decided reports to put back to 'ausstehend' (list them with list_freigaben status 'abgelehnt'/'freigegeben').");
                StrProp(w2, "notiz", "Note kept with the decision; required as the reason when rejecting.");
                StrProp(w2, "idempotencyKey", IdempotencyArg);
            });

        w.WriteEndArray();
    }

    // ---- tool-schema helpers ---------------------------------------------------------------

    /// <summary>The optional per-call Mandant selector every tool supports.</summary>
    private static void MandantProp(Utf8JsonWriter w) =>
        IntProp(w, "mandantId",
            "Optional Mandant (tenant) id to run this call as — the result is scoped to that Mandant only. "
            + "Allowed are the Mandanten list_mandanten returns (a key with 'alleMandanten' true in whoami may use "
            + "every one; any other id → 403). Omit for the connection's default: the Mandant marked 'aktiv' in "
            + "list_mandanten / 'mandantenStammId' in whoami — or, when that is empty, all Mandanten combined "
            + "(writes then need a mandantId).");

    /// <summary>
    /// The common head of a tool object: name, human title, description — and the MCP tool annotations.
    /// Read tools are read-only/non-destructive; write tools are never read-only, and every tool is
    /// idempotent (reads trivially, writes through the deterministic Idempotency-Key). Nothing here
    /// reaches beyond the configured AGIL API (openWorldHint false).
    /// </summary>
    private static void ToolHead(Utf8JsonWriter w, string name, string title, string description, bool readOnly, bool destructive)
    {
        w.WriteString("name", name);
        w.WriteString("title", title);
        w.WriteString("description", description);
        w.WritePropertyName("annotations");
        w.WriteStartObject();
        w.WriteString("title", title);
        w.WriteBoolean("readOnlyHint", readOnly);
        w.WriteBoolean("destructiveHint", destructive);
        w.WriteBoolean("idempotentHint", true);
        w.WriteBoolean("openWorldHint", false);
        w.WriteEndObject();
    }

    /// <summary>A statistics tool: optional period von/bis (default the current month, at most 366 days).</summary>
    private static void StatistikTool(Utf8JsonWriter w, string name, string title, string description) =>
        SimpleTool(w, name, title, description + " Period at most 366 days; target hours are only right for whole months.", w2 =>
        {
            StrProp(w2, "von", "First day (ISO yyyy-MM-dd, default the first of the current month).");
            StrProp(w2, "bis", "Last day (ISO yyyy-MM-dd, default the last day of von's month).");
        });

    /// <summary>A read tool with no required arguments; <paramref name="extra"/> adds optional filters.</summary>
    private static void SimpleTool(Utf8JsonWriter w, string name, string title, string description, Action<Utf8JsonWriter>? extra = null)
    {
        w.WriteStartObject();
        ToolHead(w, name, title, description, readOnly: true, destructive: false);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        extra?.Invoke(w);
        MandantProp(w);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>A read tool whose only required argument is the record id.</summary>
    private static void IdTool(Utf8JsonWriter w, string name, string title, string description)
    {
        w.WriteStartObject();
        ToolHead(w, name, title, description, readOnly: true, destructive: false);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        IntProp(w, "id", "The record id.");
        MandantProp(w);
        w.WriteEndObject();
        w.WritePropertyName("required"); w.WriteStartArray(); w.WriteStringValue("id"); w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>
    /// A write tool with an explicit property block and required-field list. <paramref name="destructive"/>
    /// marks tools that change or irreversibly transform existing data (updates, close/reopen, hire,
    /// assign, book); pure creates are non-destructive.
    /// </summary>
    private static void WriteTool(Utf8JsonWriter w, string name, string title, bool destructive, string description, string[] required, Action<Utf8JsonWriter> props)
    {
        w.WriteStartObject();
        ToolHead(w, name, title, description, readOnly: false, destructive: destructive);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        props(w);
        if (ProbelaufTools.Contains(name))
            BoolProp(w, "dryRun", "Dry run: true executes the step completely and rolls it back — the answer shows what would result "
                + "(marked dryRun:true), nothing is saved. Use it to check a heavy step before doing it for real.");
        MandantProp(w);
        w.WriteEndObject();
        w.WritePropertyName("required");
        w.WriteStartArray();
        foreach (var r in required) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>A read tool with an explicit property block and required-field list.</summary>
    private static void RequiredReadTool(Utf8JsonWriter w, string name, string title, string description, string[] required, Action<Utf8JsonWriter> props)
    {
        w.WriteStartObject();
        ToolHead(w, name, title, description, readOnly: true, destructive: false);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        props(w);
        MandantProp(w);
        w.WriteEndObject();
        w.WritePropertyName("required");
        w.WriteStartArray();
        foreach (var r in required) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>The fields of a skill (add_kenntnis / update_kenntnis).</summary>
    private static void KenntnisProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "kenntnis", forCreate ? "The skill, e.g. \"Staplerschein\" (max. 255 characters)." : "The skill text.");
        StrProp(w, "kenntnisart", "Skill type, e.g. \"Fähigkeit\", \"Sprachkenntnisse\" (see list_kenntnisse)." + clear);
        IntProp(w, "bewertungId", "Rating id (list_kenntnisbewertungen)." + clear);
        NumProp(w, "berufserfahrung", "Years of experience, one decimal (0–99.9)." + clear);
    }

    /// <summary>The fields of an occupation (add_beruf / update_beruf).</summary>
    private static void BerufProps(Utf8JsonWriter w)
    {
        IntProp(w, "berufsId", "Occupation id (resolve the name via list_berufe).");
        StrProp(w, "beruf", "Occupation as text instead of berufsId (an exact match of the occupation list is linked).");
        StrProp(w, "bezeichnung", "Optional designation (max. 64 characters).");
        BoolProp(w, "aktiv", "Active occupation (default true); false keeps it as history.");
    }

    /// <summary>The writable applicant fields, mirroring the REST create/update contract.</summary>
    private static void ApplicantProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "name", forCreate ? "Last name (Nachname). Required." : "Last name (Nachname).");
        StrProp(w, "vorname", "First name (Vorname)." + clear);
        StrProp(w, "salutation", "Salutation (Anrede), e.g. 'Frau' or 'Herr'." + clear);
        StrProp(w, "birthDate", "Birth date (ISO yyyy-MM-dd)." + clear);
        StrProp(w, "birthPlace", "Place of birth (Geburtsort)." + clear);
        StrProp(w, "street", "Street and house number (Strasse)." + clear);
        StrProp(w, "postalCode", "Postal code (PLZ)." + clear);
        StrProp(w, "city", "City (Ort)." + clear);
        StrProp(w, "country", "Country code (Land), e.g. 'D'." + clear);
        StrProp(w, "phone1", "Primary phone number." + clear);
        StrProp(w, "phone2", "Secondary phone number." + clear);
        StrProp(w, "email", "E-mail address." + clear);
        StrProp(w, "applicationDate", "Date the application was received (Bewerbung vom, ISO yyyy-MM-dd)." + clear);
        IntProp(w, "applicantStatusId", "Applicant status id (Themen_Stamm_ID_Bewerberstatus) — e.g. to mark 'ready to hire' for a human, or hire directly with hire_applicant." + (forCreate ? "" : " Pass null to clear."));
        IntProp(w, "applicantRating", "Applicant rating (Bewerbernote), small integer like a school grade." + (forCreate ? "" : " Pass null to clear."));
        StrProp(w, "applicantNote", "Free-text applicant note (Bewerbungsnotiz) — good place for a CV summary." + clear);
        StrProp(w, "desiredLocation", "Desired work location (EinsatzortBewerber)." + clear);
        StrProp(w, "salaryExpectation", "Salary expectation as free text (Gehaltswunsch), e.g. '18 €/h'." + clear);
        StrProp(w, "trainedAs", "Trained/learned profession (Lehre als)." + clear);
        StrProp(w, "remarks", "General remarks (Bemerkungen)." + clear);
    }

    /// <summary>The writable address fields, mirroring the REST create/update contract.</summary>
    private static void AddressProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "name1", forCreate ? "Company / last name (Name 1). Required." : "Company / last name (Name 1).");
        StrProp(w, "name2", "Name addition (Name 2)." + clear);
        StrProp(w, "fullName", "Display/search name (Gesamtname); defaults to name1." + clear);
        StrProp(w, "customerNumber", "Customer number (Kundennummer). An assignment can only be staffed for a customer that has one." + clear);
        IntProp(w, "addressType", "Address category code — see list_adressenarten (e.g. 2 = Kunden)." + (forCreate ? "" : " Omit to keep the current one."));
        StrProp(w, "country", "Country code (Land), e.g. 'D'." + clear);
        StrProp(w, "postalCode", "Postal code (PLZ)." + clear);
        StrProp(w, "city", "City (Ort)." + clear);
        StrProp(w, "phone", "Phone number." + clear);
        StrProp(w, "email", "E-mail address." + clear);
        StrProp(w, "customerSince", "Customer since (ISO yyyy-MM-dd)." + clear);
        BoolProp(w, "active", "false deactivates the address (the only form of removal); default true.");
    }

    /// <summary>The writable contact-person fields, mirroring the REST create/update contract.</summary>
    private static void AnsprechpartnerProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "lastName", forCreate ? "Last name. Required." : "Last name.");
        StrProp(w, "firstName", "First name." + clear);
        StrProp(w, "salutation", "'Herr' or 'Frau'." + clear);
        StrProp(w, "title", "Academic title, e.g. 'Dr.'." + clear);
        StrProp(w, "position", "Position / function at the customer." + clear);
        StrProp(w, "department", "Department." + clear);
        StrProp(w, "phone1", "Phone number." + clear);
        StrProp(w, "phone2", "Second phone number." + clear);
        StrProp(w, "mobile", "Mobile number." + clear);
        StrProp(w, "fax", "Fax number." + clear);
        StrProp(w, "email", "E-mail address." + clear);
        StrProp(w, "note", "Free-text note on the person." + clear);
    }

    /// <summary>Whose contact history a contact tool addresses.</summary>
    private static void DokumentParentProps(Utf8JsonWriter w)
    {
        StrProp(w, "parent", "Whose documents: 'adresse' (customer / address), 'personal' (employee / applicant) or 'auftrag' (assignment). Required.");
        IntProp(w, "parentId", "Id of that address, person or assignment. Required.");
    }

    private static void KontaktParentProps(Utf8JsonWriter w)
    {
        StrProp(w, "parent", "Whose contact history: 'adresse' (customer / address) or 'personal' (employee / applicant). Required.");
        IntProp(w, "parentId", "Id of that address or person. Required.");
    }

    /// <summary>The writable contact fields, mirroring the REST create/update contract.</summary>
    private static void KontaktProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "note", forCreate ? "What was discussed — the note text. Required." : "The note text.");
        StrProp(w, "subject", "Subject (Betreff)." + clear);
        StrProp(w, "contactType", "Kind of contact by NAME, e.g. 'telefonisch', 'persönlich', 'E-Mail' — see list_kontaktarten (level 1)." + clear);
        StrProp(w, "contactType2", "Secondary classification by NAME, e.g. 'K Kundenbesuch' — see list_kontaktarten (level 2)." + clear);
        IntProp(w, "contactPersonId", "The contact person spoken to (addresses only; see list_adresse_ansprechpartner)." + (forCreate ? "" : " Pass null to clear."));
        StrProp(w, "followUpOn", "Follow-up date (ISO yyyy-MM-dd), not in the past." + (forCreate ? "" : " Empty string clears it — that marks the follow-up as done."));
        IntProp(w, "rating", "Rating 0-4." + (forCreate ? "" : " Pass null to clear."));
    }

    /// <summary>The writable commission fields, mirroring the REST create/update contract.</summary>
    private static void KommissionProps(Utf8JsonWriter w, bool forCreate)
    {
        var clear = forCreate ? "" : " Empty string clears it.";
        StrProp(w, "commission", forCreate
            ? "The label text, e.g. 'Kostenstelle: 2470' or 'Werk Waldstetten'. Required."
            : "The label text, e.g. 'Kostenstelle: 2470' or 'Werk Waldstetten'.");
        StrProp(w, "teamNumber", "Team number (max 5 characters)." + clear);
        BoolProp(w, "active", "Whether the label is in use.");
        BoolProp(w, "isProjectNumber", "Whether the label is a project number.");
        IntProp(w, "projectAttempt", "Project attempt counter.");
        IntProp(w, "projectNumberNumeric", "Numeric part of the project number.");
        StrProp(w, "validFrom", "Valid from (ISO yyyy-MM-dd)." + clear);
        StrProp(w, "validTo", "Valid to (ISO yyyy-MM-dd)." + clear);
    }

    /// <summary>A paged read tool (page/pageSize) with extra optional filters.</summary>
    private static void PagedTool(Utf8JsonWriter w, string name, string title, string description, Action<Utf8JsonWriter> extra)
    {
        w.WriteStartObject();
        ToolHead(w, name, title, description, readOnly: true, destructive: false);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        extra(w);
        IntProp(w, "page", "1-based page number (default 1).");
        IntProp(w, "pageSize", "Items per page (default 50, max 500).");
        MandantProp(w);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static void StrProp(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "string");
        w.WriteString("description", description);
        w.WriteEndObject();
    }

    private static void IntProp(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "integer");
        w.WriteString("description", description);
        w.WriteEndObject();
    }

    private static void BoolProp(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "boolean");
        w.WriteString("description", description);
        w.WriteEndObject();
    }

    /// <summary>The editable columns of a billing rate (same names as list_auftrag_verrechnungssaetze returns).</summary>
    private static void RateProps(Utf8JsonWriter w)
    {
        StrProp(w, "validFrom", "First day the rate applies, yyyy-MM-dd ('ab Datum'); not before the assignment's start.");
        NumProp(w, "price", "Billing rate per hour in EUR ('Ver.-Satz'), e.g. 32.50.");
        NumProp(w, "basis", "Alternative billing basis ('Basis'); invoicing prefers it for basis-capable articles when not 0.");
        NumProp(w, "employeeWage", "The employee's hourly wage on this rate ('Lohnsatz').");
        NumProp(w, "assignmentBonus", "Assignment-related bonus per hour ('A-Zulage').");
        NumProp(w, "aboveScaleBonus", "Above-scale bonus per hour ('Ü-Zulage').");
        NumProp(w, "sectorBonus", "Sector surcharge per hour ('B-Zulage').");
    }

    private static void NumProp(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "number");
        w.WriteString("description", description);
        w.WriteEndObject();
    }

    /// <summary>An array of integers (e.g. the ids of the entries to book).</summary>
    private static void IntArrProp(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "array");
        w.WriteString("description", description);
        w.WritePropertyName("items");
        w.WriteStartObject();
        w.WriteString("type", "integer");
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>An array of objects with their own property block (e.g. the day lines of a batch).</summary>
    private static void ObjArrProp(Utf8JsonWriter w, string name, string description,
        string[] itemRequired, Action<Utf8JsonWriter> itemProps)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "array");
        w.WriteString("description", description);
        w.WritePropertyName("items");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        itemProps(w);
        w.WriteEndObject();
        w.WritePropertyName("required");
        w.WriteStartArray();
        foreach (var r in itemRequired) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    // ---- JSON-RPC envelope helpers ---------------------------------------------------------

    private static void Write(TextWriter stdout, JsonElement? id, Action<Utf8JsonWriter> writeResult)
    {
        if (id is null) return;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id"); id.Value.WriteTo(w);
            w.WritePropertyName("result");
            w.WriteStartObject();
            writeResult(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        stdout.Write(Encoding.UTF8.GetString(ms.ToArray()));
        stdout.Write('\n');
    }

    /// <summary>The complete tool list ({"tools":[…]}), built once.</summary>
    private static readonly Lazy<JsonDocument> AlleToolsLazy = new(() =>
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            WriteToolList(w);
            w.WriteEndObject();
        }
        return JsonDocument.Parse(ms.ToArray());
    });

    /// <summary>Every tool the server knows, unfiltered (<c>{"tools":[…]}</c>).</summary>
    public static JsonDocument AlleTools => AlleToolsLazy.Value;

    /// <summary>
    /// F-037: the names of the tools to offer — those of the chosen Bereiche (basis always) whose operation
    /// the key may use right now. The API is asked once per list (<c>GET /api/v1/meta/operationen</c>, with the
    /// default Mandant); when it cannot answer (unreachable, old API, bad key) the Bereich choice alone decides,
    /// and the tool calls will report the real reason.
    /// </summary>
    private async Task<HashSet<string>> SichtbareToolsAsync(CancellationToken ct)
    {
        HashSet<string>? erlaubt = null;
        var antwort = await _api.GetAsync("api/v1/meta/operationen", null, ct).ConfigureAwait(false);
        if (antwort.Ok)
        {
            try
            {
                using var doc = JsonDocument.Parse(antwort.Body);
                erlaubt = doc.RootElement.GetProperty("operationen").EnumerateArray()
                    .Where(o => o.GetProperty("erlaubt").GetBoolean())
                    .Select(o => o.GetProperty("methode").GetString() + " " + o.GetProperty("pfad").GetString())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Console.Error.WriteLine($"[mcp] meta/operationen unreadable, offering tools by Bereich only: {ex.Message}");
            }
        }
        else
        {
            Console.Error.WriteLine("[mcp] meta/operationen not available, offering tools by Bereich only.");
        }

        var namen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in AlleTools.RootElement.GetProperty("tools").EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString()!;
            if (!McpToolKatalog.Tools.TryGetValue(name, out var eintrag))
            {
                namen.Add(name); // not catalogued (a test prevents this) — rather offer than hide
                continue;
            }
            if (eintrag.Bereich != McpToolKatalog.Basis && _bereiche is not null && !_bereiche.Contains(eintrag.Bereich))
                continue;
            if (eintrag.Operationen.Length == 0 || erlaubt is null || eintrag.Operationen.Any(erlaubt.Contains))
                namen.Add(name);
        }
        return namen;
    }

    /// <summary>prompts/get: the filled template as one user message.</summary>
    private static void VorlageHolen(TextWriter stdout, JsonElement? id, JsonElement root)
    {
        var prms = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var name = Arg(prms, "name");
        var vorlage = McpVorlagen.Alle.FirstOrDefault(v => v.Name == name);
        if (vorlage is null)
        {
            WriteError(stdout, id, -32602, $"Unknown prompt: {name}");
            return;
        }

        var argumente = new Dictionary<string, string>(StringComparer.Ordinal);
        if (prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object)
            foreach (var a in args.EnumerateObject())
                if (Arg(args, a.Name) is string wert && !string.IsNullOrWhiteSpace(wert))
                    argumente[a.Name] = wert;

        var fehlt = vorlage.Argumente.Where(a => a.Pflicht && !argumente.ContainsKey(a.Name)).Select(a => a.Name).ToList();
        if (fehlt.Count > 0)
        {
            WriteError(stdout, id, -32602, "Missing required argument(s): " + string.Join(", ", fehlt));
            return;
        }

        Write(stdout, id, w =>
        {
            w.WriteString("description", vorlage.Beschreibung);
            w.WritePropertyName("messages");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("role", "user");
            w.WritePropertyName("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", vorlage.Text(argumente));
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndArray();
        });
    }

    private static void WriteError(TextWriter stdout, JsonElement? id, int code, string message)
    {
        if (id is null) return;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id"); id.Value.WriteTo(w);
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        stdout.Write(Encoding.UTF8.GetString(ms.ToArray()));
        stdout.Write('\n');
    }
}
