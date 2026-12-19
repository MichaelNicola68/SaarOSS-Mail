// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed class AccountLogin(string? password = null, OAuthMailToken? token = null)
{
    public string? Password { get; } = password;
    public OAuthMailToken? Token { get; } = token;
}

public sealed class AccountChanges(ICredentialStore credentials, IOAuthTokenStore tokens, Func<string, Task>? deleteOAuth = null,
    IAccountCredentialJournal? journal = null)
{
    public static string CredentialKey(AccountConfig account) => AccountCredentialReference.Of(account).Key();

    public async Task RecoverAsync(Func<Task<IReadOnlyList<AccountConfig>>> load)
    {
        if (journal is null) return;
        using var exclusive = journal.Acquire();
        var pending = journal.Read();
        if (pending is null) { journal.Complete(); return; }
        var active = (await load()).SingleOrDefault(account => account.Id == pending.New.AccountId);
        var saved = active is not null && Matches(AccountCredentialReference.Of(active), pending.New);
        var obsolete = saved ? pending.Previous : pending.New;
        if (obsolete is not null) await DeleteCredentialAsync(obsolete);
        journal.Complete();
    }

    private static bool Matches(AccountCredentialReference first, AccountCredentialReference second) =>
        first.AccountId == second.AccountId && first.Authentication == second.Authentication &&
        (first.Revision ?? "") == (second.Revision ?? "");

    public async Task<AccountConfig[]> SaveAsync(IReadOnlyList<AccountConfig> accounts, AccountConfig edited, AccountLogin? login,
        Func<AccountConfig[], Task> persist, Action? cleanupFailed = null)
    {
        edited = edited.Copy();
        var previous = accounts.FirstOrDefault(item => item.Id == edited.Id);
        if (previous is not null && !previous.Email.Equals(edited.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Richte für eine andere Postfachadresse ein eigenes Konto ein. Entwürfe und Favoriten sind mit der bisherigen Adresse verbunden.");
        AccountManagement.Validate(edited);
        if (previous is null && accounts.Count >= AccountManagement.Limit)
            throw new InvalidOperationException("Das Kontenlimit ist erreicht.");
        if (AccountManagement.Duplicate(edited, accounts))
            throw new InvalidOperationException("Für diese E-Mail-Adresse ist bereits ein Konto eingerichtet.");
        if (previous is not null && login is null && !AccountManagement.SameLogin(previous, edited))
            throw new InvalidOperationException("Bestätige die Anmeldung an den neuen Servern, bevor du diese Änderung speicherst.");

        if (login is not null)
        {
            ValidateCredential(edited, login);
            edited.CredentialRevision = Guid.NewGuid().ToString("N");
        }
        else edited.CredentialRevision = previous?.CredentialRevision ?? "";

        var replacement = accounts.Select(item => item.Id == edited.Id ? edited :
            edited.DefaultSender && item.DefaultSender ? WithoutDefault(item) : item).ToList();
        if (previous is null) replacement.Add(edited);
        var final = replacement.ToArray();
        using var exclusive = login is not null ? journal?.Acquire() : null;
        var pending = login is not null ? new AccountCredentialChange(AccountCredentialReference.Of(edited),
            previous is null ? null : AccountCredentialReference.Of(previous)) : null;
        if (pending is not null) journal?.Stage(pending);
        try
        {
            if (login is not null) WriteCredential(edited, login);
            await persist(final);
        }
        catch
        {
            if (pending is not null && await TryDeleteAsync(pending.New, cleanupFailed)) journal?.Complete();
            throw;
        }
        if (pending is not null && (pending.Previous is null || await TryDeleteAsync(pending.Previous, cleanupFailed)))
        {
            try { journal?.Complete(); }
            catch (Exception) { cleanupFailed?.Invoke(); }
        }
        return final;
    }

    public async Task<AccountConfig[]> RemoveAsync(IReadOnlyList<AccountConfig> accounts, string id, Func<AccountConfig[], Task> persist)
    {
        var account = accounts.Single(item => item.Id == id);
        var remaining = accounts.Where(item => item.Id != id).ToArray();
        await persist(remaining);
        try { await DeleteCredentialAsync(AccountCredentialReference.Of(account)); }
        catch
        {
            await persist(accounts.ToArray());
            throw;
        }
        return remaining;
    }

    private static AccountConfig WithoutDefault(AccountConfig account)
    {
        var copy = account.Copy();
        copy.DefaultSender = false;
        return copy;
    }

    private static void ValidateCredential(AccountConfig account, AccountLogin login)
    {
        if (account.Authentication == AccountAuthentication.OAuth ? login.Token is null :
            string.IsNullOrWhiteSpace(login.Password))
            throw new InvalidOperationException("Es fehlen passende Zugangsdaten für die gewählte Anmeldung.");
    }

    private void WriteCredential(AccountConfig account, AccountLogin login)
    {
        var key = CredentialKey(account);
        if (account.Authentication == AccountAuthentication.OAuth) tokens.Save(key, login.Token!);
        else credentials.Save(key, account.Email, login.Password!);
    }

    private async Task DeleteCredentialAsync(AccountCredentialReference account)
    {
        var key = account.Key();
        if (account.Authentication == AccountAuthentication.OAuth)
        {
            if (deleteOAuth is null) tokens.Delete(key);
            else await deleteOAuth(key);
        }
        else credentials.Delete(key);
    }

    private async Task<bool> TryDeleteAsync(AccountCredentialReference account, Action? cleanupFailed)
    {
        try { await DeleteCredentialAsync(account); return true; }
        catch (Exception) { cleanupFailed?.Invoke(); return false; }
    }
}

