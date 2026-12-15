using System.Text;
using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class VersionEditorTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ChangesOnlyTheVersionCharacters()
    {
        var original = "<Project>\r\n  <!-- keep me -->\r\n  <ItemGroup>\r\n    <PackageReference   Include=\"A\"   Version=\"1.2.3\"/>\r\n    <PackageReference Include=\"B\"><Version> 4.5.6 </Version></PackageReference>\r\n  </ItemGroup>\r\n</Project>";
        var path = Path.Combine(_temp.Create("App"), "App.csproj");
        File.WriteAllText(path, original, new UTF8Encoding(true));
        var result = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);
        var usages = result.Projects[0].Packages;

        VersionEditor.Apply([
            new VersionEdit(usages.Single(u => u.PackageId == "A").Slot!.Location!, "1.10.0"),
            new VersionEdit(usages.Single(u => u.PackageId == "B").Slot!.Location!, "5.0.0-rc.1"),
        ]);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        Assert.Equal(original.Replace("1.2.3", "1.10.0", StringComparison.Ordinal).Replace("4.5.6", "5.0.0-rc.1", StringComparison.Ordinal),
            "" + Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public void RefusesWhenTheFileChangedSinceTheScan()
    {
        var path = _temp.Write("App/App.csproj", "<Project><ItemGroup><PackageReference Include=\"A\" Version=\"1.2.3\" /></ItemGroup></Project>");
        var location = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken).Projects[0].Packages[0].Slot!.Location!;
        File.WriteAllText(path, "<Project><ItemGroup><PackageReference Include=\"A\" Version=\"2.0.0\" /></ItemGroup></Project>");

        var ex = Assert.Throws<FileChangedOnDiskException>(() => VersionEditor.Apply([new VersionEdit(location, "3.0.0")]));

        Assert.Equal(path, ex.FilePath);
        Assert.Contains("2.0.0", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void WritesNothingWhenAnyFileIsStale()
    {
        var a = _temp.Write("A/A.csproj", "<Project><ItemGroup><PackageReference Include=\"X\" Version=\"1.0.0\" /></ItemGroup></Project>");
        var b = _temp.Write("B/B.csproj", "<Project><ItemGroup><PackageReference Include=\"X\" Version=\"1.0.0\" /></ItemGroup></Project>");
        var scan = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken);
        var edits = scan.Projects.Select(p => new VersionEdit(p.Packages[0].Slot!.Location!, "2.0.0")).ToList();
        File.WriteAllText(b, "<Project></Project>");

        Assert.Throws<FileChangedOnDiskException>(() => VersionEditor.Apply(edits));

        Assert.Contains("1.0.0", File.ReadAllText(a), StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsValuesThatWouldBreakTheXml()
    {
        _temp.Write("App/App.csproj", "<Project><ItemGroup><PackageReference Include=\"A\" Version=\"1.2.3\" /></ItemGroup></Project>");
        var location = ProjectScanner.Scan(_temp.Root, TestContext.Current.CancellationToken).Projects[0].Packages[0].Slot!.Location!;

        Assert.Throws<ArgumentException>(() => VersionEditor.Apply([new VersionEdit(location, "1.0\" Evil=\"x")]));
    }
}
