using System.Globalization;

namespace PackagesUI.Models;

/// <summary>
/// A NuGet package version (SemVer 2 with an optional fourth number), compared the way NuGet does:
/// numbers first, then a release without a label is newer than one with a label. Build metadata is ignored.
/// </summary>
public sealed class NuGetVersion : IComparable<NuGetVersion>, IEquatable<NuGetVersion>
{
    private NuGetVersion(int major, int minor, int patch, int revision, string release)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Release = release;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public int Revision { get; }

    /// <summary>The prerelease label without the dash, or empty for a stable version.</summary>
    public string Release { get; }

    public bool IsPrerelease => Release.Length > 0;

    public static NuGetVersion Parse(string text) =>
        TryParse(text, out var version) ? version : throw new FormatException($"'{text}' is not a NuGet version.");

    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NuGetVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim();
        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            s = s[..plus];
        }

        var release = string.Empty;
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            release = s[(dash + 1)..];
            s = s[..dash];
            if (release.Length == 0 || release.Split('.').Any(p => p.Length == 0 || !p.All(IsLabelChar)))
            {
                return false;
            }
        }

        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit)
                || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = new NuGetVersion(numbers[0], numbers[1], numbers[2], numbers[3], release);
        return true;
    }

    private static bool IsLabelChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '-';

    /// <summary>The normalized form NuGet uses: 1.0 becomes 1.0.0, the fourth number only when it isn't 0.</summary>
    public override string ToString()
    {
        var core = Revision > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}.{Revision}")
            : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        return IsPrerelease ? core + "-" + Release : core;
    }

    public int CompareTo(NuGetVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var c = Major.CompareTo(other.Major);
        if (c == 0) c = Minor.CompareTo(other.Minor);
        if (c == 0) c = Patch.CompareTo(other.Patch);
        if (c == 0) c = Revision.CompareTo(other.Revision);
        if (c != 0)
        {
            return c;
        }

        if (!IsPrerelease || !other.IsPrerelease)
        {
            return other.IsPrerelease.CompareTo(IsPrerelease);
        }

        var a = Release.Split('.');
        var b = other.Release.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNum = int.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var x);
            var bNum = int.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var y);
            c = (aNum, bNum) switch
            {
                (true, true) => x.CompareTo(y),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(a[i], b[i], StringComparison.OrdinalIgnoreCase),
            };
            if (c != 0)
            {
                return c;
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    public bool Equals(NuGetVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is NuGetVersion other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Major, Minor, Patch, Revision, Release.ToUpperInvariant());

    public static bool operator ==(NuGetVersion? left, NuGetVersion? right) => left?.Equals(right) ?? right is null;

    public static bool operator !=(NuGetVersion? left, NuGetVersion? right) => !(left == right);

    public static bool operator <(NuGetVersion? left, NuGetVersion? right) => Compare(left, right) < 0;

    public static bool operator >(NuGetVersion? left, NuGetVersion? right) => Compare(left, right) > 0;

    public static bool operator <=(NuGetVersion? left, NuGetVersion? right) => Compare(left, right) <= 0;

    public static bool operator >=(NuGetVersion? left, NuGetVersion? right) => Compare(left, right) >= 0;

    private static int Compare(NuGetVersion? left, NuGetVersion? right) =>
        left is null ? (right is null ? 0 : -1) : left.CompareTo(right);
}
