// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SaarOSS.Mail.Models;

internal sealed class ReplaceableCollection<T> : ObservableCollection<T>
{
    public void ReplaceWith(IReadOnlyList<T> items)
    {
        if (Count == items.Count && this.SequenceEqual(items)) return;
        CheckReentrancy();
        Items.Clear();
        foreach (var value in items) Items.Add(value);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

