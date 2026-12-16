using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class CredentialProviderTests : IDisposable
{
    private const string Feed = "https://pkgs.dev.azure.com/company/_packaging/main/nuget/v3/index.json";
    private const string Registration = "https://pkgs.dev.azure.com/company/_packaging/main/nuget/v3/registrations/";
    private static readonly FeedSource AzureFeed = new("Company", Feed, null);

    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Basic(string user, string password) =>
        "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{user}:{password}"));

    private static FakeHandler AzureHandler(string token)
    {
        var handler = new FakeHandler { RequiredAuthorization = Basic("VssSessionToken", token) };
        handler.Responses[Feed] = $$"""{ "version": "3.0.0", "resources": [ { "@id": "{{Registration}}", "@type": "RegistrationsBaseUrl/3.6.0" } ] }""";
        handler.Responses[Registration + "company.core/index.json"] =
            """{ "items": [ { "items": [ { "catalogEntry": { "id": "Company.Core", "version": "1.4.0" } } ] } ] }""";
        return handler;
    }

    [Theory]
    [InlineData("https://pkgs.dev.azure.com/org/_packaging/f/nuget/v3/index.json", true)]
    [InlineData("https://org.pkgs.visualstudio.com/_packaging/f/nuget/v3/index.json", true)]
    [InlineData("https://api.nuget.org/v3/index.json", false)]
    [InlineData("https://nuget.pkg.github.com/org/index.json", false)]
    public void KnowsAzureArtifactsHosts(string url, bool expected) =>
        Assert.Equal(expected, AzureArtifactsCredentialProvider.IsAzureArtifacts(new Uri(url)));

    [Fact]
    public async Task AsksTheProviderWhenAnAzureFeedWantsALogin()
    {
        var handler = AzureHandler("cached-token");
        var provider = new FakeCredentialProvider();
        provider.Logins.Enqueue(new FeedCredentials("VssSessionToken", "cached-token"));
        using var client = new NuGetClient(handler, provider);

        var lookup = await client.GetPackageAsync("Company.Core", [AzureFeed], Ct);

        Assert.Empty(lookup.Errors);
        Assert.Equal("1.4.0", Assert.Single(lookup.Info!.Versions).Version.ToString());
        Assert.Equal(["get"], provider.Calls);

        await client.GetPackageAsync("Company.Other", [AzureFeed], Ct);
        Assert.Equal(["get"], provider.Calls);
    }

    [Fact]
    public async Task AsksForAFreshTokenWhenTheCachedOneIsRefused()
    {
        var handler = AzureHandler("fresh-token");
        var provider = new FakeCredentialProvider();
        provider.Logins.Enqueue(new FeedCredentials("VssSessionToken", "stale-token"));
        provider.Logins.Enqueue(new FeedCredentials("VssSessionToken", "fresh-token"));
        using var client = new NuGetClient(handler, provider);

        var lookup = await client.GetPackageAsync("Company.Core", [AzureFeed], Ct);

        Assert.NotNull(lookup.Info);
        Assert.Equal(["get", "retry"], provider.Calls);
    }

    [Fact]
    public async Task AsksToSignInWhenTheProviderHasNoTokenAndSignsIn()
    {
        var handler = AzureHandler("signed-in-token");
        var provider = new FakeCredentialProvider { SignInLogin = new FeedCredentials("VssSessionToken", "signed-in-token") };
        using var client = new NuGetClient(handler, provider);

        var first = await client.GetPackageAsync("Company.Core", [AzureFeed], Ct);
        Assert.Null(first.Info);
        Assert.Equal([AzureFeed], first.NeedsSignIn);
        Assert.Contains("sign in", Assert.Single(first.Errors), StringComparison.Ordinal);

        var messages = new List<string>();
        Assert.True(await client.SignInAsync(AzureFeed, messages.Add, Ct));
        Assert.Equal(["device code ABC"], messages);

        var second = await client.GetPackageAsync("Company.Core", [AzureFeed], Ct);
        Assert.NotNull(second.Info);
        Assert.Empty(second.NeedsSignIn);
    }

    [Fact]
    public async Task NeverAsksTheProviderForOtherFeedsOrWhenNuGetConfigHasALogin()
    {
        var handler = new FakeHandler { Status = System.Net.HttpStatusCode.Unauthorized };
        var provider = new FakeCredentialProvider();
        using var client = new NuGetClient(handler, provider);

        var other = await client.GetPackageAsync("X", [new FeedSource("Other", "https://pkgs.other.test/index.json", null)], Ct);
        var withPat = await client.GetPackageAsync("X", [new FeedSource("Company", Feed, new FeedCredentials("me", "pat"))], Ct);

        Assert.Empty(provider.Calls);
        Assert.Empty(other.NeedsSignIn);
        Assert.Contains("refused the login", Assert.Single(withPat.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestsInstallingTheProviderWhenItIsMissing()
    {
        var handler = new FakeHandler { Status = System.Net.HttpStatusCode.Unauthorized };
        using var client = new NuGetClient(handler, new FakeCredentialProvider { IsAvailable = false });

        var lookup = await client.GetPackageAsync("X", [AzureFeed], Ct);

        Assert.Contains("Azure Artifacts Credential Provider", Assert.Single(lookup.Errors), StringComparison.Ordinal);
        Assert.Empty(lookup.NeedsSignIn);
    }

    [Fact]
    public async Task RunsTheInstalledProviderInStandAloneMode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a shell script as the provider.");
        var dir = _temp.Create(".nuget/plugins/netcore/CredentialProvider.Microsoft");
        var log = Path.Combine(_temp.Root, "args.txt");
        var script = Path.Combine(dir, "CredentialProvider.Microsoft");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            echo "$@" > "{{log}}"
            echo "[Information] Using cached token" >&2
            echo '{"Username":"VssSessionToken","Password":"token-from-provider"}'
            """);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var provider = new AzureArtifactsCredentialProvider(_ => null, _temp.Root);

        Assert.True(provider.IsAvailable);
        var login = await provider.GetAsync(new Uri(Feed), isRetry: false, Ct);

        Assert.Equal("VssSessionToken", login!.Username);
        Assert.Equal("token-from-provider", login.Password);
        Assert.Equal($"-Uri {Feed} -NonInteractive -OutputFormat Json -Verbosity Information", File.ReadAllText(log).Trim());

        var messages = new List<string>();
        await provider.SignInAsync(new Uri(Feed), messages.Add, Ct);
        Assert.Equal($"-Uri {Feed} -IsRetry -OutputFormat Json -Verbosity Information", File.ReadAllText(log).Trim());
        Assert.Equal(["[Information] Using cached token"], messages);
    }

    [Fact]
    public void IsNotAvailableWhenNotInstalled() =>
        Assert.False(new AzureArtifactsCredentialProvider(_ => null, _temp.Root).IsAvailable);

    [Theory]
    [InlineData("{\"Username\":\"u\",\"Password\":\"p\"}", "u")]
    [InlineData("noise\n{\"Username\":\"\",\"Password\":\"p\"}\n", "VssSessionToken")]
    [InlineData("{\"Username\":\"u\",\"Password\":\"\"}", null)]
    [InlineData("not json", null)]
    public void ParsesTheProvidersJson(string output, string? user) =>
        Assert.Equal(user, AzureArtifactsCredentialProvider.Parse(output)?.Username);
}
