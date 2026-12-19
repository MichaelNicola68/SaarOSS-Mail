// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SaarOSS.Mail.Services;

internal static class LocalGermanSpelling
{
    private const int TextLimit = 32_000;
    private const int ResultLimit = 80;
    private const string Unavailable = "Für Deutsch ist auf diesem Gerät kein lokales Wörterbuch verfügbar.";

    internal static string Check(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Es gibt noch keinen Text zu prüfen.";
        var sample = text[..Math.Min(text.Length, TextLimit)];
        string[]? words = null;
        try
        {
            if (OperatingSystem.IsWindows()) words = CheckWindows(sample);
            else if (OperatingSystem.IsLinux()) words = CheckLinuxAsync(sample).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is COMException or InvalidCastException or IOException or
            System.ComponentModel.Win32Exception or OperationCanceledException or NotSupportedException)
        {
            return "Die lokale Rechtschreibprüfung ist momentan nicht verfügbar. Prüfe, ob ein deutsches Wörterbuch installiert ist.";
        }
        if (words is null) return Unavailable;
        var footer = text.Length > TextLimit ? "\n\nGeprüft wurden die ersten 32.000 Zeichen." : "";
        return (words.Length == 0 ? "Das lokale Wörterbuch hat keine auffälligen Wörter gemeldet." :
            "Bitte prüfe diese Wörter. Eigennamen und Fachbegriffe können korrekt sein.\n\n" + string.Join("\n", words.Take(ResultLimit))) + footer;
    }

    private static async Task<string[]?> CheckLinuxAsync(string text)
    {
        const string executable = "/usr/bin/hunspell";
        if (!File.Exists(executable)) return null;
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true
        };
        foreach (var argument in new[] { "-d", "de_DE", "-i", "UTF-8", "-l" }) info.ArgumentList.Add(argument);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var process = Process.Start(info);
        if (process is null) return null;
        try
        {
            var results = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardInput.WriteAsync(text.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            await errors;
            return process.ExitCode != 0 ? null : (await results).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(ResultLimit).ToArray();
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    [SupportedOSPlatform("windows")]
    private static string[]? CheckWindows(string text)
    {
        var type = Type.GetTypeFromCLSID(new Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"));
        if (type is null || Activator.CreateInstance(type) is not ISpellCheckerFactory factory) return null;
        try
        {
            factory.IsSupported("de-DE", out var supported);
            if (!supported) return null;
            factory.Create("de-DE", out var checker);
            if (checker == 0) return null;
            try
            {
                Marshal.ThrowExceptionForHR(Method<CheckText>(checker, 4)(checker, text, out var results));
                if (results == 0) return null;
                try
                {
                    var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var next = Method<NextError>(results, 3);
                    for (var index = 0; index < 600 && words.Count < ResultLimit; index++)
                    {
                        var status = next(results, out var error);
                        Marshal.ThrowExceptionForHR(status);
                        if (status != 0 || error == 0) break;
                        try
                        {
                            Marshal.ThrowExceptionForHR(Method<ErrorValue>(error, 3)(error, out var offset));
                            Marshal.ThrowExceptionForHR(Method<ErrorValue>(error, 4)(error, out var length));
                            if (offset >= 0 && length > 0 && offset <= text.Length - length)
                                words.Add(text.Substring(offset, length));
                        }
                        finally { Marshal.Release(error); }
                    }
                    return [.. words];
                }
                finally { Marshal.Release(results); }
            }
            finally { Marshal.Release(checker); }
        }
        finally { Marshal.FinalReleaseComObject(factory); }
    }

    private static T Method<T>(nint instance, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CheckText(nint instance, [MarshalAs(UnmanagedType.LPWStr)] string text, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NextError(nint instance, out nint error);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ErrorValue(nint instance, out int value);

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellCheckerFactory
    {
        void GetLanguages(out nint languages);
        void IsSupported([MarshalAs(UnmanagedType.LPWStr)] string language, [MarshalAs(UnmanagedType.Bool)] out bool supported);
        void Create([MarshalAs(UnmanagedType.LPWStr)] string language, out nint checker);
    }
}
