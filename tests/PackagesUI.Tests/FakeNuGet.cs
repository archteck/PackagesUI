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

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add(url);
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

    public void Add(string id, params string[] versions) => Packages[id] = new PackageInfo(id,
        versions.Select(v => new PackageVersionInfo(NuGetVersion.Parse(v), true, null, [])).OrderBy(v => v.Version).ToList());

    public void Set(string id, string version, Func<PackageVersionInfo, PackageVersionInfo> change)
    {
        var info = Packages[id];
        Packages[id] = info with { Versions = info.Versions.Select(v => v.Version == NuGetVersion.Parse(version) ? change(v) : v).ToList() };
    }

    public Task<PackageInfo?> GetPackageAsync(string id, CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(Packages.GetValueOrDefault(id));
    }

    public void ClearCache()
    {
    }
}
