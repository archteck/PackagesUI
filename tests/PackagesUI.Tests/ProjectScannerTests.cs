using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class ProjectScannerTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static PackageUsage Usage(ScanResult result, string project, string id) =>
        result.Projects.Single(p => p.Name == project).Packages.Single(u => u.PackageId == id);

    private static string Text(VersionLocation location) =>
        MsBuildFile.ReadText(location.FilePath).Substring(location.Offset, location.Value.Length);

    [Fact]
    public void ReadsVersionsFromAttributesAndElements()
    {
        _temp.Write("app/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" Version="3.1.1" />
                <PackageReference Include="Dapper">
                  <Version>2.0.123</Version>
                </PackageReference>
                <PackageReference Include = 'Humanizer'   Version = '2.14.1'/>
              </ItemGroup>
            </Project>
            """);

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        var project = Assert.Single(result.Projects);
        Assert.False(project.CentralManagement);
        Assert.Equal(["Dapper", "Humanizer", "Serilog"], project.Packages.Select(p => p.PackageId));
        foreach (var (id, version) in new[] { ("Serilog", "3.1.1"), ("Dapper", "2.0.123"), ("Humanizer", "2.14.1") })
        {
            var slot = Usage(result, "App", id).Slot!;
            Assert.Equal(version, slot.Version!.ToString());
            Assert.Equal(VersionSource.PackageReference, slot.Source);
            Assert.Equal(version, Text(slot.Location!));
        }

        Assert.Equal(5, Usage(result, "App", "Dapper").Slot!.Location!.Line);
    }

    [Fact]
    public void FollowsCentralPackageManagement()
    {
        _temp.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="3.1.1" />
                <PackageVersion Include="Polly" Version="8.4.0" />
                <PackageVersion Include="Unused.Package" Version="1.0.0" />
                <GlobalPackageReference Include="Nerdbank.GitVersioning" Version="3.6.143" />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("src/A/A.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" />
                <PackageReference Include="Polly" VersionOverride="7.2.4" />
                <PackageReference Include="Missing.Package" />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("src/B/B.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Serilog" />
                <PackageReference Include="Polly" />
              </ItemGroup>
            </Project>
            """);

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        Assert.All(result.Projects, p => Assert.True(p.CentralManagement));
        var serilogA = Usage(result, "A", "Serilog").Slot!;
        Assert.Same(serilogA, Usage(result, "B", "Serilog").Slot);
        Assert.Equal(VersionSource.CentralPackageVersion, serilogA.Source);
        Assert.EndsWith("Directory.Packages.props", serilogA.Location!.FilePath, StringComparison.Ordinal);

        var overridden = Usage(result, "A", "Polly").Slot!;
        Assert.Equal(VersionSource.VersionOverride, overridden.Source);
        Assert.Equal("7.2.4", overridden.Version!.ToString());
        Assert.Equal("8.4.0", Usage(result, "B", "Polly").Slot!.Version!.ToString());

        Assert.Null(Usage(result, "A", "Missing.Package").Slot);
        Assert.NotNull(Usage(result, "A", "Missing.Package").Problem);

        Assert.Equal(VersionSource.GlobalPackageReference, Usage(result, "B", "Nerdbank.GitVersioning").Slot!.Source);
        Assert.Contains(result.Slots, s => s.PackageId == "Unused.Package");
    }

    [Fact]
    public void ResolvesVersionPropertiesAndSharesTheirLocation()
    {
        _temp.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <AvaloniaVersion>11.0.0</AvaloniaVersion>
              </PropertyGroup>
            </Project>
            """);
        _temp.Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Avalonia" Version="$(AvaloniaVersion)" />
                <PackageReference Include="Avalonia.Desktop" Version="$(AvaloniaVersion)" />
                <PackageReference Include="Other" Version="$(NotSet)" />
              </ItemGroup>
            </Project>
            """);

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        var a = Usage(result, "App", "Avalonia").Slot!;
        var b = Usage(result, "App", "Avalonia.Desktop").Slot!;
        Assert.Equal("AvaloniaVersion", a.PropertyName);
        Assert.Equal("11.0.0", a.Version!.ToString());
        Assert.EndsWith("Directory.Build.props", a.Location!.FilePath, StringComparison.Ordinal);
        Assert.Equal(a.LocationKey, b.LocationKey);

        var other = Usage(result, "App", "Other").Slot!;
        Assert.False(other.IsEditable);
        Assert.Contains("NotSet", other.NotEditableReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[1.0,2.0)", "range")]
    [InlineData("1.*", "Floating")]
    [InlineData("$(A).$(B)", "properties")]
    public void LeavesRangesAndExpressionsAlone(string version, string reason)
    {
        _temp.Write("App/App.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Pkg" Version="{version}" />
              </ItemGroup>
            </Project>
            """);

        var slot = Usage(ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken), "App", "Pkg").Slot!;

        Assert.False(slot.IsEditable);
        Assert.Null(slot.Version);
        Assert.Contains(reason, slot.NotEditableReason, StringComparison.Ordinal);
    }

    [Fact]
    public void MarksConditionalItemsAndUsesUpdateItems()
    {
        _temp.Write("Directory.Build.targets", """
            <Project>
              <ItemGroup>
                <PackageReference Update="Serilog" Version="4.0.0" />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Legacy" Version="1.0.0" />
              </ItemGroup>
              <ItemGroup>
                <PackageReference Include="Serilog" Version="3.0.0" />
              </ItemGroup>
            </Project>
            """);

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        Assert.True(Usage(result, "App", "Legacy").Slot!.IsConditional);
        var serilog = Usage(result, "App", "Serilog").Slot!;
        Assert.Equal(VersionSource.UpdateItem, serilog.Source);
        Assert.Equal("4.0.0", serilog.Version!.ToString());
    }

    [Fact]
    public void SkipsBuildOutputAndHiddenFoldersAndReportsBadXml()
    {
        _temp.Write("App/App.csproj", "<Project><ItemGroup><PackageReference Include=\"A\" Version=\"1.0.0\" /></ItemGroup></Project>");
        _temp.Write("App/obj/Generated.csproj", "<Project />");
        _temp.Write(".git/Hidden.csproj", "<Project />");
        _temp.Write("Broken/Broken.csproj", "<Project>");

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        Assert.Equal(["App", "Broken"], result.Projects.Select(p => p.Name));
        Assert.NotNull(result.Projects[1].Problem);
        Assert.Single(result.Problems);
    }

    [Fact]
    public void PositionsSurviveCrlfAndBom()
    {
        var path = Path.Combine(_temp.Create("App"), "App.csproj");
        var text = "<Project>\r\n  <ItemGroup>\r\n    <PackageReference Include=\"A\" Version=\"1.2.3\" />\r\n    <PackageReference Include=\"B\">\r\n      <Version>4.5.6</Version>\r\n    </PackageReference>\r\n  </ItemGroup>\r\n</Project>\r\n";
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(text)]);

        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);

        Assert.Equal("1.2.3", Text(Usage(result, "App", "A").Slot!.Location!));
        Assert.Equal("4.5.6", Text(Usage(result, "App", "B").Slot!.Location!));
    }
}
