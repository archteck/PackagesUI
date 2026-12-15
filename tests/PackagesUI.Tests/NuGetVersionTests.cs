using PackagesUI.Models;

namespace PackagesUI.Tests;

public sealed class NuGetVersionTests
{
    [Theory]
    [InlineData("1.0", "1.0.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("1.2.3.0", "1.2.3")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData(" 2.0.0-preview.1+abc ", "2.0.0-preview.1")]
    [InlineData("10", "10.0.0")]
    public void ParsesAndNormalizes(string text, string expected) =>
        Assert.Equal(expected, NuGetVersion.Parse(text).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("1.*")]
    [InlineData("[1.0,2.0)")]
    [InlineData("$(Version)")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3.4.5")]
    [InlineData("1.-2")]
    public void RejectsWhatIsNotOneVersion(string text) => Assert.False(NuGetVersion.TryParse(text, out _));

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.1", "1.1.0")]
    [InlineData("1.9.0", "1.10.0")]
    [InlineData("1.0.0-alpha", "1.0.0")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10")]
    [InlineData("1.0.0-alpha.10", "1.0.0-beta")]
    [InlineData("1.0.0-rc.1", "1.0.0-RC.2")]
    [InlineData("1.0.0.1", "1.0.1")]
    public void OrdersLikeNuGet(string lower, string higher)
    {
        Assert.True(NuGetVersion.Parse(lower) < NuGetVersion.Parse(higher));
        Assert.True(NuGetVersion.Parse(higher) > NuGetVersion.Parse(lower));
    }

    [Fact]
    public void EqualityIgnoresTrailingZerosLabelCaseAndMetadata()
    {
        Assert.Equal(NuGetVersion.Parse("1.0"), NuGetVersion.Parse("1.0.0.0"));
        Assert.Equal(NuGetVersion.Parse("1.0.0-RC"), NuGetVersion.Parse("1.0.0-rc+build"));
        Assert.Equal(NuGetVersion.Parse("1.0").GetHashCode(), NuGetVersion.Parse("1.0.0").GetHashCode());
    }
}
