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

    /// <summary>When set, requests to RequiredHost without this Authorization header get a 401.</summary>
    public string? RequiredAuthorization { get; set; }

    public string RequiredHost { get; set; } = "pkgs.dev.azure.com";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        lock (Requests)
        {
            Requests.Add(url);
            Authorizations.Add((url, request.Headers.Authorization?.ToString()));
        }

        if (RequiredAuthorization is { } required && request.RequestUri.Host == RequiredHost
                                                   && request.Headers.Authorization?.ToString() != required)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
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
        var signIn = feeds.Where(f => SignInFeeds.Contains(f.Name)).ToList();
        var info = errors.Count == feeds.Count && feeds.Count > 0 ? null : Packages.GetValueOrDefault(id);
        return Task.FromResult(new PackageLookup(info is null ? null : info with { Sources = [feeds.Count > 0 ? feeds[0].Name : "nuget.org"] }, errors)
        {
            NeedsSignIn = signIn,
        });
    }

    public void ClearCache()
    {
    }

    /// <summary>Feeds that answer "sign in first" until SignInAsync is called for them.</summary>
    public HashSet<string> SignInFeeds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<bool> SignInAsync(FeedSource feed, Action<string> message, CancellationToken ct = default)
    {
        message("To sign in, use a web browser to open the page https://microsoft.com/devicelogin and enter the code TEST123.");
        SignInFeeds.Remove(feed.Name);
        FailingFeeds.Remove(feed.Name);
        return Task.FromResult(true);
    }
}

/// <summary>A credential provider that hands out logins from a queue and records the calls.</summary>
internal sealed class FakeCredentialProvider : IFeedCredentialProvider
{
    public bool IsAvailable { get; set; } = true;

    public Queue<FeedCredentials?> Logins { get; } = new();

    public FeedCredentials? SignInLogin { get; set; }

    public List<string> Calls { get; } = [];

    public Task<FeedCredentials?> GetAsync(Uri feed, bool isRetry, CancellationToken ct = default)
    {
        lock (Calls)
        {
            Calls.Add(isRetry ? "retry" : "get");
            return Task.FromResult(Logins.Count > 0 ? Logins.Dequeue() : null);
        }
    }

    public Task<FeedCredentials?> SignInAsync(Uri feed, Action<string> message, CancellationToken ct = default)
    {
        Calls.Add("signin");
        message("device code ABC");
        return Task.FromResult(SignInLogin);
    }
}
