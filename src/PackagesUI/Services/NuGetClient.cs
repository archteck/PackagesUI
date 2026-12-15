using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using PackagesUI.Models;

namespace PackagesUI.Services;

/// <summary>A known vulnerability of a package version (severity 0 low, 1 moderate, 2 high, 3 critical).</summary>
public sealed record VulnerabilityInfo(string AdvisoryUrl, int Severity)
{
    public string SeverityText => Severity switch
    {
        0 => "Low",
        1 => "Moderate",
        2 => "High",
        3 => "Critical",
        _ => "Unknown",
    };
}

/// <summary>Why the author deprecated a package version, and what to use instead.</summary>
public sealed record DeprecationInfo(IReadOnlyList<string> Reasons, string? Message, string? AlternatePackage);

public sealed record PackageVersionInfo(
    NuGetVersion Version,
    bool Listed,
    DeprecationInfo? Deprecation,
    IReadOnlyList<VulnerabilityInfo> Vulnerabilities);

/// <summary>Everything nuget.org knows about a package's versions, oldest first.</summary>
public sealed record PackageInfo(string Id, IReadOnlyList<PackageVersionInfo> Versions)
{
    public PackageVersionInfo? Find(NuGetVersion version) => Versions.FirstOrDefault(v => v.Version == version);
}

/// <summary>Where package information comes from (nuget.org, or a fake in tests).</summary>
public interface IPackageSource
{
    /// <summary>The package's versions, or null when the source doesn't have the package.</summary>
    Task<PackageInfo?> GetPackageAsync(string id, CancellationToken ct = default);

    /// <summary>Forgets what was fetched, so the next call asks again.</summary>
    void ClearCache();
}

/// <summary>
/// Reads nuget.org's public registration API (no key): every version with listed state, deprecation and
/// known vulnerabilities. Results are kept in memory for the session.
/// </summary>
public sealed class NuGetClient : IPackageSource, IDisposable
{
    public const string DefaultBaseUrl = "https://api.nuget.org/v3/registration5-gz-semver2/";

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly ConcurrentDictionary<string, Task<PackageInfo?>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(6);

    public NuGetClient(HttpMessageHandler? handler = null, string baseUrl = DefaultBaseUrl)
    {
        _http = handler is null
            ? new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate })
            : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PackagesUI");
        _baseUrl = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
    }

    public Task<PackageInfo?> GetPackageAsync(string id, CancellationToken ct = default)
    {
        var task = _cache.GetOrAdd(id, key => FetchAsync(key, CancellationToken.None));
        if (task.IsFaulted || task.IsCanceled)
        {
            // Don't keep a failure: the next scan tries again.
            _cache.TryRemove(new KeyValuePair<string, Task<PackageInfo?>>(id, task));
        }

        return task.WaitAsync(ct);
    }

    public void ClearCache() => _cache.Clear();

    private async Task<PackageInfo?> FetchAsync(string id, CancellationToken ct)
    {
        try
        {
            var index = await GetJsonAsync(new Uri($"{_baseUrl}{Uri.EscapeDataString(id.ToLowerInvariant())}/index.json"), ct)
                .ConfigureAwait(false);
            if (index is null)
            {
                return null;
            }

            using (index)
            {
                var versions = new List<PackageVersionInfo>();
                string? name = null;
                foreach (var page in index.RootElement.GetProperty("items").EnumerateArray())
                {
                    if (page.TryGetProperty("items", out var items))
                    {
                        var found = ReadLeaves(items, versions);
                        name ??= found;
                        continue;
                    }

                    var pageUrl = page.GetProperty("@id").GetString()!;
                    using var pageDoc = await GetJsonAsync(new Uri(pageUrl), ct).ConfigureAwait(false);
                    if (pageDoc is not null && pageDoc.RootElement.TryGetProperty("items", out var pageItems))
                    {
                        var found = ReadLeaves(pageItems, versions);
                        name ??= found;
                    }
                }

                versions.Sort((a, b) => a.Version.CompareTo(b.Version));
                return new PackageInfo(name ?? id, versions);
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"nuget.org sent data for {id} that couldn't be read: {ex.Message}", ex);
        }
    }

    /// <summary>Reads the versions in a page; returns the package id as nuget.org spells it.</summary>
    private static string? ReadLeaves(JsonElement items, List<PackageVersionInfo> versions)
    {
        string? name = null;
        foreach (var leaf in items.EnumerateArray())
        {
            if (!leaf.TryGetProperty("catalogEntry", out var entry) || entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!NuGetVersion.TryParse(entry.GetProperty("version").GetString(), out var version))
            {
                continue;
            }

            name ??= entry.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            var listed = !entry.TryGetProperty("listed", out var l) || l.ValueKind != JsonValueKind.False;

            DeprecationInfo? deprecation = null;
            if (entry.TryGetProperty("deprecation", out var d) && d.ValueKind == JsonValueKind.Object)
            {
                var reasons = d.TryGetProperty("reasons", out var r) && r.ValueKind == JsonValueKind.Array
                    ? r.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList()
                    : [];
                var message = d.TryGetProperty("message", out var m) ? m.GetString() : null;
                var alternate = d.TryGetProperty("alternatePackage", out var a) && a.TryGetProperty("id", out var aid)
                    ? aid.GetString()
                    : null;
                deprecation = new DeprecationInfo(reasons, message, alternate);
            }

            var vulnerabilities = new List<VulnerabilityInfo>();
            if (entry.TryGetProperty("vulnerabilities", out var v) && v.ValueKind == JsonValueKind.Array)
            {
                foreach (var vuln in v.EnumerateArray())
                {
                    var url = vuln.TryGetProperty("advisoryUrl", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var severity = vuln.TryGetProperty("severity", out var s)
                        ? s.ValueKind == JsonValueKind.Number ? s.GetInt32()
                        : int.TryParse(s.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1
                        : -1;
                    vulnerabilities.Add(new VulnerabilityInfo(url, severity));
                }
            }

            versions.Add(new PackageVersionInfo(version, listed, deprecation, vulnerabilities));
        }

        return name;
    }

    private async Task<JsonDocument?> GetJsonAsync(Uri url, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
