// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public sealed record UiLayoutSettings
{
    public string ReaderPosition { get; init; } = "Bottom";
    public string ViewMode { get; init; } = "Table";
    public bool ProtectionFileExpanded { get; init; }
    public double NavigationWidth { get; init; } = 270;
    public double RightListRatio { get; init; } = 1.2;
    public double RightReaderRatio { get; init; } = 1.0;
    public double BottomListRatio { get; init; } = 0.62;
    public double BottomReaderRatio { get; init; } = 0.38;
    public double WindowWidth { get; init; } = 1550;
    public double WindowHeight { get; init; } = 900;
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public bool ShowAccountColumn { get; init; }
    public double AccountColumnWidth { get; init; } = 128;
    public double[] MessageColumnWidths { get; init; } = [54, 125, 260, 126, 76, 56, 60];
    public AppearanceSettings Appearance { get; init; } = new();
    public MessageColumnLayout[] TableColumns { get; init; } = [];

    public UiLayoutSettings Normalize()
    {
        var columns = MessageColumnWidths is { Length: 7 }
            ? MessageColumnWidths.Select(width => double.IsFinite(width) ? Math.Clamp(width, 44, 1000) : 100).ToArray()
            : [54d, 125d, 260d, 126d, 76d, 56d, 60d];
        return this with
        {
            ReaderPosition = ReaderPosition is "Right" or "Bottom" or "Hidden" ? ReaderPosition : "Bottom",
            ViewMode = ViewMode is "Normal" or "Compact" or "Table" ? ViewMode : "Table",
            NavigationWidth = ClampFinite(NavigationWidth, 270, 210, 480),
            RightListRatio = ClampFinite(RightListRatio, 1.2, 0.55, 3.5),
            RightReaderRatio = ClampFinite(RightReaderRatio, 1.0, 0.55, 3.5),
            BottomListRatio = ClampFinite(BottomListRatio, 0.62, 0.35, 3.5),
            BottomReaderRatio = ClampFinite(BottomReaderRatio, 0.38, 0.35, 3.5),
            WindowWidth = ClampFinite(WindowWidth, 1550, 1200, 4000),
            WindowHeight = ClampFinite(WindowHeight, 900, 700, 3000),
            AccountColumnWidth = ClampFinite(AccountColumnWidth, 128, 104, 600),
            MessageColumnWidths = columns,
            Appearance = (Appearance ?? new()).Normalize(),
            TableColumns = (TableColumns ?? []).Where(column => column is not null && Enum.IsDefined(column.Column))
                .DistinctBy(column => column.Column).Where(column => column.DisplayIndex is >= 1 and <= 10)
                .Select(column => column with { Width = column.Width is double width && double.IsFinite(width)
                    ? Math.Clamp(width, 44, 1000) : null }).ToArray()
        };
    }

    private static double ClampFinite(double value, double fallback, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
