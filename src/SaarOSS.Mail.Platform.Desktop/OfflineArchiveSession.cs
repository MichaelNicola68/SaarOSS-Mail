// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Platform;

public interface IOfflineArchiveView : IDisposable
{
    OfflineMailStore Store { get; }
}

public sealed class OfflineArchiveSession : IOfflineArchiveView
{
    private readonly string _directory;
    private readonly SessionKey _key = new();
    public OfflineMailStore Store { get; }

    public OfflineArchiveSession(DesktopProfile profile)
    {
        _directory = Path.Combine(profile.Runtime, Guid.NewGuid().ToString("N"));
        DesktopProfile.EnsurePrivateDirectory(_directory);
        Store = new OfflineMailStore(Path.Combine(_directory, "archiv"), _key);
    }

    public OfflineBackupPreview Inspect(string path, char[] password, CancellationToken token) =>
        OfflineMailStore.InspectBackup(path, password, _directory, token);

    public void Open(string path, char[] password, OfflineBackupPreview preview, CancellationToken token) =>
        Store.RestoreBackup(path, password, preview, token);

    public void Dispose()
    {
        _key.Dispose();
        var archive = Path.Combine(_directory, "archiv");
        if (Directory.Exists(archive))
        {
            foreach (var name in new[] { "offline.db", "offline.db-shm", "offline.db-wal", "offline.db-journal", "offline-key.dat" })
                File.Delete(Path.Combine(archive, name));
            Directory.Delete(archive);
        }
        Directory.Delete(_directory);
    }

    // The local key file contains only a random reference. The data key remains in this process.
    private sealed class SessionKey : ILocalDataProtector, IDisposable
    {
        private readonly byte[] _reference = RandomNumberGenerator.GetBytes(32);
        private byte[]? _secret;
        private bool _disposed;

        public byte[] Protect(byte[] plaintext)
        {
            if (_disposed || _secret is not null || plaintext.Length != 32)
                throw new CryptographicException("Der Offline-Sitzungsschlüssel kann nicht eingerichtet werden.");
            _secret = (byte[])plaintext.Clone();
            return (byte[])_reference.Clone();
        }

        public byte[] Unprotect(byte[] ciphertext)
        {
            if (_disposed || _secret is null || !CryptographicOperations.FixedTimeEquals(_reference, ciphertext))
                throw new CryptographicException("Der Offline-Sitzungsschlüssel ist nicht verfügbar.");
            return (byte[])_secret.Clone();
        }

        public void Dispose()
        {
            _disposed = true;
            if (_secret is not null) CryptographicOperations.ZeroMemory(_secret);
            CryptographicOperations.ZeroMemory(_reference);
        }
    }
}
