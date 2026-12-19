// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Runtime.CompilerServices;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Models;

public sealed class FolderNavigationItem(string path, MailboxRole role = MailboxRole.Protected, bool selectable = true,
    bool allowsChildren = false) : INotifyPropertyChanged
{
    private int? _unreadCount;

    public string Path { get; } = path;
    public MailboxRole Role { get; } = role;
    public bool Selectable { get; } = selectable;
    public bool AllowsChildren { get; } = allowsChildren;
    public string RoleLabel => Role switch
    {
        MailboxRole.Inbox => "Posteingang", MailboxRole.Archive => "Archiv", MailboxRole.Spam => "Spam",
        MailboxRole.Trash => "Papierkorb", MailboxRole.Sent => "Gesendet", MailboxRole.Drafts => "Entwürfe",
        MailboxRole.Custom => "Benutzerdefinierter Ordner", _ => "Geschützter Ordner"
    };
    public string Name => Role is not (MailboxRole.Custom or MailboxRole.Protected) ? RoleLabel :
        Path.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "Posteingang" :
        new[] { "Trash", "Deleted", "Deleted Items", "Papierkorb" }.Contains(Path, StringComparer.OrdinalIgnoreCase) ? "Papierkorb" : Path;
    public string Hint => Name == Path ? Name : $"{Name} · Serverordner {Path}";
    public string Symbol => Role switch
    {
        MailboxRole.Inbox => "↓", MailboxRole.Sent => "↗", MailboxRole.Drafts => "✎", MailboxRole.Archive => "▣",
        MailboxRole.Spam => "⚠", MailboxRole.Trash => "⌫", _ => "▱"
    };
    public string UnreadCountLabel => UnreadCount is > 0 ? UnreadCount.Value.ToString("N0") : "";

    public int? UnreadCount
    {
        get => _unreadCount;
        set
        {
            if (_unreadCount == value) return;
            _unreadCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UnreadCountLabel));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
