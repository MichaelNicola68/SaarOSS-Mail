using SaarOSS.Mail.Services;

internal static class PrivacyChecks
{
    internal static int Run()
    {
        var failed = 0;
        void Check(string label, bool result)
        {
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: Datenschutz · {label}");
            if (!result) failed++;
        }

        var profile = Path.Combine(Path.GetTempPath(), "SaarOSS-Datenschutz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var config = Path.Combine(profile, "accounts.json");
        var prefs = Path.Combine(profile, "preferences.json");
        using (var file = new FileStream(config, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            file.WriteByte(42);
            file.Flush();
            Directory.CreateDirectory(prefs);
            var inventory = PrivacyInventory.Inspect(profile);
            Check("vorhandene Kontodatei ist trotz gesperrten Dateiinhalts erkennbar",
                inventory.Single(row => row.Location == "accounts.json").Presence == PrivacyPresence.Present);
            Check("fehlende Entwurfsablage wird von vorhandenen Pfaden unterschieden",
                inventory.Single(row => row.Location == "compose.dat").Presence == PrivacyPresence.Missing);
            Check("falscher Dateityp bleibt ungeprüft",
                inventory.Single(row => row.Location == "preferences.json").Presence == PrivacyPresence.Unchecked);
            Check("Kennwortspeicher wird nicht geprüft", inventory.Single(row => row.Title == "Kennwörter").Presence == PrivacyPresence.Unchecked);
        }
        Check("Profilprüfung verändert keine Dateiinhalte", File.ReadAllBytes(config).SequenceEqual(new byte[] { 42 }));
        Check("Netzwerkpfade werden nicht verfolgt",
            PrivacyInventory.InspectPath(@"\\synthetisch.invalid\profil\SaarOSS Mail", directory: true) == PrivacyPresence.Unchecked);
        File.Delete(config);
        Directory.Delete(prefs);
        Directory.Delete(profile);
        return failed;
    }
}
