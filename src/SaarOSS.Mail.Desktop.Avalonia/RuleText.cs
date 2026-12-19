// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal static class RuleText
{
    internal static string Field(RuleField field) => field switch
    {
        RuleField.Sender => "Absenderadresse", RuleField.SenderDomain => "Absenderdomain", RuleField.Recipient => "Empfängeradresse",
        RuleField.Subject => "Betreff", RuleField.Body => "Sicher verfügbarer Nurtext", RuleField.Date => "Nachrichtendatum (UTC)",
        RuleField.AgeDays => "Nachrichtenalter in Tagen", RuleField.Size => "Nachrichtengröße in Byte", RuleField.Read => "Gelesen",
        RuleField.Flagged => "Gekennzeichnet", RuleField.HasAttachment => "Anhang vorhanden", RuleField.AttachmentName => "Anhangsname",
        RuleField.AttachmentType => "Gemeldeter Anhangstyp", RuleField.Account => "Konto", RuleField.Folder => "Tatsächlicher Ordner",
        RuleField.KnownContact => "Bekannter Kontakt", RuleField.ContactGroup => "Kontaktgruppe", RuleField.OpenPgpEncrypted => "PGP/MIME-verschlüsselt",
        RuleField.Signature => "OpenPGP-Signaturstatus", _ => "Lokaler Phishing-Befund"
    };

    internal static string Comparison(RuleComparison value) => value switch
    {
        RuleComparison.Contains => "Enthält", RuleComparison.NotContains => "Enthält nicht", RuleComparison.Equal => "Ist gleich",
        RuleComparison.NotEqual => "Ist nicht gleich", RuleComparison.StartsWith => "Beginnt mit", RuleComparison.EndsWith => "Endet mit",
        RuleComparison.Greater => "Größer als", RuleComparison.Less => "Kleiner als", _ => "Von bis einschließlich"
    };

    internal static string Action(RuleActionKind value) => value switch
    {
        RuleActionKind.Read => "Als gelesen markieren", RuleActionKind.Unread => "Als ungelesen markieren", RuleActionKind.Flag => "Kennzeichnen",
        RuleActionKind.Unflag => "Kennzeichnung entfernen", RuleActionKind.Move => "In einen anderen Ordner verschieben", RuleActionKind.Archive => "Archivieren",
        RuleActionKind.Notice => "Lokalen Sicherheitshinweis anzeigen", RuleActionKind.Stop => "Weitere Regeln für diese Nachricht beenden",
        RuleActionKind.Spam => "In den Spamordner verschieben", _ => "In den Papierkorb verschieben"
    };

    internal static string Status(RuleActionState value) => value switch
    {
        RuleActionState.Pending => "Begonnen · Ausgang ungeklärt", RuleActionState.Confirmed => "Bestätigt", RuleActionState.Conflict => "Konflikt",
        RuleActionState.Uncertain => "Serverantwort unklar", RuleActionState.Failed => "Fehlgeschlagen", RuleActionState.Cancelled => "Abgebrochen", _ => "Rückgängig gemacht"
    };

    internal static string Signature(OpenPgpSignatureStatus status) => status switch
    {
        OpenPgpSignatureStatus.None => "Keine Signatur", OpenPgpSignatureStatus.UnknownKey => "Schlüssel unbekannt",
        OpenPgpSignatureStatus.Unconfirmed => "Identität unbestätigt", OpenPgpSignatureStatus.Confirmed => "Signatur und Zuordnung bestätigt",
        OpenPgpSignatureStatus.Invalid => "Signatur ungültig", OpenPgpSignatureStatus.Expired => "Schlüssel abgelaufen",
        OpenPgpSignatureStatus.Revoked => "Schlüssel widerrufen", _ => "Nicht unterstützt"
    };
}
