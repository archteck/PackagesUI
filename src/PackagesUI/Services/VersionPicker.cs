using PackagesUI.Models;

namespace PackagesUI.Services;

/// <summary>How far an update may go from the version in use.</summary>
public enum UpdateLevel
{
    /// <summary>Same major and minor: 1.2.3 → 1.2.9.</summary>
    Patch,

    /// <summary>Same major: 1.2.3 → 1.9.0.</summary>
    Minor,

    /// <summary>Anything newer: 1.2.3 → 3.0.0.</summary>
    Major,
}

/// <summary>Picks versions to update to, like <c>dotnet list package --outdated</c>.</summary>
public static class VersionPicker
{
    /// <summary>
    /// Listed versions worth offering: stable ones, and prereleases when asked for or when the version in use
    /// is a prerelease itself.
    /// </summary>
    public static IEnumerable<NuGetVersion> Candidates(PackageInfo info, NuGetVersion? current, bool includePrerelease)
    {
        ArgumentNullException.ThrowIfNull(info);
        var allowPre = includePrerelease || current?.IsPrerelease == true;
        return info.Versions.Where(v => v.Listed && (allowPre || !v.Version.IsPrerelease)).Select(v => v.Version);
    }

    /// <summary>The newest version above <paramref name="current"/> within the level, or null when there's none.</summary>
    public static NuGetVersion? Latest(PackageInfo info, NuGetVersion current, bool includePrerelease, UpdateLevel level = UpdateLevel.Major)
    {
        ArgumentNullException.ThrowIfNull(current);
        return Candidates(info, current, includePrerelease)
            .Where(v => v > current && level switch
            {
                UpdateLevel.Patch => v.Major == current.Major && v.Minor == current.Minor,
                UpdateLevel.Minor => v.Major == current.Major,
                _ => true,
            })
            .Max();
    }

    /// <summary>The newest version overall (for the "Latest" column).</summary>
    public static NuGetVersion? Newest(PackageInfo info, bool includePrerelease, bool anyInUseIsPrerelease) =>
        Candidates(info, null, includePrerelease || anyInUseIsPrerelease).Max();
}
