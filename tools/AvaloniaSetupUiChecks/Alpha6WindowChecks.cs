// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using static SetupWindowChecks;

internal static class Alpha6WindowChecks
{
    internal static int Run(AppearanceMode mode, string output)
    {
        Directory.CreateDirectory(output);
        var id = Guid.NewGuid();
        using (var profile = DesktopProfile.Open(id))
            profile.SaveLayout(new() { Appearance = new() { Mode = mode } });
        return AppBuilder.Configure(() => new DesktopApp(id)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Avalonia-Desktop-Sitzung fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await InspectAsync(lifetime.MainWindow!, mode, output);
                        lifetime.MainWindow!.Close();
                    }
                    catch (Exception error) { Console.Error.WriteLine("FEHLER · " + error); lifetime.Shutdown(1); }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static async Task InspectAsync(Window main, AppearanceMode mode, string output)
    {
        static T Named<T>(Window root, string title) where T : Control => root.GetVisualDescendants().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == title);
        static async Task<Window> OpenAsync(Window root, string button, string window)
        {
            var trigger = MainMenuInput.Command(root, button);
            if (trigger is not MenuItem) trigger.BringIntoView();
            await Task.Delay(130);
            Click(root, trigger);
            await ExpectAsync(() => root.OwnedWindows.Any(item => item.IsVisible && item.Title?.Contains(window) == true), "Fenster fehlt: " + window);
            return root.OwnedWindows.Single(item => item.IsVisible && item.Title?.Contains(window) == true);
        }
        static Task Escape(Window window)
        {
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            if (window.IsVisible) window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            return ExpectAsync(() => !window.IsVisible, "Fenster blieb nach Escape offen.");
        }
        async Task Capture(Window window, string name)
        {
            await Task.Delay(120);
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible &&
                b.TemplatedParent is null && b.Content is not null).ToArray();
            foreach (var b in buttons)
            {
                var nameText = AutomationProperties.GetName(b) ?? b.Content?.ToString();
                if (b is CheckBox && b.Content is null) continue;
                if (string.IsNullOrWhiteSpace(ToolTip.GetTip(b)?.ToString()))
                    Console.WriteLine($"HINWEIS · {name} · Maus-Erklärung prüfen · {nameText}");
                if (b.TranslatePoint(default, window) is { } pos && (pos.X < -1 || pos.X + b.Bounds.Width > window.Bounds.Width + 1))
                    Console.WriteLine($"HINWEIS · {name} · Breite prüfen · {nameText}");
            }
            Console.WriteLine($"INVENTAR · {name} · {buttons.Length} sichtbare Schaltflächen");
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Avalonia lieferte kein gerendertes Fenster.");
            frame.Save(Path.Combine(output, $"{name}-{mode}.png"), PngBitmapEncoderOptions.Default);
        }

        await ExpectAsync(() => Named<Button>(main, "Neue Nachricht").IsEnabled, "Aufruf blieb im neuen Profil gesperrt.");
        await Capture(main, "Hauptfenster");
        var originalSize = main.Bounds.Size;
        main.Width = 930;
        main.Height = 670;
        await Capture(main, "Hauptfenster-klein");
        main.Width = originalSize.Width;
        main.Height = originalSize.Height;
        await Task.Delay(180);
        var accounts = await OpenAsync(main, "Konten …", "Konten");
        await Capture(accounts, "Konten");
        var setup = await OpenAsync(accounts, "Konto hinzufügen …", "Konto einrichten");
        await Capture(setup, "Kontoeinrichtung");
        await Escape(setup);
        await Escape(accounts);
        foreach (var title in new[] { "Darstellung", "Nachrichtenoptionen", "Nachrichtenspalten", "Funktionsumfang" })
        {
            var window = await OpenAsync(main, title + " …", title);
            await Capture(window, title);
            await Escape(window);
        }
        var signatures = await OpenAsync(main, "Signaturen …", "Signaturverwaltung");
        Require(Named<Button>(signatures, "Neue Signatur …").IsEnabled, "Neue Signatur ist nicht erreichbar.");
        await Capture(signatures, "Signaturverwaltung");
        var edit = await OpenAsync(signatures, "Neue Signatur …", "Signatur bearbeiten");
        await Capture(edit, "Signaturbearbeitung");
        await Escape(edit);
        await Escape(signatures);
        var pgp = await OpenAsync(main, "Verschlüsselungszentrum", "Verschlüsselungszentrum");
        Require(Named<Button>(pgp, "Schlüssel erstellen …").IsEnabled, "Schlüsselerstellung ist nicht erreichbar.");
        Require(!Named<Button>(pgp, "Öffentlichen Schlüssel exportieren …").IsEnabled && !Named<Button>(pgp, "Privaten Schlüssel verschlüsselt sichern …").IsEnabled, "Schlüsselaktion ohne Schlüssel verfügbar.");
        await Capture(pgp, "Verschluesselungszentrum");
        await Escape(pgp);
        var offline = await OpenAsync(main, "Offline-Zentrum", "Offline-Zentrum");
        Require(Named<ListBox>(offline, "Ordner für Offline-Speicherung").Items.Count == 0, "Das leere Offline-Profil enthält unerwartete Daten.");
        Require(!Named<Button>(offline, "Ordner einstellen …").IsEnabled && !Named<Button>(offline, "Synchronisierung abbrechen").IsVisible, "Offline-Aktion ohne Ordner oder Vorgang aktiv.");
        await Capture(offline, "Offline-Zentrum");
        await Escape(offline);
        var rules = await OpenAsync(main, "Regel-Zentrum", "Regel-Zentrum");
        Require(Named<ListBox>(rules, "Gespeicherte Nachrichtenregeln").Items.Count == 0, "Das leere Profil enthält unerwartete Regeln.");
        Require(!Named<Button>(rules, "Regel entfernen …").IsEnabled && !Named<Button>(rules, "Manuell ausführen …").IsEnabled, "Regelaktion ohne Regel verfügbar.");
        await Capture(rules, "Regel-Zentrum");
        await Escape(rules);
        var book = await OpenAsync(main, "Adressbuch …", "Adressbuch");
        await Capture(book, "Adressbuch");
        var contact = await OpenAsync(book, "Neuer Kontakt …", "Neuer Kontakt");
        foreach (var label in new[] { "Allgemein", "E-Mail-Adressen", "Telefon", "Anschriften", "Firma", "Notizen", "Kontaktfoto" })
        {
            Click(contact, Named<TabItem>(contact, label));
            Require(Named<TabItem>(contact, label).IsSelected && Named<Button>(contact, "Kontakt speichern").IsEffectivelyVisible,
                "Registerkarte oder fester Speichern-Knopf fehlt: " + label);
        }
        await Capture(contact, "Kontaktbearbeitung");
        await Escape(contact);
        await Escape(book);
        var security = await OpenAsync(main, "Sicherheitszentrum", "Sicherheitszentrum");
        await Capture(security, "Sicherheitszentrum");
        await Escape(security);
        var privacy = await OpenAsync(main, "Datenschutz-Zentrum", "Datenschutz-Zentrum");
        // Die Schließen-Aktion ist während der ersten Bestandsaufnahme absichtlich gesperrt.
        await ExpectAsync(() => Named<Button>(privacy, "Schließen").IsEffectivelyEnabled &&
            privacy.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Die Übersicht umfasst bekannte lokale Profilpfade") == true),
            "Lokale Speicherübersicht ist nicht bereit.");
        await Capture(privacy, "Datenschutz-Zentrum");
        await Escape(privacy);
        var editor = await OpenAsync(main, "Neue Nachricht", "Nachricht verfassen");
        Require(Named<ComboBox>(editor, "OpenPGP-Schutz").Items.Count == 4 &&
            !Named<Button>(editor, "Prüfen & senden").IsEnabled, "Editor-Modi oder Offline-Sperre fehlen.");
        Require(!editor.GetVisualDescendants().OfType<ComboBox>().Any(box => box.PlaceholderText?.Contains("$Default") == true),
            "Interne Schriftbezeichnung im Editor sichtbar.");
        await Capture(editor, "Editor");
        editor.Close();
        await Task.Delay(250);
        Require(!editor.IsVisible, "Unveränderter Editor bleibt beim Schließen geöffnet.");
        var edited = await OpenAsync(main, "Neue Nachricht", "Nachricht verfassen");
        Click(edited, Named<TextBox>(edited, "Betreff"));
        edited.KeyTextInput("Synthetische Änderung");
        edited.Close();
        await ExpectAsync(() => edited.OwnedWindows.Any(w => w.IsVisible && w.Title!.Contains("Geänderter Entwurf")),
            "Eine echte Änderung löst keine Rückfrage aus.");
        var prompt = edited.OwnedWindows.Single(w => w.IsVisible);
        await Capture(prompt, "Entwurfsrueckfrage");
        Click(prompt, Named<Button>(prompt, "Änderungen verwerfen"));
        await ExpectAsync(() => !edited.IsVisible, "Editor nach dem Verwerfen geöffnet.");
        Console.WriteLine($"BESTANDEN · {mode} · Fenster, Kontaktregister, Entwurfsrückfrage, Maus und Tastatur geprüft.");
    }
}

