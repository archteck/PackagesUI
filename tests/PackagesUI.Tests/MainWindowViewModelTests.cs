using ArchTeck.AppKit.Updates;
using PackagesUI.Models;
using PackagesUI.Services;
using PackagesUI.ViewModels;

namespace PackagesUI.Tests;

public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly FakeSource _source = new();
    private readonly string _repos;
    private readonly string _packagesProps;
    private readonly string _petClinic;

    public MainWindowViewModelTests()
    {
        _repos = _temp.Create("repos");
        _packagesProps = _temp.Write("repos/Bookstore/Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="3.1.1" />
                <PackageVersion Include="Polly" Version="8.4.0" />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("repos/Bookstore/src/Bookstore.Api/Bookstore.Api.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" />
                <PackageReference Include="Polly" />
              </ItemGroup>
            </Project>
            """);
        _petClinic = _temp.Write("repos/PetClinic/PetClinic.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" Version="4.0.0" />
                <PackageReference Include="Old.Package" Version="1.0.0" />
                <PackageReference Include="Vuln.Package" Version="1.0.0" />
                <PackageReference Include="Private.Package" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        _source.Add("Serilog", "3.1.1", "3.1.2", "4.0.0", "4.1.0", "5.0.0-dev.1");
        _source.Add("Polly", "8.4.0", "8.5.0");
        _source.Add("Old.Package", "1.0.0");
        _source.Set("Old.Package", "1.0.0", v => v with { Deprecation = new DeprecationInfo(["Legacy"], "Gone", "New.Package") });
        _source.Add("Vuln.Package", "1.0.0", "1.0.1");
        _source.Set("Vuln.Package", "1.0.0", v => v with { Vulnerabilities = [new VulnerabilityInfo("https://example.test/adv", 3)] });
    }

    public void Dispose() => _temp.Dispose();

    // No real user NuGet.Config in tests: only the files written here, and no environment.
    private NuGetConfigReader Configs() => new(Path.Combine(_temp.Root, "user-nuget.config"), _ => null);

    private async Task<MainWindowViewModel> ScannedAsync(bool confirm = true)
    {
        var vm = new MainWindowViewModel(new NoUpdates(), new SettingsStore(Path.Combine(_temp.Root, "settings.json")), _source, Configs())
        {
            Confirm = (_, _, _) => Task.FromResult(confirm),
        };
        await vm.InitializeAsync();
        vm.ProjectRoot = _repos;
        await vm.ScanCommand.ExecuteAsync(null);
        return vm;
    }

    private static PackageRowViewModel Row(MainWindowViewModel vm, string id) => vm.Packages.Single(p => p.Id == id);

    [Fact]
    public async Task ListsPackagesWithTheirProblems()
    {
        var vm = await ScannedAsync();

        Assert.Equal(["Old.Package", "Polly", "Private.Package", "Serilog", "Vuln.Package"], vm.Packages.Select(p => p.Id));
        var serilog = Row(vm, "Serilog");
        Assert.Equal("3.1.1, 4.0.0", serilog.VersionsText);
        Assert.Equal("4.1.0", serilog.LatestText);
        Assert.True(serilog.IsOutdated);
        Assert.True(serilog.IsInconsistent);
        Assert.Equal("2 projects", serilog.ProjectsText);
        Assert.True(Row(vm, "Old.Package").IsDeprecated);
        Assert.False(Row(vm, "Old.Package").IsOutdated);
        Assert.Contains(Row(vm, "Vuln.Package").Badges, b => b.Text == "Vulnerable · Critical");
        Assert.Contains(Row(vm, "Private.Package").Badges, b => b.Text == "Not on your feeds");
        Assert.Equal("5 packages · 1 vulnerable · 1 deprecated · 3 outdated · 1 with mixed versions", vm.Summary);
        Assert.Equal(["All projects", "Bookstore.Api", "PetClinic"], vm.Projects.Select(p => p.Title));
    }

    [Fact]
    public async Task FiltersByProjectStatusTextAndPrerelease()
    {
        var vm = await ScannedAsync();

        vm.SelectedProject = vm.Projects.Single(p => p.Title == "Bookstore.Api");
        Assert.Equal(["Polly", "Serilog"], vm.Packages.Select(p => p.Id));

        vm.SelectedProject = vm.Projects[0];
        vm.FilterIndex = (int)PackageFilter.Vulnerable;
        Assert.Equal(["Vuln.Package"], vm.Packages.Select(p => p.Id));

        vm.FilterIndex = (int)PackageFilter.All;
        vm.PackageFilterText = "pol";
        Assert.Equal(["Polly"], vm.Packages.Select(p => p.Id));

        vm.PackageFilterText = null;
        vm.IncludePrerelease = true;
        Assert.Equal("5.0.0-dev.1", Row(vm, "Serilog").LatestText);
    }

    [Fact]
    public async Task ShowsWhereTheVersionIsSet()
    {
        var vm = await ScannedAsync();

        vm.SelectedPackage = Row(vm, "Serilog");

        Assert.Equal(2, vm.Slots.Count);
        Assert.Contains(vm.Slots, s => s.LocationText.StartsWith("PackageVersion in Bookstore", StringComparison.Ordinal)
                                       && s.UsedByText == "Used by Bookstore.Api");
        Assert.Equal("4.1.0", vm.SelectedTarget);
        Assert.Equal(["4.1.0", "4.0.0", "3.1.2", "3.1.1"], vm.TargetVersions);
        Assert.True(vm.CanAlign);
        Assert.Equal("Use 4.0.0 everywhere", vm.AlignText);

        vm.SelectedPackage = Row(vm, "Vuln.Package");
        Assert.Contains("Critical vulnerability", Assert.Single(vm.Slots).Notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdatesTheTickedPlaces()
    {
        var vm = await ScannedAsync();
        vm.SelectedPackage = Row(vm, "Serilog");
        vm.Slots.Single(s => s.LocationText.Contains("PetClinic", StringComparison.Ordinal)).IsSelected = false;

        await vm.UpdateSelectedCommand.ExecuteAsync(null);

        Assert.Contains("""<PackageVersion Include="Serilog" Version="4.1.0" />""", File.ReadAllText(_packagesProps), StringComparison.Ordinal);
        Assert.Contains("""<PackageReference Include="Serilog" Version="4.0.0" />""", File.ReadAllText(_petClinic), StringComparison.Ordinal);
        Assert.Equal("4.0.0, 4.1.0", Row(vm, "Serilog").VersionsText);
        Assert.Same(Row(vm, "Serilog"), vm.SelectedPackage);
    }

    [Fact]
    public async Task AlignsMixedVersions()
    {
        var vm = await ScannedAsync();
        vm.SelectedPackage = Row(vm, "Serilog");

        await vm.AlignCommand.ExecuteAsync(null);

        Assert.Equal("4.0.0", Row(vm, "Serilog").VersionsText);
        Assert.False(Row(vm, "Serilog").IsInconsistent);
    }

    [Fact]
    public async Task UpdatesEverythingOutdatedWithinTheLevel()
    {
        var vm = await ScannedAsync();
        vm.BulkLevelIndex = (int)UpdateLevel.Patch;

        await vm.UpdateAllCommand.ExecuteAsync(null);

        Assert.Equal("3.1.2, 4.0.0", Row(vm, "Serilog").VersionsText);
        Assert.Equal("8.4.0", Row(vm, "Polly").VersionsText);
        Assert.Equal("1.0.1", Row(vm, "Vuln.Package").VersionsText);
        Assert.False(Row(vm, "Vuln.Package").IsVulnerable);

        vm.BulkLevelIndex = (int)UpdateLevel.Major;
        await vm.UpdateAllCommand.ExecuteAsync(null);
        Assert.Equal("4.1.0", Row(vm, "Serilog").VersionsText);
        Assert.Equal("8.5.0", Row(vm, "Polly").VersionsText);
    }

    [Fact]
    public async Task ChangesNothingWhenNotConfirmed()
    {
        var before = File.ReadAllText(_packagesProps);
        var vm = await ScannedAsync(confirm: false);

        await vm.UpdateAllCommand.ExecuteAsync(null);

        Assert.Equal(before, File.ReadAllText(_packagesProps));
    }

    [Fact]
    public async Task RemembersTheFolderAndChoices()
    {
        var vm = await ScannedAsync();
        vm.IncludePrerelease = true;
        vm.BulkLevelIndex = 2;

        var again = new MainWindowViewModel(new NoUpdates(), new SettingsStore(Path.Combine(_temp.Root, "settings.json")), _source, Configs());
        await again.InitializeAsync();

        Assert.Equal(_repos, again.ProjectRoot);
        Assert.True(again.IncludePrerelease);
        Assert.Equal(2, again.BulkLevelIndex);
        Assert.NotEmpty(again.Packages);
    }

    [Fact]
    public async Task LooksPackagesUpOnTheFeedsOfTheirProjects()
    {
        _temp.Write("repos/PetClinic/nuget.config", """
            <configuration>
              <packageSources>
                <add key="Company" value="https://pkgs.company.test/feed/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                <packageSource key="Company"><package pattern="Private.*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        _source.Add("Private.Package", "1.0.0", "1.1.0");
        var vm = await ScannedAsync();

        Assert.Equal(["Company"], _source.FeedsAsked["Private.Package"].Select(f => f.Name));
        Assert.Equal(["nuget.org"], _source.FeedsAsked["Serilog"].Select(f => f.Name).Distinct());
        Assert.Equal(["nuget.org"], _source.FeedsAsked["Polly"].Select(f => f.Name));
        Assert.True(Row(vm, "Private.Package").IsOutdated);
        Assert.Equal("Feeds: nuget.org, Company", vm.FeedsText);

        vm.SelectedPackage = Row(vm, "Private.Package");
        Assert.EndsWith("From Company", vm.DetailSubtitle, StringComparison.Ordinal);
        Assert.False(vm.CanOpenNuGetOrg);
    }

    [Fact]
    public async Task ShowsFeedErrors()
    {
        _temp.Write("repos/PetClinic/nuget.config", """
            <configuration>
              <packageSources><clear /><add key="Company" value="https://pkgs.company.test/feed/index.json" /></packageSources>
            </configuration>
            """);
        _source.FailingFeeds["Company"] = "the feed refused the login (401).";
        var vm = await ScannedAsync();

        Assert.Contains(Row(vm, "Old.Package").Badges, b => b.Text == "Lookup failed");
        vm.SelectedPackage = Row(vm, "Old.Package");
        Assert.Contains("Company: the feed refused the login (401).", vm.DetailNote, StringComparison.Ordinal);
        Assert.Contains("refused the login", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffersToSignInToAzureArtifacts()
    {
        _temp.Write("repos/PetClinic/nuget.config", """
            <configuration>
              <packageSources><add key="Company" value="https://pkgs.dev.azure.com/company/_packaging/main/nuget/v3/index.json" /></packageSources>
              <packageSourceMapping>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                <packageSource key="Company"><package pattern="Private.*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        _source.Add("Private.Package", "1.0.0", "1.1.0");
        _source.SignInFeeds.Add("Company");
        _source.FailingFeeds["Company"] = "Azure Artifacts needs you to sign in (401).";
        var vm = await ScannedAsync();

        Assert.True(vm.NeedsSignIn);
        Assert.StartsWith("Company (Azure Artifacts)", vm.SignInText, StringComparison.Ordinal);
        Assert.Contains(Row(vm, "Private.Package").Badges, b => b.Text == "Lookup failed");

        await vm.SignInCommand.ExecuteAsync(null);

        Assert.False(vm.NeedsSignIn);
        Assert.True(Row(vm, "Private.Package").IsOutdated);
    }

    [Fact]
    public void PlanGivesASharedPropertyTheLowestTarget()
    {
        var location = new VersionLocation("/x/Directory.Build.props", 10, "11.0.0", 3);
        VersionSlot Slot(string id) => new()
        {
            PackageId = id, DeclaredIn = "/x/App.csproj", Source = VersionSource.PackageReference, RawVersion = "11.0.0",
            Version = NuGetVersion.Parse("11.0.0"), Location = location, PropertyName = "AvaloniaVersion",
        };

        var plan = MainWindowViewModel.PlanEdits([
            ("Avalonia", Slot("Avalonia"), NuGetVersion.Parse("11.2.0")),
            ("Avalonia.Desktop", Slot("Avalonia.Desktop"), NuGetVersion.Parse("11.1.0")),
        ]);

        var (edit, label) = Assert.Single(plan);
        Assert.Equal("11.1.0", edit.NewValue);
        Assert.Equal("$(AvaloniaVersion) (Avalonia, Avalonia.Desktop): 11.0.0 → 11.1.0", label);
    }

    private sealed class NoUpdates : IUpdateService
    {
        public Task<ReleaseInfo?> GetLatestReleaseAsync(CancellationToken ct = default) => Task.FromResult<ReleaseInfo?>(null);

        public bool IsUpdateAvailable(Version latest) => false;

        public Task<string> DownloadAssetAsync(string url, IProgress<double>? progress = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public string ExtractToNewFolder(string zipPath, string? versionLabel = null) => throw new NotSupportedException();

        public bool StartUpdaterAndExit(string extractedDir) => throw new NotSupportedException();
    }
}
