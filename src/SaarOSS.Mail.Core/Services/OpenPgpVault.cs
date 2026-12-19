// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed record OpenPgpEntry(byte[] Public, byte[]? Private, string[] Confirmed, string[] Preferred, bool Disabled)
{
    [JsonIgnore] public OpenPgpKeyInfo Info => OpenPgpKeys.Describe(Public);
    [JsonIgnore] public OpenPgpKeyMaterial Material => new(Public, Private, Info);
}

public sealed record OpenPgpPlan(OpenPgpMode Mode, OpenPgpRecipient[] Recipients, OpenPgpEntry? Signer,
    string[] Fingerprints, string Revision);

public sealed class OpenPgpVault(string directory, ILocalDataProtector protector)
{
    public const string FileName = "openpgp.dat";
    private const int MaximumVaultBytes = 20 * 1024 * 1024;
    private const int MaximumEntries = 48;

    public string Revision => Access(entries => Digest(entries));
    public OpenPgpEntry[] List() => Access(entries => entries.OrderBy(item => item.Info.Fingerprint).ToArray());
    public OpenPgpIdentity[] VerificationKeys() => Access(entries => entries.Select(entry =>
        new OpenPgpIdentity(entry.Public, entry.Disabled ? [] : entry.Confirmed)).ToArray());

    public void Add(OpenPgpKeyMaterial material, char[]? privatePassphrase = null)
    {
        var parsed = OpenPgpKeys.Read(material.Private ?? material.Public);
        var publicData = OpenPgpKeys.Read(material.Public);
        if (parsed.Info.Fingerprint != publicData.Info.Fingerprint || parsed.Info.Fingerprint != material.Info.Fingerprint || publicData.Private is not null)
            throw new InvalidDataException("Der angezeigte Fingerabdruck passt nicht mehr zur Schlüsseldatei.");
        if (parsed.Private is not null)
            OpenPgpKeys.CheckPassphrase(parsed.Private, privatePassphrase ??
                throw new InvalidDataException("Bestätige die Passphrase des privaten Schlüssels."));
        Access(entries =>
        {
            var old = entries.FindIndex(item => item.Info.Fingerprint == parsed.Info.Fingerprint);
            if (old >= 0)
            {
                var existing = entries[old];
                if (existing.Private is not null || parsed.Private is null)
                    throw new InvalidDataException("Dieser Fingerabdruck ist bereits vorhanden. Vorhandene Schlüssel werden nicht überschrieben.");
                entries[old] = existing with { Private = parsed.Private };
            }
            else
            {
                if (entries.Count >= MaximumEntries) throw new InvalidDataException("Die lokale Ablage enthält bereits 48 Schlüssel.");
                entries.Add(new(publicData.Public, parsed.Private, [], [], false));
            }
            return true;
        }, write: true);
    }

    public void Confirm(string fingerprint, string address, string checkedFingerprint, bool preferred)
    {
        address = RequiredAddress(address);
        if (!string.Equals(fingerprint, checkedFingerprint.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der vollständig eingegebene Fingerabdruck stimmt nicht überein.");
        Access(entries =>
        {
            var index = Find(entries, fingerprint);
            var entry = entries[index];
            if (entry.Disabled || !(entry.Info.CanEncrypt || entry.Info.CanSign) || !OpenPgpKeys.HasIdentity(entry.Public, address))
                throw new InvalidDataException("Die Adresse ist in diesem verwendbaren Schlüssel nicht selbstbescheinigt.");
            entries[index] = entry with { Confirmed = AddAddress(entry.Confirmed, address) };
            if (preferred)
                for (var i = 0; i < entries.Count; i++)
                    entries[i] = entries[i] with { Preferred = i == index ? AddAddress(entries[i].Preferred, address) : RemoveAddress(entries[i].Preferred, address) };
            return true;
        }, write: true);
    }

    public void SetDisabled(string fingerprint, bool disabled) => Change(fingerprint, entry => entry with { Disabled = disabled });
    public void ApplyRevocation(string fingerprint, byte[] revocation) =>
        Change(fingerprint, entry => entry with { Public = OpenPgpKeys.ApplyRevocation(entry.Public, revocation) });
    public void ForgetConfirmation(string fingerprint, string address)
    {
        address = RequiredAddress(address);
        Change(fingerprint, entry => entry with { Confirmed = RemoveAddress(entry.Confirmed, address), Preferred = RemoveAddress(entry.Preferred, address) });
    }

    public void Remove(string fingerprint) => Access(entries =>
    {
        entries.RemoveAt(Find(entries, fingerprint));
        return true;
    }, write: true);

    public OpenPgpPlan Plan(OpenPgpMode mode, string sender, IEnumerable<string> recipients, bool hasBlindCopy)
    {
        if (!Enum.IsDefined(mode) || mode == OpenPgpMode.None) throw new InvalidDataException("Der OpenPGP-Modus ist ungültig.");
        var encrypt = mode is OpenPgpMode.Encrypt or OpenPgpMode.EncryptAndSign;
        var sign = mode is OpenPgpMode.Sign or OpenPgpMode.EncryptAndSign;
        if (encrypt && hasBlindCopy)
            throw new InvalidDataException("Verschlüsselter Versand mit BCC ist gesperrt, weil Schlüsselkennungen BCC-Empfänger offenlegen könnten.");
        return Access(entries =>
        {
            var fingerprints = new List<string>();
            var selected = new List<OpenPgpRecipient>();
            var own = Select(entries, sender, own: true, encrypt: encrypt, sign: sign);
            fingerprints.Add(own.Info.Fingerprint);
            if (encrypt)
            {
                if (!OpenPgpKeys.HasPrivateEncryptionKey(own.Material, sender))
                    throw new InvalidDataException("Der eigene private Schlüssel passt nicht zur Verschlüsselung der Gesendet-Kopie.");
                selected.Add(new(own.Public, sender));
                foreach (var address in recipients)
                {
                    var item = Select(entries, address, own: false, encrypt: true, sign: false);
                    fingerprints.Add(item.Info.Fingerprint);
                    selected.Add(new(item.Public, address));
                }
            }
            return new OpenPgpPlan(mode, [.. selected], sign ? own : null, [.. fingerprints.Distinct()], Digest(entries));
        });
    }

    private static OpenPgpEntry Select(List<OpenPgpEntry> entries, string address, bool own, bool encrypt, bool sign)
    {
        address = RequiredAddress(address);
        var known = entries.Where(entry => (own ? entry.Private is not null :
            entry.Confirmed.Contains(address, StringComparer.OrdinalIgnoreCase)) && OpenPgpKeys.HasIdentity(entry.Public, address)).ToArray();
        var preferred = known.Where(entry => entry.Preferred.Contains(address, StringComparer.OrdinalIgnoreCase)).ToArray();
        var choices = preferred.Length > 0 ? preferred : known;
        if (choices.Length != 1)
            throw new InvalidDataException(choices.Length > 1 ?
                $"Für {address} sind mehrere Schlüssel zugeordnet. Lege einen bevorzugten Schlüssel ausdrücklich fest." :
                own ? $"Für {address} fehlt ein eigener privater OpenPGP-Schlüssel." :
                $"Für {address} fehlt ein unabhängig bestätigter öffentlicher Schlüssel.");
        var selected = choices[0];
        var info = selected.Info;
        if (selected.Disabled || info.Revoked || encrypt && !info.CanEncrypt || sign && !info.CanSign)
            throw new InvalidDataException($"Der gewählte Schlüssel für {address} ist deaktiviert, widerrufen, abgelaufen oder für diesen Zweck ungeeignet.");
        return selected;
    }

    private void Change(string fingerprint, Func<OpenPgpEntry, OpenPgpEntry> change) => Access(entries =>
    {
        var index = Find(entries, fingerprint);
        entries[index] = change(entries[index]);
        return true;
    }, write: true);

    private T Access<T>(Func<List<OpenPgpEntry>, T> operation, bool write = false)
    {
        var path = Path.GetFullPath(Path.Combine(directory, FileName));
        using var mutex = new Mutex(false, "SaarOSS-Mail-OpenPGP-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path))));
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(4))) throw new IOException("Die Schlüsselablage wird gerade verwendet."); }
        catch (AbandonedMutexException) { }
        try
        {
            var entries = Load(path);
            var result = operation(entries);
            if (write)
            {
                var raw = JsonSerializer.SerializeToUtf8Bytes(entries);
                try
                {
                    var protectedBytes = protector.Protect(raw);
                    if (protectedBytes.Length > MaximumVaultBytes)
                        throw new InvalidDataException("Die Größenbegrenzung der Schlüsselablage wurde erreicht.");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    WriteAtomic(path, protectedBytes, overwrite: true);
                }
                finally { CryptographicOperations.ZeroMemory(raw); }
            }
            return result;
        }
        finally { mutex.ReleaseMutex(); }
    }

    private List<OpenPgpEntry> Load(string path)
    {
        if (!File.Exists(path)) return [];
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > MaximumVaultBytes)
            throw new InvalidDataException("Die lokale Schlüsselablage überschreitet ihre Größenbegrenzung.");
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        var plaintext = protector.Unprotect(data);
        try
        {
            var entries = JsonSerializer.Deserialize<List<OpenPgpEntry>>(plaintext);
            if (entries is null || entries.Count > MaximumEntries || entries.Any(entry => entry?.Public is not { Length: > 0 and <= OpenPgpKeys.MaximumKeyBytes } ||
                entry.Private?.Length > OpenPgpKeys.MaximumKeyBytes || entry.Confirmed is null || entry.Preferred is null))
                throw new InvalidDataException("Die Schlüsselablage enthält ungültige Einträge.");
            return entries;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static void WriteAtomic(string path, byte[] bytes, bool overwrite)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".unvollstaendig";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Digest(List<OpenPgpEntry> entries)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(entries);
        try { return Convert.ToHexString(SHA256.HashData(raw)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static int Find(List<OpenPgpEntry> entries, string fingerprint)
    {
        var index = entries.FindIndex(entry => entry.Info.Fingerprint == fingerprint);
        return index >= 0 ? index : throw new InvalidDataException("Der Schlüssel befindet sich nicht mehr in der Ablage.");
    }

    private static string[] AddAddress(string[] addresses, string address) =>
        addresses.Contains(address, StringComparer.OrdinalIgnoreCase) ? addresses : [.. addresses, address];
    private static string[] RemoveAddress(string[] addresses, string address) =>
        addresses.Where(item => !item.Equals(address, StringComparison.OrdinalIgnoreCase)).ToArray();
    private static string RequiredAddress(string address) => AddressBookRules.CanonicalEmail(address) ??
        throw new InvalidDataException("Gib eine gültige E-Mail-Adresse ein.");
}
