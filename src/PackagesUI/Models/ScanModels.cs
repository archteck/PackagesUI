namespace PackagesUI.Models;

/// <summary>Where a version is written: the exact characters of the value in a file, so it can be replaced alone.</summary>
/// <param name="FilePath">The file that holds the value.</param>
/// <param name="Offset">Index of the value's first character in the file's text (after any BOM).</param>
/// <param name="Value">The value as it is written there.</param>
/// <param name="Line">1-based line, for display.</param>
public sealed record VersionLocation(string FilePath, int Offset, string Value, int Line);

/// <summary>What kind of declaration a version comes from.</summary>
public enum VersionSource
{
    /// <summary>Version on a PackageReference (project file or Directory.Build.props/targets).</summary>
    PackageReference,

    /// <summary>PackageVersion in Directory.Packages.props (central package management).</summary>
    CentralPackageVersion,

    /// <summary>VersionOverride on a PackageReference, under central package management.</summary>
    VersionOverride,

    /// <summary>GlobalPackageReference in Directory.Packages.props: used by every project.</summary>
    GlobalPackageReference,

    /// <summary>A PackageReference Update item that sets the version.</summary>
    UpdateItem,
}

/// <summary>
/// One place that declares a package's version. Several projects can share one slot (a PackageVersion in
/// Directory.Packages.props, a PackageReference in Directory.Build.props), and one slot is edited once.
/// </summary>
public sealed class VersionSlot
{
    public required string PackageId { get; init; }

    /// <summary>The file with the declaration (the PackageReference or PackageVersion item).</summary>
    public required string DeclaredIn { get; init; }

    public required VersionSource Source { get; init; }

    /// <summary>The version as written, e.g. 1.2.3, [1.0,2.0), 1.*, $(SomeVersion).</summary>
    public required string RawVersion { get; init; }

    /// <summary>The version after resolving an MSBuild property, when it is one plain version.</summary>
    public NuGetVersion? Version { get; init; }

    /// <summary>Where to write a new version, or null when the app can't (range, unresolved property...).</summary>
    public VersionLocation? Location { get; init; }

    /// <summary>The MSBuild property that holds the version, when the declaration uses one.</summary>
    public string? PropertyName { get; init; }

    /// <summary>Why the version can't be changed here, when Location is null.</summary>
    public string? NotEditableReason { get; init; }

    /// <summary>True when the item or its group has a Condition: it may not apply to every build.</summary>
    public bool IsConditional { get; init; }

    public bool IsEditable => Location is not null;

    /// <summary>Identifies the characters this slot writes, so two slots pointing at one property are edited once.</summary>
    public string? LocationKey => Location is { } l ? $"{l.FilePath}|{l.Offset}" : null;
}

/// <summary>A project's use of a package.</summary>
public sealed class PackageUsage
{
    public required ProjectInfo Project { get; init; }

    public required string PackageId { get; init; }

    /// <summary>Where the version comes from, or null when none was found (Problem says why).</summary>
    public VersionSlot? Slot { get; init; }

    public string? Problem { get; init; }
}

/// <summary>A project file found by the scan.</summary>
public sealed class ProjectInfo
{
    public required string ProjectPath { get; init; }

    public string Name => Path.GetFileNameWithoutExtension(ProjectPath);

    /// <summary>Central package management is on for this project.</summary>
    public bool CentralManagement { get; set; }

    public string? PackagesPropsPath { get; set; }

    /// <summary>Set when the project file couldn't be read.</summary>
    public string? Problem { get; set; }

    public List<PackageUsage> Packages { get; } = [];
}

/// <summary>What a scan found.</summary>
public sealed class ScanResult
{
    public List<ProjectInfo> Projects { get; } = [];

    /// <summary>Every version declaration, including PackageVersion entries no project uses.</summary>
    public List<VersionSlot> Slots { get; } = [];

    /// <summary>Files that couldn't be read, with the reason.</summary>
    public List<string> Problems { get; } = [];
}
