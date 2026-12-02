# AGIL Zeit MCP

Verbindet KI-Assistenten wie **Claude** mit **AGIL Zeit**. Über das
[Model Context Protocol (MCP)](https://modelcontextprotocol.io) kann der Assistent in
AGIL Zeit nachschlagen und — wenn Sie es erlauben — auch arbeiten: Mitarbeiter, Bewerber,
Kunden, Aufträge, Zeiterfassung, Planung, Rechnungen, Auswertungen.

```
Claude (Ihre App)
      │  startet und spricht mit
      ▼
agil-zeit-mcp.exe          ← dieses Programm
      │  ruft per HTTPS auf (mit Ihrem API-Schlüssel)
      ▼
AGIL Zeit API              ← Ihr AGIL-Zeit-Server
      │
      ▼
AGIL-Zeit-Datenbank
```

Das Programm greift **nie selbst auf die Datenbank zu**. Es übersetzt nur zwischen dem
Assistenten und der AGIL Zeit API. Was der Assistent sehen und tun darf, bestimmt allein
Ihr **API-Schlüssel** — dieselben Rechte, Mandanten und Sperren wie bei jedem anderen
Zugriff auf die API.

## Voraussetzungen

| Was | Woher |
|---|---|
| **Adresse der AGIL Zeit API**, erreichbar von Ihrem PC | von AGIL Software (siehe unten) |
| **API-Schlüssel** (beginnt mit `agk_`) | von AGIL Software bzw. Ihrem AGIL-Zeit-Administrator — wie ein Passwort behandeln |
| **Claude Code** oder die Claude-App mit dem Befehl `claude` | [claude.com](https://claude.com) |
| Windows 10/11, 64 Bit | eine .NET-Installation ist **nicht** nötig |

**Welche Adresse?** Das hängt davon ab, wo Ihre AGIL-Zeit-Datenbank liegt:

- **Datenbank bei AGIL Software:** Sie nutzen die gemeinsame AGIL Zeit API von
  AGIL Software. Ihr Schlüssel führt automatisch zu Ihrer Datenbank. Adresse und
  Schlüssel erhalten Sie gemeinsam von uns.
- **Datenbank im eigenen Haus:** Die API läuft bei Ihnen, in Ihrem Netz (z. B.
  `https://zeit-api.ihre-firma.de`). AGIL Software richtet sie mit Ihrer IT ein; die
  Adresse nennt Ihnen Ihre IT, den Schlüssel AGIL Software.

In der Anleitung steht für diese Adresse der Platzhalter `IHR-SERVER`.

Prüfen Sie im Browser, ob die API erreichbar ist: `https://IHR-SERVER/healthz` muss
`Healthy` anzeigen.

## Einrichten

### Variante A: mit dem Programm (stdio)

1. Unter [**Releases**](../../releases/latest) die Datei `agil-zeit-mcp-win-x64.zip`
   herunterladen und `agil-zeit-mcp.exe` in einen festen Ordner entpacken, z. B.
   `C:\AGIL\agil-zeit-mcp\` (nicht „Downloads": Claude startet die Datei jedes Mal von
   dort).
2. In einer Eingabeaufforderung (Adresse, Schlüssel und Pfad ersetzen):

   ```
   claude mcp add agil-zeit --scope user --env AGIL_API_KEY=agk_IHR_SCHLUESSEL --env AGIL_API_BASEURL=https://IHR-SERVER -- C:\AGIL\agil-zeit-mcp\agil-zeit-mcp.exe
   ```

3. Claude komplett schließen und neu starten.

> Windows SmartScreen kann beim ersten Start warnen. Prüfen Sie dann die Prüfsumme der
> ZIP-Datei gegen die Angabe im Release (`SHA256SUMS.txt`) und wählen Sie *Weitere
> Informationen → Trotzdem ausführen*.

### Variante B: ohne Programm, direkt über das Netzwerk

Ist am Server der MCP-Zugang eingeschaltet, genügt ein Befehl — dann brauchen Sie dieses
Programm gar nicht:

```
claude mcp add --transport http agil-zeit https://IHR-SERVER/mcp --header "Authorization: Bearer agk_IHR_SCHLUESSEL"
```

Antwortet die Adresse mit `404`, ist der Zugang am Server aus — dann Variante A.

### Andere MCP-Clients

Jeder Client, der lokale MCP-Server (stdio) startet, kann das Programm nutzen. Beispiel
einer Konfiguration:

```json
{
  "mcpServers": {
    "agil-zeit": {
      "command": "C:\\AGIL\\agil-zeit-mcp\\agil-zeit-mcp.exe",
      "env": {
        "AGIL_API_KEY": "agk_IHR_SCHLUESSEL",
        "AGIL_API_BASEURL": "https://IHR-SERVER"
      }
    }
  }
}
```

## Funktionstest

Fragen Sie den Assistenten:

> „Führe **whoami** auf agil-zeit aus — als wer bin ich angemeldet und was darf ich?"

Er nennt Ihren Schlüssel, Ihre Mandanten und Ihre Rechte. Danach zum Beispiel:

- „Wie viele aktive Mitarbeiter haben wir in Mandant 1?"
- „Welche Aufträge laufen in den nächsten 30 Tagen aus?"
- „Was steht heute an — welche Wiedervorlagen sind fällig?"
- „Wer passt auf die offene Anfrage von Firma Müller?"
- „Zeig mir die Stunden von Frau Schmidt im letzten Monat."

Dazu gibt es fertige **Vorlagen** (in Claude Desktop über das „+" im Eingabefeld):
Tagesüberblick, Bewerber einstellen, Wer passt?, Stundenzettel übergeben, Fehlzeit
eintragen, Monat abschließen, Rechnungsentwurf, Kundenanfrage.

## Einstellungen

| Umgebungsvariable | Bedeutung | Standard |
|---|---|---|
| `AGIL_API_KEY` | Ihr API-Schlüssel (Pflicht) | — |
| `AGIL_API_BASEURL` | Adresse der AGIL Zeit API, mit `https://` | `http://localhost:5179` |
| `AGIL_MANDANT_ID` | Mandant, in dem gearbeitet wird, wenn in der Frage keiner genannt ist | der Standard-Mandant des Schlüssels |
| `AGIL_MCP_BEREICHE` | Nur Werkzeuge dieser Bereiche anbieten, durch Komma getrennt: `personal`, `adressen`, `auftraege`, `zeiterfassung`, `planung`, `rechnungen`, `auswertungen`, `kommunikation` | alle |

Mit weniger Bereichen wird die Werkzeugliste kürzer — hilfreich, wenn ein Assistent nur
für eine Aufgabe gedacht ist (z. B. `AGIL_MCP_BEREICHE=zeiterfassung,planung`).

## Sicherheit

- **Der Schlüssel bestimmt alles.** Ein Lese-Schlüssel kann nichts ändern, egal worum
  man den Assistenten bittet. Geldbeträge sind ohne das Recht `financials:read` leer.
- **Schreiben ist doppelt gesperrt:** Der Schlüssel braucht Schreibrechte, und das
  Schreiben muss am Server eingeschaltet sein. Einzelne Schreibfunktionen lassen sich je
  Mandant in den AGIL-Zeit-Optionen abschalten.
- **Erst fragen, dann ändern:** Schreibende Werkzeuge sind für den Assistenten als solche
  gekennzeichnet; vor Schritten wie „Bewerber einstellen" oder „Zeiten buchen" fragt er
  nach. Viele dieser Schritte lassen sich vorher als **Probelauf** ausführen, der nichts
  speichert. Eine versehentlich wiederholte Anfrage legt nichts doppelt an.
- **Nachvollziehbar:** Jeder Schreibzugriff wird am Server protokolliert und in AGIL Zeit
  mit dem Benutzer gestempelt, an den der Schlüssel gebunden ist.
- **Nur HTTPS:** Mit `http://` zu einem fremden Rechner warnt das Programm, denn Schlüssel
  und Daten gingen dann unverschlüsselt durchs Netz.
- **Den Schlüssel nie in Chats, E-Mails oder Tickets einfügen.** Bei Verdacht beim
  Administrator sperren lassen.

## Wenn etwas nicht funktioniert

| Symptom | Ursache | Lösung |
|---|---|---|
| Claude kennt keine AGIL-Werkzeuge | nach `claude mcp add` nicht neu gestartet | Claude komplett schließen und neu öffnen |
| Verbindungsfehler | Server nicht erreichbar | `https://IHR-SERVER/healthz` im Browser prüfen, ggf. VPN |
| `401` | Schlüssel falsch oder gesperrt | Schlüssel prüfen, ggf. neuen anfordern |
| `403` mit `requiredScope` | dem Schlüssel fehlt das genannte Recht | beim Administrator anfragen |
| `403 WRITES_DISABLED` | Schreiben ist am Server aus | so gewollt; ggf. Administrator fragen |
| `403 WRITE_FUNCTION_DISABLED` | diese Schreibfunktion ist für den Mandanten abgeschaltet | in AGIL Zeit unter Optionen freischalten lassen |
| `403 HTTPS_REQUIRED` | Adresse beginnt mit `http://` | `claude mcp remove agil-zeit`, mit `https://` neu einrichten |
| `400 MANDANT_REQUIRED` | beim Schreiben ist kein Mandant bestimmt | Mandanten in der Frage nennen oder `AGIL_MANDANT_ID` setzen |
| `429` | zu viele Anfragen in kurzer Zeit | kurz warten |

Verbindung entfernen: `claude mcp remove agil-zeit` (danach kann die Exe gelöscht werden).

## Selbst bauen

Mit dem [.NET 10 SDK](https://dotnet.microsoft.com/download):

```
pwsh ./build.ps1
```

Das erzeugt `artifacts/agil-zeit-mcp.exe` (eine Datei, bringt .NET mit). Die technische
Referenz aller Werkzeuge steht in [`AGIL_Zeit_Api.Mcp/README.md`](AGIL_Zeit_Api.Mcp/README.md)
(englisch).

## Hinweise

Dieses Repository ist ein Spiegel: Der Code wird bei AGIL Software zusammen mit der AGIL
Zeit API entwickelt und hier zu jeder Version veröffentlicht. Fragen und Probleme bitte
an Ihren AGIL-Ansprechpartner.

Lizenz: [MIT](LICENSE). AGIL Zeit selbst und die AGIL Zeit API sind nicht Teil dieses
Repositorys und nicht unter dieser Lizenz.
