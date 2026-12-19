// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class SignatureEditorWindow : Window
{
    private readonly TextBox _name = new() { MaxLength = 100 };
    private readonly ComboBox _scope = new();
    private readonly ComboBox _format = new() { ItemsSource = new[] { "Nurtext", "Formatiertes HTML" } };
    private readonly ComboBox _purpose = new() { ItemsSource = new[] { "Allgemein", "Privat", "Geschäftlich" },
        ToolTip = "Lokale Kennzeichnung für die Verwaltung. Sie erscheint nicht in der Nachricht." };
    private readonly TextBox _plain = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 16000,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly RichMailEditor _rich = new();
    private readonly TextBlock _status = ComposeUi.Text("", 12, true, AppearanceTheme.Brush("Danger"));
    private bool _restoringFormat;
    public MailSignature Signature { get; private set; }

    public SignatureEditorWindow(MailSignature signature, IReadOnlyList<AccountConfig> accounts, bool changeScope, bool nameEditable = true)
    {
        Signature = signature;
        Title = "SaarOSS Mail – Signatur bearbeiten";
        Width = 730; Height = 620; MinWidth = 560; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _name.Text = signature.Name; _name.IsReadOnly = !nameEditable;
        _name.ToolTip = "Beschreibender lokaler Name. Er erscheint nicht in der Nachricht.";
        _scope.Items.Add(new ComboBoxItem { Content = "Gemeinsam", Tag = null });
        foreach (var account in accounts)
            _scope.Items.Add(new ComboBoxItem { Content = account.DisplayName + " · " + account.Email, Tag = account.Id });
        _scope.SelectedItem = _scope.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, signature.AccountId)) ?? _scope.Items[0];
        _scope.IsEnabled = changeScope;
        _scope.ToolTip = "Für alle Konten oder nur das ausgewählte E-Mail-Konto verfügbar.";
        _format.ToolTip = "Nurtext oder formatiertes HTML für diese Signatur.";
        _plain.Text = signature.Text;
        _plain.Language = System.Windows.Markup.XmlLanguage.GetLanguage("de-DE");
        _plain.SpellCheck.IsEnabled = true;
        _rich.SpellCheckEnabled = true;
        _rich.Notice += (_, status) => _status.Text = status;
        if (signature.Document is {} doc) _rich.Load(doc);
        _format.SelectedIndex = signature.Document is null ? 0 : 1;
        _purpose.SelectedIndex = (int)signature.Purpose;
        _format.SelectionChanged += (_, _) => SwitchFormat();
        ApplyFormat();
        var root = new DockPanel { Margin = new(14) };
        var header = new StackPanel();
        header.Children.Add(ComposeUi.Text("Signatur", 21, true));
        header.Children.Add(ComposeUi.Field("Name", _name));
        header.Children.Add(ComposeUi.Field("Verfügbar für", _scope));
        header.Children.Add(ComposeUi.Field("Verwendung", _purpose));
        header.Children.Add(ComposeUi.Field("Format", _format));
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var footer = new StackPanel { Margin = new(0, 8, 0, 0) };
        footer.Children.Add(_status);
        var commands = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        commands.Children.Add(ComposeUi.Button("Vorschau …", "Die aus der Signatur erzeugte Nurtextfassung öffnen.", Preview));
        var cancel = ComposeUi.Button("Abbrechen", "Die Signatur mit dem bisherigen Inhalt belassen.");
        cancel.IsCancel = true;
        commands.Children.Add(cancel);
        var accept = ComposeUi.Button("Signatur übernehmen", "Die geprüfte Fassung übernehmen.", Accept, primary: true);
        commands.Children.Add(accept);
        footer.Children.Add(commands);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var body = new Grid();
        body.Children.Add(_plain); body.Children.Add(_rich);
        root.Children.Add(body); Content = root;
    }

    private void SwitchFormat()
    {
        if (_restoringFormat) return;
        try
        {
            if (_format.SelectedIndex == 1) _rich.Load(new(SafeMailHtml.PlainMarkup(_plain.Text), []));
            else
            {
                var content = _rich.Snapshot();
                if (MessageBox.Show(this, "Beim Wechsel zu Nurtext gehen Bilder, Tabellenlayout und Formatierungen verloren. Möchtest du wechseln?",
                        "Signaturformat ändern", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                { ResetFormat(1); return; }
                _plain.Text = content.PlainText;
            }
            ApplyFormat();
        }
        catch (InvalidDataException error) { _status.Text = error.Message; ResetFormat(1 - _format.SelectedIndex); }
    }

    private void ResetFormat(int index)
    {
        _restoringFormat = true;
        _format.SelectedIndex = index;
        _restoringFormat = false;
        ApplyFormat();
    }

    private void ApplyFormat()
    {
        _plain.Visibility = _format.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
        _rich.Visibility = _format.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Accept()
    {
        try
        {
            var rich = _format.SelectedIndex == 1 ? _rich.Snapshot() : null;
            Signature = MailSignatureFiles.Validate(Signature with { Name = _name.Text.Trim(),
                AccountId = _scope.IsEnabled ? (_scope.SelectedItem as ComboBoxItem)?.Tag as string : Signature.AccountId,
                Text = rich?.PlainText ?? _plain.Text, Document = rich?.Document, Purpose = (SignaturePurpose)_purpose.SelectedIndex });
            DialogResult = true;
        }
        catch (InvalidDataException error) { _status.Text = error.Message; }
    }

    private void Preview()
    {
        try
        {
            var text = _format.SelectedIndex == 1 ? _rich.Snapshot().PlainText : _plain.Text;
            var preview = ComposeUi.Dialog(this, "Signaturvorschau", 550, 370);
            preview.Content = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new(14),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            preview.ShowDialog();
        }
        catch (InvalidDataException error) { _status.Text = error.Message; }
    }
}
