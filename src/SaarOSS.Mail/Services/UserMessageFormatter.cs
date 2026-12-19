// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Projektleitung: Michael Nicola | KI-Programmierassistenz: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

/// <summary>Formuliert technische Ausnahmen als verständliche deutsche Hinweise.</summary>
public static class UserMessageFormatter
{
    public static string ToGerman(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is OAuthMailException or SaarOSS.Mail.Platform.AccountCredentialMissingException) return exception.Message;
        var details = string.Join("\n", Enumerate(exception).Select(item => item.Message));

        if (ContainsAny(details, "revocation check", "revocation status", "Sperrprüfung", "Sperrfunktion"))
        {
            return "Die verschlüsselte Verbindung zum Mailserver konnte nicht sicher bestätigt werden.\n\n" +
                   "Windows konnte den Sperrstatus des Serverzertifikats nicht prüfen. SaarOSS Mail hat die Verbindung deshalb vorsorglich abgebrochen. Das Zertifikat wurde nicht ungeprüft akzeptiert.\n\n" +
                   "Bitte prüfe die Internetverbindung, Datum und Uhrzeit des PCs sowie mögliche Sperren durch Firewall, Virenschutz oder Proxy. Versuche den Verbindungstest danach erneut.";
        }

        if (ContainsAny(details,
            "An error occurred while attempting to establish an SSL or TLS connection",
            "SSL certificate could not be validated",
            "certificate validation",
            "certificate chain",
            "remote certificate"))
        {
            return "Die verschlüsselte Verbindung zum Mailserver konnte nicht sicher bestätigt werden. SaarOSS Mail hat die Verbindung abgebrochen und das Zertifikat nicht ungeprüft akzeptiert. Bitte prüfe Servername, Internetverbindung sowie Datum und Uhrzeit des PCs.";
        }

        if (ContainsAny(details, "Authentication failed", "Invalid credentials", "authentication unsuccessful", "Anmeldung fehlgeschlagen"))
            return "Die Anmeldung am Mailserver ist fehlgeschlagen. Prüfe die E-Mail-Adresse, das Kennwort beziehungsweise App-Passwort und die Sicherheitseinstellungen deines E-Mail-Anbieters.";

        if (ContainsAny(details, "timed out", "timeout", "Zeitüberschreitung"))
            return "Der Mailserver hat nicht rechtzeitig geantwortet. Prüfe die Internetverbindung und versuche es erneut.";

        if (ContainsAny(details, "Name or service not known", "No such host", "nodename nor servname", "actively refused", "connection refused", "Network is unreachable"))
            return "Der Mailserver ist unter der eingetragenen Adresse nicht erreichbar. Prüfe Servername, Anschlussnummer und Internetverbindung.";

        return "Der Vorgang konnte nicht abgeschlossen werden. Weitere technische Einzelheiten findest du im Fenster „Fehler & Updates“ unter „Fehlerakte“.";
    }

    private static IEnumerable<Exception> Enumerate(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            yield return current;
    }

    private static bool ContainsAny(string text, params string[] fragments) =>
        fragments.Any(fragment => text.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
