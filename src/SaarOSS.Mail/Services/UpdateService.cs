// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

/// <summary>
/// Prüft signierte Update-Manifeste über HTTPS und lädt nur Pakete mit passender SHA-256-Prüfsumme.
/// Die Signatur wird mit dem projektspezifischen öffentlichen RSA-Schlüssel geprüft.
/// </summary>
public sealed class UpdateService
{
    private const int MaxManifestBytes = 256 * 1024;
    private const long MaxPackageBytes = 600L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = CreateClient();
    private readonly string _stateDirectory = Path.Combine(
        AppDataDirectory.Root, "SaarOSS Mail", "updates");
    private string SettingsPath => Path.Combine(_stateDirectory, "update-settings.json");
    private string PublicKeyPath => Path.Combine(AppContext.BaseDirectory, "UpdatePublicKey.pem");

    public string CurrentVersion => typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false
        });
        client.Timeout = TimeSpan.FromSeconds(35);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SaarOSS-Mail-UpdateClient/0.1");
        return client;
    }

    public async Task<string> LoadFeedUrlAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(SettingsPath)) return "";
            await using var stream = File.OpenRead(SettingsPath);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.TryGetProperty("manifestUrl", out var url) ? url.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    public async Task SaveFeedUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(url)) ValidateHttpsUrl(url);
        Directory.CreateDirectory(_stateDirectory);
        var temp = SettingsPath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(new { manifestUrl = url.Trim() }, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        File.Move(temp, SettingsPath, true);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(string manifestUrl, CancellationToken cancellationToken = default)
    {
        OfflineNetwork.RequireOnline();
        ValidateHttpsUrl(manifestUrl);
        if (!File.Exists(PublicKeyPath))
            throw new InvalidOperationException("Der Signaturschlüssel für Veröffentlichungen ist noch nicht eingerichtet. Der Projektverantwortliche muss zuerst tools/New-ReleaseSigningKey.ps1 ausführen und die Anwendung mit dem öffentlichen Schlüssel neu veröffentlichen.");

        var manifestUri = new Uri(manifestUrl);
        var manifestBytes = await DownloadBoundedAsync(manifestUri, MaxManifestBytes, cancellationToken);
        var signatureUri = new Uri(manifestUri.AbsoluteUri + ".sig");
        var signatureBytes = await DownloadBoundedAsync(signatureUri, 16 * 1024, cancellationToken);
        var signatureText = System.Text.Encoding.UTF8.GetString(signatureBytes).Trim();
        var signature = Convert.FromBase64String(signatureText);

        using (var rsa = RSA.Create())
        {
            rsa.ImportFromPem(await File.ReadAllTextAsync(PublicKeyPath, cancellationToken));
            if (!rsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new CryptographicException("Die digitale Signatur der Programmaktualisierung ist ungültig. Die Installation wurde blockiert.");
        }

        var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestBytes, JsonOptions)
            ?? throw new InvalidDataException("Die Beschreibungsdatei der Programmaktualisierung ist leer oder ungültig.");
        if (!Version.TryParse(manifest.Version, out var remoteVersion) || !Version.TryParse(CurrentVersion, out var currentVersion))
            throw new InvalidDataException("Die Beschreibungsdatei enthält keine gültige Versionsnummer.");
        if (!Version.TryParse(manifest.MinimumVersion, out var minimumVersion))
            throw new InvalidDataException("Die erforderliche Mindestversion in der Beschreibungsdatei ist ungültig.");
        if (!Regex.IsMatch(manifest.PackageSha256, "^[A-Fa-f0-9]{64}$"))
            throw new InvalidDataException("Die SHA-256-Prüfsumme des Programmpakets fehlt oder ist ungültig.");
        ValidateHttpsUrl(manifest.PackageUrl);
        if ((manifest.ReleaseNotes ?? string.Empty).Length > 20_000) throw new InvalidDataException("Die Versionshinweise sind ungewöhnlich groß.");
        if (minimumVersion > currentVersion)
            throw new InvalidOperationException($"Dieses Update setzt mindestens Version {manifest.MinimumVersion} voraus. Installiert ist {CurrentVersion}.");
        var versionDirectory = Path.Combine(_stateDirectory, SanitizeVersion(manifest.Version));
        Directory.CreateDirectory(versionDirectory);
        await File.WriteAllBytesAsync(Path.Combine(versionDirectory, "update-manifest.json"), manifestBytes, cancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(versionDirectory, "update-manifest.json.sig"), signatureBytes, cancellationToken);

        if (remoteVersion <= currentVersion)
            return new UpdateCheckResult(false, $"SaarOSS Mail ist aktuell (Version {CurrentVersion}).");

        return new UpdateCheckResult(true, $"Version {manifest.Version} ist verfügbar.", manifest);
    }

    public async Task<string> DownloadAndStageAsync(UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        OfflineNetwork.RequireOnline();
        ValidateHttpsUrl(manifest.PackageUrl);
        if (!Regex.IsMatch(manifest.PackageSha256, "^[A-Fa-f0-9]{64}$"))
            throw new InvalidDataException("Die Paket-Prüfsumme ist ungültig.");
        Directory.CreateDirectory(_stateDirectory);
        var versionDirectory = Path.Combine(_stateDirectory, SanitizeVersion(manifest.Version));
        Directory.CreateDirectory(versionDirectory);
        var packagePath = Path.Combine(versionDirectory, "SaarOSS-Mail-update.zip");
        var uri = new Uri(manifest.PackageUrl);
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Der Update-Server hat eine nicht sichere Weiterleitung versucht. Die Anfrage wurde blockiert.");
        if (response.Content.Headers.ContentLength is > MaxPackageBytes)
            throw new InvalidDataException("Das Programmpaket überschreitet die maximal erlaubte Größe von 600 MiB.");

        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(packagePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxPackageBytes) throw new InvalidDataException("Das Programmpaket ist größer als 600 MiB.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }
        }
        catch
        {
            try { if (File.Exists(packagePath)) File.Delete(packagePath); } catch { }
            throw;
        }

        await using var packageStream = File.OpenRead(packagePath);
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(packageStream, cancellationToken));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash), Convert.FromHexString(manifest.PackageSha256)))
        {
            File.Delete(packagePath);
            throw new CryptographicException("Die SHA-256-Prüfsumme stimmt nicht überein. Das Programmpaket wurde verworfen.");
        }
        return packagePath;
    }

    public ProcessStartInfo CreateUpdaterStartInfo(string packagePath, UpdateManifest manifest, int processId)
    {
        var updaterPath = Path.Combine(AppContext.BaseDirectory, "SaarOSS.Mail.Updater.exe");
        if (!File.Exists(updaterPath))
            throw new FileNotFoundException("Der Update-Helfer fehlt. Die Datei SaarOSS.Mail.Updater.exe muss neben SaarOSS.Mail.exe liegen.", updaterPath);
        var versionDirectory = Path.Combine(_stateDirectory, SanitizeVersion(manifest.Version));
        var manifestPath = Path.Combine(versionDirectory, "update-manifest.json");
        var signaturePath = Path.Combine(versionDirectory, "update-manifest.json.sig");
        if (!File.Exists(manifestPath) || !File.Exists(signaturePath))
            throw new FileNotFoundException("Das zuvor geprüfte signierte Update-Manifest fehlt. Bitte die Update-Prüfung erneut ausführen.");

        var startInfo = new ProcessStartInfo(updaterPath) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        startInfo.ArgumentList.Add("--install-update");
        startInfo.ArgumentList.Add(Path.GetFullPath(packagePath));
        startInfo.ArgumentList.Add("--manifest");
        startInfo.ArgumentList.Add(manifestPath);
        startInfo.ArgumentList.Add("--signature");
        startInfo.ArgumentList.Add(signaturePath);
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return startInfo;
    }

    private static async Task<byte[]> DownloadBoundedAsync(Uri uri, int maximumBytes, CancellationToken cancellationToken)
    {
        OfflineNetwork.RequireOnline();
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Der Update-Server hat eine nicht sichere Weiterleitung versucht. Die Anfrage wurde blockiert.");
        if (response.Content.Headers.ContentLength is long length && length > maximumBytes)
            throw new InvalidDataException($"Die Datei {uri.AbsolutePath} überschreitet die erlaubte Größe.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memory.Length + read > maximumBytes) throw new InvalidDataException("Die heruntergeladene Datei ist zu groß.");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static void ValidateHttpsUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Für Update-Adressen ist eine gültige HTTPS-URL ohne Zugangsdaten erforderlich.");
    }

    private static string SanitizeVersion(string value) => Regex.Replace(value, "[^0-9A-Za-z._-]", "_");
}
