using System.Net;
using System.Text;
using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.Tests;

/// <summary>Serves canned registration JSON by URL; anything else is a 404.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public Dictionary<string, string> Responses { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Requests { get; } = [];

    /// <summary>The Authorization header sent with each request (null when none).</summary>
    public List<(string Url, string? Value)> Authorizations { get; } = [];

    /// <summary>When set, every request gets this status.</summary>
    public HttpStatusCode? Status { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        lock (Requests)
        {
            Requests.Add(url);
            Authorizations.Add((url, request.Headers.Authorization?.ToString()));
        }

        if (Status is { } status)
        {
            return Task.FromResult(new HttpResponseMessage(status));
        }

        return Task.FromResult(Responses.TryGetValue(url, out var json)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>An in-memory package source for view model tests.</summary>
internal sealed class FakeSource : IPackageSource
{
    public Dictionary<string, PackageInfo> Packages { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int Calls { get; private set; }

    /// <summary>The feeds each package was looked up on.</summary>
    public Dictionary<string, IReadOnlyList<FeedSource>> FeedsAsked { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Feeds that fail with this message.</summary>
    public Dictionary<string, string> FailingFeeds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string id, params string[] versions) => Packages[id] = new PackageInfo(id,
        versions.Select(v => new PackageVersionInfo(NuGetVersion.Parse(v), true, null, [])).OrderBy(v => v.Version).ToList());

    public void Set(string id, string version, Func<PackageVersionInfo, PackageVersionInfo> change)
    {
        var info = Packages[id];
        Packages[id] = info with { Versions = info.Versions.Select(v => v.Version == NuGetVersion.Parse(version) ? change(v) : v).ToList() };
    }

    public Task<PackageLookup> GetPackageAsync(string id, IReadOnlyList<FeedSource> feeds, CancellationToken ct = default)
    {
        Calls++;
        lock (FeedsAsked)
        {
            FeedsAsked[id] = feeds;
        }

        var errors = feeds.Where(f => FailingFeeds.ContainsKey(f.Name)).Select(f => $"{f.Name}: {FailingFeeds[f.Name]}").ToList();
        var info = errors.Count == feeds.Count && feeds.Count > 0 ? null : Packages.GetValueOrDefault(id);
        return Task.FromResult(new PackageLookup(info is null ? null : info with { Sources = [feeds.Count > 0 ? feeds[0].Name : "nuget.org"] }, errors));
    }

    public void ClearCache()
    {
    }
}
