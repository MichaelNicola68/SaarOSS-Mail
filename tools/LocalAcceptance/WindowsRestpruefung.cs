// Copyright (C) 2026 Michael Nicola · GPL-3.0-only
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

internal static class WindowsRestpruefung
{
    private static readonly string[] Groups =
    [
        "AccountPlatformChecks", "CredentialRecoveryChecks", "SmartProfileChecks",
        "TrashImapChecks", "WindowsContactChecks", "TlsEndpointChecks", "OpenPgpWindowsChecks"
    ];

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (!OperatingSystem.IsWindows() || Environment.Version != new Version(10, 0, 16))
        {
            Console.WriteLine("NICHT AUSGEFÜHRT | Die Windows-Prüfung benötigt die .NET-Laufzeit 10.0.16.");
            return 2;
        }

        var suite = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "TlsValidationChecks.dll"));
        if (args is ["--test-zugangsdaten-abbruch", _, _, _])
            return await Result(suite.EntryPoint!.Invoke(null, [args]));
        var checks = new MethodInfo[Groups.Length];
        for (var index = 0; index < Groups.Length; index++)
        {
            checks[index] = suite.GetType(Groups[index], throwOnError: true)!
                .GetMethod("RunAsync", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidDataException("Eine erwartete Gruppe der Windows-Sicherheitsprüfung fehlt.");
        }
        if (args is ["--nur-umgebung"])
        {
            Console.WriteLine("BESTANDEN | Laufzeit 10.0.16 und alle sieben Gruppen der Restprüfung gefunden.");
            return 0;
        }
        if (args.Length != 0) return 2;

        Console.WriteLine("Windows-Restprüfung · Laufzeit .NET " + Environment.Version);
        var failed = false;
        foreach (var check in checks)
        {
            Console.WriteLine("GRUPPE | " + check.DeclaringType!.Name);
            try
            {
                if (await Result(check.Invoke(null, null)) != 0) failed = true;
            }
            catch (Exception error)
            {
                var cause = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
                var detail = cause is System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
                    ? "Windows verweigert den Zugriff auf eine Ressource (Fehler 5)."
                    : $"{cause.GetType().Name}, Code 0x{cause.HResult:X8}.";
                Console.WriteLine("FEHLGESCHLAGEN | " + check.DeclaringType!.Name + " · " + detail);
                failed = true;
            }
        }
        return failed ? 1 : 0;
    }

    private static async Task<int> Result(object? value) => value switch
    {
        int exitCode => exitCode,
        Task<int> task => await task,
        _ => throw new InvalidDataException("Die Testgruppe liefert keinen gültigen Abschlusscode.")
    };
}
