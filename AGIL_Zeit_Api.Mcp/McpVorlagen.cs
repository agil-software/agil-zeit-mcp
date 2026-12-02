namespace AGIL_Zeit_Api.Mcp;

/// <summary>An argument of a template (MCP prompt).</summary>
public sealed record VorlagenArgument(string Name, string Beschreibung, bool Pflicht);

/// <summary>
/// A guided workflow offered as an MCP prompt (F-037): the client shows it to the user (in Claude e.g. as
/// a selectable entry), the user fills the arguments, and the text tells the model which tools to use in
/// which order. <see cref="Tools"/> are the tools the workflow needs — the template is only offered when
/// all of them are (rights, write switch, chosen Bereiche).
/// </summary>
public sealed record Vorlage(
    string Name,
    string Titel,
    string Beschreibung,
    IReadOnlyList<VorlagenArgument> Argumente,
    IReadOnlyList<string> Tools,
    Func<IReadOnlyDictionary<string, string>, string> Text);

/// <summary>The templates of the MCP server (German: they are read by the user and steer a German conversation).</summary>
public static class McpVorlagen
{
    private const string Regeln = """

        Regeln für diesen Ablauf:
        - Arbeite nur mit den AGIL-Zeit-Tools. Löse Namen (Mitarbeiter, Kunde, Auftrag, Beruf, Tarif) immer über die passenden list_-Tools in IDs auf; gibt es mehrere Treffer, frage nach, statt zu raten.
        - Fasse vor JEDEM Schreibschritt kurz zusammen, was du ändern wirst, und warte auf die ausdrückliche Bestätigung des Benutzers.
        - Bietet ein Schreib-Tool „dryRun“ an, mache bei Unsicherheit zuerst einen Probelauf und zeige das Ergebnis.
        - Lehnt die API einen Schritt ab, gib die Meldung verständlich wieder und versuche nicht, sie zu umgehen. Eine abgeschaltete Schreibfunktion (WRITE_FUNCTION_DISABLED) schaltet nur der Kunde im Programm frei.
        - Beträge siehst du nur mit der Berechtigung financials:read; fehlen sie, sage das, statt Zahlen zu schätzen.
        """;

    private static string Wert(IReadOnlyDictionary<string, string> a, string name, string ersatz) =>
        a.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : ersatz;

    public static readonly IReadOnlyList<Vorlage> Alle = new Vorlage[]
    {
        new("tagesueberblick", "Tagesüberblick",
            "Was heute ansteht: Kennzahlen, Abwesenheiten, auslaufende Einsätze und fällige Erinnerungen.",
            Array.Empty<VorlagenArgument>(),
            ["get_kennzahlen", "list_abwesenheiten", "list_auslaufende_einsaetze", "list_erinnerungen"],
            _ => """
                Erstelle mir einen kurzen Tagesüberblick aus AGIL Zeit:
                1. get_kennzahlen – die wichtigsten Zahlen in zwei, drei Sätzen.
                2. list_abwesenheiten – wer heute fehlt (Name, Grund).
                3. list_auslaufende_einsaetze mit tage=14 – welche Einsätze in den nächsten zwei Wochen enden; schlage vor, wo ein Folgeauftrag oder ein Anruf beim Kunden sinnvoll ist.
                4. list_erinnerungen – die fälligen und überfälligen Wiedervorlagen (die ersten 20), überfällige zuerst.
                Gib das Ergebnis als kurze Liste mit Überschriften aus. Ändere nichts.
                """ + Regeln),

        new("bewerber_einstellen", "Bewerber einstellen und einsetzen",
            "Einen Bewerber als Mitarbeiter einstellen und – wenn gewünscht – gleich einem Auftrag zuteilen.",
            [
                new("bewerber", "Name oder Nummer des Bewerbers", true),
                new("eintritt", "Eintrittsdatum (z. B. 01.12.2026)", false),
                new("auftrag", "Auftrag oder Kunde, bei dem er eingesetzt werden soll (optional)", false),
            ],
            ["list_personal", "get_personal", "list_tarifvertraege", "hire_applicant"],
            a => $"""
                Ich möchte den Bewerber „{Wert(a, "bewerber", "?")}“ einstellen{(a.ContainsKey("auftrag") ? $" und beim Auftrag/Kunden „{Wert(a, "auftrag", "")}“ einsetzen" : "")}.
                1. Suche den Bewerber mit list_personal und prüfe mit get_personal, dass er noch Bewerber ist (isApplicant).
                2. Eintrittsdatum: {Wert(a, "eintritt", "frage mich danach")}.
                3. Ermittle mit list_tarifvertraege Tarifvertrag und Entgeltgruppe; frage mich, welche gilt, und nach Wochenstunden und Arbeitstagen pro Woche, falls der Bewerber keine hat.
                4. Mache mit hire_applicant zuerst einen Probelauf (dryRun) und zeige mir Personalnummer und Ergebnis; erst nach meinem Ja wirklich einstellen.
                5. Soll er eingesetzt werden: finde den Auftrag (list_auftraege, nur offene Anfragen ohne Mitarbeiter) und teile ihn mit assign_auftrag zu – ebenfalls erst nach Probelauf und Bestätigung.
                """ + Regeln),

        new("wer_passt", "Wer passt auf den Auftrag?",
            "Passende Bewerber und freie Mitarbeiter für einen Auftrag finden.",
            [new("auftrag", "Auftragsnummer, Anfragenummer oder Kunde + Tätigkeit", true)],
            ["list_auftraege", "get_auftrag", "find_passende_bewerber", "list_verfuegbare_mitarbeiter"],
            a => $"""
                Finde passende Leute für den Auftrag „{Wert(a, "auftrag", "?")}“:
                1. Suche den Auftrag mit list_auftraege und lies ihn mit get_auftrag (Beruf, Einsatzbeginn, Beschreibung).
                2. find_passende_bewerber – die besten Treffer mit Prozentwert und dem, was passt bzw. fehlt.
                3. list_verfuegbare_mitarbeiter für den Einsatzzeitraum – wer ist ab Einsatzbeginn frei?
                4. Stelle beides als kurze Rangliste dar (höchstens je 5) und schlage den nächsten Schritt vor (z. B. Gesprächsnotiz, Zuteilung). Ändere nichts ohne meine Bestätigung.
                """ + Regeln),

        new("stundenzettel_uebergeben", "Stundenzettel übergeben",
            "Arbeitszeiten eines Mitarbeiters an AGIL Zeit übergeben und auf Wunsch buchen.",
            [
                new("mitarbeiter", "Name oder Personalnummer", true),
                new("zeiten", "Die Zeiten, z. B. eingefügt aus dem Stundenzettel (Datum, von, bis, Pause)", true),
                new("auftrag", "Auftrag oder Kunde, falls nicht eindeutig", false),
            ],
            ["list_personal", "list_auftraege", "list_erfassungsartikel", "create_time_entries"],
            a => $"""
                Übergib diese Zeiten von „{Wert(a, "mitarbeiter", "?")}“ an AGIL Zeit:

                {Wert(a, "zeiten", "(keine Zeiten angegeben – frage mich danach)")}

                1. Finde den Mitarbeiter (list_personal) und seinen Auftrag im Zeitraum (list_auftraege{(a.ContainsKey("auftrag") ? $", Hinweis: „{Wert(a, "auftrag", "")}“" : "")}).
                2. Wähle mit list_erfassungsartikel (auftragId, datum, search „Arbeitsstunden“) den Artikel für normale Arbeitszeit; Nacht/Sonntag/Feiertag ergänzt die Buchung selbst.
                3. Zeige mir die Zeilen als Tabelle (Datum, von, bis, Pause, Stunden) und übergib sie nach meinem Ja mit create_time_entries in EINEM Aufruf.
                4. Frage, ob gebucht werden soll; wenn ja: book_time_entries mit den neuen IDs, vorher als Probelauf, und nenne Beträge und ergänzte Zuschlagszeilen.
                """ + Regeln),

        new("fehlzeit_eintragen", "Krankheit oder Urlaub eintragen",
            "Eine Fehlzeit (Krank, Urlaub, …) für einen Zeitraum buchen und das Urlaubskonto zeigen.",
            [
                new("mitarbeiter", "Name oder Personalnummer", true),
                new("art", "Krank, Urlaub, unbezahlter Urlaub …", true),
                new("von", "Erster Tag", true),
                new("bis", "Letzter Tag", true),
            ],
            ["list_personal", "list_fehlzeitenartikel", "create_fehlzeit", "get_urlaub"],
            a => $"""
                Trage für „{Wert(a, "mitarbeiter", "?")}“ die Fehlzeit „{Wert(a, "art", "?")}“ vom {Wert(a, "von", "?")} bis {Wert(a, "bis", "?")} ein.
                1. Finde den Mitarbeiter (list_personal) und den passenden Fehlzeitenartikel (list_fehlzeitenartikel).
                2. Bei Urlaub: zeige vorher den Resturlaub (get_urlaub).
                3. Buche mit create_fehlzeit – zuerst als Probelauf, nach meinem Ja wirklich – und nenne danach die gebuchten Tage und (bei Urlaub) den neuen Resturlaub.
                """ + Regeln),

        new("monatsabschluss", "Monat abschließen",
            "Einen Monat prüfen (ungebuchte Zeiten, Lohnexport-Prüfung) und abschließen.",
            [new("monat", "Monat als JJJJ-MM, z. B. 2026-11", true)],
            ["get_monatsabschluss", "get_lohnexport_pruefung", "set_monatsabschluss"],
            a => $"""
                Bereite den Monatsabschluss für {Wert(a, "monat", "?")} vor:
                1. get_monatsabschluss – wer ist schon abgeschlossen, wer hat noch ungebuchte Zeilen?
                2. get_lohnexport_pruefung mit nurAuffaellige=true – welche Fehler und Hinweise gibt es für die Lohnübergabe?
                3. Fasse zusammen: was ist bereit, was muss vorher noch geklärt oder gebucht werden (mit Namen).
                4. Nur wenn ich es bestätige: set_monatsabschluss für die bereiten Mitarbeiter, vorher als Probelauf. Ungebuchte Zeilen nicht einfach ignorieren – frage mich.
                Die Lohnübergabe selbst macht der Benutzer im Programm.
                """ + Regeln),

        new("rechnungsentwurf", "Rechnungsentwurf anlegen",
            "Abrechenbare Zeiten eines Kunden prüfen und als Rechnungsentwurf ohne Nummer anlegen.",
            [
                new("kunde", "Kundenname oder -nummer", true),
                new("von", "Erster Tag des Abrechnungszeitraums", true),
                new("bis", "Letzter Tag des Abrechnungszeitraums", true),
            ],
            ["list_adressen", "get_abrechnungsvorschau", "create_rechnungsentwurf"],
            a => $"""
                Lege für den Kunden „{Wert(a, "kunde", "?")}“ einen Rechnungsentwurf für {Wert(a, "von", "?")} bis {Wert(a, "bis", "?")} an:
                1. Finde den Kunden (list_adressen).
                2. get_abrechnungsvorschau – welche Aufträge, Stunden und Zeiten sind abrechenbar? Zeige es mir als Tabelle.
                3. Nach meinem Ja: create_rechnungsentwurf, zuerst als Probelauf. Nenne danach die Entwürfe und Warnungen.
                Der Entwurf hat keine Rechnungsnummer; prüfen, freigeben und versenden macht der Benutzer im Programm.
                """ + Regeln),

        new("neue_anfrage", "Kundenanfrage aufnehmen",
            "Eine Personalanfrage eines Kunden als Anfrage in AGIL Zeit anlegen.",
            [
                new("kunde", "Kundenname oder -nummer", true),
                new("taetigkeit", "Gesuchter Beruf / Tätigkeit", true),
                new("einsatz_ab", "Gewünschter Einsatzbeginn", true),
                new("details", "Weitere Angaben (Dauer, Stundensatz, Anforderungen)", false),
            ],
            ["list_adressen", "list_berufe", "create_anfrage"],
            a => $"""
                Lege für „{Wert(a, "kunde", "?")}“ eine Anfrage an: gesucht „{Wert(a, "taetigkeit", "?")}“ ab {Wert(a, "einsatz_ab", "?")}.
                Weitere Angaben: {Wert(a, "details", "keine")}.
                1. Finde den Kunden (list_adressen) und den Beruf (list_berufe mit search).
                2. Zeige mir die Anfrage (Kunde, Beruf, Einsatz ab/bis, Beschreibung, Stundensatz) und lege sie nach meinem Ja mit create_anfrage an.
                3. Schlage danach vor, mit find_passende_bewerber passende Leute zu suchen.
                Hinweis: Ist für den Mandanten die Kalkulationssperre an, braucht die Anfrage einen Stundensatz, bevor jemand zugeteilt werden kann.
                """ + Regeln),
    };
}
