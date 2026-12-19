// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SaarOSS.Mail.Models;

public enum AppearanceMode { Light, Dark, System, HighContrast }
public enum MessageDensity { Existing, Compact, Comfortable, Large }
public enum ToolbarAppearance { Existing, TextAndIcons, Icons, Compact }
public enum MessageColumn { Status, Account, Sender, Subject, Date, Size, Attachment, Flag, Recipient, Folder }
public readonly record struct SystemAppearance(bool Dark, bool HighContrast);

public interface ISystemAppearanceSource
{
    SystemAppearance Current { get; }
    event EventHandler? Changed;
}

[JsonConverter(typeof(AppearanceSettingsConverter))]
public sealed record AppearanceSettings
{
    public AppearanceMode Mode { get; init; }
    public string Accent { get; init; } = "#1769AA";
    public string? Font { get; init; }
    public int InterfaceSize { get; init; } = 13;
    public int NavigationSize { get; init; } = 12;
    public int ListSize { get; init; }
    public int ReaderSize { get; init; } = 13;
    public MessageDensity Density { get; init; }
    public int RowHeight { get; init; }
    public ToolbarAppearance Toolbar { get; init; }
    // Null visibility retains the existing per-folder/default visibility.
    public Dictionary<MessageColumn, bool> Visibility { get; init; } = [];

    public AppearanceMode Resolve(SystemAppearance system) => Mode == AppearanceMode.System
        ? system.HighContrast ? AppearanceMode.HighContrast : system.Dark ? AppearanceMode.Dark : AppearanceMode.Light
        : Mode;

    public AppearanceSettings Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : AppearanceMode.Light,
        Accent = RgbColor.TryParse(Accent, out var accent) ? accent.ToString() : "#1769AA",
        Font = Font is { Length: > 0 and <= 100 } name && !name.Any(char.IsControl) ? name.Trim() : null,
        InterfaceSize = InRange(InterfaceSize, 13, 11, 17),
        NavigationSize = InRange(NavigationSize, 12, 10, 18),
        ListSize = InRange(ListSize, 0, 10, 20),
        ReaderSize = InRange(ReaderSize, 13, 11, 22),
        Density = Enum.IsDefined(Density) ? Density : MessageDensity.Existing,
        RowHeight = InRange(RowHeight, 0, 24, 72),
        Toolbar = Enum.IsDefined(Toolbar) ? Toolbar : ToolbarAppearance.Existing,
        Visibility = (Visibility ?? []).Where(pair => Enum.IsDefined(pair.Key)).ToDictionary()
    };

    private static int InRange(int value, int fallback, int low, int high) =>
        value >= low && value <= high ? value : fallback;
}

public sealed record MessageColumnLayout(MessageColumn Column, int DisplayIndex, double? Width);

public readonly record struct RgbColor(byte Red, byte Green, byte Blue)
{
    public static bool TryParse(string? value, out RgbColor color)
    {
        color = default;
        if (value is not { Length: 7 } || value[0] != '#' ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)) return false;
        color = new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public override string ToString() => $"#{Red:X2}{Green:X2}{Blue:X2}";

    public double ContrastWith(RgbColor other)
    {
        var first = Luminance();
        var second = other.Luminance();
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    public RgbColor WithContrast(double minimum, params RgbColor[] backgrounds)
    {
        var original = this;
        if (backgrounds.All(back => original.ContrastWith(back) >= minimum)) return original;
        var dark = new RgbColor(0, 0, 0);
        var light = new RgbColor(255, 255, 255);
        var target = backgrounds.Min(dark.ContrastWith) >= backgrounds.Min(light.ContrastWith) ? dark : light;
        for (var index = 1; index < 20; index++)
        {
            var candidate = Blend(target, index / 20d);
            if (backgrounds.All(back => candidate.ContrastWith(back) >= minimum)) return candidate;
        }
        return target;
    }

    public RgbColor Blend(RgbColor other, double amount) => new(
        (byte)Math.Round(Red + (other.Red - Red) * amount),
        (byte)Math.Round(Green + (other.Green - Green) * amount),
        (byte)Math.Round(Blue + (other.Blue - Blue) * amount));

    private double Luminance() => 0.2126 * Linear(Red) + 0.7152 * Linear(Green) + 0.0722 * Linear(Blue);
    private static double Linear(byte value) => value / 255d is var channel && channel <= 0.04045
        ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}

public sealed class AppearanceSettingsConverter : JsonConverter<AppearanceSettings>
{
    // A damaged appearance value must not erase the rest of ui-settings.json.
    public override AppearanceSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement is not { ValueKind: JsonValueKind.Object } root) return new();
        var visibility = new Dictionary<MessageColumn, bool>();
        if (root.TryGetProperty(nameof(AppearanceSettings.Visibility), out var columns) && columns.ValueKind == JsonValueKind.Object)
            foreach (var column in columns.EnumerateObject())
                if (Enum.TryParse<MessageColumn>(column.Name, out var key) && Enum.IsDefined(key) &&
                    column.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    visibility[key] = column.Value.GetBoolean();
        return new AppearanceSettings
        {
            Mode = (AppearanceMode)Number(nameof(AppearanceSettings.Mode), 0),
            Accent = Text(nameof(AppearanceSettings.Accent)) ?? "#1769AA",
            Font = Text(nameof(AppearanceSettings.Font)),
            InterfaceSize = Number(nameof(AppearanceSettings.InterfaceSize), 13),
            NavigationSize = Number(nameof(AppearanceSettings.NavigationSize), 12),
            ListSize = Number(nameof(AppearanceSettings.ListSize), 0),
            ReaderSize = Number(nameof(AppearanceSettings.ReaderSize), 13),
            Density = (MessageDensity)Number(nameof(AppearanceSettings.Density), 0),
            RowHeight = Number(nameof(AppearanceSettings.RowHeight), 0),
            Toolbar = (ToolbarAppearance)Number(nameof(AppearanceSettings.Toolbar), 0),
            Visibility = visibility
        }.Normalize();
        int Number(string name, int fallback) => root.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : fallback;
        string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public override void Write(Utf8JsonWriter writer, AppearanceSettings value, JsonSerializerOptions options)
    {
        var settings = value.Normalize();
        JsonSerializer.Serialize(writer, new
        {
            Mode = (int)settings.Mode, settings.Accent, settings.Font, settings.InterfaceSize, settings.NavigationSize,
            settings.ListSize, settings.ReaderSize, Density = (int)settings.Density, settings.RowHeight,
            Toolbar = (int)settings.Toolbar, settings.Visibility
        }, options);
    }
}
