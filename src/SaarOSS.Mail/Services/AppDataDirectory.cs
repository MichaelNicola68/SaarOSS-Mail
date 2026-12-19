// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Projektleitung: Michael Nicola | KI-Programmierassistenz: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace SaarOSS.Mail.Services;

/// <summary>Erlaubt ausdrücklich getrennte Datenordner für lokale Tests.</summary>
public static class AppDataDirectory
{
    public static string Root
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT");
            return string.IsNullOrWhiteSpace(configured)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : Path.GetFullPath(configured);
        }
    }
}
