using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class NuGetConfigReaderTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);

    public void Dispose() => _temp.Dispose();

    private NuGetConfigReader Reader(string? userConfig = null) =>
        new(userConfig ?? Path.Combine(_temp.Root, "no-user.config"), name => _env.GetValueOrDefault(name));

    [Fact]
    public void DefaultsToNuGetOrg()
    {
        var set = Reader().ForDirectory(_temp.Create("repo"));

        var source = Assert.Single(set.Sources);
        Assert.True(source.IsNuGetOrg);
        Assert.Null(source.Credentials);
    }

    [Fact]
    public void ReadsTheUserConfigWithAPatAndCloserConfigsOnTop()
    {
        var user = _temp.Write("user/NuGet.Config", """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
                <add key="Company Feed" value="https://pkgs.company.test/feed/index.json" />
              </packageSources>
              <packageSourceCredentials>
                <Company_x0020_Feed>
                  <add key="Username" value="me" />
                  <add key="ClearTextPassword" value="pat-from-config" />
                </Company_x0020_Feed>
              </packageSourceCredentials>
            </configuration>
            """);
        _temp.Write("repo/nuget.config", """
            <configuration>
              <packageSources>
                <add key="local" value="../packages" />
              </packageSources>
              <disabledPackageSources>
                <add key="nuget.org" value="true" />
              </disabledPackageSources>
            </configuration>
            """);

        var set = Reader(user).ForDirectory(_temp.Create("repo/src/App"));

        Assert.Equal(["Company Feed", "local"], set.Sources.Select(s => s.Name));
        var company = set.Sources[0];
        Assert.Equal("me", company.Credentials!.Username);
        Assert.Equal("pat-from-config", company.Credentials.Password);
        Assert.DoesNotContain("pat-from-config", company.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pat-from-config", company.Credentials.ToString(), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(_temp.Root, "packages"), set.Sources[1].Url);
        Assert.True(set.Sources[1].IsLocal);
        Assert.Equal(2, set.ConfigFiles.Count);
    }

    [Fact]
    public void ClearDropsEarlierSourcesAndEnvironmentValuesAreExpanded()
    {
        var user = _temp.Write("user/NuGet.Config", """
            <configuration><packageSources><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>
            """);
        _temp.Write("repo/NuGet.Config", """
            <configuration>
              <packageSources>
                <clear />
                <add key="Company" value="https://%FEED_HOST%/feed/index.json" />
              </packageSources>
              <packageSourceCredentials>
                <Company>
                  <add key="Username" value="build" />
                  <add key="ClearTextPassword" value="%COMPANY_PAT%" />
                </Company>
              </packageSourceCredentials>
            </configuration>
            """);
        _env["FEED_HOST"] = "pkgs.company.test";
        _env["COMPANY_PAT"] = "pat-from-env";

        var source = Assert.Single(Reader(user).ForDirectory(_temp.Create("repo")).Sources);

        Assert.Equal("https://pkgs.company.test/feed/index.json", source.Url);
        Assert.Equal("pat-from-env", source.Credentials!.Password);
    }

    [Fact]
    public void CredentialsCanComeFromTheEnvironmentLikeNuGet()
    {
        _temp.Write("repo/nuget.config", """
            <configuration><packageSources><add key="Company" value="https://pkgs.company.test/feed/index.json" /></packageSources></configuration>
            """);
        _env["NuGetPackageSourceCredentials_Company"] = "Username=ci;Password=pat-ci";

        var source = Assert.Single(Reader().ForDirectory(_temp.Create("repo")).Sources, s => s.Name == "Company");

        Assert.Equal("ci", source.Credentials!.Username);
        Assert.Equal("pat-ci", source.Credentials.Password);
    }

    [Fact]
    public void EncryptedPasswordsOutsideWindowsGiveAClearProblem()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows can decrypt the password.");
        _temp.Write("repo/nuget.config", """
            <configuration>
              <packageSources><add key="Company" value="https://pkgs.company.test/feed/index.json" /></packageSources>
              <packageSourceCredentials><Company><add key="Username" value="me" /><add key="Password" value="AQAAANCMnd8BFdER" /></Company></packageSourceCredentials>
            </configuration>
            """);

        var source = Reader().ForDirectory(_temp.Create("repo")).Sources.Single(s => s.Name == "Company");

        Assert.Null(source.Credentials);
        Assert.Contains("ClearTextPassword", source.CredentialProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void FollowsPackageSourceMapping()
    {
        _temp.Write("repo/nuget.config", """
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="Company" value="https://pkgs.company.test/feed/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                <packageSource key="Company">
                  <package pattern="Company.*" />
                  <package pattern="Serilog.Company" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        var set = Reader().ForDirectory(_temp.Create("repo"));

        Assert.Equal(["Company"], set.For("Company.Core").Select(s => s.Name));
        Assert.Equal(["Company"], set.For("Serilog.Company").Select(s => s.Name));
        Assert.Equal(["nuget.org"], set.For("Serilog").Select(s => s.Name));
    }

    [Fact]
    public void WithoutMappingEveryFeedIsAsked()
    {
        _temp.Write("repo/nuget.config", """
            <configuration><packageSources><add key="Company" value="https://pkgs.company.test/feed/index.json" /></packageSources></configuration>
            """);

        var set = Reader().ForDirectory(_temp.Create("repo"));

        Assert.Equal(["nuget.org", "Company"], set.For("Anything").Select(s => s.Name));
    }
}
