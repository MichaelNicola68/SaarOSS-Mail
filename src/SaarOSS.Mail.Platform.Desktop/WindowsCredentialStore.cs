// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only
// This program is distributed under the GNU GPL version 3. See the repository LICENSE file.

using System.Runtime.InteropServices;
using System.Text;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

/// <summary>Stores secrets in Windows Credential Manager. The JSON account file never contains passwords.</summary>
public sealed class WindowsCredentialStore(string product = "SaarOSS.Mail") : ICredentialStore
{
    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential userCredential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credentialPtr);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);

    private string Target(string accountId) => $"{product}/{accountId}";

    public void Save(string accountId, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Das Kennwort darf nicht leer sein.");
        var bytes = Encoding.Unicode.GetBytes(password + "\0");
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Type = Generic,
                TargetName = Target(accountId),
                UserName = username,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = PersistLocalMachine
            };
            if (!CredWrite(ref credential, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows konnte die Zugangsdaten nicht speichern.");
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            var clear = new byte[bytes.Length];
            Marshal.Copy(clear, 0, blob, clear.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public string Read(string accountId)
    {
        if (!CredRead(Target(accountId), Generic, 0, out var pointer))
        {
            var code = Marshal.GetLastWin32Error();
            if (code == 1168) throw new AccountCredentialMissingException();
            throw new System.ComponentModel.Win32Exception(code, "Windows konnte den geschützten Zugangseintrag nicht lesen.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            try { return Encoding.Unicode.GetString(bytes).TrimEnd('\0'); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        finally { CredFree(pointer); }
    }

    public void Delete(string accountId)
    {
        if (!CredDelete(Target(accountId), Generic, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1168) throw new System.ComponentModel.Win32Exception(error, "Die Zugangsdaten konnten nicht entfernt werden.");
        }
    }
}
