// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.IO;

namespace SaarOSS.Mail.Services;

/// <summary>Delegates an explicitly saved file to Windows Attachment Manager without opening it.</summary>
public static class WindowsAttachmentManager
{
    private static readonly Guid ClientId = new("BB9A0C0D-3D80-4B44-8BB3-CA3CB8B03C19");

    public static string MarkAndRequestWindowsHandling(string path)
    {
        object? instance = null;
        try
        {
            instance = new AttachmentServices();
            var service = (IAttachmentExecuteNative)instance;
            Check(service.SetClientGuid(ClientId));
            Check(service.SetClientTitle("SaarOSS Mail – Anhang-Wächter"));
            Check(service.SetLocalPath(path));
            Check(service.Save());
            var marked = EnsureMarkOfWeb(path);
            return marked
                ? "Windows Attachment Manager hat die Datei übernommen und die Windows-Herkunftskennzeichnung ist vorhanden. Ein konkretes Virenscan-Ergebnis wird nicht zurückgemeldet und daher nicht behauptet."
                : "Windows Attachment Manager hat die Datei übernommen. Die Herkunftskennzeichnung konnte nicht verifiziert werden; ein Virenscan-Ergebnis wird nicht behauptet.";
        }
        catch (Exception)
        {
            try
            {
                var marked = EnsureMarkOfWeb(path);
                return marked
                    ? "Windows Attachment Manager war nicht verfügbar. Die Windows-Herkunftskennzeichnung wurde gesetzt; ein Virenscan wurde nicht bestätigt."
                    : "Windows Attachment Manager war nicht verfügbar und die Herkunftskennzeichnung konnte nicht gesetzt werden. Ein Virenscan wurde nicht bestätigt.";
            }
            catch
            {
                return "Windows Attachment Manager war nicht verfügbar und die Herkunftskennzeichnung konnte nicht gesetzt werden. Ein Virenscan wurde nicht bestätigt.";
            }
        }
        finally
        {
            if (instance is not null && Marshal.IsComObject(instance))
                try { Marshal.FinalReleaseComObject(instance); } catch { }
        }
    }

    private static bool EnsureMarkOfWeb(string path)
    {
        var streamPath = path + ":Zone.Identifier";
        if (File.Exists(streamPath)) return true;
        using var stream = new FileStream(streamPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        writer.Write("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=about:internet\r\n");
        writer.Flush();
        return File.Exists(streamPath);
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    [ComImport, Guid("73db1241-1e85-4581-8e4f-a81e1d0f8c57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttachmentExecuteNative
    {
        [PreserveSig] int SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        [PreserveSig] int SetClientGuid(in Guid clientGuid);
        [PreserveSig] int SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        [PreserveSig] int SetSource([MarshalAs(UnmanagedType.LPWStr)] string source);
        [PreserveSig] int SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string referrer);
        [PreserveSig] int Save();
    }

    [ComImport, Guid("4125DD96-E03A-4103-8F70-E0597D803B9C"), ClassInterface(ClassInterfaceType.None)]
    private class AttachmentServices { }
}
