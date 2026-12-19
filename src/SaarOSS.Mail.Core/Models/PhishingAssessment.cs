// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public enum PhishingStatus { NotChecked, Incomplete, NoLocalFindings, Attention, Multiple, Severe, Informational }

public sealed record PhishingFinding(string Title, string Reason, string Advice, string Unchecked)
{
    public SecurityFindingLevel Level { get; init; } = SecurityFindingLevel.Suspicion;
}

public sealed record PhishingAssessment(PhishingStatus Status, PhishingFinding[] Findings, string[] Limitations)
{
    public static PhishingAssessment NotChecked { get; } = new(PhishingStatus.NotChecked, [], []);

    public string Label => Status switch
    {
        PhishingStatus.Incomplete => "Prüfung unvollständig",
        PhishingStatus.NoLocalFindings => "Keine lokalen Auffälligkeiten erkannt",
        PhishingStatus.Attention => "Aufmerksamkeit erforderlich",
        PhishingStatus.Multiple => "Mehrere verdächtige Merkmale erkannt",
        PhishingStatus.Severe => "Schwerwiegende Auffälligkeiten erkannt",
        PhishingStatus.Informational => "Hinweise zur Nachricht",
        _ => "Nicht geprüft"
    };

    public string Symbol => Status is PhishingStatus.Attention or PhishingStatus.Multiple or PhishingStatus.Severe || Findings.Any(finding => finding.Level != SecurityFindingLevel.Information) ? "⚠" : "ⓘ";
    public string Detail => Findings.Length > 0 ? Findings[0].Title + " · Details öffnen"
        : Limitations.FirstOrDefault() ?? "Lokale Musterprüfung · keine Sicherheitsgarantie";
}
