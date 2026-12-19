// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class NuGetPruefer
{
    private const string Source = "https://data.nuget.org/v3/index.json";
    private const int MaxJsonBytes = 64 * 1024 * 1024;
    private const string ResourceType = "VulnerabilityInfo/6.7.0";
    private static readonly Regex PackageId = new(@"\A[a-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant);

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args is ["--selbsttest", var testParser]) return await SelfTest(testParser);
        if (args is not [var inventory, var parser] || !File.Exists(parser)) return 2;
        try
        {
            var versioning = new NuGetRanges(parser);
            var packages = File.ReadLines(inventory).Select(row =>
            {
                var fields = row.Split('\t');
                if (fields.Length != 2 || !Regex.IsMatch(fields[0], @"\A[A-Za-z0-9._-]{1,128}\z") ||
                    !Regex.IsMatch(fields[1], @"\A[A-Za-z0-9.+-]{1,128}\z")) throw new InvalidDataException();
                return (Id: fields[0], Version: fields[1], Parsed: versioning.ParseVersion(fields[1]));
            }).ToArray();
            if (packages.Length == 0 || packages.DistinctBy(package =>
                (package.Id.ToLowerInvariant(), package.Version.ToLowerInvariant())).Count() != packages.Length)
                throw new InvalidDataException();
            var byId = packages.ToLookup(package => package.Id.ToLowerInvariant(), StringComparer.Ordinal);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false,
                CheckCertificateRevocationList = true,
                UseCookies = false
            });
            client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip, br, deflate");
            var token = timeout.Token;
            var phase = "Dienstindex";
            try
            {
                using var service = await Fetch(client, Source, token);
                var endpoint = service.RootElement.GetProperty("resources").EnumerateArray().Single(node =>
                    node.GetProperty("@type").GetString() == ResourceType);
                phase = "Index der Sicherheitsmeldungen";
                using var directory = await Fetch(client, endpoint.GetProperty("@id").GetString()!, token);
                var pages = ReadPageIndex(directory.RootElement);
                RequireOfficialLayers(pages);
                var observations = new HashSet<(string Id, string Version, int Severity, string Url)>();
                foreach (var page in pages)
                {
                    phase = $"Sicherheitsmeldungen {page.Name}";
                    using var data = await Fetch(client, page.Url, token, advisoryPage: true);
                    var isUpdate = IsOfficialUpdate(page);
                    var count = 0;
                    foreach (var (id, severity, url, versionRange) in ReadAdvisories(data.RootElement, isUpdate))
                    {
                        count++;
                        var range = versioning.ParseRange(versionRange);
                        foreach (var package in byId[id])
                        {
                            if (!versioning.Satisfies(range, package.Parsed)) continue;
                            var shownUrl = Regex.IsMatch(url, @"\Ahttps://[a-zA-Z0-9./_#%+-]{1,500}\z")
                                ? url : "Hinweis im offiziellen NuGet-Datenbestand";
                            observations.Add((package.Id, package.Version, severity, shownUrl));
                        }
                    }
                    if (page.Name == "base" && count == 0)
                        throw new InvalidDataException("Das offizielle Basisblatt enthält keine Sicherheitsmeldungen.");
                    var form = data.RootElement.ValueKind == JsonValueKind.Array ? "JSON-Liste" : "JSON-Objekt";
                    Console.WriteLine($"Datenblatt {page.Name}: {form}, {count} Meldungen.");
                }
                Console.WriteLine($"NuGet.org live: {packages.Length} Paketversionen, {pages.Length} Datenblätter, {observations.Count} Treffer.");
                foreach (var item in observations.OrderByDescending(row => row.Severity).ThenBy(row => row.Id))
                {
                    var severity = new[] { "niedrig", "mittel", "hoch", "kritisch" }[item.Severity];
                    Console.WriteLine($"Bekannte Schwachstelle: {item.Id} {item.Version} · {severity} · {item.Url}");
                }
                return observations.Count == 0 ? 0 : 1;
            }
            catch (Exception error)
            {
                var detail = error switch
                {
                    InvalidDataException => error.Message,
                    HttpRequestException request => request.HttpRequestError switch
                    {
                        HttpRequestError.NameResolutionError => "Die Namensauflösung für eine offizielle NuGet-Adresse ist fehlgeschlagen.",
                        HttpRequestError.SecureConnectionError => "Die TLS-Verbindung konnte nicht sicher aufgebaut werden.",
                        _ => "Die HTTPS-Verbindung wurde unterbrochen oder abgelehnt."
                    },
                    OperationCanceledException => "Die Ausführungsfrist für den vollständigen Live-Abruf ist abgelaufen.",
                    _ => "Die JSON-Datenstruktur oder eine NuGet-Versionsangabe ist ungültig."
                };
                Console.WriteLine($"NuGet-Abruf unvollständig · {phase} · {detail}");
                return 3;
            }
        }
        catch (Exception error)
        {
            Console.WriteLine($"NuGet-Prüfer konnte den Paketbestand oder Versionsparser nicht lesen · {error.GetType().Name}.");
            return 2;
        }
    }

    private static Uri OfficialUrl(string? raw, bool advisoryPage)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.Host is not ("api.nuget.org" or "data.nuget.org") || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0 ||
            !(url.AbsolutePath.StartsWith("/v3/", StringComparison.Ordinal) ||
              (advisoryPage && url.AbsolutePath.StartsWith("/v3-vulnerabilities/", StringComparison.Ordinal))))
            throw new InvalidDataException("Der JSON-Index verweist auf eine unerwartete NuGet-HTTPS-Adresse.");
        return url;
    }

    private static (string Name, string Url)[] ReadPageIndex(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is < 1 or > 16)
            throw new InvalidDataException("Der Sicherheitsindex muss eine Liste mit 1 bis 16 Datenblättern sein.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var urls = new HashSet<Uri>();
        return root.EnumerateArray().Select(page =>
        {
            var name = page.GetProperty("@name").GetString() ?? "";
            var url = OfficialUrl(page.GetProperty("@id").GetString(), advisoryPage: true);
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,32}\z") || !names.Add(name) || !urls.Add(url) ||
                !page.GetProperty("@updated").TryGetDateTimeOffset(out _))
                throw new InvalidDataException("Der Sicherheitsindex enthält doppelte oder ungültige Datenblattangaben.");
            return (name, url.AbsoluteUri);
        }).ToArray();
    }

    private static bool IsOfficialUpdate((string Name, string Url) page) =>
        page.Name == "update" && new Uri(page.Url).AbsolutePath.EndsWith("/vulnerability.update.json", StringComparison.Ordinal);

    private static void RequireOfficialLayers((string Name, string Url)[] pages)
    {
        if (!pages.Any(page => page.Name == "base") || !pages.Any(IsOfficialUpdate))
            throw new InvalidDataException("Im offiziellen Sicherheitsindex fehlt die Basis oder das Aktualisierungsblatt.");
    }

    private static IEnumerable<(string Id, int Severity, string Url, string Versions)> ReadAdvisories(
        JsonElement root, bool allowEmptyUpdateObject = false)
    {
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0) yield break;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Erwartet werden ein JSON-Objekt mit Paketmeldungen oder eine leere JSON-Liste.");
        if (!root.EnumerateObject().Any())
        {
            if (allowEmptyUpdateObject) yield break;
            throw new InvalidDataException("Ein leeres JSON-Objekt ist nur für das offizielle Aktualisierungsblatt zulässig.");
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in root.EnumerateObject())
        {
            if (!PackageId.IsMatch(entry.Name) || !ids.Add(entry.Name) ||
                entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() == 0)
                throw new InvalidDataException("Das Datenblatt enthält einen ungültigen oder doppelten Paketeintrag.");
            foreach (var advisory in entry.Value.EnumerateArray())
            {
                var severity = advisory.GetProperty("severity").GetInt32();
                var url = advisory.GetProperty("url").GetString();
                var range = advisory.GetProperty("versions").GetString();
                if (severity is < 0 or > 3 || !Uri.TryCreate(url, UriKind.Absolute, out var link) ||
                    link.Scheme is not ("https" or "http") || string.IsNullOrWhiteSpace(range))
                    throw new InvalidDataException("Eine Meldung enthält keinen gültigen Schweregrad, Link oder Versionsbereich.");
                yield return (entry.Name, severity, url!, range);
            }
        }
    }

    private static async Task<JsonDocument> Fetch(HttpClient client, string raw, CancellationToken token,
        bool advisoryPage = false)
    {
        using var response = await client.GetAsync(OfficialUrl(raw, advisoryPage),
            HttpCompletionOption.ResponseHeadersRead, token);
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var encodings = response.Content.Headers.ContentEncoding.Select(value => value.ToLowerInvariant()).ToArray();
        var encoding = encodings.Length == 1 ? encodings[0] : "";
        var encodingLabel = encodings.Length == 0 ? "ohne" :
            encoding is "identity" or "gzip" or "br" or "deflate" ? encoding : "unbekannt oder mehrfach";
        var mimeLabel = mime is "application/json" or "text/html" or "text/plain" or "application/octet-stream"
            ? mime : "fehlend oder unbekannt";
        var description = $"HTTP {(int)response.StatusCode}, Inhaltstyp {mimeLabel}, Komprimierung {encodingLabel}";
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException($"{description}. Erwartet wird eine vollständige Antwort mit HTTP 200.");
        if (mime is not (null or "application/json" or "text/plain" or "application/octet-stream") &&
            !mime.EndsWith("+json", StringComparison.Ordinal))
            throw new InvalidDataException($"{description}. NuGet lieferte keinen unterstützten JSON-Inhaltstyp.");
        if (encodingLabel == "unbekannt oder mehrfach")
            throw new InvalidDataException($"{description}. Die Antwort kann nicht verlässlich entpackt werden.");
        await using var network = await response.Content.ReadAsStreamAsync(token);
        await using var decoded = encoding switch
        {
            "gzip" => new GZipStream(network, CompressionMode.Decompress, leaveOpen: true),
            "br" => new BrotliStream(network, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => new ZLibStream(network, CompressionMode.Decompress, leaveOpen: true),
            _ => network
        };
        using var data = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int count;
            while ((count = await decoded.ReadAsync(buffer, token)) > 0)
            {
                if (data.Length + count > MaxJsonBytes)
                    throw new InvalidDataException("Die Antwort überschreitet die zulässige JSON-Größe.");
                data.Write(buffer, 0, count);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            throw new InvalidDataException($"{description}. Die Antwort konnte nicht vollständig gelesen " +
                "oder innerhalb der Größenbegrenzung entpackt werden.", error);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        var bytes = data.GetBuffer().AsMemory(0, (int)data.Length);
        if (bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
        try
        {
            var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            try { RequireUniqueProperties(json.RootElement); return json; }
            catch { json.Dispose(); throw; }
        }
        catch (JsonException error)
        {
            var form = bytes.Span.StartsWith(new byte[] { 0x1F, 0x8B })
                ? " Nicht deklarierte GZIP-Daten erkannt." : "";
            throw new InvalidDataException($"{description}. Ungültiges oder unvollständiges UTF-8-JSON bei Zeile " +
                $"{(error.LineNumber ?? 0) + 1}, Byte {(error.BytePositionInLine ?? 0) + 1}.{form}", error);
        }
    }

    private static void RequireUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RequireUniqueProperties(item);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Das JSON-Datenblatt enthält doppelte Eigenschaften.");
                RequireUniqueProperties(property.Value);
            }
        }
    }

    private sealed class NuGetRanges
    {
        private readonly MethodInfo parseVersion;
        private readonly MethodInfo parseRange;
        private readonly MethodInfo satisfies;

        public NuGetRanges(string parser)
        {
            var assembly = Assembly.LoadFrom(parser);
            var versions = assembly.GetType("NuGet.Versioning.NuGetVersion", true)!;
            var ranges = assembly.GetType("NuGet.Versioning.VersionRange", true)!;
            parseVersion = versions.GetMethod("Parse", [typeof(string)])!;
            parseRange = ranges.GetMethod("Parse", [typeof(string)])!;
            satisfies = ranges.GetMethod("Satisfies", [versions])!;
        }

        public object ParseVersion(string value) => parseVersion.Invoke(null, [value])!;
        public object ParseRange(string value) => parseRange.Invoke(null, [value])!;
        public bool Satisfies(object range, object version) => (bool)satisfies.Invoke(range, [version])!;
    }

    private static async Task<int> SelfTest(string parser)
    {
        const string page = "https://api.nuget.org/v3-vulnerabilities/Test/vulnerability.base.json";
        var index = "[{\"@name\":\"base\",\"@id\":\"" + page + "\",\"@updated\":\"2026-01-01T00:00:00Z\"}]";
        using (var positive = await Fixture(HttpStatusCode.OK, "application/json", "gzip", "\uFEFF" + index))
            if (ReadPageIndex(positive.RootElement).Single().Url != page) return 1;
        using (var positive = await Fixture(HttpStatusCode.OK, "application/json", "br",
            "{\"test.package\":[{\"severity\":2,\"url\":\"https://example.invalid/advisory\",\"versions\":\"(,2.0)\"}]}"))
            if (ReadAdvisories(positive.RootElement).Single().Severity != 2) return 1;
        using (var empty = await Fixture(HttpStatusCode.OK, "application/json", "deflate", "[]"))
            if (ReadAdvisories(empty.RootElement).Any()) return 1;
        using (var empty = await Fixture(HttpStatusCode.OK, "application/json", "", "{}"))
            if (ReadAdvisories(empty.RootElement, allowEmptyUpdateObject: true).Any()) return 1;
        await MustReject(async () => { using var data = await Fixture(HttpStatusCode.PartialContent, "application/json", "", "[]"); });
        await MustReject(async () => { using var data = await Fixture(HttpStatusCode.OK, "text/html", "", "<html>"); });
        await MustReject(async () => { using var data = await Fixture(HttpStatusCode.OK, "application/json", "", "[{\"@name\":"); });
        await MustReject(async () => { using var data = await Fixture(HttpStatusCode.OK, "application/json", "", "{\"x\":1,\"x\":2}"); });
        await MustReject(async () => { using var data = await Fixture(HttpStatusCode.OK, "application/json", "unbekannt", "[]"); });
        await MustReject(async () =>
        {
            using var broken = new HttpClient(new FixtureHandler(HttpStatusCode.OK, "application/json", "gzip", [1, 2, 3, 4]));
            using var data = await Fetch(broken, Source, CancellationToken.None);
        });
        await MustReject(() => { using var data = JsonDocument.Parse("[]"); ReadPageIndex(data.RootElement); return Task.CompletedTask; });
        await MustReject(() =>
        {
            using var data = JsonDocument.Parse("[" + index[1..^1] + "," + index[1..^1] + "]");
            ReadPageIndex(data.RootElement);
            return Task.CompletedTask;
        });
        await MustReject(() => { using var data = JsonDocument.Parse("{}"); _ = ReadAdvisories(data.RootElement).ToArray(); return Task.CompletedTask; });
        await MustReject(() => { using var data = JsonDocument.Parse("null"); _ = ReadAdvisories(data.RootElement, true).ToArray(); return Task.CompletedTask; });
        await MustReject(() => { using var data = JsonDocument.Parse("[null]"); _ = ReadAdvisories(data.RootElement, true).ToArray(); return Task.CompletedTask; });
        await MustReject(() => { RequireOfficialLayers([("base", page)]); return Task.CompletedTask; });
        await MustReject(() => { OfficialUrl("https://example.invalid/v3/a.json", true); return Task.CompletedTask; });
        const string update = "https://data.nuget.org/v3-vulnerabilities/Test/vulnerability.update.json";
        RequireOfficialLayers([("base", page), ("update", update)]);
        var versions = new NuGetRanges(parser);
        var bounded = versions.ParseRange("[2.0.0,2.1.0)");
        if (!versions.Satisfies(bounded, versions.ParseVersion("2.0.0")) ||
            versions.Satisfies(bounded, versions.ParseVersion("2.1.0")) ||
            !versions.Satisfies(versions.ParseRange("[2.1.0-beta.1,2.1.0)"), versions.ParseVersion("2.1.0-beta.2"))) return 1;
        Console.WriteLine("BESTANDEN · 21 synthetische NuGet-Prüfungen ohne Internetzugriff.");
        return 0;
    }

    private static async Task MustReject(Func<Task> test)
    {
        try { await test(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Eine absichtlich ungültige Antwort wurde angenommen.");
    }

    private static async Task<JsonDocument> Fixture(HttpStatusCode status, string mime, string encoding, string json)
    {
        using var payload = new MemoryStream();
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        using (var target = encoding switch
        {
            "gzip" => new GZipStream(payload, CompressionMode.Compress, leaveOpen: true),
            "br" => new BrotliStream(payload, CompressionMode.Compress, leaveOpen: true),
            "deflate" => new ZLibStream(payload, CompressionMode.Compress, leaveOpen: true),
            _ => (Stream)payload
        }) target.Write(bytes);
        using var client = new HttpClient(new FixtureHandler(status, mime, encoding, payload.ToArray()));
        return await Fetch(client, Source, CancellationToken.None);
    }

    private sealed class FixtureHandler(HttpStatusCode status, string mime, string encoding, byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var result = new HttpResponseMessage(status) { Content = new ByteArrayContent(payload) };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            if (encoding.Length != 0) result.Content.Headers.ContentEncoding.Add(encoding);
            return Task.FromResult(result);
        }
    }
}
