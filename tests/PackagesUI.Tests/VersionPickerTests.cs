using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.Tests;

public sealed class VersionPickerTests
{
    private static readonly PackageInfo Info = new("Pkg",
    [
        .. new[] { "1.0.0", "1.0.5", "1.2.0", "1.3.0-beta", "2.0.0", "2.1.0", "3.0.0-preview.1" }
            .Select(v => new PackageVersionInfo(NuGetVersion.Parse(v), true, null, [])),
        new PackageVersionInfo(NuGetVersion.Parse("2.2.0"), Listed: false, null, []),
    ]);

    [Theory]
    [InlineData("1.0.0", UpdateLevel.Patch, false, "1.0.5")]
    [InlineData("1.0.0", UpdateLevel.Minor, false, "1.2.0")]
    [InlineData("1.0.0", UpdateLevel.Major, false, "2.1.0")]
    [InlineData("1.0.0", UpdateLevel.Major, true, "3.0.0-preview.1")]
    [InlineData("1.2.0", UpdateLevel.Minor, true, "1.3.0-beta")]
    [InlineData("1.3.0-beta", UpdateLevel.Minor, false, null)]
    [InlineData("2.1.0", UpdateLevel.Major, false, null)]
    public void PicksTheNewestWithinTheLevel(string current, UpdateLevel level, bool pre, string? expected)
    {
        var latest = VersionPicker.Latest(Info, NuGetVersion.Parse(current), pre, level);

        Assert.Equal(expected, latest?.ToString());
    }

    [Fact]
    public void SkipsUnlistedVersions() =>
        Assert.DoesNotContain(VersionPicker.Candidates(Info, null, true), v => v.ToString() == "2.2.0");
}
