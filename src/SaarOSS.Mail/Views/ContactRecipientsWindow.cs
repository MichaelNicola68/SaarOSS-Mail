// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal enum ContactRecipientField { To, Cc, Bcc }

internal sealed class ContactRecipientsWindow : Window
{
    internal string[] Addresses { get; private set; } = [];
    internal ContactRecipientField Field { get; private set; }

    internal ContactRecipientsWindow(MailContact[] selection, AccountConfig sender, ContactRecipientField initial)
    {
        Title = "SaarOSS Adressbuch – Empfänger kontrollieren";
        Width = 680;
        Height = 535;
        MinWidth = 495;
        MinHeight = 350;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ComposeUi.Brush("Canvas");

        var permitted = selection.Where(contact => AddressBookRules.VisibleInAccount(contact.AccountId, sender.Id) && contact.Emails.Length > 0).ToArray();
        var rows = new List<(CheckBox Include, ComboBox Address)>();
        var layout = new DockPanel { Margin = new(16) };
        var top = new StackPanel();
        top.Children.Add(ComposeUi.Text("Empfänger kontrollieren", 21, true));
        top.Children.Add(ComposeUi.Text($"Absender: {sender.DisplayName} · {sender.Email}", 12));
        var target = new ComboBox { ItemsSource = new[] { "An", "CC (sichtbare Kopie)", "BCC (verdeckte Kopie)" }, SelectedIndex = (int)initial,
            ToolTip = "Empfängerfeld bewusst auswählen. BCC verbirgt die übrigen BCC-Adressen vor den Empfängern." };
        top.Children.Add(ComposeUi.Field("Empfängerfeld", target));
        if (selection.Length != permitted.Length) top.Children.Add(ComposeUi.Text($"{selection.Length - permitted.Length} Einträge sind für dieses Konto oder ohne E-Mail-Adresse nicht auswählbar.", 12));
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);

        var bottom = new StackPanel();
        var preview = ComposeUi.Text("", 12, true);
        bottom.Children.Add(preview);
        var actions = new WrapPanel();
        var cancel = ComposeUi.Button("Abbrechen", "Zum Adressbuch zurückkehren. Die Empfängerfelder bleiben unverändert.", () => DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var commit = ComposeUi.Button("Adressen übernehmen", "Die ausdrücklich ausgewählten Adressen in das angezeigte Empfängerfeld eintragen.", () => DialogResult = true, primary: true);
        actions.Children.Add(commit);
        bottom.Children.Add(actions);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        var panel = new StackPanel();
        foreach (var contact in permitted.Take(100))
        {
            var row = new Grid { Margin = new(0, 0, 0, 5) };
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = new(1.6, GridUnitType.Star) });
            var include = new CheckBox { Content = ComposeUi.Text(contact.Name, 12), VerticalAlignment = VerticalAlignment.Center, IsChecked = true,
                ToolTip = "Aktiviert übernimmt die Adresse dieses Kontakts." };
            var email = new ComboBox { ItemsSource = contact.Emails, SelectedItem = contact.MainEmail, ToolTip = "Bevorzugte oder alternative Adresse dieses Kontakts ausdrücklich auswählen." };
            AutomationProperties.SetName(email, $"Adresse für {contact.Name}");
            include.Checked += (_, _) => Review();
            include.Unchecked += (_, _) => Review();
            email.SelectionChanged += (_, _) => Review();
            row.Children.Add(include);
            Grid.SetColumn(email, 1);
            row.Children.Add(email);
            panel.Children.Add(row);
            rows.Add((include, email));
        }
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = layout;
        target.SelectionChanged += (_, _) => Review();
        Review();

        void Review()
        {
            Field = (ContactRecipientField)Math.Max(0, target.SelectedIndex);
            try
            {
                (Addresses, var duplicates) = ContactChanges.Recipients(rows.Where(row => row.Include.IsChecked == true)
                    .Select(row => row.Address.SelectedItem as string ?? ""), sender.Id, permitted);
                commit.IsEnabled = Addresses.Length is > 0 and <= 50 && permitted.Length <= 100;
                preview.Text = $"{Addresses.Length} eindeutige Empfänger · {duplicates} doppelte Adressen zusammengefasst." +
                    (Addresses.Length > 1 && Field != ContactRecipientField.Bcc ? " An und CC legen Adressen offen. Für verdeckte Kopien wähle BCC." : "") +
                    (Addresses.Length > 50 || permitted.Length > 100 ? " Bitte die Auswahl auf höchstens 50 Empfänger verkleinern." : "");
            }
            catch (InvalidDataException ex) { preview.Text = ex.Message; commit.IsEnabled = false; }
        }
    }
}

