using System.Net;
using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class NuGetClientTests : IDisposable
{
    private const string Org = NuGetClient.NuGetOrgRegistration;
    private const string Company = "https://pkgs.company.test/feed/";
    private static readonly FeedSource NuGetOrg = new("nuget.org", "https://api.nuget.org/v3/index.json", null);

    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Leaf(string id, string version, string extra = "") =>
        $$"""{ "@id": "x/{{id}}/{{version}}.json", "catalogEntry": { "id": "{{id}}", "version": "{{version}}"{{extra}} } }""";

    private static string Index(string? registration = Company + "registration/", string? flat = null) => $$"""
        { "version": "3.0.0", "resources": [
            {{(registration is null ? string.Empty : $$"""{ "@id": "{{registration}}", "@type": "RegistrationsBaseUrl/3.6.0" },""")}}
            {{(flat is null ? string.Empty : $$"""{ "@id": "{{flat}}", "@type": "PackageBaseAddress/3.0.0" },""")}}
            { "@id": "https://other.test/search", "@type": "SearchQueryService" }
        ] }
        """;

    private static FeedSource CompanyFeed(FeedCredentials? credentials = null) => new("Company", Company + "index.json", credentials);

    [Fact]
    public async Task ReadsInlinedAndLinkedPagesFromNuGetOrg()
    {
        var handler = new FakeHandler();
        handler.Responses[Org + "bookstore.client/index.json"] = $$"""
            { "items": [
                { "@id": "{{Org}}bookstore.client/page/1.json", "lower": "1.0.0", "upper": "1.1.0" },
                { "@id": "inline", "items": [
                    {{Leaf("Bookstore.Client", "2.0.0", ", \"listed\": false")}},
                    {{Leaf("Bookstore.Client", "2.1.0-beta.1")}}
                ] }
            ] }
            """;
        handler.Responses[Org + "bookstore.client/page/1.json"] = $$"""
            { "items": [
                {{Leaf("Bookstore.Client", "1.0.0", ", \"vulnerabilities\": [ { \"advisoryUrl\": \"https://example.test/adv/1\", \"severity\": \"2\" } ]")}},
                {{Leaf("Bookstore.Client", "1.1.0", ", \"deprecation\": { \"reasons\": [\"Legacy\"], \"message\": \"Old\", \"alternatePackage\": { \"id\": \"Bookstore.Sdk\", \"range\": \"*\" } }")}}
            ] }
            """;
        using var client = new NuGetClient(handler);

        var info = (await client.GetPackageAsync("Bookstore.Client", [NuGetOrg], Ct)).Info;

        Assert.NotNull(info);
        Assert.Equal("Bookstore.Client", info.Id);
        Assert.Equal(["nuget.org"], info.Sources);
        Assert.Equal(["1.0.0", "1.1.0", "2.0.0", "2.1.0-beta.1"], info.Versions.Select(v => v.Version.ToString()));
        Assert.Equal("High", Assert.Single(info.Find(NuGetVersion.Parse("1.0.0"))!.Vulnerabilities).SeverityText);
        Assert.Equal("Bookstore.Sdk", info.Find(NuGetVersion.Parse("1.1"))!.Deprecation!.AlternatePackage);
        Assert.False(info.Find(NuGetVersion.Parse("2.0.0"))!.Listed);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task UsesThePrivateFeedsServiceIndexAndSendsTheLoginOnlyToItsHost()
    {
        var handler = new FakeHandler();
        handler.Responses[Company + "index.json"] = Index();
        handler.Responses[Company + "registration/company.core/index.json"] = """
            { "items": [ { "@id": "https://cdn.other.test/page.json" } ] }
            """;
        handler.Responses["https://cdn.other.test/page.json"] = $$"""{ "items": [ {{Leaf("Company.Core", "2.3.0")}} ] }""";
        using var client = new NuGetClient(handler);

        var lookup = await client.GetPackageAsync("Company.Core", [CompanyFeed(new FeedCredentials("me", "pat-123"))], Ct);

        Assert.Empty(lookup.Errors);
        Assert.Equal("2.3.0", Assert.Single(lookup.Info!.Versions).Version.ToString());
        Assert.Equal(["Company"], lookup.Info.Sources);
        var expected = "Basic " + Convert.ToBase64String("me:pat-123"u8.ToArray());
        Assert.All(handler.Authorizations.Where(a => a.Url.StartsWith(Company, StringComparison.Ordinal)),
            a => Assert.Equal(expected, a.Value));
        Assert.Null(handler.Authorizations.Single(a => a.Url.StartsWith("https://cdn.other.test", StringComparison.Ordinal)).Value);
    }

    [Fact]
    public async Task FallsBackToTheFlatContainer()
    {
        var handler = new FakeHandler();
        handler.Responses[Company + "index.json"] = Index(registration: null, flat: Company + "flat");
        handler.Responses[Company + "flat/company.core/index.json"] = """{ "versions": [ "1.0.0", "1.2.0-rc.1", "1.1.0" ] }""";
        using var client = new NuGetClient(handler);

        var info = (await client.GetPackageAsync("Company.Core", [CompanyFeed()], Ct)).Info!;

        Assert.Equal(["1.0.0", "1.1.0", "1.2.0-rc.1"], info.Versions.Select(v => v.Version.ToString()));
    }

    [Theory]
    [InlineData(true, "refused the login")]
    [InlineData(false, "needs a login")]
    public async Task ExplainsLoginFailuresWithoutTheSecret(bool withLogin, string expected)
    {
        var handler = new FakeHandler { Status = HttpStatusCode.Unauthorized };
        using var client = new NuGetClient(handler);

        var lookup = await client.GetPackageAsync("Company.Core",
            [CompanyFeed(withLogin ? new FeedCredentials("me", "super-secret-pat") : null)], Ct);

        Assert.Null(lookup.Info);
        var error = Assert.Single(lookup.Errors);
        Assert.StartsWith("Company: ", error, StringComparison.Ordinal);
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-pat", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MergesFeedsAndKeepsWhatTheOthersFound()
    {
        var handler = new FakeHandler();
        handler.Responses[Org + "shared/index.json"] = $$"""{ "items": [ { "items": [ {{Leaf("Shared", "1.0.0")}}, {{Leaf("Shared", "1.1.0")}} ] } ] }""";
        var local = _temp.Create("local");
        _temp.Write("local/shared.2.0.0.nupkg", "x");
        _temp.Write("local/shared/3.0.0/shared.nuspec", "x");
        using var client = new NuGetClient(handler);

        var lookup = await client.GetPackageAsync("Shared",
            [NuGetOrg, new FeedSource("Local", local, null), new FeedSource("Gone", Path.Combine(local, "missing"), null)], Ct);

        Assert.Equal(["1.0.0", "1.1.0", "2.0.0", "3.0.0"], lookup.Info!.Versions.Select(v => v.Version.ToString()));
        Assert.Equal(["nuget.org", "Local"], lookup.Info.Sources);
        Assert.Contains("Gone:", Assert.Single(lookup.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReturnsNothingForUnknownPackagesAndCachesAnswers()
    {
        var handler = new FakeHandler();
        handler.Responses[Org + "known/index.json"] = $$"""{ "items": [ { "items": [ {{Leaf("Known", "1.0.0")}} ] } ] }""";
        using var client = new NuGetClient(handler);

        var unknown = await client.GetPackageAsync("Private.Package", [NuGetOrg], Ct);
        Assert.Null(unknown.Info);
        Assert.Empty(unknown.Errors);
        await client.GetPackageAsync("Known", [NuGetOrg], Ct);
        await client.GetPackageAsync("KNOWN", [NuGetOrg], Ct);
        Assert.Equal(2, handler.Requests.Count);

        client.ClearCache();
        await client.GetPackageAsync("Known", [NuGetOrg], Ct);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectsV2Feeds()
    {
        var handler = new FakeHandler();
        handler.Responses["https://old.test/nuget/"] = "<service xmlns=\"http://www.w3.org/2007/app\" />";
        using var client = new NuGetClient(handler);

        var lookup = await client.GetPackageAsync("Any", [new FeedSource("Old", "https://old.test/nuget/", null)], Ct);

        Assert.Contains("only NuGet v3 feeds", Assert.Single(lookup.Errors), StringComparison.Ordinal);
    }
}
