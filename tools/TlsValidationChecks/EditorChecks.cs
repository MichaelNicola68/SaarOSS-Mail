using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class EditorChecks
{
    internal static int Run()
    {
        var failed = 0;
        void Check(string label, bool passed)
        {
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: Editor · {label}");
            if (!passed) failed++;
        }

        var contacts = new[] { "alpha@example.invalid", "ALPHA@example.invalid", "albert@example.invalid", "beta@example.invalid" };
        Check("Vorschläge beginnen erst ab zwei Zeichen", RecipientCompletion.Suggest("a", 1, contacts).Length == 0);
        Check("Vorschläge passen zum Präfix und sind eindeutig", RecipientCompletion.Suggest("Al", 2, contacts).SequenceEqual(["alpha@example.invalid", "albert@example.invalid"]));
        Check("bereits ausgeschriebene Adresse wird nicht erneut angeboten", RecipientCompletion.Suggest(contacts[0], contacts[0].Length, contacts).Length == 0);
        Check("Vorschläge sind auf sechs Einträge begrenzt", RecipientCompletion.Suggest("al", 2,
            Enumerable.Range(0, 30).Select(i => $"alpha{i}@example.invalid")).Length == 6);
        const string text = "vorher@example.invalid; alpX , nachher@example.invalid";
        var caret = text.IndexOf("alpX", StringComparison.Ordinal) + 3;
        var inserted = RecipientCompletion.Insert(text, caret, contacts[0]);
        Check("Übernahme ersetzt nur den Eintrag am Cursor und lässt Nachbarn unverändert",
            inserted.Text == "vorher@example.invalid; alpha@example.invalid , nachher@example.invalid" &&
            inserted.Caret == inserted.Text.IndexOf(" ,", StringComparison.Ordinal));
        const string twoLines = "vorher@example.invalid\r\nal";
        Check("Zeilenumbruch wird bei der Vervollständigung berücksichtigt",
            RecipientCompletion.Suggest(twoLines, twoLines.Length, contacts).Length == 2);
        Check("ungültige Schriftgröße fällt auf lesbaren Standard zurück", new ComposePreferences(1).Normalize().FontSize == 14);

        var root = Path.Combine(Path.GetTempPath(), "SaarOSS-EditorTest-" + Guid.NewGuid().ToString("N"));
        var store = new OutgoingDraftStore(root);
        var oldStyle = store.Save(new OutgoingDraft { AccountId = "synthetisch", Subject = "Manuelle Fassung", Cc = "sichtbar@example.invalid", Bcc = "verdeckt@example.invalid" });
        var automated = store.Save(oldStyle with { AutomaticallySaved = true, Body = "Automatisch verschlüsselter Testtext" });
        store.SaveEditorPreferences(new ComposePreferences(20, false, true));
        var restarted = new OutgoingDraftStore(root);
        Check("aktivierte Einstellungen bleiben nach Neustart erhalten", restarted.EditorPreferences() == new ComposePreferences(20, false, true));
        Check("automatische Fassung im Neustart verfügbar und bisherige Adressen erhalten", restarted.List().Single() is var draft &&
            draft.Id == automated.Id && draft.AutomaticallySaved && draft.Body == automated.Body && draft.Cc == oldStyle.Cc && draft.Bcc == oldStyle.Bcc);
        var profile = Path.Combine(root, "SaarOSS Mail");
        Check("automatische Fassung liegt nicht im Klartext auf dem Datenträger", !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(profile, "compose.dat"))).Contains(automated.Body));
        var conflicting = restarted.Save(automated with { AutomaticallySaved = false, Body = "Manuelle neuere Fassung" });
        var conflictBlocked = false;
        try { store.Save(automated with { AutomaticallySaved = true, Body = "Veraltete automatische Fassung" }); }
        catch (InvalidOperationException) { conflictBlocked = true; }
        Check("veraltete automatische Sicherung überschreibt neuere Fassung nicht", conflictBlocked && restarted.List().Single().Revision == conflicting.Revision);
        var beforeSend = store.Begin(conflicting with { AutomaticallySaved = true }, "nur-synthetische-kennung");
        var wasBlocked = false;
        try { restarted.Save(beforeSend with { State = OutgoingState.Editable, AutomaticallySaved = true }); }
        catch (InvalidOperationException) { wasBlocked = true; }
        Check("Übergabesperre lässt sich durch Autosave nicht aufheben", wasBlocked && !restarted.List().Single().AutomaticallySaved);
        File.Delete(Path.Combine(profile, "compose.dat"));
        File.Delete(Path.Combine(profile, "compose.lock"));
        Directory.Delete(profile);
        Directory.Delete(root);
        if (Environment.GetEnvironmentVariable("SAAROSS_LEGACY_COMPOSE_FIXTURE") is { Length: > 0 } fixture)
        {
            Directory.CreateDirectory(profile);
            var destination = Path.Combine(profile, "compose.dat");
            File.Copy(fixture, destination);
            var legacy = new OutgoingDraftStore(root);
            var previous = legacy.List().Single();
            var expectedDefaults = legacy.EditorPreferences() == new ComposePreferences();
            legacy.SaveEditorPreferences(new ComposePreferences(18, true, true));
            Check("verschlüsselter Entwurf aus 0.1.9-alpha1 bleibt beim Speichern neuer Einstellungen unverändert",
                expectedDefaults && previous.Subject == "Synthetische Versandprüfung" && previous.Bcc == "verdeckt@example.invalid" &&
                legacy.List().Single() is var after && previous.Revision == after.Revision && previous.Body == after.Body && previous.Bcc == after.Bcc);
            File.Delete(destination);
            File.Delete(Path.Combine(profile, "compose.lock"));
            Directory.Delete(profile);
            Directory.Delete(root);
        }
        return failed;
    }
}
