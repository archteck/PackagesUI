using CommunityToolkit.Mvvm.ComponentModel;
using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.ViewModels;

/// <summary>State of the nuget.org lookup for a package.</summary>
public enum LookupState
{
    Pending,
    Found,
    NotFound,
    Failed,
}

/// <summary>A small coloured label in the package list.</summary>
public sealed record StatusBadge(string Text, string Kind, string Tip)
{
    public bool IsBad => Kind == "bad";

    public bool IsWarn => Kind == "warn";

    public bool IsInfo => Kind == "info";

    public bool IsMuted => Kind == "muted";
}

/// <summary>One package across every scanned project: the versions in use and what nuget.org says about them.</summary>
public sealed partial class PackageRowViewModel : ViewModelBase
{
    public PackageRowViewModel(string id, IReadOnlyList<VersionSlot> slots, IReadOnlyList<PackageUsage> usages)
    {
        Id = id;
        Slots = slots;
        Usages = usages;
        Recompute(includePrerelease: false);
    }

    public string Id { get; private set; }

    public IReadOnlyList<VersionSlot> Slots { get; }

    public IReadOnlyList<PackageUsage> Usages { get; }

    public PackageInfo? Info { get; private set; }

    public LookupState Lookup { get; private set; } = LookupState.Pending;

    /// <summary>Why the lookup failed, or which feeds failed when others answered.</summary>
    public string? LookupError { get; private set; }

    /// <summary>The feeds this package is looked up on (from the NuGet.Config of the projects that use it).</summary>
    public IReadOnlyList<FeedSource> Feeds { get; set; } = [];

    public bool FoundOnNuGetOrg => Info is { } info && Feeds.Any(f => f.IsNuGetOrg && info.Sources.Contains(f.Name));

    public string FeedsText => Feeds.Count == 0 ? "no feed (package source mapping)" : string.Join(", ", Feeds.Select(f => f.Name));

    [ObservableProperty] private string _versionsText = string.Empty;
    [ObservableProperty] private string _latestText = "…";
    [ObservableProperty] private string _projectsText = string.Empty;
    [ObservableProperty] private IReadOnlyList<StatusBadge> _badges = [];
    [ObservableProperty] private bool _isOutdated;
    [ObservableProperty] private bool _isVulnerable;
    [ObservableProperty] private bool _isDeprecated;
    [ObservableProperty] private bool _isInconsistent;

    public NuGetVersion? Latest { get; private set; }

    public bool NeedsAttention => IsOutdated || IsVulnerable || IsDeprecated || IsInconsistent;

    /// <summary>Slots that projects actually use (a PackageVersion nobody references doesn't count).</summary>
    public IEnumerable<VersionSlot> UsedSlots =>
        Usages.Count == 0 ? Slots : Slots.Where(s => Usages.Any(u => ReferenceEquals(u.Slot, s)));

    public void SetInfo(PackageInfo? info, LookupState state, string? error = null)
    {
        Info = info;
        Lookup = state;
        LookupError = error;
        if (info is not null)
        {
            Id = info.Id;
            OnPropertyChanged(nameof(Id));
        }
    }

    public bool UsedBy(ProjectInfo project) => Usages.Any(u => ReferenceEquals(u.Project, project));

    /// <summary>Works out the version columns and badges again, e.g. after nuget.org answered or the prerelease switch changed.</summary>
    public void Recompute(bool includePrerelease)
    {
        var used = UsedSlots.ToList();
        var shown = used.Select(s => s.Version?.ToString() ?? s.RawVersion).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var versions = used.Where(s => s.Version is not null).Select(s => s.Version!).Distinct().Order().ToList();
        VersionsText = shown.Count == 0 ? "?" : string.Join(", ", versions.Select(v => v.ToString())
            .Concat(shown.Where(t => !NuGetVersion.TryParse(t, out _))));
        var projectCount = Usages.Select(u => u.Project).Distinct().Count();
        ProjectsText = projectCount switch
        {
            0 => "not used",
            1 => "1 project",
            _ => $"{projectCount} projects",
        };

        IsInconsistent = shown.Count > 1;
        var badges = new List<StatusBadge>();
        Latest = null;
        IsOutdated = IsVulnerable = IsDeprecated = false;

        switch (Lookup)
        {
            case LookupState.Pending:
                LatestText = "…";
                break;
            case LookupState.NotFound:
                LatestText = "—";
                badges.Add(Feeds.Count == 0
                    ? new StatusBadge("No feed", "muted", "Package source mapping sends this package to no feed.")
                    : new StatusBadge("Not on your feeds", "muted", $"None of these feeds has it: {FeedsText}."));
                break;
            case LookupState.Failed:
                LatestText = "?";
                badges.Add(new StatusBadge("Lookup failed", "bad", LookupError ?? "Couldn't reach the feeds."));
                break;
            case LookupState.Found when Info is { } info:
                Latest = VersionPicker.Newest(info, includePrerelease, versions.Any(v => v.IsPrerelease));
                LatestText = Latest?.ToString() ?? "—";

                var vulnerabilities = versions.SelectMany(v => info.Find(v)?.Vulnerabilities ?? []).ToList();
                if (vulnerabilities.Count > 0)
                {
                    IsVulnerable = true;
                    var worst = vulnerabilities.MaxBy(v => v.Severity)!;
                    badges.Add(new StatusBadge($"Vulnerable · {worst.SeverityText}", "bad",
                        string.Join(Environment.NewLine, vulnerabilities.Select(v => v.AdvisoryUrl).Distinct())));
                }

                var deprecations = versions.Select(v => info.Find(v)?.Deprecation).OfType<DeprecationInfo>().ToList();
                if (deprecations.Count > 0)
                {
                    IsDeprecated = true;
                    var d = deprecations[0];
                    badges.Add(new StatusBadge("Deprecated", "warn",
                        d.AlternatePackage is { } alt ? $"Use {alt} instead. {d.Message}" : d.Message ?? string.Join(", ", d.Reasons)));
                }

                IsOutdated = versions.Any(v => VersionPicker.Latest(info, v, includePrerelease) is not null);
                if (IsOutdated)
                {
                    badges.Add(new StatusBadge("Outdated", "info", $"{LatestText} is available."));
                }

                if (versions.Any(v => info.Find(v) is { Listed: false }))
                {
                    badges.Add(new StatusBadge("Unlisted", "muted", "A version in use was unlisted on its feed."));
                }

                break;
        }

        if (IsInconsistent)
        {
            badges.Add(new StatusBadge("Mixed versions", "warn", $"Projects use {VersionsText}."));
        }

        if (Usages.Count == 0)
        {
            badges.Add(new StatusBadge("Unused", "muted", "Declared in Directory.Packages.props, but no scanned project references it."));
        }

        if (Usages.Any(u => u.Problem is not null))
        {
            badges.Add(new StatusBadge("No version", "bad", string.Join(Environment.NewLine, Usages.Select(u => u.Problem).OfType<string>().Distinct())));
        }

        Badges = badges;
        OnPropertyChanged(nameof(NeedsAttention));
    }

    public bool Matches(string? filter) =>
        string.IsNullOrWhiteSpace(filter) || Id.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);
}
