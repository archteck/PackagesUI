using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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

/// <summary>Everything the feeds know about a package's versions, oldest first, and which feeds have it.</summary>
public sealed record PackageInfo(string Id, IReadOnlyList<PackageVersionInfo> Versions)
{
    /// <summary>Names of the feeds that have the package.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    public PackageVersionInfo? Find(NuGetVersion version) => Versions.FirstOrDefault(v => v.Version == version);
}

/// <summary>What a lookup across feeds found: the package (null if no feed has it) and the feeds that failed.</summary>
public sealed record PackageLookup(PackageInfo? Info, IReadOnlyList<string> Errors);

/// <summary>Where package information comes from (the configured feeds, or a fake in tests).</summary>
public interface IPackageSource
{
    /// <summary>Looks the package up on each feed and merges what they say.</summary>
    Task<PackageLookup> GetPackageAsync(string id, IReadOnlyList<FeedSource> feeds, CancellationToken ct = default);

    /// <summary>Forgets what was fetched, so the next call asks again.</summary>
    void ClearCache();
}

/// <summary>A feed answered with an error the user has to fix (login, unsupported feed type).</summary>
public sealed class FeedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads NuGet v3 feeds (nuget.org, Azure Artifacts, GitHub Packages, ...) and local folder feeds: every
/// version with listed state, deprecation and known vulnerabilities where the feed has them. Credentials from
/// NuGet.Config are sent only to the feed's own host, in memory, and never written or logged.
/// </summary>
public sealed class NuGetClient : IPackageSource, IDisposable
{
    public const string NuGetOrgRegistration = "https://api.nuget.org/v3/registration5-gz-semver2/";

    private static readonly string[] RegistrationTypes =
        ["RegistrationsBaseUrl/3.6.0", "RegistrationsBaseUrl/3.4.0", "RegistrationsBaseUrl/Versioned", "RegistrationsBaseUrl"];

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<PackageInfo?>> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<FeedEndpoints>>> _endpoints = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(6);

    public NuGetClient(HttpMessageHandler? handler = null)
    {
        _http = handler is null
            ? new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate })
            : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PackagesUI");
    }

    private sealed record FeedEndpoints(string? Registration, string? FlatContainer);

    public async Task<PackageLookup> GetPackageAsync(string id, IReadOnlyList<FeedSource> feeds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(feeds);
        var results = await Task.WhenAll(feeds.Select(async feed =>
        {
            try
            {
                return (feed, Info: await GetFromFeedAsync(id, feed).WaitAsync(ct), Error: (string?)null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                           or InvalidDataException or FeedException or UnauthorizedAccessException)
            {
                return (feed, Info: (PackageInfo?)null, Error: $"{feed.Name}: {ex.Message}");
            }
        }));

        var errors = results.Select(r => r.Error).OfType<string>().ToList();
        var found = results.Where(r => r.Info is not null).Select(r => (r.feed, r.Info!)).ToList();
        return new PackageLookup(found.Count == 0 ? null : Merge(found), errors);
    }

    public void ClearCache()
    {
        _cache.Clear();
        _endpoints.Clear();
    }

    /// <summary>One package on one feed (null when the feed doesn't have it), cached for the session.</summary>
    private Task<PackageInfo?> GetFromFeedAsync(string id, FeedSource feed)
    {
        var key = feed.Key + "|" + id;
        var task = _cache.GetOrAdd(key, _ => FetchAsync(id, feed));
        if (task.IsFaulted || task.IsCanceled)
        {
            // Don't keep a failure: the next scan tries again.
            _cache.TryRemove(new KeyValuePair<string, Task<PackageInfo?>>(key, task));
        }

        return task;
    }

    private static PackageInfo Merge(List<(FeedSource Feed, PackageInfo Info)> found)
    {
        var versions = new Dictionary<NuGetVersion, PackageVersionInfo>();
        foreach (var (_, info) in found)
        {
            foreach (var v in info.Versions)
            {
                versions[v.Version] = versions.TryGetValue(v.Version, out var seen)
                    ? seen with
                    {
                        Listed = seen.Listed || v.Listed,
                        Deprecation = seen.Deprecation ?? v.Deprecation,
                        Vulnerabilities = seen.Vulnerabilities.Concat(v.Vulnerabilities).DistinctBy(x => x.AdvisoryUrl).ToList(),
                    }
                    : v;
            }
        }

        return new PackageInfo(found[0].Info.Id, versions.Values.OrderBy(v => v.Version).ToList())
        {
            Sources = found.Select(f => f.Feed.Name).ToList(),
        };
    }

    private async Task<PackageInfo?> FetchAsync(string id, FeedSource feed)
    {
        if (feed.CredentialProblem is { } problem)
        {
            throw new FeedException(problem);
        }

        if (feed.IsLocal)
        {
            return await Task.Run(() => LocalFeed.Read(id, feed.Url));
        }

        var endpoints = feed.IsNuGetOrg
            ? new FeedEndpoints(NuGetOrgRegistration, null)
            : await GetEndpointsAsync(feed);
        try
        {
            if (endpoints.Registration is { } registration)
            {
                return await FetchRegistrationAsync(id, registration, feed);
            }

            return await FetchFlatContainerAsync(id, endpoints.FlatContainer!, feed);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException($"the feed sent data for {id} that couldn't be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The feed's service index, read once per session: packages share it, and a feed that refuses the login is
    /// asked only once (until Refresh) instead of once per package.
    /// </summary>
    private Task<FeedEndpoints> GetEndpointsAsync(FeedSource feed) =>
        _endpoints.GetOrAdd(feed.Key, _ => new Lazy<Task<FeedEndpoints>>(() => ReadServiceIndexAsync(feed))).Value;

    private async Task<FeedEndpoints> ReadServiceIndexAsync(FeedSource feed)
    {
        if (!Uri.TryCreate(feed.Url, UriKind.Absolute, out var url))
        {
            throw new FeedException($"'{feed.Url}' is not a feed URL.");
        }

        JsonDocument? index;
        try
        {
            index = await GetJsonAsync(url, feed);
        }
        catch (JsonException ex)
        {
            throw new FeedException("only NuGet v3 feeds (a URL ending in index.json) are supported.", ex);
        }

        if (index is null)
        {
            throw new FeedException("the feed URL wasn't found (404).");
        }

        using (index)
        {
            if (index.RootElement.ValueKind != JsonValueKind.Object || !index.RootElement.TryGetProperty("resources", out var resources))
            {
                throw new FeedException("only NuGet v3 feeds (a URL ending in index.json) are supported.");
            }

            var byType = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.TryGetProperty("@id", out var rid) && rid.GetString() is { } address
                                                                && resource.TryGetProperty("@type", out var type))
                {
                    var types = type.ValueKind == JsonValueKind.Array
                        ? type.EnumerateArray().Select(t => t.GetString()).OfType<string>()
                        : [type.GetString() ?? string.Empty];
                    foreach (var t in types)
                    {
                        byType.TryAdd(t, address);
                    }
                }
            }

            var registration = RegistrationTypes.Select(t => byType.GetValueOrDefault(t)).FirstOrDefault(a => a is not null);
            var flat = byType.GetValueOrDefault("PackageBaseAddress/3.0.0");
            if (registration is null && flat is null)
            {
                throw new FeedException("the feed's index.json lists no package metadata service.");
            }

            return new FeedEndpoints(registration is null ? null : WithSlash(registration), flat is null ? null : WithSlash(flat));
        }
    }

    private static string WithSlash(string url) => url.EndsWith('/') ? url : url + "/";

    private async Task<PackageInfo?> FetchRegistrationAsync(string id, string baseUrl, FeedSource feed)
    {
        using var index = await GetJsonAsync(new Uri($"{baseUrl}{Uri.EscapeDataString(id.ToLowerInvariant())}/index.json"), feed);
        if (index is null)
        {
            return null;
        }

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
            using var pageDoc = await GetJsonAsync(new Uri(pageUrl), feed);
            if (pageDoc is not null && pageDoc.RootElement.TryGetProperty("items", out var pageItems))
            {
                var found = ReadLeaves(pageItems, versions);
                name ??= found;
            }
        }

        versions.Sort((a, b) => a.Version.CompareTo(b.Version));
        return versions.Count == 0 ? null : new PackageInfo(name ?? id, versions);
    }

    private async Task<PackageInfo?> FetchFlatContainerAsync(string id, string baseUrl, FeedSource feed)
    {
        using var doc = await GetJsonAsync(new Uri($"{baseUrl}{Uri.EscapeDataString(id.ToLowerInvariant())}/index.json"), feed);
        if (doc is null || !doc.RootElement.TryGetProperty("versions", out var list))
        {
            return null;
        }

        var versions = list.EnumerateArray()
            .Select(v => NuGetVersion.TryParse(v.GetString(), out var parsed) ? parsed : null)
            .OfType<NuGetVersion>()
            .Distinct()
            .Order()
            .Select(v => new PackageVersionInfo(v, true, null, []))
            .ToList();
        return versions.Count == 0 ? null : new PackageInfo(id, versions);
    }

    /// <summary>Reads the versions in a page; returns the package id as the feed spells it.</summary>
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

    private async Task<JsonDocument?> GetJsonAsync(Uri url, FeedSource feed)
    {
        await _gate.WaitAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // The login goes only over HTTPS to the host the feed's URL names, never to other hosts its index points at.
            if (feed.Credentials is { } credentials && Uri.TryCreate(feed.Url, UriKind.Absolute, out var feedUrl)
                                                    && string.Equals(url.Host, feedUrl.Host, StringComparison.OrdinalIgnoreCase)
                                                    && url.Scheme == Uri.UriSchemeHttps)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials.BasicValue);
            }

            using var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new FeedException(feed.Credentials is null
                    ? $"the feed needs a login ({(int)response.StatusCode}). Add a username and PAT for it under packageSourceCredentials in NuGet.Config."
                    : $"the feed refused the login ({(int)response.StatusCode}). Check the username and PAT in NuGet.Config (expired?).");
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            return await JsonDocument.ParseAsync(stream);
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

/// <summary>A folder used as a feed: hierarchical (id/version/) or flat (id.version.nupkg).</summary>
internal static class LocalFeed
{
    public static PackageInfo? Read(string id, string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new FeedException($"the folder {folder} doesn't exist.");
        }

        var versions = new HashSet<NuGetVersion>();
        foreach (var dir in new[] { Path.Combine(folder, id.ToLowerInvariant()), Path.Combine(folder, id) }.Distinct().Where(Directory.Exists))
        {
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (NuGetVersion.TryParse(Path.GetFileName(sub), out var v))
                {
                    versions.Add(v);
                }
            }
        }

        var prefix = id + ".";
        foreach (var file in Directory.EnumerateFiles(folder, "*.nupkg"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && NuGetVersion.TryParse(name[prefix.Length..], out var v))
            {
                versions.Add(v);
            }
        }

        return versions.Count == 0
            ? null
            : new PackageInfo(id, versions.Order().Select(v => new PackageVersionInfo(v, true, null, [])).ToList());
    }
}
