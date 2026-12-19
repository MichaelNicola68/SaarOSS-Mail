// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only
// This program is distributed under the GNU GPL version 3. See the repository LICENSE file.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Models;

public sealed class MailSummary : INotifyPropertyChanged
{
    private bool _isRead;
    private bool _isFlagged;
    private bool _isBatchSelected;

    public string AccountId { get; set; } = "";
    public string FolderPath { get; set; } = "INBOX";
    private string _accountName = "", _accountColor = "";
    public string AccountName
    {
        get => _accountName;
        set { if (_accountName != value) { _accountName = value; OnPropertyChanged(); } }
    }
    public string AccountColor
    {
        get => _accountColor;
        set { if (_accountColor != value) { _accountColor = value; OnPropertyChanged(); OnPropertyChanged(nameof(AccountAccent)); } }
    }
    public string AccountAccent => AccountManagement.Colors.ContainsKey(AccountColor ?? "") && !string.IsNullOrEmpty(AccountColor)
        ? AccountColor : "#B8C6D7";
    public uint Uid { get; set; }
    public uint UidValidity { get; set; }
    public MessageIdentity Identity => new(new(AccountId, FolderPath, UidValidity), Uid);
    public bool IsBatchSelected
    {
        get => _isBatchSelected;
        set
        {
            if (_isBatchSelected == value) return;
            _isBatchSelected = value;
            OnPropertyChanged();
        }
    }
    public string Sender { get; set; } = "";
    public string SenderAddress { get; set; } = "";
    public string Recipients { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string[]? LiveTo { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string[]? LiveCc { get; set; }
    public string Subject { get; set; } = "(Ohne Betreff)";
    public DateTimeOffset Date { get; set; }
    public long Size { get; set; }
    public string[] AttachmentNames { get; set; } = [];
    public MailAttachmentInfo[] Attachments { get; set; } = [];
    public bool? OpenPgpMimeEncrypted { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OpenPgpMimeSigned { get; set; }
    public bool? OverviewConfirmed { get; set; }
    public bool HasAttachments => AttachmentNames.Length > 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public string OfflineLabel { get; set; } = "";

    public bool IsRead
    {
        get => _isRead;
        set { _isRead = value; OnPropertyChanged(); OnPropertyChanged(nameof(FontWeight)); }
    }

    public bool IsFlagged
    {
        get => _isFlagged;
        set { _isFlagged = value; OnPropertyChanged(); }
    }

    public string DateLabel => Date == DateTimeOffset.MinValue ? "Datum unbekannt" : Date.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string SizeLabel => Size < 1024 ? $"{Size} B" : Size < 1024 * 1024 ? $"{Size / 1024d:0.#} KB" : $"{Size / (1024d * 1024):0.##} MB";
    public string FontWeight => IsRead ? "Normal" : "Bold";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
