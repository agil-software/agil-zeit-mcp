# AGIL_Zeit_Api.Mcp

A thin [Model Context Protocol](https://modelcontextprotocol.io) server
(JSON-RPC 2.0) that lets AI agents call the AGIL_Zeit REST API as tools. It is
served over two transports — stdio (this project's executable) and HTTP (the
API's own `POST /mcp`); see [Transports](#transports).

It never talks to the database itself: it only speaks HTTP to the **AGIL Zeit
REST API**, sending a normal API key. It therefore inherits the API's authentication, per-key scopes
and rate limits for free — an agent can only do what its key is allowed to.

## Transports

`McpServer.cs`, `AgilApiClient.cs`, `McpToolKatalog.cs` and `McpVorlagen.cs` are linked into
the API project, so both transports serve the **same 136 tools and 8 templates from the same code**.

| | stdio | HTTP |
|---|---|---|
| Host | `agil-zeit-mcp.exe` (this project), started by the MCP client | the API: `POST /mcp` (not under `/api/v1`) |
| Use it when | the AI client is a desktop app on the same PC / in the company network | the AI runs on a server or in the cloud, or nothing shall be installed on the client |
| Switched on by | running the executable | `Mcp:Enabled` in the API configuration — default `false`, the endpoint then answers `404` |
| API key | env `AGIL_API_KEY` | header `Authorization: Bearer agk_…` (the same key as for REST; no OAuth) |
| Default Mandant | env `AGIL_MANDANT_ID` | header `X-Mandant-Id` on the request |
| Tool groups (Bereiche) | env `AGIL_MCP_BEREICHE` | header `X-Mcp-Bereiche` on the request |
| REST base URL | env `AGIL_API_BASEURL` | the address the request came in on, or `Mcp:LoopbackBaseUrl` |

In both, a tool's own `mandantId` argument overrides the default Mandant.

### Connect over HTTP

Claude Code:

```
claude mcp add --transport http agil-zeit https://your-host/mcp --header "Authorization: Bearer agk_..."
```

Any other MCP client that supports HTTP servers needs the URL
(`https://your-host/mcp`) and the `Authorization` header; `X-Mandant-Id` is
optional. The client must be able to send a fixed header — the endpoint offers
no OAuth flow.

Behaviour of the HTTP endpoint (part of the AGIL Zeit API):

- **Runs as the caller.** Each tool call is a call to the REST API of the same
  process with the key of the request: scopes, granted Mandanten, the write
  switch `Writes:Enabled`, the user binding, idempotency and the write audit
  apply unchanged.
- **Stateless request/response.** One JSON-RPC message or a batch of 1–50
  messages per `POST`, answered as `application/json` (a batch as an array, in
  order, without entries for notifications). A notification — or a batch of
  notifications only — is answered `202` without a body. No sessions, no event
  stream, no server-initiated messages; `GET` and `DELETE` → `405`.
- **Errors.** No or an invalid key → `401`. Malformed JSON → `400` with JSON-RPC
  error `-32700`; a body that is neither an object nor an array, an empty batch
  or one with more than 50 messages → `400` with `-32600`. A request body over
  1 MB → `413`.
- **HTTPS.** With `Security:RequireHttps` the endpoint must be called over
  `https://` (else `403 HTTPS_REQUIRED`). The endpoint's own calls to the REST
  API stay on the machine and are exempt.
- **Origin.** A request with an `Origin` header (a browser) is refused with
  `403` unless the origin is the API's own or listed in `Mcp:AllowedOrigins`.
  Requests without the header are not affected.
- **Rate limits.** The REST calls a tool makes are counted — a read as a read,
  a write as a write — not the carrying `POST /mcp`.
- **`Mcp:LoopbackBaseUrl`.** Set it (e.g. `http://localhost:80`) when the host
  cannot reach itself under its public name, as is common under IIS or behind
  a reverse proxy; otherwise tool calls return
  `{"error":"request failed","detail":…}`.

The `Mcp` options are read per request, so a changed configuration file takes
effect without a restart.

## Configure (stdio)

| Env var            | Purpose                                   | Default                  |
|--------------------|-------------------------------------------|--------------------------|
| `AGIL_API_BASEURL` | Base URL of the REST API — must be an absolute `http://`/`https://` URL (else the server exits with code 2). Plain `http://` to a non-local host prints a loud warning on stderr: the API key then travels in cleartext, use HTTPS. | `http://localhost:5179`  |
| `AGIL_API_KEY`     | Bearer key sent on every call (required)  | —                        |
| `AGIL_MANDANT_ID`  | Act as this Mandant on every call (sent as `X-Mandant-Id`; the key must be granted it). Omit to use the key's home Mandant. Every tool also takes a per-call `mandantId` argument that overrides it. | — |
| `AGIL_MCP_BEREICHE` | Offer only the tools of these groups, comma-separated: `personal`, `adressen`, `auftraege`, `zeiterfassung`, `planung`, `rechnungen`, `auswertungen`, `kommunikation`. The basis tools are always offered; unknown names are ignored (stderr). | all |

HTTP requests time out after 120 s (booking a large batch runs the app's payroll chain).

## Which tools are offered

`tools/list` asks the API `GET /api/v1/meta/operationen` (what the key may do now: effective
scopes of the default Mandant, `Writes:Enabled`, the default Mandant's write-function switches)
and lists only the tools whose REST operation would be allowed — and of those only the chosen
Bereiche. The tool → (Bereich, operations) table is `McpToolKatalog.cs`; a test checks that it
covers every tool and that every operation exists in the API. **Adding a tool therefore means
two places:** the tool in `McpServer.cs` and its row in `McpToolKatalog.cs`. If the API cannot
answer (older API, unreachable), every tool of the chosen Bereiche is listed.

## Templates (prompts)

`prompts/list` / `prompts/get` serve the guided workflows of `McpVorlagen.cs` (German): Tagesüberblick,
Bewerber einstellen, Wer passt?, Stundenzettel übergeben, Fehlzeit eintragen, Monat abschließen,
Rechnungsentwurf, Kundenanfrage. A template is listed only when all tools it needs are offered.
`prompts/get` returns one user message with the filled text; a missing required argument → `-32602`.

## Tools

136 tools: 78 read, 58 write (server version 1.2.0), identical over both transports.
Every tool takes an optional `mandantId`. The 16 heavy write tools (`hire_applicant`, `set_austritt`,
`set_umstufung`, `assign_auftrag`, `set_auftrag_einsatzende`, `create_time_entries`, `book_time_entries`,
`update_time_entry`, `delete_time_entry`, `correct_time_entries`, `create_fehlzeit`, `remove_fehlzeiten`, `rebook_fehlzeiten`,
`set_monatsabschluss`, `book_planung`, `create_rechnungsentwurf`, `discard_rechnungsentwurf`) also take
`dryRun` — the API runs the step and rolls it back; the answer comes as `{"dryRun":true,"hinweis","ergebnis"}`.

### Read tools (78)

| Tool                  | REST endpoint                     | Scope               |
|-----------------------|-----------------------------------|---------------------|
| `whoami`              | `GET /api/v1/me`                  | (any key)           |
| `list_domains`        | `GET /api/v1/meta/domains`        | (any key)           |
| `list_zeiterfassung`  | `GET /api/v1/zeiterfassung` — filters incl. `lohnartId`, `artikelId`, `auftragId`, `gebucht`, `nurZuschlaege` | `zeiterfassung:read` (+ `financials:read` for the rate) |
| `get_lohnjournal`     | `GET /api/v1/zeiterfassung/lohnjournal` — payroll journal of a month (`monat` required) | `zeiterfassung:read` (+ `financials:read` for the sums) |
| `get_monatsabschluss` | `GET /api/v1/zeiterfassung/monatsabschluss` — month-close state per employee (`monat` required) | `zeiterfassung:read` |
| `get_lohnexport_pruefung` | `GET /api/v1/zeiterfassung/lohnexport` — read-only check before the payroll export of a month (`monat` required; `nurAuffaellige`) | `zeiterfassung:read` |
| `get_zeiterfassung`   | `GET /api/v1/zeiterfassung/{id}`  | `zeiterfassung:read`|
| `list_erfassungsartikel` | `GET /api/v1/zeiterfassung/artikel` | `zeiterfassung:read` (+ `financials:read` for prices) |
| `list_personal`       | `GET /api/v1/personal`            | `personal:read`     |
| `get_personal`        | `GET /api/v1/personal/{id}` — returns `{etag, data}` | `personal:read` |
| `list_adressen`       | `GET /api/v1/adressen`            | `adressen:read`     |
| `get_adresse`         | `GET /api/v1/adressen/{id}` — returns `{etag, data}` | `adressen:read` |
| `list_adresse_kommissionen` | `GET /api/v1/adressen/{id}/kommissionen` | `adressen:read` |
| `get_adresse_kommission` | `GET /api/v1/adressen/{id}/kommissionen/{kommissionId}` — returns `{etag, data}` | `adressen:read` |
| `list_adresse_ansprechpartner` | `GET /api/v1/adressen/{id}/ansprechpartner` | `adressen:read` |
| `get_adresse_ansprechpartner` | `GET /api/v1/adressen/{id}/ansprechpartner/{ansprechpartnerId}` — returns `{etag, data}` | `adressen:read` |
| `list_adresse_arbeitsplaetze` | `GET /api/v1/adressen/{id}/arbeitsplaetze` | `adressen:read` |
| `list_kontakte`       | `GET /api/v1/adressen/{id}/kontakte` (`parent: "adresse"`) or `GET /api/v1/personal/{id}/kontakte` (`parent: "personal"`) | `adressen:read` or `personal:read` (by parent) |
| `get_kontakt`         | `GET /api/v1/adressen/{id}/kontakte/{kontaktId}` or `GET /api/v1/personal/{id}/kontakte/{kontaktId}` — returns `{etag, data}` | `adressen:read` or `personal:read` (by parent) |
| `get_email_entwurf`   | `GET /api/v1/{adressen,personal}/{id}/email-entwuerfe/{kontaktId}` — an e-mail of the contact history with its text; returns `{etag, data}` | `adressen:read` or `personal:read` (by parent) |
| `list_dokumente`     | `GET /api/v1/{adressen,personal,auftraege}/{id}/dokumente` (`parent: "adresse"`, `"personal"` or `"auftrag"`) — letters, e-mails, attachments | `adressen:read`, `personal:read` or `auftraege:read` (by parent) |
| `get_dokument`       | `GET …/dokumente/{dokumentId}` — details incl. size | by parent |
| `get_dokument_inhalt` | `GET …/dokumente/{dokumentId}/inhalt?format=base64` — text files as `inhaltText`, else `inhaltBase64`; at most 3 MB | by parent |
| `list_dokumentvorlagen` | `GET /api/v1/meta/dokumentvorlagen?bereich=` (`parent` → `bereich`) — the program's letter templates, `fuellbar`/`geschuetzt` | `lookups:read` |
| `get_urlaub`          | `GET /api/v1/personal/{id}/urlaub` | `personal:read`    |
| `list_lohnvorgaben` | `GET /api/v1/personal/{id}/lohnvorgaben` — wage defaults (agreement, pay group, wage, bonus) by date; amounts only with `financials:read` | `personal:read` |
| `list_beschaeftigungen` | `GET /api/v1/personal/{id}/beschaeftigungen` — employments with entry, exit, notice details | `personal:read` |
| `list_verfuegbare_mitarbeiter` | `GET /api/v1/personal/verfuegbar` — employees without an assignment in a period | `personal:read` |
| `get_bewerber_pipeline` | `GET /api/v1/personal/{id}/pipeline` | `personal:read` |
| `get_qualifikationen` | `GET /api/v1/personal/{id}/qualifikationen` — skills and occupations of an applicant or employee | `personal:read` |
| `find_passende_bewerber` | `GET /api/v1/auftraege/{id}/passende-bewerber` — the program's applicant search "Wer passt?" for an assignment (structured, read-only) | `auftraege:read` + `personal:read` |
| `list_gespraechsnotizen` | `GET /api/v1/personal/{id}/gespraechsnotizen` | `personal:read` |
| `list_stellenanzeigen` | `GET /api/v1/stellenanzeigen`    | `personal:read`     |
| `list_fehlzeitenartikel` | `GET /api/v1/zeiterfassung/fehlzeitenartikel` | `zeiterfassung:read` |
| `list_abschlaege`     | `GET /api/v1/zeiterfassung/abschlaege` — advances (enter one with `create_abschlag`) | `zeiterfassung:read` (+ `financials:read` for the amount) |
| `list_freigaben`      | `GET /api/v1/zeiterfassung/freigaben` — portal time reports, by default those awaiting approval (`status` `freigegeben`/`abgelehnt` for the decided ones; decide with `decide_freigaben`) | `zeiterfassung:read` |
| `list_planung`        | `GET /api/v1/planung`             | `planung:read`      |
| `get_kennzahlen`      | `GET /api/v1/uebersicht/kennzahlen` | `uebersicht:read` (+ `financials:read` for the revenue figure) |
| `list_abwesenheiten`  | `GET /api/v1/uebersicht/abwesenheiten` | `uebersicht:read` |
| `list_auslaufende_einsaetze` | `GET /api/v1/uebersicht/auslaufende-einsaetze` | `uebersicht:read` |
| `list_erinnerungen`   | `GET /api/v1/uebersicht/erinnerungen` | `uebersicht:read` |
| `get_statistik_mitarbeiter` | `GET /api/v1/kennzahlen/mitarbeiter` — the program's employee statistics | `kennzahlen:read` (+ `financials:read` for money) |
| `get_statistik_kunden` | `GET /api/v1/kennzahlen/kunden` | `kennzahlen:read` (+ `financials:read` for money) |
| `get_statistik_kostenstellen` | `GET /api/v1/kennzahlen/kostenstellen` | `kennzahlen:read` (+ `financials:read` for money) |
| `get_statistik_mandanten` | `GET /api/v1/kennzahlen/mandanten` — per Mandant (branch) | `kennzahlen:read` (+ `financials:read` for money) |
| `list_auftraege`      | `GET /api/v1/auftraege`           | `auftraege:read`    |
| `get_auftrag`         | `GET /api/v1/auftraege/{id}` — returns `{etag, data}` | `auftraege:read` |
| `list_auftrag_pausen`          | `GET /api/v1/auftraege/{id}/pausen`            | `auftraege:read` |
| `list_auftrag_zeiten`          | `GET /api/v1/auftraege/{id}/zeiten`            | `auftraege:read` |
| `list_auftrag_untersuchungen`  | `GET /api/v1/auftraege/{id}/untersuchungen`    | `auftraege:read` |
| `list_auftrag_unterweisungen`  | `GET /api/v1/auftraege/{id}/unterweisungen`    | `auftraege:read` |
| `list_auftrag_schutzkleidung`  | `GET /api/v1/auftraege/{id}/schutzkleidung`    | `auftraege:read` |
| `list_auftrag_artikel`         | `GET /api/v1/auftraege/{id}/artikel`           | `auftraege:read` (+ `financials:read` to unredact price/rate) |
| `list_auftrag_verrechnungssaetze` | `GET /api/v1/auftraege/{id}/verrechnungssaetze` | `auftraege:read` (+ `financials:read` to unredact) |
| `list_auftrag_vergleichslohn`  | `GET /api/v1/auftraege/{id}/vergleichslohn`    | `auftraege:read` (+ `financials:read` to unredact) |
| `list_rechnungen`     | `GET /api/v1/rechnungen` (`draftsOnly` = only drafts; every row carries `isDraft`) | `rechnungen:read` (+ `financials:read` to unredact) |
| `get_rechnung`        | `GET /api/v1/rechnungen/{id}`     | `rechnungen:read` (+ `financials:read` to unredact) |
| `list_rechnung_zeilen`| `GET /api/v1/rechnungen/{id}/zeilen` | `rechnungen:read` (+ `financials:read` to unredact) |
| `list_rechnung_zahlungseingaenge` | `GET /api/v1/rechnungen/{id}/zahlungseingaenge` | `rechnungen:read` (+ `financials:read` to unredact) |
| `get_abrechnungsvorschau` | `GET /api/v1/rechnungen/vorschau` — invoice preview: what can still be invoiced in a period (read-only) | `rechnungen:read` |
| `get_fibu_export_pruefung` | `GET /api/v1/rechnungen/fibu-export` — read-only check before the FiBu/DATEV export of a period (`von`/`bis` required; amounts with `financials:read`) | `rechnungen:read` |
| `list_mandanten`      | `GET /api/v1/meta/mandanten`      | `lookups:read`      |
| `list_lohnarten`      | `GET /api/v1/meta/lohnarten`      | `lookups:read`      |
| `list_adressenarten`  | `GET /api/v1/meta/adressenarten`  | `lookups:read`      |
| `list_berufe`         | `GET /api/v1/meta/berufe`         | `lookups:read`      |
| `list_tarifvertraege` | `GET /api/v1/meta/tarifvertraege` | `lookups:read`      |
| `list_kostenstellen`  | `GET /api/v1/meta/kostenstellen`  | `lookups:read`      |
| `list_kostentraeger`  | `GET /api/v1/meta/kostentraeger`  | `lookups:read`      |
| `list_schichtplaene`  | `GET /api/v1/meta/schichtplaene`  | `lookups:read`      |
| `list_rechnungsarten` | `GET /api/v1/meta/rechnungsarten` | `lookups:read`      |
| `list_zahlungsarten`  | `GET /api/v1/meta/zahlungsarten`  | `lookups:read`      |
| `list_rechnungsbedingungen` | `GET /api/v1/meta/rechnungsbedingungen` | `lookups:read` |
| `list_kontaktarten`   | `GET /api/v1/meta/kontaktarten`   | `lookups:read`      |
| `list_schreibfunktionen` | `GET /api/v1/meta/schreibfunktionen` — which write functions the Mandant allows | none (needs a Mandant) |
| `list_bewerberstufen` | `GET /api/v1/meta/bewerberstufen` | `lookups:read`      |
| `list_kenntnisse`     | `GET /api/v1/meta/kenntnisse`     | `lookups:read`      |
| `list_kenntnisbewertungen` | `GET /api/v1/meta/kenntnisbewertungen` | `lookups:read` |
| `list_bewerber_suchprofile` | `GET /api/v1/meta/bewerber-suchprofile` | `lookups:read` |

The four overview tools compute per Mandant: an all-access key must pass `mandantId`
(or set `AGIL_MANDANT_ID`; over HTTP the `X-Mandant-Id` header), else the API answers
`400 MANDANT_REQUIRED`.

### Write tools (57)

All of them additionally need the API deployment to have writes enabled
(`Writes:Enabled`, default off), and the key must also hold the read scope of the
same domain.

| Tool                  | REST endpoint                     | Scope               |
|-----------------------|-----------------------------------|---------------------|
| `create_time_entries` | `POST /api/v1/zeiterfassung`      | `zeiterfassung:write`|
| `book_time_entries`   | `POST /api/v1/zeiterfassung/buchen` | `zeiterfassung:write` (+ `financials:read` for the amounts) |
| `update_time_entry`   | `GET` + `PUT /api/v1/zeiterfassung/{id}` — correct one line (read-merge-write) | `zeiterfassung:write` |
| `delete_time_entry`   | `DELETE /api/v1/zeiterfassung/{id}` — delete one line (booked: day recalculated) | `zeiterfassung:write` |
| `correct_time_entries` | `POST /api/v1/zeiterfassung/korrekturen` — up to 200 changes/deletions in one call, all or nothing (`entryErrors` per index); reads every line's ETag itself | `zeiterfassung:write` |
| `create_fehlzeit`     | `POST /api/v1/zeiterfassung/fehlzeiten` | `zeiterfassung:write` |
| `remove_fehlzeiten`   | `POST /api/v1/zeiterfassung/fehlzeiten/entfernen` — remove booked absences of a period | `zeiterfassung:write` |
| `rebook_fehlzeiten`   | `POST /api/v1/zeiterfassung/fehlzeiten/umbuchen` — turn them into another kind | `zeiterfassung:write` |
| `set_monatsabschluss` | `POST /api/v1/zeiterfassung/monatsabschluss` — close or reopen a month | `zeiterfassung:write` |
| `create_abschlag`     | `POST /api/v1/zeiterfassung/abschlaege` | `zeiterfassung:write` **and** `financials:read` |
| `decide_freigaben`    | `POST /api/v1/zeiterfassung/freigaben/entscheiden` | `zeiterfassung:write` |
| `create_rechnungsentwurf` | `POST /api/v1/rechnungen/entwuerfe` — invoice drafts (number "-1") for one customer and period | `rechnungen:write` **and** `financials:read` |
| `discard_rechnungsentwurf` | `GET` + `DELETE /api/v1/rechnungen/{id}` — discard one draft, its times become invoiceable again | `rechnungen:write` **and** `financials:read` |
| `create_applicant`    | `POST /api/v1/personal`           | `personal:write`    |
| `update_applicant`    | `GET` + `PUT /api/v1/personal/{id}` (read-merge-write) | `personal:write` |
| `hire_applicant`      | `POST /api/v1/personal/{id}/einstellen` | `personal:write` |
| `update_personal_kontaktdaten` | `GET /api/v1/personal/{id}` + `PUT /api/v1/personal/{id}/kontaktdaten` (read-merge-write) | `personal:write` |
| `set_austritt` | `GET /api/v1/personal/{id}/beschaeftigungen` + `POST /api/v1/personal/{id}/austritt` — enter or take back an exit; returns `{etag, data}` | `personal:write` |
| `set_umstufung` | `GET /api/v1/personal/{id}/lohnvorgaben` + `POST /api/v1/personal/{id}/umstufung` — regrade and/or set the above-tariff bonus from a date; returns `{etag, data}` | `personal:write` (bonus: + `financials:read`) |
| `move_bewerber_stufe` | `POST /api/v1/personal/{id}/pipeline/stufe` | `personal:write` |
| `set_bewerber_wiedervorlage` | `PUT /api/v1/personal/{id}/pipeline/wiedervorlage` | `personal:write` |
| `create_gespraechsnotiz` | `POST /api/v1/personal/{id}/gespraechsnotizen` | `personal:write` |
| `propose_absage`      | `POST /api/v1/personal/{id}/absage-vorschlag` | `personal:write` |
| `add_kenntnis` | `GET …/qualifikationen` + `POST /api/v1/personal/{id}/kenntnisse` — add a skill | `personal:write` |
| `update_kenntnis` | `GET …/qualifikationen` + `PUT /api/v1/personal/{id}/kenntnisse/{kenntnisId}` — read-merge-write | `personal:write` |
| `remove_kenntnis` | `GET …/qualifikationen` + `DELETE /api/v1/personal/{id}/kenntnisse/{kenntnisId}` | `personal:write` |
| `add_beruf` | `GET …/qualifikationen` + `POST /api/v1/personal/{id}/berufe` — add an occupation | `personal:write` |
| `update_beruf` | `GET …/qualifikationen` + `PUT /api/v1/personal/{id}/berufe/{berufId}` — read-merge-write | `personal:write` |
| `remove_beruf` | `GET …/qualifikationen` + `DELETE /api/v1/personal/{id}/berufe/{berufId}` | `personal:write` |
| `create_adresse`      | `POST /api/v1/adressen`           | `adressen:write`    |
| `update_adresse`      | `GET` + `PUT /api/v1/adressen/{id}` (read-merge-write) | `adressen:write` |
| `create_adresse_kommission` | `POST /api/v1/adressen/{id}/kommissionen` | `adressen:write` |
| `update_adresse_kommission` | `GET` + `PUT /api/v1/adressen/{id}/kommissionen/{kommissionId}` (read-merge-write) | `adressen:write` |
| `create_adresse_ansprechpartner` | `POST /api/v1/adressen/{id}/ansprechpartner` | `adressen:write` |
| `create_arbeitsplatz` | `POST /api/v1/adressen/{id}/arbeitsplaetze` — empty or as a copy of a template workplace | `adressen:write` |
| `update_adresse_ansprechpartner` | `GET` + `PUT /api/v1/adressen/{id}/ansprechpartner/{ansprechpartnerId}` (read-merge-write) | `adressen:write` |
| `create_kontakt`      | `POST /api/v1/adressen/{id}/kontakte` (`parent: "adresse"`) or `POST /api/v1/personal/{id}/kontakte` (`parent: "personal"`) | `adressen:write` or `personal:write` (by parent) |
| `update_kontakt`      | `GET` + `PUT /api/v1/adressen/{id}/kontakte/{kontaktId}` or `…/personal/{id}/kontakte/{kontaktId}` (read-merge-write) | `adressen:write` or `personal:write` (by parent) |
| `create_email_entwurf` | `POST /api/v1/{adressen,personal}/{id}/email-entwuerfe` — an e-mail as a **draft** in the contact history; **nothing is sent** (the user sends it in the program) | `adressen:write` or `personal:write` (by parent) |
| `discard_email_entwurf` | `GET` + `DELETE /api/v1/{adressen,personal}/{id}/email-entwuerfe/{kontaktId}` — unsent drafts only | `adressen:write` or `personal:write` (by parent) |
| `upload_dokument`    | `POST /api/v1/{adressen,personal,auftraege}/{id}/dokumente` — store a file (`dateiname` + `inhaltBase64`/`inhaltText`, ≤ 20 MB) | `adressen:write`, `personal:write` or `auftraege:write` (by parent) |
| `create_dokument_aus_vorlage` | `POST …/dokumente/aus-vorlage` — a letter from a program template (`vorlageId`, `ansprechpartnerId`, `betreff`); placeholders filled from the program's fields, money fields only with `financials:read` | by parent |
| `create_anfrage`      | `POST /api/v1/auftraege/anfragen` | `auftraege:write` (+ `financials:read` to pass `hourlyRate`/`basis`) |
| `create_auftrag`      | `POST /api/v1/auftraege` — returns `{etag, data}` | `auftraege:write` (+ `financials:read` to pass `hourlyRate`/`basis`) |
| `create_folgeauftrag` | `POST /api/v1/auftraege/{id}/folgeauftrag` — returns `{etag, data}` | `auftraege:write` |
| `apply_arbeitsplatz`  | `POST /api/v1/auftraege/{id}/arbeitsplatz`    | `auftraege:write` |
| `close_auftrag`       | `POST /api/v1/auftraege/{id}/abschliessen`    | `auftraege:write` |
| `reopen_auftrag`      | `POST /api/v1/auftraege/{id}/wiedereroeffnen` | `auftraege:write` |
| `update_auftrag`      | `GET` + `PUT /api/v1/auftraege/{id}` (read-merge-write) | `auftraege:write` |
| `assign_auftrag`      | `POST /api/v1/auftraege/{id}/zuteilen`        | `auftraege:write` |
| `set_auftrag_einsatzende` | `GET` + `POST /api/v1/auftraege/{id}/einsatzende` — extend, end early or remove the end; returns `{etag, data}` | `auftraege:write` |
| `create_verrechnungssatz` | `GET` + `POST /api/v1/auftraege/{id}/verrechnungssaetze` — a billing rate from a date on | `auftraege:write` + `financials:read` |
| `update_verrechnungssatz` | `GET` + `PUT /api/v1/auftraege/{id}/verrechnungssaetze/{vsId}` (read-merge-write) | `auftraege:write` + `financials:read` |
| `delete_verrechnungssatz` | `GET` + `DELETE /api/v1/auftraege/{id}/verrechnungssaetze/{vsId}` | `auftraege:write` + `financials:read` |
| `recalculate_verrechnungssaetze` | `GET` + `POST /api/v1/auftraege/{id}/verrechnungssaetze/berechnen` — the program's "Berechnen" | `auftraege:write` + `financials:read` |
| `plan_tage`           | `POST /api/v1/planung/tage`                   | `planung:write` |
| `remove_planung`      | `POST /api/v1/planung/tage/entfernen`         | `planung:write` |
| `book_planung`        | `POST /api/v1/planung/uebernehmen` — take planned days over into the time recording and book them | `zeiterfassung:write` |

The contact-history tools (`list_kontakte`, `get_kontakt`, `create_kontakt`,
`update_kontakt`) and the e-mail draft tools take `parent` (`"adresse"` or `"personal"`) and `parentId` instead of
`id`; the single entry is addressed by `kontaktId`.
The document tools take `parent` (`"adresse"`, `"personal"` or `"auftrag"`) and `parentId`;
the single document is addressed by `dokumentId`.

The `lookups:read` tools resolve the codes the data tools return (tenant, wage
type, address category) to names, enumerate the distinct values in use for
free-form columns (cost center, cost bearer), list per-customer shift plans
(`list_schichtplaene`, with shifts nested), and resolve the names an agent works
with to the ids the write tools need (`list_berufe` → `berufsId` for
`create_anfrage`; `list_tarifvertraege` → `tarifvertragId` + a valid
`entgeltgruppe` for `hire_applicant`).

The eight `list_auftrag_*` tools read one assignment's satellites (breaks, weekly
time template, exams, briefings, protective clothing, article/rate lines, billing
rates, equal-pay); `list_adresse_kommissionen` reads an address's project/PO labels.
On the financial ones (`artikel`, `verrechnungssaetze`, `vergleichslohn`) the
monetary/rate fields are **redacted (null)** unless the key also holds
`financials:read`; each row's `financialsIncluded` flag says which.

### Single-record reads carry the ETag

`get_personal`, `get_auftrag`, `get_adresse`, `get_adresse_kommission`,
`get_adresse_ansprechpartner` and `get_kontakt` return the record wrapped as
`{"etag": "...", "data": {...}}` — the same wrapper the write tools use — so the
agent can pass the `etag` as `ifMatch` on a later write (or use it directly with
the REST API's `If-Match`). List tools and the other reads (`get_urlaub`,
`get_bewerber_pipeline`, `get_kennzahlen`, `list_planung`, `list_abschlaege`,
`list_freigaben`) return the API JSON verbatim.

### Tool annotations

Every tool in `tools/list` carries a `title` and MCP `annotations`:

- read tools: `readOnlyHint: true`, `destructiveHint: false`;
- `create_applicant`, `create_anfrage`, `create_time_entries`, `create_adresse`,
  `create_adresse_kommission`, `create_adresse_ansprechpartner`, `create_kontakt`,
  `create_gespraechsnotiz`, `propose_absage`, `create_verrechnungssatz`, `create_arbeitsplatz`, `create_rechnungsentwurf`: `readOnlyHint: false`,
  `destructiveHint: false` (pure creates);
- the seven update tools (`update_applicant`, `update_auftrag`, `update_adresse`,
  `update_adresse_kommission`, `update_adresse_ansprechpartner`, `update_kontakt`,
  `update_personal_kontaktdaten`), `close_auftrag`, `reopen_auftrag`,
  `move_bewerber_stufe`, `set_bewerber_wiedervorlage`, `apply_arbeitsplatz`,
  `plan_tage`, `remove_planung`, `create_auftrag`, `create_folgeauftrag`,
  `set_auftrag_einsatzende`, `update_verrechnungssatz`, `delete_verrechnungssatz`,
  `recalculate_verrechnungssaetze`, `set_austritt`, `set_umstufung`, `hire_applicant`, `assign_auftrag`, `book_time_entries`, `book_planung`,
  `create_fehlzeit`, `remove_fehlzeiten`, `rebook_fehlzeiten`, `set_monatsabschluss`, `create_abschlag`, `decide_freigaben`, `update_time_entry`,
  `delete_time_entry`, `correct_time_entries`, `discard_rechnungsentwurf`:
  `readOnlyHint: false`, `destructiveHint: true` — the payroll tools among them are **irreversible
  via the API** (no un-hire, no un-assign, no un-book, no change or delete of an advance,
  no revoking of an approval a time entry came from),
  and their descriptions tell the agent to confirm with the user first;
  so do `create_auftrag` and `create_folgeauftrag`, which staff the assignment when
  `personalId` is passed;
- all tools: `idempotentHint: true` (reads trivially, writes through the
  deterministic Idempotency-Key below) and `openWorldHint: false`.

`initialize` negotiates the protocol revision: the client's requested
`protocolVersion` is echoed if it is one of `2024-11-05`, `2025-03-26`,
`2025-06-18`; otherwise the server answers `2025-06-18`. `serverInfo.version`
is `1.2.0` (`McpServer.ServerVersion`, kept in step with `<Version>` in the csproj).

## How the write tools work

The write tools mirror the API's narrow, audited write surface and respect its
rules so the agent does not have to:

- **Deterministic `Idempotency-Key`.** The API requires one on every write. When
  the agent does not pass `idempotencyKey`, the server derives it from the call:
  `"mcp-"` + the first 48 hex chars of SHA-256 over `tool name + "\n" +` the
  canonical JSON of the arguments (keys sorted, `idempotencyKey` excluded). Same
  arguments → same key → the API replays the first result instead of creating a
  second record, so **retrying a write with the same arguments is safe**. Pass a
  different `idempotencyKey` only to deliberately create a second, identical record.
- **Read-merge-write for the update tools.** The REST `PUT`s (`/personal/{id}`,
  `/personal/{id}/kontaktdaten`, `/auftraege/{id}`, `/adressen/{id}`,
  `/adressen/{id}/kommissionen/{kid}`, `/adressen/{id}/ansprechpartner/{aid}`,
  `…/kontakte/{kid}`) are full replaces and **require a concrete `If-Match` ETag**
  (missing or `*` → `428 PRECONDITION_REQUIRED`, stale → `412 CONCURRENCY_CONFLICT`).
  The seven update tools (`update_applicant`, `update_auftrag`, `update_adresse`,
  `update_adresse_kommission`, `update_adresse_ansprechpartner`, `update_kontakt`,
  `update_personal_kontaktdaten` — the last reads `GET /personal/{id}`)
  therefore first `GET` the current record (with its ETag),
  build the full `PUT` body from the record's current values for every writable
  field, overlay **only the arguments the agent supplied**, and send `If-Match` =
  the ETag just read. Result: the agent changes one field without clearing the
  others and can never lose-update a human's concurrent edit (the human's change
  → 412 → re-read and retry). To **clear** a field the agent passes an empty
  string (`null` for the integer `kommissionId`). If the agent passes its own
  `ifMatch`, that value is sent instead, so a deliberately stale ETag still
  yields 412. A 404 on the read is returned as the tool error.
- **`{etag, data}` wrapper.** A successful single-record write (and the
  single-record reads above) **always** comes back as `{"etag": …, "data": {…}}`,
  so the ETag travels with the record. **Changed:** the shape no longer depends
  on whether the API sent an ETag — on an **idempotent replay** the stored
  response carries none, and the result is then `{"etag": null, "data": {…}}`
  (before, a replay came back unwrapped); read the record again to get its ETag.
  **Failures are passed on unwrapped** (the API's problem+json, `isError: true`).
  `create_time_entries`, `book_time_entries`, `delete_time_entry`, `correct_time_entries`, `create_fehlzeit`, `remove_fehlzeiten`,
  `rebook_fehlzeiten`, `set_monatsabschluss`, `create_abschlag`, `decide_freigaben`, `plan_tage`, `remove_planung`, `book_planung`,
  `create_rechnungsentwurf`, `discard_rechnungsentwurf` and the four
  pipeline write tools return the API JSON verbatim.
- **Active Mandant required.** Every write needs an active Mandant: an all-access
  key without one gets `400 MANDANT_REQUIRED` — pass `mandantId` on the call or
  set `AGIL_MANDANT_ID` (over HTTP: the `X-Mandant-Id` header). Keys with a home Mandant are fine without it.
- **Scopes.** Each write needs the domain `:write` scope on the key plus
  `Writes:Enabled` on the API. `hourlyRate`/`basis` on `create_anfrage` and
  `create_auftrag` are monetary and additionally need `financials:read` (else `403`).
  `create_abschlag` writes money as a whole: it needs `zeiterfassung:write` **and**
  `financials:read` (else `403` with `requiredScope`).

What the tools do:

- **Applicants (Bewerber), scope `personal:write`:** `create_applicant` creates an
  applicant in the Personal master data (e.g. from a parsed CV); `update_applicant`
  changes its fields (read-merge-write, applicants only — a hired employee returns
  `409 NOT_APPLICANT`); `hire_applicant` runs the app's own hire sequence (Personal
  number, employment record incl. the weekly hours and working days, tariff grading,
  probation, vacation) — irreversible. The working time is required unless the
  applicant or the template person already carries one.
  `update_personal_kontaktdaten` changes address, phones, e-mail and remarks of an
  employee or applicant. `set_austritt` enters a hired employee's exit (or takes it
  back) with the program's checks — refused when it cuts into another employment or
  times are recorded after it — and its follow-ups (exit month, vacation, master
  record; `einsaetzeBeenden` ends the open assignments). `set_umstufung` regrades
  (agreement + pay group from a date) and/or sets the above-tariff bonus from a date
  through the program's wage-default recalculation (rows from the date rebuilt from the
  pay table incl. later raises; the bonus melts by each raise); refused without a pay-table
  value at the date, after the exit or in a closed payroll month. Name, contract, tax,
  social-insurance and bank data stay in the AGIL app.
- **Applicant pipeline, scope `personal:write`:** `move_bewerber_stufe` moves an
  applicant to a stage out of `get_bewerber_pipeline`'s `allowedStages` (a move that
  is not configured → `409 PIPELINE_REJECTED`; an unknown, inactive or end stage →
  `400`); `set_bewerber_wiedervorlage` sets the pipeline follow-up or clears it when
  `on` is omitted; `create_gespraechsnotiz` adds an interview note (not changeable
  afterwards); `propose_absage` files a rejection proposal for approval in the
  program — it sends nothing and does not change the stage; a second proposal while
  one is open → `409 PIPELINE_REJECTED`. On a hired employee: `409 NOT_APPLICANT`.
- **Addresses, scope `adressen:write`:** `create_adresse`/`update_adresse` (set
  `addressType` on create — see `list_adressenarten`; no delete, `active=false`
  deactivates); `create_adresse_kommission`/`update_adresse_kommission` (project/PO
  labels); `create_adresse_ansprechpartner`/`update_adresse_ansprechpartner`
  (contact persons — `lastName` required, `salutation` is `Herr` or `Frau`; letter
  salutation and sort position are set by the server like the program does);
  `create_arbeitsplatz` (a customer workplace — empty with the address's defaults,
  or with `vorlageArbeitsplatzId` a copy of a workplace of the same Mandant or of a
  template address, child tables included, like the program's "duplizieren").
- **Contact history, scope `adressen:write` or `personal:write` (by parent):**
  `create_kontakt` records a note (`note` required) with optional `subject`,
  `contactType`/`contactType2` (the **names** from `list_kontaktarten`),
  `contactPersonId` (addresses only), `rating` (0–4) and a follow-up `followUpOn`,
  which shows up in the program's reminders under the user the key writes as;
  `update_kontakt` changes a note — **a follow-up is marked as done by passing
  `followUpOn` as an empty string**. Letters, e-mails and attachments are read-only
  (`409 NOT_A_NOTE`).
- **Assignments, scope `auftraege:write`:** `create_anfrage` files an **Anfrage**
  (customer inquiry — a no-employee precursor: customer, job, window, offered rate);
  `assign_auftrag` **besetzt** it (assigns a person → turns the Anfrage into a real
  Auftrag by calling the app's OWN write logic: real Auftragsnummer from the number
  circle + rebuilt Verrechnungssätze/Kunden in the app transaction, byte-identical
  to a manual besetzung; the person must be a hired Mitarbeiter/Freiberufler of the
  same Mandant as the assignment's customer — a Bewerber gives `409
  ASSIGNMENT_REJECTED`, a person of another Mandant "not found") — irreversible;
  `close_auftrag`/`reopen_auftrag` flip the completed flag (exactly the app's own
  close semantics, idempotent); `update_auftrag` changes the **descriptive fields**
  (read-merge-write; a `kommissionId` must belong to the assignment's own customer
  address). `assign_auftrag` also computes the AÜG deadlines (Höchstüberlassung,
  Equal Pay, Branchenzuschlag) after staffing; assignments staffed through the API
  before that was added carry none. `apply_arbeitsplatz` sets the
  workplace of an **unstaffed** inquiry — the customer's template (working times,
  breaks, surcharges, briefings, protective clothing, examinations, comparison wage,
  cost center, branch) is copied in by the program's own logic, replacing what was
  there; call it **before** `assign_auftrag` (a staffed or closed assignment → `409
  ASSIGNMENT_REJECTED`, a workplace of another customer → `400`).
  `create_auftrag` creates an assignment **in one call** by running these steps in
  sequence — inquiry, contact person (`contactPersonId`), workplace template
  (`arbeitsplatzId`), staffing (`personalId`); `customerId`, `berufsId` and
  `deployedFrom` are required, without `personalId` the result is an inquiry.
  Everything checkable is checked before the first write (`400`). The steps are
  separate transactions of the program's logic: if a later step is refused, the
  inquiry stays and the tool returns `409 ASSIGNMENT_INCOMPLETE` with `auftragId`
  (the inquiry that exists) and `step` (`arbeitsplatz` or `zuteilen`) — the agent
  continues with that inquiry (`apply_arbeitsplatz` / `assign_auftrag`) instead of
  creating another one. `create_folgeauftrag` creates a follow-up of assignment
  `id` (same customer, job, workplace, contact person, descriptions and offered
  rate; new `deployedFrom`/`deployedTo`, optional `personalId`). It is built like a
  new assignment, not copied: the conditions come fresh from the workplace
  template, and what was adjusted by hand on the source is not carried over.
  `set_auftrag_einsatzende` extends a running assignment, ends it early or removes
  its end (`einsatzBis` = new last day, or `ohneEnde: true`) with the program's
  checks: working hours after the new end → `409 ASSIGNMENT_REJECTED`; other lines
  after it (absences, surcharges) only with `unproduktiveTrennen: true`, which
  detaches them from the assignment; `warnungen` names equal pay, the maximum
  leasing period and planned days left after the end. Nothing is recalculated —
  the program does not either.
  The billing-rate tools (`create_verrechnungssatz`, `update_verrechnungssatz`,
  `delete_verrechnungssatz`, `recalculate_verrechnungssaetze`) need
  `financials:read` besides `auftraege:write` and work like the program's rate
  grid: the factor and the assignment's price are recomputed, every changed
  column goes to the change log, a new rate takes what it does not name from the
  rate in force on its date. Recalculating replaces all rates (backup kept,
  restorable in the program; `preiseBehalten` keeps the old prices). Equal-pay
  rows, a rate before the start, two rates on one date and deleting the last
  rate are refused. Each tool reads the rates' ETag itself.
- **Planning, scope `planung:write`:** `plan_tage` plans the employee of a
  **staffed** assignment for a period (max 62 days) through the program's own
  planning routine ("Stunden planen"): `auftragId`, `von`, `bis`, `stunden` (more
  than 0, at most 24) and `artikelId` (from `list_erfassungsartikel`) are required;
  `beginn`/`ende` (`HH:mm`), `pause` (hours) and `mitWochenenden` are optional. Days
  already planned are overwritten; weekends are skipped unless `mitWochenenden` is
  true. An unstaffed or closed assignment, a period outside the deployment or a
  period in which times are already recorded refuses the whole call (`409
  PLANNING_REJECTED`, nothing written). `remove_planung` removes the planning of an
  assignment for a period (like "Stunden löschen"), refused with `409` when times
  are already recorded. Planned days are not recorded times; nothing is booked.
  `book_planung` (scope `zeiterfassung:write`) takes the planned days of an
  assignment in a period over into the time recording and books them — "Planung
  buchen" in the program (assignment planning): wage amount and surcharges by the
  program, payroll-relevant and irreversible. A day without article or hours,
  already taken over, with recorded or billed times, without employment or in a
  closed payroll month refuses the whole call (`409 PLANNING_REJECTED`).
- **Time entries, scope `zeiterfassung:write`:** `create_time_entries` hands
  recorded day lines over (recorded, not booked — all-or-nothing batch);
  `book_time_entries` books them through the app's own booking chain (wage amount,
  surcharges, monthly values) — payroll-relevant; a line is never booked twice.
  `update_time_entry` / `delete_time_entry` correct one line; on a booked line
  (working hours) the app recalculates the day (surcharges, monthly values, hour
  accounts); deleting a booked absence also updates the vacation account. Invoiced
  lines, closed months, generated surcharge lines and a change of a booked absence
  are refused (`409 TIME_ENTRY_REJECTED`).
- **Absences, scope `zeiterfassung:write`:** `create_fehlzeit` books vacation,
  sickness or another absence over a period (max 62 days) through the program's own
  routine behind its dialog "Fehlzeiten buchen" — payroll-relevant. Weekends are skipped unless `mitWochenenden` is true; days
  that already carry booked times are left unchanged and listed in
  `nichtGeaenderteTage`. A closed payroll month, a period outside the employment, or
  an employee without a weekly working time on record (the day would carry 0 hours)
  refuses the whole call (`409 ABSENCE_REJECTED`, nothing written). Resolve the
  article via `list_fehlzeitenartikel`, check the balance via `get_urlaub`.
  Corrections: `remove_fehlzeiten` removes the booked absences of a period (each day
  recalculated like the program's day grid does after a delete, then 50-day period,
  hour accounts and vacation account), `rebook_fehlzeiten` turns them into another
  kind (e.g. vacation → sickness: remove + book again through the absence routine).
  Both run in one transaction and refuse invoiced lines and closed months.
- **Month close, scope `zeiterfassung:write`:** `set_monatsabschluss` closes or reopens the
  payroll month of employees (the program's checkbox "Monat abgeschlossen"; `get_monatsabschluss`
  shows the state first). All or nothing; refused (`409 MONTH_CLOSE_REJECTED`, `hindernisse`)
  while unbooked lines lie in the month (unless `ungebuchteIgnorieren`) and for reopening a month
  whose movement data was already sent to payroll.
- **Invoice drafts, scopes `rechnungen:write` and `financials:read`:** `create_rechnungsentwurf`
  runs the program's own invoice creation ("Rechnungen erzeugen") for one customer and period
  with "ohne Rechnungsnummer": the booked, not yet invoiced times become invoices with lines,
  rates, surcharges and totals, but with invoice number `-1` — **no number is drawn**. One
  customer may get several drafts (the customer's invoicing mode decides). The user checks the
  draft in the program and assigns the number there (batch print "Rg.-Nr vergeben"), which also
  sets invoice date and due date; until then the draft cannot be printed, e-mailed, exported or
  dunned and does not count as revenue or open item. Nothing to invoice, or the program's invoice
  creation stopping → `409 INVOICE_REJECTED` with the program's notes in `warnungen`, nothing
  written. `discard_rechnungsentwurf` removes one draft like "Löschen" on the program's invoice
  page (its times become invoiceable again); invoices **with** a number are never deleted — they
  are cancelled in the program. Find drafts with `list_rechnungen` `draftsOnly: true`.
- **Advances, scopes `zeiterfassung:write` and `financials:read`:** `create_abschlag`
  enters an advance (Abschlag / Vorschuss) the way it is entered in the program's
  time recording under "Monatswerte": one monthly value in the employee's payroll
  month. `mitarbeiterId` and `betrag` are required; `betrag` is passed as a
  **positive** number (more than 0, at most 5000, at most two decimals) and stored
  with the sign the database already books advances with — customer databases
  differ (deduction negative or payout positive). The response's `betrag` is the
  amount paid out (positive), `gespeicherterBetrag` the stored value. When the sign
  cannot be told (fewer than five advances, or mixed signs) the call is refused
  (`409 ADVANCE_SIGN_UNKNOWN`, nothing written). `datum` (default today, from three
  months back to one month ahead) decides the payroll month. A closed payroll month
  or a day without employment refuses the call (`409 ADVANCE_REJECTED`, nothing
  written); an applicant or an employee of another
  Mandant gives `400`. Payroll-relevant; an advance cannot be changed or deleted
  through the API.
- **Portal time reports, scope `zeiterfassung:write`:** `decide_freigaben` approves
  (`freigeben`) and/or rejects (`ablehnen`) reports taken from `list_freigaben`,
  through the program's own approval: an approved report becomes a time entry on
  the employee's month and day. At most 200 reports per call; rejecting needs a
  reason in `notiz`. A report must still be pending and belong to the caller's
  Mandant, and a report to approve needs computed start and end times (else `400`).
  All-or-nothing: a closed payroll month, a day without employment or a day with
  billed times refuses the whole call (`409 APPROVAL_REJECTED`, nothing written).
  `zuruecknehmen` puts decided reports back to pending: a rejection always, an
  approval only while no time entry came from it — practically never after an
  approval, so that is refused with `409 APPROVAL_REJECTED` naming the entry (the
  program itself silently keeps such an approval). Payroll-relevant.

There is no delete tool for records (`remove_planung` only takes planned days
back) and no invoice write — those stay in the AGIL app, as do project planning,
shift planning, the cash book and the SEPA file for advances,
changing or deleting an advance, revoking an approval a time entry already came
from, approving absence
reports from the portal, and letters/e-mails.

Each tool returns the API's JSON response verbatim; a non-2xx response (e.g. a
`403` for a missing scope, `412`/`428` on an ETag problem, or `429` when
rate-limited) is returned as the tool text with `isError: true`.

## Run (stdio)

For the HTTP transport there is nothing to run here — switch on `Mcp:Enabled` in
the API and connect as described under [Transports](#transports).

```
AGIL_API_KEY=agk_... dotnet run --project AGIL_Zeit_Api.Mcp
```

Example MCP client config (stdio):

```json
{
  "command": "dotnet",
  "args": ["run", "--project", "AGIL_Zeit_Api.Mcp"],
  "env": { "AGIL_API_KEY": "agk_...", "AGIL_API_BASEURL": "https://your-host" }
}
```
