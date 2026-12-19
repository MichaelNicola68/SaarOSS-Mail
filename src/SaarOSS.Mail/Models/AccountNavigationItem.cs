// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;

namespace SaarOSS.Mail.Models;

public sealed class AccountNavigationItem : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isActive;
    private string? _selectedFolder = "INBOX";

    public AccountNavigationItem(AccountConfig account)
    {
        Account = account;
        Folders.CollectionChanged += Folders_CollectionChanged;
    }

    public AccountConfig Account { get; private set; }
    private string _connectionIssue = "";
    public string StateLabel => Account.Paused ? "Pausiert" : _connectionIssue.Length > 0 ? "Verbindungsproblem" : "";
    public string HeaderHint => $"{Account.DisplayName} · {Account.Email}" + (StateLabel.Length == 0 ? "" : "\n" + StateLabel) +
        (_connectionIssue.Length == 0 ? "" : "\n" + _connectionIssue) + "\nKontoordner ein- oder ausklappen.";
    public string Accent => string.IsNullOrEmpty(Account.Color) ? "#B8C6D7" : Account.Color;

    public void UpdateAccount(AccountConfig account)
    {
        Account = account;
        foreach (var property in new[] { nameof(DisplayName), nameof(Email), nameof(Accent), nameof(StateLabel), nameof(HeaderHint) })
            PropertyChanged?.Invoke(this, new(property));
    }

    public void SetConnectionIssue(string detail)
    {
        _connectionIssue = detail;
        PropertyChanged?.Invoke(this, new(nameof(StateLabel)));
        PropertyChanged?.Invoke(this, new(nameof(HeaderHint)));
    }
    public ObservableCollection<FolderNavigationItem> Folders { get; } = new();
    public string DisplayName => Account.DisplayName;
    public string Email => Account.Email;
    public string UnreadCountLabel => Folders.Count == 0 || Folders.Any(folder => folder.UnreadCount is null)
        ? ""
        : Folders.Sum(folder => folder.UnreadCount ?? 0).ToString("N0");

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    public string? SelectedFolder
    {
        get => _selectedFolder;
        set => SetField(ref _selectedFolder, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Folders_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (FolderNavigationItem folder in e.OldItems) folder.PropertyChanged -= Folder_PropertyChanged;
        if (e.NewItems is not null)
            foreach (FolderNavigationItem folder in e.NewItems) folder.PropertyChanged += Folder_PropertyChanged;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCountLabel)));
    }

    private void Folder_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderNavigationItem.UnreadCountLabel))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCountLabel)));
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
