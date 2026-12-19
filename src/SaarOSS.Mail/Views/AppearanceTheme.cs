// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

public enum TypographyArea { Interface, Navigation, List, Reader, Editor }

internal sealed class WindowsAppearanceSource : ISystemAppearanceSource, IDisposable
{
    public WindowsAppearanceSource()
    {
        SystemEvents.UserPreferenceChanged += OnPreference;
        SystemParameters.StaticPropertyChanged += OnParameter;
    }

    public SystemAppearance Current
    {
        get
        {
            try
            {
                var mode = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                return new(mode is 0, SystemParameters.HighContrast);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            {
                return new(false, SystemParameters.HighContrast);
            }
        }
    }

    public event EventHandler? Changed;
    private void OnPreference(object sender, UserPreferenceChangedEventArgs args) => Changed?.Invoke(this, EventArgs.Empty);
    private void OnParameter(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast)) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnPreference;
        SystemParameters.StaticPropertyChanged -= OnParameter;
    }
}

public static class AppearanceTheme
{
    private static readonly Dictionary<string, SolidColorBrush> BrushesByRole = [];
    private static readonly Dictionary<string, ColorSlot> Colors = [];
    private static readonly TypographySlots Typography = new();
    private static readonly SystemBrushResources NativeResources = new();
    private static WindowsAppearanceSource? _windows;
    private static AppearanceMode _mode;
    public static AppearanceSettings Current { get; private set; } = new();
    internal static AppearanceMode EffectiveMode => _mode;

    public static readonly DependencyProperty AreaProperty = DependencyProperty.RegisterAttached("Area", typeof(TypographyArea),
        typeof(AppearanceTheme), new FrameworkPropertyMetadata(TypographyArea.Interface, FrameworkPropertyMetadataOptions.Inherits));

    public static void SetArea(DependencyObject target, TypographyArea value) => target.SetValue(AreaProperty, value);

    public static void Initialize(Application app)
    {
        _windows = new();
        _windows.Changed += OnSystemChanged;
        app.Resources.MergedDictionaries.Add(NativeResources);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnElementLoaded));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded));
        Apply(new());
    }

    public static void Stop()
    {
        if (_windows is null) return;
        _windows.Changed -= OnSystemChanged;
        _windows.Dispose();
        _windows = null;
    }

    private static void OnSystemChanged(object? sender, EventArgs args) =>
        Application.Current?.Dispatcher.BeginInvoke(() => Apply(Current));

    public static SolidColorBrush Brush(string role)
    {
        if (BrushesByRole.TryGetValue(role, out var brush)) return brush;
        var color = new ColorSlot();
        // A live binding keeps WPF from freezing the shared brush inside a style.
        brush = new SolidColorBrush();
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new Binding(nameof(ColorSlot.Value)) { Source = color, Mode = BindingMode.OneWay });
        Colors.Add(role, color);
        BrushesByRole.Add(role, brush);
        return brush;
    }

    public static IEnumerable<string> InstalledFonts() =>
        Fonts.SystemFontFamilies.Select(family => family.Source).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase);

    public static void Apply(AppearanceSettings settings)
    {
        Current = settings.Normalize();
        var system = _windows?.Current ?? default;
        _mode = Current.Resolve(system);
        var palette = BuildPalette(_mode, Current.Accent, system.HighContrast);
        foreach (var (role, color) in palette)
        {
            var brush = Brush(role);
            Colors[role].Value = Color.FromRgb(color.Red, color.Green, color.Blue);
            var key = "Saar" + role;
            if (!Application.Current.Resources.Contains(key)) Application.Current.Resources[key] = brush;
        }
        NativeResources.Apply(_mode);
        Typography.Update(Current);
        foreach (Window window in Application.Current.Windows) ApplyCaption(window);
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Window window || !ReferenceEquals(args.Source, window)) return;
        if (window.ReadLocalValue(Control.BackgroundProperty) == DependencyProperty.UnsetValue)
            window.SetResourceReference(Control.BackgroundProperty, "SaarCanvas");
        if (window.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue)
            window.SetResourceReference(Control.ForegroundProperty, "SaarInk");
        BindingOperations.SetBinding(window, Control.FontFamilyProperty, new Binding(nameof(TypographySlots.Font)) { Source = Typography, Mode = BindingMode.OneWay });
        if (window.ReadLocalValue(Control.FontSizeProperty) == DependencyProperty.UnsetValue)
            SetBaseSize(window, 13);
        ConstrainWindow(window);
        window.DpiChanged -= OnWindowDpiChanged;
        window.DpiChanged += OnWindowDpiChanged;
        ApplyCaption(window);
    }

    private static void OnWindowDpiChanged(object sender, DpiChangedEventArgs args)
    {
        var window = (Window)sender;
        window.Dispatcher.BeginInvoke(() => ConstrainWindow(window));
    }

    private static void ConstrainWindow(Window window)
    {
        if (window.WindowState != WindowState.Normal) return;
        var (width, height) = AvailableSize(window);
        window.MinWidth = Math.Min(window.MinWidth, width);
        window.MinHeight = Math.Min(window.MinHeight, height);
        if (window.Width > width) window.Width = width;
        if (window.Height > height) window.Height = height;
    }

    internal static (double Width, double Height) AvailableSize(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return (SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        var dpi = VisualTreeHelper.GetDpi(window);
        return ((info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Screen; public NativeRect Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private static void OnElementLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not (Control or TextBlock) || !ReferenceEquals(sender, args.Source)) return;
        var element = (FrameworkElement)sender;
        if (element.ReadLocalValue(TextElement.FontSizeProperty) is double size &&
            (TypographyArea)element.GetValue(AreaProperty) != TypographyArea.Editor)
            SetBaseSize(element, size);
    }

    public static void SetBaseSize(FrameworkElement element, double size)
    {
        var sizes = new MultiBinding { Converter = new SizeConverter(size), Mode = BindingMode.OneWay };
        sizes.Bindings.Add(new Binding(nameof(TypographySlots.Sizes)) { Source = Typography });
        sizes.Bindings.Add(new Binding { Path = new PropertyPath("(0)", AreaProperty), RelativeSource = RelativeSource.Self });
        BindingOperations.SetBinding(element, TextElement.FontSizeProperty, sizes);
    }

    private static void ApplyCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var dark = _mode == AppearanceMode.Dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);

    internal static Dictionary<string, RgbColor> BuildPalette(AppearanceMode mode, string accent, bool systemContrast = false) =>
        AppearancePalette.Build(mode, accent, systemContrast
            ? new HighContrastColors(Rgb(SystemColors.WindowColor), Rgb(SystemColors.WindowTextColor), Rgb(SystemColors.HighlightColor))
            : null);

    private static RgbColor Rgb(Color color) => new(color.R, color.G, color.B);


    private sealed class ColorSlot : INotifyPropertyChanged
    {
        private Color _value;
        public Color Value
        {
            get => _value;
            set { if (_value != value) { _value = value; PropertyChanged?.Invoke(this, new(nameof(Value))); } }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class TypographySlots : INotifyPropertyChanged
    {
        public FontFamily Font { get; private set; } = new("Segoe UI, Arial, sans-serif");
        public (int Interface, int Navigation, int List, int Reader) Sizes { get; private set; } = (13, 12, 0, 13);
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Update(AppearanceSettings settings)
        {
            var sizes = (settings.InterfaceSize, settings.NavigationSize, settings.ListSize, settings.ReaderSize);
            if (Sizes != sizes) { Sizes = sizes; PropertyChanged?.Invoke(this, new(nameof(Sizes))); }
            var name = settings.Font is { } stored
                ? InstalledFonts().FirstOrDefault(font => font.Equals(stored, StringComparison.CurrentCultureIgnoreCase))
                : null;
            var source = name is null ? "Segoe UI, Arial, sans-serif" : name + ", Segoe UI, Arial, sans-serif";
            if (Font.Source == source) return;
            Font = new(source);
            PropertyChanged?.Invoke(this, new(nameof(Font)));
        }
    }

    private sealed class SizeConverter(double size) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (values[0] is not ValueTuple<int, int, int, int> sizes) return size;
            return values[1] switch
            {
                TypographyArea.Navigation => size * sizes.Item2 / 12d,
                TypographyArea.List => size,
                TypographyArea.Reader => size * sizes.Item4 / 13d,
                TypographyArea.Editor => size,
                _ => size * sizes.Item1 / 13d
            };
        }
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }

    private sealed class SystemBrushResources : ResourceDictionary
    {
        private AppearanceMode? _lastMode;
        public void Apply(AppearanceMode mode)
        {
            if (_lastMode == mode) return;
            _lastMode = mode;
            if (mode == AppearanceMode.Light) { if (Count > 0) Clear(); return; }
            AddRole("Panel", SystemColors.WindowBrushKey, SystemColors.MenuBrushKey, SystemColors.InfoBrushKey);
            AddRole("Ink", SystemColors.WindowTextBrushKey, SystemColors.ControlTextBrushKey, SystemColors.MenuTextBrushKey, SystemColors.InfoTextBrushKey);
            AddRole("Raised", SystemColors.ControlBrushKey, SystemColors.ControlLightBrushKey, SystemColors.ControlLightLightBrushKey);
            AddRole("Edge", SystemColors.ControlDarkBrushKey, SystemColors.ControlDarkDarkBrushKey, SystemColors.ActiveBorderBrushKey);
            AddRole("Selected", SystemColors.HighlightBrushKey, SystemColors.InactiveSelectionHighlightBrushKey);
            AddRole("OnSelected", SystemColors.HighlightTextBrushKey, SystemColors.InactiveSelectionHighlightTextBrushKey);
            AddRole("Muted", SystemColors.GrayTextBrushKey);
            AddRole("AccentInk", SystemColors.HotTrackBrushKey);
        }

        private void AddRole(string role, params ResourceKey[] keys)
        {
            foreach (var key in keys)
                this[key] = Brush(role);
        }
    }
}
