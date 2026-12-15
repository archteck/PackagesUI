using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class NuGetClientTests
{
    private const string Base = "https://feed.test/reg/";

    private static string Leaf(string id, string version, string extra = "") =>
        $$"""{ "@id": "{{Base}}{{id}}/{{version}}.json", "catalogEntry": { "id": "{{id}}", "version": "{{version}}"{{extra}} } }""";

    [Fact]
    public async Task ReadsInlinedAndLinkedPages()
    {
        var handler = new FakeHandler();
        handler.Responses[Base + "bookstore.client/index.json"] = $$"""
            { "items": [
                { "@id": "{{Base}}bookstore.client/page/1.json", "lower": "1.0.0", "upper": "1.1.0" },
                { "@id": "inline", "items": [
                    {{Leaf("Bookstore.Client", "2.0.0", ", \"listed\": false")}},
                    {{Leaf("Bookstore.Client", "2.1.0-beta.1")}}
                ] }
            ] }
            """;
        handler.Responses[Base + "bookstore.client/page/1.json"] = $$"""
            { "items": [
                {{Leaf("Bookstore.Client", "1.0.0", ", \"vulnerabilities\": [ { \"advisoryUrl\": \"https://example.test/adv/1\", \"severity\": \"2\" } ]")}},
                {{Leaf("Bookstore.Client", "1.1.0", ", \"deprecation\": { \"reasons\": [\"Legacy\"], \"message\": \"Old\", \"alternatePackage\": { \"id\": \"Bookstore.Sdk\", \"range\": \"*\" } }")}}
            ] }
            """;
        using var client = new NuGetClient(handler, Base);

        var info = await client.GetPackageAsync("Bookstore.Client", TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal("Bookstore.Client", info.Id);
        Assert.Equal(["1.0.0", "1.1.0", "2.0.0", "2.1.0-beta.1"], info.Versions.Select(v => v.Version.ToString()));
        var v100 = info.Find(NuGetVersion.Parse("1.0.0"))!;
        Assert.Equal("High", Assert.Single(v100.Vulnerabilities).SeverityText);
        var v110 = info.Find(NuGetVersion.Parse("1.1"))!;
        Assert.Equal("Bookstore.Sdk", v110.Deprecation!.AlternatePackage);
        Assert.Equal(["Legacy"], v110.Deprecation.Reasons);
        Assert.False(info.Find(NuGetVersion.Parse("2.0.0"))!.Listed);
    }

    [Fact]
    public async Task ReturnsNullForUnknownPackagesAndCachesAnswers()
    {
        var handler = new FakeHandler();
        handler.Responses[Base + "known/index.json"] = $$"""{ "items": [ { "items": [ {{Leaf("Known", "1.0.0")}} ] } ] }""";
        using var client = new NuGetClient(handler, Base);

        Assert.Null(await client.GetPackageAsync("Private.Package", TestContext.Current.CancellationToken));
        await client.GetPackageAsync("Known", TestContext.Current.CancellationToken);
        await client.GetPackageAsync("KNOWN", TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Requests.Count);

        client.ClearCache();
        await client.GetPackageAsync("Known", TestContext.Current.CancellationToken);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ReportsUnreadableData()
    {
        var handler = new FakeHandler();
        handler.Responses[Base + "bad/index.json"] = "not json";
        using var client = new NuGetClient(handler, Base);

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetPackageAsync("Bad", TestContext.Current.CancellationToken));
    }
}
