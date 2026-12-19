// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record AccountCredentialReference(string AccountId, string Revision, AccountAuthentication Authentication)
{
    public static AccountCredentialReference Of(AccountConfig account) => new(account.Id, account.CredentialRevision, account.Authentication);
    public string Key() => string.IsNullOrEmpty(Revision) ? AccountId : AccountId + "/" + Revision;
}

public sealed record AccountCredentialChange(AccountCredentialReference New, AccountCredentialReference? Previous);

public interface IAccountCredentialJournal
{
    IDisposable Acquire();
    AccountCredentialChange? Read();
    void Stage(AccountCredentialChange change);
    void Complete();
}

