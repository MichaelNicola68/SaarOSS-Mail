// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    internal sealed class ComposeRecipients
    {
        private const double FieldHeight = 32;
        private readonly CopyField _cc;
        private readonly CopyField _bcc;

        internal ComposeRecipients(ComboBox from, TextBox to, TextBox cc, TextBox bcc, TextBox subject, Button? addressBook = null)
        {
            from.MinHeight = FieldHeight;
            from.HorizontalAlignment = HorizontalAlignment.Stretch;
            foreach (var input in new[] { to, cc, bcc, subject })
            {
                input.MinHeight = FieldHeight;
                input.VerticalContentAlignment = VerticalAlignment.Center;
                ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Disabled);
                ScrollViewer.SetHorizontalScrollBarVisibility(input, ScrollBarVisibility.Hidden);
            }

            _cc = new("CC", "sichtbare Kopien", cc);
            _bcc = new("BCC", "verdeckte Kopien", bcc);
            var address = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 4, Children = { to, _cc.Toggle, _bcc.Toggle } };
            Grid.SetColumn(_cc.Toggle, 1);
            Grid.SetColumn(_bcc.Toggle, 2);
            if (addressBook is not null)
            {
                address.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                Grid.SetColumn(addressBook, 3);
                addressBook.MinHeight = FieldHeight;
                addressBook.Padding = new Thickness(7, 3);
                address.Children.Add(addressBook);
            }
            View = new StackPanel { Spacing = 3, Children =
            {
                Field("Von", from), Field("An", address), _cc.Row, _bcc.Row, Field("Betreff", subject)
            } };
        }

        internal Control View { get; }

        internal void ResetVisibility()
        {
            _cc.ResetVisibility();
            _bcc.ResetVisibility();
        }

        private sealed class CopyField
        {
            private readonly string _label, _description;
            private readonly TextBox _input;
            private bool HasRecipients => !string.IsNullOrWhiteSpace(_input.Text);

            internal CopyField(string label, string description, TextBox input)
            {
                _label = label;
                _description = description;
                _input = input;
                Row = Field(label, input);
                Toggle = Button(label + " +", "", () => Run(ToggleVisibility));
                Toggle.MinHeight = FieldHeight;
                Toggle.Padding = new Thickness(7, 3);
                input.TextChanged += (_, _) => Update();
                ResetVisibility();
            }

            internal Control Row { get; }
            internal Button Toggle { get; }

            internal void ResetVisibility()
            {
                Row.IsVisible = HasRecipients;
                Update();
            }

            private void ToggleVisibility()
            {
                if (HasRecipients) return;
                Row.IsVisible = !Row.IsVisible;
                Update();
                if (Row.IsVisible) _input.Focus();
            }

            private void Update()
            {
                var populated = HasRecipients;
                if (populated) Row.IsVisible = true;
                Toggle.Content = _label + (Row.IsVisible ? " −" : " +");
                Toggle.IsEnabled = !populated;
                var action = Row.IsVisible ? "ausblenden" : "anzeigen";
                Configure(Toggle, _label + " " + action, populated
                    ? $"Das Feld für {_description} enthält Adressen und bleibt sichtbar."
                    : $"Das Feld für {_description} {action}.");
            }
        }
    }
}
