// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public readonly record struct HighContrastColors(RgbColor Window, RgbColor Text, RgbColor Highlight);

public static class AppearancePalette
{
    public static Dictionary<string, RgbColor> Build(AppearanceMode mode, string accent, HighContrastColors? systemColors = null)
    {
        var dark = mode == AppearanceMode.Dark;
        var high = mode == AppearanceMode.HighContrast;
        var useWindows = high && systemColors.HasValue;
        var canvas = useWindows ? systemColors!.Value.Window : Hex(high ? "#000000" : dark ? "#141C25" : "#F3F6FB");
        var panel = useWindows ? canvas : Hex(high ? "#000000" : dark ? "#1D2835" : "#FFFFFF");
        var raised = useWindows ? canvas : Hex(high ? "#101010" : dark ? "#263646" : "#EEF3F8");
        var ink = useWindows ? systemColors!.Value.Text : Hex(high ? "#FFFFFF" : dark ? "#F0F5FC" : "#172B4D");
        var muted = Hex(high ? "#FFFFFF" : dark ? "#BACBE0" : "#52657B").WithContrast(4.5, panel, canvas, raised);
        var line = useWindows ? ink : Hex(high ? "#FFFFFF" : dark ? "#52687D" : "#DCE5EF");
        var edge = useWindows ? ink : Hex(high ? "#FFFFFF" : dark ? "#91A8BE" : "#75899E");
        var selected = useWindows ? systemColors!.Value.Highlight :
            Hex(high ? "#FFFF00" : dark ? "#9ACAFF" : accent).Blend(panel, 0.79);
        var primary = useWindows ? systemColors!.Value.Highlight : Hex(high ? "#FFFF00" : dark && accent == "#1769AA" ? "#8BC8FF" : accent);
        var onAccent = Hex("#FFFFFF").WithContrast(4.5, primary);
        var accentInk = primary.WithContrast(4.5, panel, canvas, raised);
        if (!high && !dark && accent != "#1769AA") selected = primary.Blend(panel, 0.82);
        var infoFill = useWindows ? panel : Hex(high ? "#0C1C37" : dark ? "#163246" : "#EAF3FC");
        var warnFill = useWindows ? panel : Hex(high ? "#221704" : dark ? "#3C2D1C" : "#FFF0DC");
        var dangerFill = useWindows ? panel : Hex(high ? "#310909" : dark ? "#432329" : "#FCE6E4");
        var goodFill = useWindows ? panel : Hex(high ? "#092713" : dark ? "#18382D" : "#E7F5ED");
        return new()
        {
            ["Canvas"] = canvas, ["Panel"] = panel, ["Raised"] = raised, ["Input"] = panel,
            ["Ink"] = ink, ["Muted"] = muted, ["Line"] = line, ["Edge"] = edge,
            ["Accent"] = primary, ["AccentInk"] = accentInk, ["OnAccent"] = onAccent, ["Selected"] = selected,
            ["OnSelected"] = ink.WithContrast(4.5, selected),
            ["Hover"] = raised, ["Pressed"] = selected, ["Disabled"] = raised, ["DisabledInk"] = muted,
            ["Focus"] = accentInk, ["Success"] = Semantic("#207E4E", "#A2EAC4", goodFill), ["SuccessFill"] = goodFill,
            ["Attention"] = Semantic("#763900", "#FFD29A", warnFill), ["AttentionFill"] = warnFill,
            ["Danger"] = Semantic("#93201E", "#FFBFC2", dangerFill), ["DangerFill"] = dangerFill,
            ["Info"] = Semantic("#294967", "#B6DBFF", infoFill), ["InfoFill"] = infoFill,
            ["Unknown"] = muted, ["ReadStar"] = Semantic("#825900", "#FFD261", panel),
            ["Unread"] = Semantic("#1769AA", "#92CDFF", panel)
        };
        RgbColor Semantic(string light, string bright, RgbColor fill) =>
            Hex(dark || high ? bright : light).WithContrast(4.5, panel, canvas, raised, fill);
    }

    private static RgbColor Hex(string value) => RgbColor.TryParse(value, out var color) ? color : new(23, 105, 170);

}
