using PackagesUI.Models;

namespace PackagesUI.Services;

/// <summary>
/// Finds the project files under a folder and the NuGet packages each one references, the way MSBuild sees
/// them from the files alone: PackageReference items in the project and in Directory.Build.props/targets,
/// central package management (Directory.Packages.props: PackageVersion, GlobalPackageReference,
/// VersionOverride) and versions that come from a plain $(Property).
/// </summary>
public static class ProjectScanner
{
    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "packages", "artifacts",
    };

    public static ScanResult Scan(string root, CancellationToken ct = default)
    {
        var result = new ScanResult();
        var files = new Dictionary<string, MsBuildFile?>(StringComparer.Ordinal);
        var slots = new Dictionary<string, VersionSlot>(StringComparer.Ordinal);
        var props = new HashSet<string>(StringComparer.Ordinal);

        foreach (var projectPath in FindProjects(root, ct))
        {
            ct.ThrowIfCancellationRequested();
            var project = new ProjectInfo { ProjectPath = projectPath };
            result.Projects.Add(project);
            var file = Load(projectPath, files, result);
            if (file is null)
            {
                project.Problem = result.Problems[^1];
                continue;
            }

            var dir = Path.GetDirectoryName(projectPath)!;
            var buildProps = FindUp(dir, "Directory.Build.props", files, result);
            var buildTargets = FindUp(dir, "Directory.Build.targets", files, result);
            var packagesProps = FindUp(dir, "Directory.Packages.props", files, result);

            // MSBuild order: Directory.Build.props, Directory.Packages.props, the project, Directory.Build.targets.
            MsBuildFile?[] chain = [buildProps, packagesProps, file, buildTargets];
            var central = chain.Select(f => f?.ManagesVersionsCentrally).LastOrDefault(v => v is not null) ?? false;
            project.CentralManagement = central && packagesProps is not null;
            project.PackagesPropsPath = project.CentralManagement ? packagesProps!.Path : null;
            if (project.CentralManagement)
            {
                props.Add(packagesProps!.Path);
            }

            var references = new Dictionary<string, (ItemDecl Item, MsBuildFile File)>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in new[] { buildProps, file, buildTargets })
            {
                foreach (var item in source?.PackageReferences ?? [])
                {
                    references[item.Id] = (item, source!);
                }
            }

            if (project.CentralManagement)
            {
                foreach (var item in packagesProps!.GlobalPackageReferences)
                {
                    references[item.Id] = (item, packagesProps);
                }
            }

            foreach (var (id, (item, from)) in references.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase))
            {
                project.Packages.Add(Resolve(project, id, item, from, chain, packagesProps, slots));
            }
        }

        // PackageVersion entries no scanned project uses still belong in the list.
        foreach (var path in props)
        {
            if (files[path] is not { } packagesProps)
            {
                continue;
            }

            foreach (var item in packagesProps.PackageVersions)
            {
                GetSlot(item.Id, item.Version, item, packagesProps, VersionSource.CentralPackageVersion,
                    [null, packagesProps, null, null], slots);
            }
        }

        result.Slots.AddRange(slots.Values);
        return result;
    }

    private static PackageUsage Resolve(ProjectInfo project, string id, ItemDecl item, MsBuildFile from,
        MsBuildFile?[] chain, MsBuildFile? packagesProps, Dictionary<string, VersionSlot> slots)
    {
        VersionSlot? slot = null;
        string? problem = null;
        var isGlobal = ReferenceEquals(from, packagesProps) && project.CentralManagement;
        if (isGlobal)
        {
            slot = GetSlot(id, item.Version, item, from, VersionSource.GlobalPackageReference, chain, slots);
        }
        else if (project.CentralManagement)
        {
            if (item.VersionOverride is not null)
            {
                slot = GetSlot(id, item.VersionOverride, item, from, VersionSource.VersionOverride, chain, slots);
            }
            else if (packagesProps!.PackageVersions.LastOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) is { } pv)
            {
                slot = GetSlot(id, pv.Version, pv, packagesProps, VersionSource.CentralPackageVersion, chain, slots);
            }
            else
            {
                problem = $"No PackageVersion for {id} in {packagesProps.Path}";
            }
        }
        else if (item.Version is not null)
        {
            slot = GetSlot(id, item.Version, item, from, VersionSource.PackageReference, chain, slots);
        }
        else
        {
            problem = "No version: the PackageReference has no Version.";
        }

        // Update items in a later file set the version over what came before (not used with central management).
        if (!project.CentralManagement)
        {
            var fromIndex = Array.IndexOf(chain, from);
            for (var i = Math.Max(fromIndex, 0); i < chain.Length; i++)
            {
                if (chain[i]?.PackageReferenceUpdates.LastOrDefault(u => string.Equals(u.Id, id, StringComparison.OrdinalIgnoreCase)) is { } update)
                {
                    slot = GetSlot(id, update.Version, update, chain[i]!, VersionSource.UpdateItem, chain, slots);
                    problem = null;
                }
            }
        }

        return new PackageUsage { Project = project, PackageId = id, Slot = slot, Problem = problem };
    }

    private static VersionSlot GetSlot(string id, ValueDecl? value, ItemDecl item, MsBuildFile declaredIn, VersionSource source,
        MsBuildFile?[] chain, Dictionary<string, VersionSlot> slots)
    {
        var raw = value?.Value ?? string.Empty;
        var location = value?.Location;
        string? propertyName = null;
        string? reason = null;

        if (MsBuildFile.PropertyReference(raw) is { } property)
        {
            propertyName = property;
            (location, raw, reason) = ResolveProperty(property, chain);
        }
        else if (raw.Contains("$(", StringComparison.Ordinal))
        {
            location = null;
            reason = "The version is built from MSBuild properties: edit it by hand.";
        }

        NuGetVersion? version = null;
        if (reason is null)
        {
            if (NuGetVersion.TryParse(raw, out var parsed))
            {
                version = parsed;
            }
            else
            {
                location = null;
                reason = raw.Length == 0
                    ? "No version."
                    : raw.Contains('*', StringComparison.Ordinal)
                        ? "Floating version: NuGet picks the newest match on restore."
                        : "Version range: edit it by hand.";
            }
        }

        if (location is null && reason is null)
        {
            reason = "The value can't be changed in place (entities or CDATA in the file).";
        }

        // One slot per place written; slots with no place are kept per declaration.
        var key = location is { } l
            ? $"{l.FilePath}|{l.Offset}|{id.ToUpperInvariant()}"
            : $"{declaredIn.Path}|{source}|{id.ToUpperInvariant()}|{raw}";
        if (slots.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var slot = new VersionSlot
        {
            PackageId = id,
            DeclaredIn = declaredIn.Path,
            Source = source,
            RawVersion = raw,
            Version = version,
            Location = location,
            PropertyName = propertyName,
            NotEditableReason = location is null ? reason : null,
            IsConditional = item.IsConditional,
        };
        slots[key] = slot;
        return slot;
    }

    private static (VersionLocation? Location, string Raw, string? Reason) ResolveProperty(string property, MsBuildFile?[] chain)
    {
        for (var i = chain.Length - 1; i >= 0; i--)
        {
            if (chain[i] is not { } file)
            {
                continue;
            }

            if (file.ConditionalProperties.Contains(property))
            {
                return (null, $"$({property})", $"$({property}) is set under a condition: edit it by hand.");
            }

            if (file.Properties.TryGetValue(property, out var value))
            {
                if (MsBuildFile.PropertyReference(value.Value) is not null || value.Value.Contains("$(", StringComparison.Ordinal))
                {
                    return (null, value.Value, $"$({property}) uses other properties: edit it by hand.");
                }

                return (value.Location, value.Value, null);
            }
        }

        return (null, $"$({property})", $"$({property}) isn't set in the project or its Directory.*.props files.");
    }

    private static MsBuildFile? Load(string path, Dictionary<string, MsBuildFile?> files, ScanResult result)
    {
        if (files.TryGetValue(path, out var cached))
        {
            return cached;
        }

        MsBuildFile? file = null;
        try
        {
            file = MsBuildFile.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            result.Problems.Add($"{path}: {ex.Message}");
        }

        files[path] = file;
        return file;
    }

    private static MsBuildFile? FindUp(string dir, string name, Dictionary<string, MsBuildFile?> files, ScanResult result)
    {
        for (var current = new DirectoryInfo(dir); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, name);
            if (File.Exists(candidate))
            {
                return Load(candidate, files, result);
            }
        }

        return null;
    }

    /// <summary>Project files under the folder, skipping build output, hidden folders and links.</summary>
    public static List<string> FindProjects(string root, CancellationToken ct = default)
    {
        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                found.AddRange(Directory.EnumerateFiles(dir)
                    .Where(f => ProjectExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)));
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var info = new DirectoryInfo(sub);
                    if (info.Name.StartsWith('.') || SkippedFolders.Contains(info.Name) || info.LinkTarget is not null)
                    {
                        continue;
                    }

                    pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder we can't read: skip it.
            }
        }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }
}
