// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.IO;

namespace SaarOSS.Mail.Services;

public static class WindowsAntivirusStatus
{
    private const uint AntivirusProvider = 0x4;

    public static string Describe()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var avgCliFound = new[]
        {
            Path.Combine(programFiles, "AVG", "Antivirus", "ashCmd.exe"),
            Path.Combine(programFilesX86, "AVG", "Antivirus", "ashCmd.exe")
        }.Any(File.Exists);
        var avgNote = avgCliFound ? " AVG-Kommandozeilenprogramm gefunden; Installation und Datei-Präsenz bestätigen keinen aktiven Echtzeitschutz. Es wurde kein AVG-Scan gestartet." : "";
        try
        {
            var result = WscGetSecurityProviderHealth(AntivirusProvider, out var health);
            if (result != 0) return "Windows Security Center konnte den Virenschutzstatus nicht bereitstellen. Ein Scan wurde nicht bestätigt." + avgNote;
            var detail = health switch
            {
                0 => "Windows Security Center meldet keinen erkannten Virenschutzanbieter.",
                1 => "Windows Security Center meldet einen aktiven/gut bewerteten Virenschutzanbieter.",
                2 => "Windows Security Center meldet, dass der Virenschutzstatus nicht überwacht wird.",
                3 => "Windows Security Center meldet einen beeinträchtigten Virenschutzstatus.",
                4 => "Windows Security Center meldet einen vorübergehend ausgesetzten Virenschutzstatus.",
                _ => "Windows Security Center lieferte einen nicht bekannten Status."
            };
            return detail + " Diese Systemmeldung bestätigt keinen Scan dieses Anhangs." + avgNote;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        {
            return "Windows Security Center ist in dieser Sitzung nicht auslesbar. Ein Virenschutz- oder Scanergebnis wird nicht behauptet." + avgNote;
        }
    }

    [DllImport("wscapi.dll", ExactSpelling = true)]
    private static extern int WscGetSecurityProviderHealth(uint providers, out uint health);
}
