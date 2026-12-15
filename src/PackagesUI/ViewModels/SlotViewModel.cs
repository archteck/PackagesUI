using CommunityToolkit.Mvvm.ComponentModel;
using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.ViewModels;

/// <summary>One place that sets the selected package's version, in the details pane.</summary>
public sealed partial class SlotViewModel : ViewModelBase
{
    public SlotViewModel(VersionSlot slot, IEnumerable<PackageUsage> usages, string? root, PackageInfo? info,
        IReadOnlyList<string> sharedWith)
    {
        ArgumentNullException.ThrowIfNull(slot);
        Slot = slot;
        _isSelected = slot.IsEditable;
        var projects = usages.Select(u => u.Project.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        UsedByText = projects.Count == 0 ? "No scanned project uses it." : "Used by " + string.Join(", ", projects);

        var file = Relative(slot.Location?.FilePath ?? slot.DeclaredIn, root);
        var where = slot.Source switch
        {
            VersionSource.CentralPackageVersion => "PackageVersion",
            VersionSource.GlobalPackageReference => "GlobalPackageReference",
            VersionSource.VersionOverride => "VersionOverride",
            VersionSource.UpdateItem => "PackageReference Update",
            _ => "PackageReference",
        };
        LocationText = slot.PropertyName is { } property
            ? $"$({property}) in {file}" + (slot.Location is { } l ? $":{l.Line}" : string.Empty) + $" · {where} in {Relative(slot.DeclaredIn, root)}"
            : $"{where} in {file}" + (slot.Location is { } loc ? $":{loc.Line}" : string.Empty);
        VersionText = slot.Version?.ToString() ?? (slot.RawVersion.Length > 0 ? slot.RawVersion : "?");

        var notes = new List<string>();
        if (slot.NotEditableReason is { } reason)
        {
            notes.Add(reason);
        }

        if (slot.IsConditional)
        {
            notes.Add("Declared under a Condition: it may not apply to every build.");
        }

        if (sharedWith.Count > 0)
        {
            notes.Add($"$({slot.PropertyName}) also sets the version of {string.Join(", ", sharedWith)}.");
        }

        if (slot.Version is { } version && info?.Find(version) is { } found)
        {
            foreach (var v in found.Vulnerabilities)
            {
                notes.Add($"{v.SeverityText} vulnerability: {v.AdvisoryUrl}");
                AdvisoryUrls.Add(v.AdvisoryUrl);
            }

            if (found.Deprecation is { } d)
            {
                notes.Add("Deprecated" + (d.Reasons.Count > 0 ? $" ({string.Join(", ", d.Reasons)})" : string.Empty)
                                       + (d.AlternatePackage is { } alt ? $": use {alt} instead." : ".")
                                       + (string.IsNullOrWhiteSpace(d.Message) ? string.Empty : " " + d.Message.Trim()));
            }

            if (!found.Listed)
            {
                notes.Add("This version is unlisted on nuget.org.");
            }
        }

        Notes = string.Join(Environment.NewLine, notes);
        IsVulnerable = AdvisoryUrls.Count > 0;
    }

    public VersionSlot Slot { get; }

    public string LocationText { get; }

    public string VersionText { get; }

    public string UsedByText { get; }

    public string Notes { get; }

    public bool HasNotes => Notes.Length > 0;

    public bool IsVulnerable { get; }

    public List<string> AdvisoryUrls { get; } = [];

    public bool IsEditable => Slot.IsEditable;

    [ObservableProperty] private bool _isSelected;

    private static string Relative(string path, string? root)
    {
        if (root is null)
        {
            return path;
        }

        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }
}
