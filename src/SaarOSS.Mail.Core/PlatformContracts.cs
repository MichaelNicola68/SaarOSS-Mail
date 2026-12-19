// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Platform;

public sealed class AccountCredentialMissingException() : InvalidOperationException("Für dieses Konto fehlen geschützte Zugangsdaten. Bearbeite das Konto, um die Anmeldung einzurichten.");
public class ProtectedCredentialStoreException(string message) : InvalidOperationException(message);

public interface ICredentialStore
{
    void Save(string accountId, string username, string password);
    string Read(string accountId);
    void Delete(string accountId);
}

public interface IOAuthBrowser
{
    void Open(Uri address);
}

public interface ILocalDataProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

public interface IUserVerification
{
    Task<bool> IsAvailableAsync();
    Task<bool> VerifyAsync(nint ownerWindow, string message);
}
