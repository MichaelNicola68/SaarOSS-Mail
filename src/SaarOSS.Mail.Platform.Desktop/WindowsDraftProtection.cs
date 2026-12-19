// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed class WindowsDraftProtection : ILocalDataProtector
{
    public byte[] Protect(byte[] plaintext) => Transform(plaintext, protect: true);
    public byte[] Unprotect(byte[] ciphertext) => Transform(ciphertext, protect: false);
    private const int NoUi = 1;
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public IntPtr Pointer; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var output = new DataBlob();
        try
        {
            var input = new DataBlob { Length = bytes.Length, Pointer = handle.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out output);
            if (!ok) throw new CryptographicException("Windows konnte die geschützten Daten nicht verarbeiten.");
            var result = new byte[output.Length];
            Marshal.Copy(output.Pointer, result, 0, output.Length);
            return result;
        }
        finally
        {
            handle.Free();
            if (output.Pointer != IntPtr.Zero)
            {
                if (!protect)
                {
                    var zero = new byte[4096];
                    for (var offset = 0; offset < output.Length; offset += zero.Length)
                        Marshal.Copy(zero, 0, IntPtr.Add(output.Pointer, offset), Math.Min(zero.Length, output.Length - offset));
                }
                LocalFree(output.Pointer);
            }
        }
    }
}
