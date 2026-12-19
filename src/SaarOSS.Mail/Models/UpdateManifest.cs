// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

/// <summary>Signiertes Release-Manifest. Die Signatur liegt als Base64 in einer separaten .sig-Datei.</summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = "";
    public string MinimumVersion { get; set; } = "0.0.0";
    public string PackageUrl { get; set; } = "";
    public string PackageSha256 { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
}

public sealed record UpdateCheckResult(bool UpdateAvailable, string Message, UpdateManifest? Manifest = null);
