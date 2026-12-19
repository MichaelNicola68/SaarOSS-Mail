// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text.RegularExpressions;

namespace SaarOSS.Mail.Platform;

internal static class SaarOssUpdateVersion
{
    private enum Stage { Alpha, Beta, ReleaseCandidate, Final }

    private const string Number = @"(?:0|[1-9][0-9]{0,9})";
    private static readonly Regex Format = new(
        $@"\A(?<release>{Number}\.{Number}\.{Number})(?:-(?<stage>alpha|beta|rc)(?<sequence>{Number})(?:\.(?<revision>[1-9][0-9]{{0,9}}))?)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void Validate(string? value) => _ = Parse(value);

    internal static void EnsureNewer(string? offered, string? installed)
    {
        var target = Parse(offered);
        var current = Parse(installed);
        if (target.CompareTo(current) <= 0)
            throw new InvalidDataException("Nur eine neuere Programmversion darf installiert werden.");
        if (current.Stage == Stage.Final && target.Stage != Stage.Final)
            throw new InvalidDataException("Eine finale Programmversion wird über die reguläre Aktualisierung nicht durch eine Vorabversion ersetzt.");
    }

    private static (Version Release, Stage Stage, int Sequence, int Revision) Parse(string? value)
    {
        var match = value is { Length: > 0 and <= 64 } ? Format.Match(value) : Match.Empty;
        if (!match.Success)
            throw new InvalidDataException("Die SaarOSS-Versionskennung ist ungültig. Erwartet wird zum Beispiel 0.9.0-beta1 oder 1.0.0.");
        if (!Version.TryParse(match.Groups["release"].Value, out var release))
            throw new InvalidDataException("Die Versionsnummer ist zu groß.");

        var stage = match.Groups["stage"].Value switch
        {
            "alpha" => Stage.Alpha,
            "beta" => Stage.Beta,
            "rc" => Stage.ReleaseCandidate,
            _ => Stage.Final
        };
        var sequence = ReadNumber(match.Groups["sequence"]);
        var revision = ReadNumber(match.Groups["revision"]);
        return (release, stage, sequence, revision);
    }

    private static int ReadNumber(Group group)
    {
        if (!group.Success) return 0;
        if (int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;
        throw new InvalidDataException("Die Versionsnummer ist zu groß.");
    }
}
