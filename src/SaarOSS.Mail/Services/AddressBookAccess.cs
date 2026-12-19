// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

internal sealed class AddressBookAccess(ProtectedContactStore store)
{
    private readonly SemaphoreSlim _access = new(1, 1);
    public AddressBookDocument Current { get; private set; } = new();
    public ContactIndex Index { get; private set; } = new([]);
    public bool Unavailable { get; private set; }

    public async Task<AddressBookDocument> ReadAsync()
    {
        await _access.WaitAsync();
        try { return Use(await Task.Run(store.Load)); }
        catch (Exception) { Unavailable = true; throw; }
        finally { _access.Release(); }
    }

    public async Task<AddressBookDocument> SaveAsync(AddressBookDocument change)
    {
        await _access.WaitAsync();
        try { return Use(await Task.Run(() => store.Save(change))); }
        finally { _access.Release(); }
    }

    private AddressBookDocument Use(AddressBookDocument value)
    {
        if (Current.Revision != value.Revision || Unavailable) Index = new(value.Contacts);
        Current = value;
        Unavailable = false;
        return value;
    }
}

