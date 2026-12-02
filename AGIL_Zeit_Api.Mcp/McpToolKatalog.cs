namespace AGIL_Zeit_Api.Mcp;

/// <summary>
/// Where every MCP tool belongs (F-037): its <b>Bereich</b> (a group the user can choose, so a client
/// only sees the tools it needs) and the REST operation(s) it stands for. The rights of an operation
/// are NOT kept here — the API says per operation whether the calling key may use it right now
/// (<c>GET /api/v1/meta/operationen</c>, read from the controllers' attributes). A tool is offered when
/// one of its operations is allowed (several = alternatives, e.g. a contact of an address OR a person).
/// A tool without operations (the discovery tools) is always offered. Operations are written like the
/// API reports them: <c>METHOD api/v1/path</c>, lower case, parameters as <c>{}</c>.
/// A test checks that every listed tool is here and every operation exists in the API.
/// </summary>
public static class McpToolKatalog
{
    /// <summary>Always offered, whatever Bereiche are chosen.</summary>
    public const string Basis = "basis";

    /// <summary>The Bereiche a user can choose (<c>AGIL_MCP_BEREICHE</c> / header <c>X-Mcp-Bereiche</c>), with a German description.</summary>
    public static readonly IReadOnlyDictionary<string, string> Bereiche = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["personal"] = "Mitarbeiter und Bewerber: Stammdaten, Einstellen, Austritt, Umstufung, Qualifikationen, Bewerber-Pipeline, Verfügbarkeit",
        ["adressen"] = "Kunden und Adressen: Ansprechpartner, Kommissionen, Arbeitsplätze",
        ["auftraege"] = "Aufträge und Anfragen: anlegen, zuteilen, Einsatzende, Verrechnungssätze, „Wer passt?“",
        ["zeiterfassung"] = "Zeiten übergeben, buchen, korrigieren; Fehlzeiten, Monatsabschluss, Abschläge, Portal-Freigaben, Lohnprüfung",
        ["planung"] = "Disposition: Tage planen, Planung übernehmen, Schichtpläne",
        ["rechnungen"] = "Rechnungen lesen, Abrechnungsvorschau, Rechnungsentwürfe, FiBu-Prüfung",
        ["auswertungen"] = "Übersicht, Erinnerungen, Kennzahlen je Mitarbeiter/Kunde/Kostenstelle/Mandant",
        ["kommunikation"] = "Kontakthistorie, E-Mail-Entwürfe, Dokumente und Briefe aus Vorlagen",
    };

    /// <summary>Tool → (Bereich, operations).</summary>
    public static readonly IReadOnlyDictionary<string, (string Bereich, string[] Operationen)> Tools =
        new Dictionary<string, (string, string[])>(StringComparer.Ordinal)
        {
            // ---- basis ----
            ["whoami"] = (Basis, []),
            ["list_schreibfunktionen"] = (Basis, []),
            ["list_domains"] = (Basis, []),
            ["list_mandanten"] = (Basis, ["GET api/v1/meta/mandanten"]),

            // ---- personal ----
            ["list_personal"] = ("personal", ["GET api/v1/personal"]),
            ["get_personal"] = ("personal", ["GET api/v1/personal/{}"]),
            ["create_applicant"] = ("personal", ["POST api/v1/personal"]),
            ["update_applicant"] = ("personal", ["PUT api/v1/personal/{}"]),
            ["hire_applicant"] = ("personal", ["POST api/v1/personal/{}/einstellen"]),
            ["update_personal_kontaktdaten"] = ("personal", ["PUT api/v1/personal/{}/kontaktdaten"]),
            ["get_urlaub"] = ("personal", ["GET api/v1/personal/{}/urlaub"]),
            ["list_beschaeftigungen"] = ("personal", ["GET api/v1/personal/{}/beschaeftigungen"]),
            ["set_austritt"] = ("personal", ["POST api/v1/personal/{}/austritt"]),
            ["list_lohnvorgaben"] = ("personal", ["GET api/v1/personal/{}/lohnvorgaben"]),
            ["set_umstufung"] = ("personal", ["POST api/v1/personal/{}/umstufung"]),
            ["get_qualifikationen"] = ("personal", ["GET api/v1/personal/{}/qualifikationen"]),
            ["add_kenntnis"] = ("personal", ["POST api/v1/personal/{}/kenntnisse"]),
            ["update_kenntnis"] = ("personal", ["PUT api/v1/personal/{}/kenntnisse/{}"]),
            ["remove_kenntnis"] = ("personal", ["DELETE api/v1/personal/{}/kenntnisse/{}"]),
            ["add_beruf"] = ("personal", ["POST api/v1/personal/{}/berufe"]),
            ["update_beruf"] = ("personal", ["PUT api/v1/personal/{}/berufe/{}"]),
            ["remove_beruf"] = ("personal", ["DELETE api/v1/personal/{}/berufe/{}"]),
            ["list_kenntnisse"] = ("personal", ["GET api/v1/meta/kenntnisse"]),
            ["list_kenntnisbewertungen"] = ("personal", ["GET api/v1/meta/kenntnisbewertungen"]),
            ["list_bewerber_suchprofile"] = ("personal", ["GET api/v1/meta/bewerber-suchprofile"]),
            ["list_bewerberstufen"] = ("personal", ["GET api/v1/meta/bewerberstufen"]),
            ["get_bewerber_pipeline"] = ("personal", ["GET api/v1/personal/{}/pipeline"]),
            ["move_bewerber_stufe"] = ("personal", ["POST api/v1/personal/{}/pipeline/stufe"]),
            ["set_bewerber_wiedervorlage"] = ("personal", ["PUT api/v1/personal/{}/pipeline/wiedervorlage"]),
            ["list_gespraechsnotizen"] = ("personal", ["GET api/v1/personal/{}/gespraechsnotizen"]),
            ["create_gespraechsnotiz"] = ("personal", ["POST api/v1/personal/{}/gespraechsnotizen"]),
            ["propose_absage"] = ("personal", ["POST api/v1/personal/{}/absage-vorschlag"]),
            ["list_stellenanzeigen"] = ("personal", ["GET api/v1/stellenanzeigen"]),
            ["list_verfuegbare_mitarbeiter"] = ("personal", ["GET api/v1/personal/verfuegbar"]),
            ["list_berufe"] = ("personal", ["GET api/v1/meta/berufe"]),
            ["list_tarifvertraege"] = ("personal", ["GET api/v1/meta/tarifvertraege"]),

            // ---- adressen ----
            ["list_adressen"] = ("adressen", ["GET api/v1/adressen"]),
            ["get_adresse"] = ("adressen", ["GET api/v1/adressen/{}"]),
            ["create_adresse"] = ("adressen", ["POST api/v1/adressen"]),
            ["update_adresse"] = ("adressen", ["PUT api/v1/adressen/{}"]),
            ["list_adresse_kommissionen"] = ("adressen", ["GET api/v1/adressen/{}/kommissionen"]),
            ["get_adresse_kommission"] = ("adressen", ["GET api/v1/adressen/{}/kommissionen/{}"]),
            ["create_adresse_kommission"] = ("adressen", ["POST api/v1/adressen/{}/kommissionen"]),
            ["update_adresse_kommission"] = ("adressen", ["PUT api/v1/adressen/{}/kommissionen/{}"]),
            ["list_adresse_ansprechpartner"] = ("adressen", ["GET api/v1/adressen/{}/ansprechpartner"]),
            ["get_adresse_ansprechpartner"] = ("adressen", ["GET api/v1/adressen/{}/ansprechpartner/{}"]),
            ["create_adresse_ansprechpartner"] = ("adressen", ["POST api/v1/adressen/{}/ansprechpartner"]),
            ["update_adresse_ansprechpartner"] = ("adressen", ["PUT api/v1/adressen/{}/ansprechpartner/{}"]),
            ["list_adresse_arbeitsplaetze"] = ("adressen", ["GET api/v1/adressen/{}/arbeitsplaetze"]),
            ["create_arbeitsplatz"] = ("adressen", ["POST api/v1/adressen/{}/arbeitsplaetze"]),
            ["list_adressenarten"] = ("adressen", ["GET api/v1/meta/adressenarten"]),

            // ---- auftraege ----
            ["list_auftraege"] = ("auftraege", ["GET api/v1/auftraege"]),
            ["get_auftrag"] = ("auftraege", ["GET api/v1/auftraege/{}"]),
            ["create_anfrage"] = ("auftraege", ["POST api/v1/auftraege/anfragen"]),
            ["create_auftrag"] = ("auftraege", ["POST api/v1/auftraege"]),
            ["create_folgeauftrag"] = ("auftraege", ["POST api/v1/auftraege/{}/folgeauftrag"]),
            ["assign_auftrag"] = ("auftraege", ["POST api/v1/auftraege/{}/zuteilen"]),
            ["apply_arbeitsplatz"] = ("auftraege", ["POST api/v1/auftraege/{}/arbeitsplatz"]),
            ["update_auftrag"] = ("auftraege", ["PUT api/v1/auftraege/{}"]),
            ["close_auftrag"] = ("auftraege", ["POST api/v1/auftraege/{}/abschliessen"]),
            ["reopen_auftrag"] = ("auftraege", ["POST api/v1/auftraege/{}/wiedereroeffnen"]),
            ["set_auftrag_einsatzende"] = ("auftraege", ["POST api/v1/auftraege/{}/einsatzende"]),
            ["create_verrechnungssatz"] = ("auftraege", ["POST api/v1/auftraege/{}/verrechnungssaetze"]),
            ["update_verrechnungssatz"] = ("auftraege", ["PUT api/v1/auftraege/{}/verrechnungssaetze/{}"]),
            ["delete_verrechnungssatz"] = ("auftraege", ["DELETE api/v1/auftraege/{}/verrechnungssaetze/{}"]),
            ["recalculate_verrechnungssaetze"] = ("auftraege", ["POST api/v1/auftraege/{}/verrechnungssaetze/berechnen"]),
            ["list_auftrag_pausen"] = ("auftraege", ["GET api/v1/auftraege/{}/pausen"]),
            ["list_auftrag_zeiten"] = ("auftraege", ["GET api/v1/auftraege/{}/zeiten"]),
            ["list_auftrag_untersuchungen"] = ("auftraege", ["GET api/v1/auftraege/{}/untersuchungen"]),
            ["list_auftrag_unterweisungen"] = ("auftraege", ["GET api/v1/auftraege/{}/unterweisungen"]),
            ["list_auftrag_schutzkleidung"] = ("auftraege", ["GET api/v1/auftraege/{}/schutzkleidung"]),
            ["list_auftrag_artikel"] = ("auftraege", ["GET api/v1/auftraege/{}/artikel"]),
            ["list_auftrag_verrechnungssaetze"] = ("auftraege", ["GET api/v1/auftraege/{}/verrechnungssaetze"]),
            ["list_auftrag_vergleichslohn"] = ("auftraege", ["GET api/v1/auftraege/{}/vergleichslohn"]),
            ["find_passende_bewerber"] = ("auftraege", ["GET api/v1/auftraege/{}/passende-bewerber"]),

            // ---- zeiterfassung ----
            ["list_zeiterfassung"] = ("zeiterfassung", ["GET api/v1/zeiterfassung"]),
            ["get_zeiterfassung"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/{}"]),
            ["list_erfassungsartikel"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/artikel"]),
            ["create_time_entries"] = ("zeiterfassung", ["POST api/v1/zeiterfassung"]),
            ["book_time_entries"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/buchen"]),
            ["update_time_entry"] = ("zeiterfassung", ["PUT api/v1/zeiterfassung/{}"]),
            ["delete_time_entry"] = ("zeiterfassung", ["DELETE api/v1/zeiterfassung/{}"]),
            ["correct_time_entries"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/korrekturen"]),
            ["list_fehlzeitenartikel"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/fehlzeitenartikel"]),
            ["create_fehlzeit"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/fehlzeiten"]),
            ["remove_fehlzeiten"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/fehlzeiten/entfernen"]),
            ["rebook_fehlzeiten"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/fehlzeiten/umbuchen"]),
            ["get_monatsabschluss"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/monatsabschluss"]),
            ["set_monatsabschluss"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/monatsabschluss"]),
            ["list_abschlaege"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/abschlaege"]),
            ["create_abschlag"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/abschlaege"]),
            ["list_freigaben"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/freigaben"]),
            ["decide_freigaben"] = ("zeiterfassung", ["POST api/v1/zeiterfassung/freigaben/entscheiden"]),
            ["get_lohnjournal"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/lohnjournal"]),
            ["get_lohnexport_pruefung"] = ("zeiterfassung", ["GET api/v1/zeiterfassung/lohnexport"]),
            ["list_lohnarten"] = ("zeiterfassung", ["GET api/v1/meta/lohnarten"]),
            ["list_kostenstellen"] = ("zeiterfassung", ["GET api/v1/meta/kostenstellen"]),
            ["list_kostentraeger"] = ("zeiterfassung", ["GET api/v1/meta/kostentraeger"]),

            // ---- planung ----
            ["list_planung"] = ("planung", ["GET api/v1/planung"]),
            ["plan_tage"] = ("planung", ["POST api/v1/planung/tage"]),
            ["remove_planung"] = ("planung", ["POST api/v1/planung/tage/entfernen"]),
            ["book_planung"] = ("planung", ["POST api/v1/planung/uebernehmen"]),
            ["list_schichtplaene"] = ("planung", ["GET api/v1/meta/schichtplaene"]),

            // ---- rechnungen ----
            ["list_rechnungen"] = ("rechnungen", ["GET api/v1/rechnungen"]),
            ["get_rechnung"] = ("rechnungen", ["GET api/v1/rechnungen/{}"]),
            ["list_rechnung_zeilen"] = ("rechnungen", ["GET api/v1/rechnungen/{}/zeilen"]),
            ["list_rechnung_zahlungseingaenge"] = ("rechnungen", ["GET api/v1/rechnungen/{}/zahlungseingaenge"]),
            ["get_abrechnungsvorschau"] = ("rechnungen", ["GET api/v1/rechnungen/vorschau"]),
            ["create_rechnungsentwurf"] = ("rechnungen", ["POST api/v1/rechnungen/entwuerfe"]),
            ["discard_rechnungsentwurf"] = ("rechnungen", ["DELETE api/v1/rechnungen/{}"]),
            ["get_fibu_export_pruefung"] = ("rechnungen", ["GET api/v1/rechnungen/fibu-export"]),
            ["list_rechnungsarten"] = ("rechnungen", ["GET api/v1/meta/rechnungsarten"]),
            ["list_zahlungsarten"] = ("rechnungen", ["GET api/v1/meta/zahlungsarten"]),
            ["list_rechnungsbedingungen"] = ("rechnungen", ["GET api/v1/meta/rechnungsbedingungen"]),

            // ---- auswertungen ----
            ["get_kennzahlen"] = ("auswertungen", ["GET api/v1/uebersicht/kennzahlen"]),
            ["list_abwesenheiten"] = ("auswertungen", ["GET api/v1/uebersicht/abwesenheiten"]),
            ["list_auslaufende_einsaetze"] = ("auswertungen", ["GET api/v1/uebersicht/auslaufende-einsaetze"]),
            ["list_erinnerungen"] = ("auswertungen", ["GET api/v1/uebersicht/erinnerungen"]),
            ["get_statistik_mitarbeiter"] = ("auswertungen", ["GET api/v1/kennzahlen/mitarbeiter"]),
            ["get_statistik_kunden"] = ("auswertungen", ["GET api/v1/kennzahlen/kunden"]),
            ["get_statistik_kostenstellen"] = ("auswertungen", ["GET api/v1/kennzahlen/kostenstellen"]),
            ["get_statistik_mandanten"] = ("auswertungen", ["GET api/v1/kennzahlen/mandanten"]),

            // ---- kommunikation ----
            ["list_kontakte"] = ("kommunikation", ["GET api/v1/adressen/{}/kontakte", "GET api/v1/personal/{}/kontakte"]),
            ["get_kontakt"] = ("kommunikation", ["GET api/v1/adressen/{}/kontakte/{}", "GET api/v1/personal/{}/kontakte/{}"]),
            ["create_kontakt"] = ("kommunikation", ["POST api/v1/adressen/{}/kontakte", "POST api/v1/personal/{}/kontakte"]),
            ["update_kontakt"] = ("kommunikation", ["PUT api/v1/adressen/{}/kontakte/{}", "PUT api/v1/personal/{}/kontakte/{}"]),
            ["list_kontaktarten"] = ("kommunikation", ["GET api/v1/meta/kontaktarten"]),
            ["create_email_entwurf"] = ("kommunikation", ["POST api/v1/adressen/{}/email-entwuerfe", "POST api/v1/personal/{}/email-entwuerfe"]),
            ["get_email_entwurf"] = ("kommunikation", ["GET api/v1/adressen/{}/email-entwuerfe/{}", "GET api/v1/personal/{}/email-entwuerfe/{}"]),
            ["discard_email_entwurf"] = ("kommunikation", ["DELETE api/v1/adressen/{}/email-entwuerfe/{}", "DELETE api/v1/personal/{}/email-entwuerfe/{}"]),
            ["list_dokumente"] = ("kommunikation", ["GET api/v1/adressen/{}/dokumente", "GET api/v1/personal/{}/dokumente", "GET api/v1/auftraege/{}/dokumente"]),
            ["get_dokument"] = ("kommunikation", ["GET api/v1/adressen/{}/dokumente/{}", "GET api/v1/personal/{}/dokumente/{}", "GET api/v1/auftraege/{}/dokumente/{}"]),
            ["get_dokument_inhalt"] = ("kommunikation", ["GET api/v1/adressen/{}/dokumente/{}/inhalt", "GET api/v1/personal/{}/dokumente/{}/inhalt", "GET api/v1/auftraege/{}/dokumente/{}/inhalt"]),
            ["upload_dokument"] = ("kommunikation", ["POST api/v1/adressen/{}/dokumente", "POST api/v1/personal/{}/dokumente", "POST api/v1/auftraege/{}/dokumente"]),
            ["list_dokumentvorlagen"] = ("kommunikation", ["GET api/v1/meta/dokumentvorlagen"]),
            ["create_dokument_aus_vorlage"] = ("kommunikation", ["POST api/v1/adressen/{}/dokumente/aus-vorlage", "POST api/v1/personal/{}/dokumente/aus-vorlage", "POST api/v1/auftraege/{}/dokumente/aus-vorlage"]),
        };

    /// <summary>
    /// Parses a Bereiche selection (comma/semicolon/space separated). Empty, <c>alle</c> or no known name =
    /// no selection (null: every Bereich). Unknown names are returned in <paramref name="unbekannt"/> and ignored.
    /// </summary>
    public static HashSet<string>? BereicheLesen(string? wert, out List<string> unbekannt)
    {
        unbekannt = new List<string>();
        if (string.IsNullOrWhiteSpace(wert))
            return null;
        var namen = wert.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (namen.Any(n => string.Equals(n, "alle", StringComparison.OrdinalIgnoreCase)))
            return null;
        var gewaehlt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in namen)
        {
            if (Bereiche.ContainsKey(n)) gewaehlt.Add(n);
            else unbekannt.Add(n);
        }
        // Nothing known chosen (a typo) would leave only the basis tools — offer everything instead.
        return gewaehlt.Count == 0 ? null : gewaehlt;
    }
}
