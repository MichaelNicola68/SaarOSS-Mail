// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Diagnostics;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Platform;

public sealed class DesktopProfile : IDisposable
{
    private const string ProductDirectory = "SaarOSS-Mail-Avalonia";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly FileStream _lease;

    public string Configuration { get; }
    public string Data { get; }
    public string Cache { get; }
    public string Runtime { get; }
    public string CredentialNamespace { get; }
    public string Diagnostics => Path.Combine(Data, "diagnose");
    public string Backups => Path.Combine(Data, "sicherungen");
    public static string KeyStoreStatus => OperatingSystem.IsLinux()
        ? "Kontozugänge benötigen einen verfügbaren und entsperrten Secret Service der Linux-Sitzung. Der Adapter benötigt libsecret."
        : "Avalonia speichert Kontozugänge getrennt im Windows-Anmeldeinformationsspeicher. Der Offline-Speicher verwendet einen Sitzungsschlüssel.";

    private DesktopProfile(string configuration, string data, string cache, string runtime, Guid? testId)
    {
        Configuration = configuration;
        Data = data;
        Cache = cache;
        Runtime = runtime;
        CredentialNamespace = testId is { } id ? "SaarOSS.Mail.Avalonia/Pruefung/" + id.ToString("N") : "SaarOSS.Mail.Avalonia";
        EnsurePrivateDirectory(configuration);
        EnsurePrivateDirectory(runtime);
        var leasePath = Path.Combine(configuration, "profil.lock");
        RefuseLink(leasePath);
        _lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static DesktopProfile Open(Guid? testId = null) => Open(testId, null);

    internal static DesktopProfile Open(Guid? testId, string? testRoot)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home)) throw new IOException("Der persönliche Speicherort konnte nicht bestimmt werden.");
        string configuration, data, cache, runtime;
        if (testId.HasValue && testRoot is not null)
            configuration = data = cache = runtime = Path.GetFullPath(testRoot);
        else if (OperatingSystem.IsLinux())
        {
            configuration = Xdg("XDG_CONFIG_HOME", home, ".config");
            data = Xdg("XDG_DATA_HOME", home, ".local/share");
            cache = Xdg("XDG_CACHE_HOME", home, ".cache");
            runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } candidate &&
                Path.IsPathFullyQualified(candidate) && Directory.Exists(candidate) &&
                File.GetUnixFileMode(candidate) == PrivateDirectory ? candidate : cache;
        }
        else if (OperatingSystem.IsWindows())
        {
            configuration = data = cache = runtime = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }
        else throw new PlatformNotSupportedException("Diese Ausgabe ist für Windows und Linux vorgesehen.");

        string AppPath(string root, string category)
        {
            if (!Path.IsPathFullyQualified(root)) throw new IOException("Ein Speicherort ist ungültig.");
            var application = Path.Combine(root, ProductDirectory);
            EnsurePrivateDirectory(application);
            return testId is { } id
                ? Path.Combine(application, "pruefprofile", id.ToString("N"), category)
                : Path.Combine(application, category);
        }

        return new(AppPath(configuration, "konfiguration"), AppPath(data, "daten"),
            AppPath(cache, "cache"), AppPath(runtime, "sitzungen"), testId);
    }

    public UiLayoutSettings LoadLayout()
    {
        var path = Path.Combine(Configuration, "ansicht.json");
        RefuseLink(path);
        if (!File.Exists(path)) return new();
        using var stream = File.OpenRead(path);
        if (stream.Length > 64 * 1024) throw new InvalidDataException("Die Ansichtseinstellungen sind zu groß.");
        return NormalizeDesktop(JsonSerializer.Deserialize<UiLayoutSettings>(stream) ?? new());
    }

    private static UiLayoutSettings NormalizeDesktop(UiLayoutSettings input)
    {
        var safe = input.Normalize();
        if (!OperatingSystem.IsWindows()) return safe;
        return safe with
        {
            WindowWidth = double.IsFinite(input.WindowWidth) ? Math.Clamp(input.WindowWidth, 930, 4000) : safe.WindowWidth,
            WindowHeight = double.IsFinite(input.WindowHeight) ? Math.Clamp(input.WindowHeight, 670, 3000) : safe.WindowHeight
        };
    }

    public void SaveLayout(UiLayoutSettings settings)
    {
        EnsurePrivateDirectory(Configuration);
        var path = Path.Combine(Configuration, "ansicht.json");
        RefuseLink(path);
        var temporary = Path.Combine(Configuration, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = CreatePrivateFile(temporary))
            {
                JsonSerializer.Serialize(stream, NormalizeDesktop(settings));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void RecordCrash(string version, Exception error)
    {
        try
        {
            EnsurePrivateDirectory(Diagnostics);
            var destination = Path.Combine(Diagnostics, "letzter-absturz.json");
            RefuseLink(destination);
            var temporary = Path.Combine(Diagnostics, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var frames = new StackTrace(error, false).GetFrames().Take(32)
                    .Select(frame => frame.GetMethod())
                    .Where(method => method?.DeclaringType?.Assembly.GetName().Name?.StartsWith("SaarOSS.Mail", StringComparison.Ordinal) == true)
                    .Select(method => method!.DeclaringType!.FullName + "." + method.Name)
                    .ToArray();
                using (var stream = CreatePrivateFile(temporary))
                {
                    JsonSerializer.Serialize(stream, new
                    {
                        ZeitpunktUtc = DateTimeOffset.UtcNow, Version = version, Fehlerklasse = error.GetType().FullName,
                        Fehlercode = error.HResult, Programmfunktionen = frames
                    });
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception)
        {
            // Ein nicht verfügbarer Diagnoseordner darf den eigentlichen Absturz nicht verdecken.
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    internal static void EnsurePrivateDirectory(string path)
    {
        path = Path.GetFullPath(path);
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            RefuseLink(directory.FullName);
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path, PrivateDirectory);
            if (File.GetUnixFileMode(path) != PrivateDirectory)
                throw new IOException("Ein SaarOSS-Verzeichnis ist nicht auf den eigenen Benutzer beschränkt.");
        }
        else Directory.CreateDirectory(path);
    }

    internal static void RefuseLink(string path)
    {
        if (new DirectoryInfo(path).LinkTarget is not null ||
            (File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Ein SaarOSS-Speicherort ist eine symbolische Verknüpfung oder Umleitung.");
    }

    private static string Xdg(string variable, string home, string fallback) =>
        Environment.GetEnvironmentVariable(variable) is { } value && Path.IsPathFullyQualified(value)
            ? Path.GetFullPath(value) : Path.Combine(home, fallback);

    public void Dispose() => _lease.Dispose();
}
