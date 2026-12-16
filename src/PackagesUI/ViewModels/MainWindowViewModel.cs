using System.Collections.ObjectModel;
using System.Reflection;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PackagesUI.Models;
using PackagesUI.Services;

namespace PackagesUI.ViewModels;

/// <summary>Which packages the list shows.</summary>
public enum PackageFilter
{
    All,
    NeedsAttention,
    Outdated,
    Vulnerable,
    Deprecated,
    MixedVersions,
}

public sealed partial class MainWindowViewModel : ViewModelBase
{
    private readonly IUpdateService _updates;
    private readonly SettingsStore _settingsStore;
    private readonly IPackageSource _source;
    private readonly NuGetConfigReader _configs;
    private readonly List<PackageRowViewModel> _allRows = [];
    private AppSettings _settings = new();
    private string? _scannedRoot;
    private int _generation;
    private bool _restoringSettings;

    // Design-time constructor for the XAML previewer.
    public MainWindowViewModel()
        : this(new UpdateService(), new SettingsStore(), new NuGetClient(credentialProvider: new AzureArtifactsCredentialProvider()))
    {
    }

    public MainWindowViewModel(IUpdateService updates, SettingsStore settingsStore, IPackageSource source,
        NuGetConfigReader? configs = null)
    {
        _updates = updates;
        _settingsStore = settingsStore;
        _source = source;
        _configs = configs ?? new NuGetConfigReader();
    }

    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "dev";

    public static string WindowTitle => $"PackagesUI {AppVersion}";

    public static IReadOnlyList<string> FilterNames { get; } =
        ["All packages", "Needs attention", "Outdated", "Vulnerable", "Deprecated", "Mixed versions"];

    public static IReadOnlyList<string> LevelNames { get; } = ["patch versions", "minor versions", "major versions"];

    public ObservableCollection<ProjectItemViewModel> Projects { get; } = [];

    /// <summary>The package list, after the project, text and status filters.</summary>
    public ObservableCollection<PackageRowViewModel> Packages { get; } = [];

    /// <summary>Places that set the selected package's version.</summary>
    public ObservableCollection<SlotViewModel> Slots { get; } = [];

    /// <summary>Versions offered for the selected package, newest first.</summary>
    public ObservableCollection<string> TargetVersions { get; } = [];

    /// <summary>Set by the view: asks a yes/no question (title, message, confirm button) and returns true on yes.</summary>
    public Func<string, string, string, Task<bool>>? Confirm { get; set; }

    [ObservableProperty] private string _statusMessage = "Ready.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _projectRoot;
    [ObservableProperty] private string? _packageFilterText;
    [ObservableProperty] private int _filterIndex;
    [ObservableProperty] private bool _includePrerelease;
    [ObservableProperty] private int _bulkLevelIndex = 1;
    [ObservableProperty] private ProjectItemViewModel? _selectedProject;
    [ObservableProperty] private string _summary = "Scan a folder to list the NuGet packages of its projects.";
    [ObservableProperty] private string _lookupProgress = string.Empty;
    [ObservableProperty] private string _feedsText = string.Empty;
    [ObservableProperty] private bool _canOpenNuGetOrg;

    // Azure Artifacts sign-in
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NeedsSignIn))]
    private string _signInText = string.Empty;
    [ObservableProperty] private string? _signInMessage;
    [ObservableProperty] private bool _isSigningIn;
    private readonly List<FeedSource> _signInFeeds = [];

    public bool NeedsSignIn => SignInText.Length > 0;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPackage))]
    private PackageRowViewModel? _selectedPackage;
    [ObservableProperty] private string _detailTitle = string.Empty;
    [ObservableProperty] private string _detailSubtitle = string.Empty;
    [ObservableProperty] private string? _detailNote;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanUpdateSelected))]
    private string? _selectedTarget;
    [ObservableProperty] private bool _canAlign;
    [ObservableProperty] private string _alignText = string.Empty;

    // App updates
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
    private string? _latestVersion;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    private bool _isUpdateAvailable;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    private bool _isCheckingUpdate;

    public string UpdateBannerText => $"Version {LatestVersion} is available.";

    public bool CanDownloadAppUpdate => IsUpdateAvailable && !IsCheckingUpdate;

    public bool HasPackage => SelectedPackage is not null;

    public bool HasScan => _scannedRoot is not null;

    public bool CanUpdateSelected => SelectedPackage is not null && NuGetVersion.TryParse(SelectedTarget, out _)
                                                                 && Slots.Any(s => s is { IsSelected: true, IsEditable: true });

    public PackageFilter Filter => (PackageFilter)Math.Clamp(FilterIndex, 0, FilterNames.Count - 1);

    public UpdateLevel BulkLevel => (UpdateLevel)Math.Clamp(BulkLevelIndex, 0, 2);

    /// <summary>Loads the settings, scans the last folder, then checks for app updates.</summary>
    public async Task InitializeAsync()
    {
        _settings = _settingsStore.Load();
        _restoringSettings = true;
        IncludePrerelease = _settings.IncludePrerelease;
        BulkLevelIndex = Math.Clamp(_settings.BulkLevel, 0, 2);
        _restoringSettings = false;
        ProjectRoot = _settings.ProjectRoot;
        if (!string.IsNullOrWhiteSpace(ProjectRoot) && Directory.Exists(ProjectRoot))
        {
            await ScanAsync();
        }

        await CheckForAppUpdateQuietlyAsync();
    }

    // ---------------------------------------------------------------- scanning

    [RelayCommand]
    private async Task ScanAsync() => await ScanCoreAsync(lookUp: true);

    /// <summary>
    /// Signs in to the Azure Artifacts feeds that asked for it, through the Azure Artifacts Credential Provider
    /// (a browser window, or a device code shown here), then checks their packages again.
    /// </summary>
    [RelayCommand]
    private async Task SignInAsync()
    {
        var feeds = _signInFeeds.ToList();
        if (feeds.Count == 0 || IsSigningIn)
        {
            return;
        }

        IsSigningIn = true;
        var failed = new List<string>();
        try
        {
            foreach (var feed in feeds)
            {
                SignInMessage = $"Signing in to {feed.Name}... A browser window may open; otherwise follow the instructions that appear here.";
                StatusMessage = $"Signing in to {feed.Name}...";
                var context = SynchronizationContext.Current;
                var ok = await _source.SignInAsync(feed, line =>
                {
                    if (context is null)
                    {
                        SignInMessage = line;
                    }
                    else
                    {
                        context.Post(_ => SignInMessage = line, null);
                    }
                });
                if (!ok)
                {
                    failed.Add(feed.Name);
                }
            }
        }
        finally
        {
            IsSigningIn = false;
            SignInMessage = null;
        }

        await ScanCoreAsync(lookUp: true);
        if (failed.Count > 0)
        {
            StatusMessage = $"Sign-in to {string.Join(", ", failed)} didn't work. Try 'dotnet restore --interactive' in a terminal.";
        }
    }

    /// <summary>Scans again and asks nuget.org again (nothing cached).</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        _source.ClearCache();
        await ScanCoreAsync(lookUp: true);
    }

    private async Task ScanCoreAsync(bool lookUp)
    {
        var root = string.IsNullOrWhiteSpace(ProjectRoot) ? null : ProjectRoot.Trim();
        if (root is null)
        {
            StatusMessage = "Pick a folder to scan.";
            return;
        }

        if (!Directory.Exists(root))
        {
            StatusMessage = $"Folder not found: {root}";
            return;
        }

        root = Path.GetFullPath(root);
        IsBusy = true;
        StatusMessage = $"Scanning {root}...";
        var generation = ++_generation;
        _configs.ClearCache();
        _signInFeeds.Clear();
        SignInText = string.Empty;
        ScanResult result;
        List<PackageRowViewModel> rows;
        try
        {
            (result, rows) = await Task.Run(() =>
            {
                var scan = ProjectScanner.Scan(root);
                return (scan, BuildRows(scan, _configs));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Scan failed: {ex.Message}";
            IsBusy = false;
            return;
        }

        var previousProject = SelectedProject?.Project?.ProjectPath;
        var previousPackage = SelectedPackage?.Id;
        var known = _allRows.Where(r => r.Lookup != LookupState.Pending)
            .ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

        _scannedRoot = root;
        OnPropertyChanged(nameof(HasScan));
        _allRows.Clear();
        _allRows.AddRange(rows);
        foreach (var row in _allRows)
        {
            // Keep what nuget.org said for packages already looked up (after an edit, a rescan needs no network).
            if (!lookUp && known.TryGetValue(row.Id, out var old))
            {
                if (old.Feeds.Select(f => f.Key).SequenceEqual(row.Feeds.Select(f => f.Key)))
                {
                    row.SetInfo(old.Info, old.Lookup, old.LookupError);
                }
            }

            row.Recompute(IncludePrerelease);
        }

        Projects.Clear();
        Projects.Add(new ProjectItemViewModel(null, root, _allRows.Count(r => r.Usages.Count > 0)));
        foreach (var project in result.Projects)
        {
            Projects.Add(new ProjectItemViewModel(project, root));
        }

        SelectedProject = Projects.FirstOrDefault(p => p.Project?.ProjectPath == previousProject) ?? Projects[0];
        RebuildList();
        SelectedPackage = previousPackage is null ? null : Packages.FirstOrDefault(p => string.Equals(p.Id, previousPackage, StringComparison.OrdinalIgnoreCase));

        _settings.ProjectRoot = root;
        _settingsStore.Save(_settings);

        var problems = result.Problems.Count == 0 ? string.Empty : $" {result.Problems.Count} file(s) couldn't be read: {result.Problems[0]}";
        StatusMessage = result.Projects.Count == 0
            ? $"No .csproj, .fsproj or .vbproj under {root}."
            : $"Found {result.Projects.Count} project(s) and {_allRows.Count} package(s).{problems}";
        var feeds = _allRows.SelectMany(r => r.Feeds).DistinctBy(f => f.Key).ToList();
        FeedsText = feeds.Count == 0
            ? string.Empty
            : "Feeds: " + string.Join(", ", feeds.Select(f => f.Credentials is null ? f.Name : f.Name + " (login)"));
        UpdateSummary();

        if (_allRows.Any(r => r.Lookup == LookupState.Pending))
        {
            await LookUpAsync(generation);
        }

        IsBusy = false;
    }

    private static List<PackageRowViewModel> BuildRows(ScanResult result, NuGetConfigReader configs)
    {
        var usages = result.Projects.SelectMany(p => p.Packages).ToList();
        var ids = result.Slots.Select(s => s.PackageId).Concat(usages.Select(u => u.PackageId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        var rows = ids.Select(id => new PackageRowViewModel(id,
                result.Slots.Where(s => string.Equals(s.PackageId, id, StringComparison.OrdinalIgnoreCase)).ToList(),
                usages.Where(u => string.Equals(u.PackageId, id, StringComparison.OrdinalIgnoreCase)).ToList()))
            .ToList();

        // Each project restores from the NuGet.Config files above its folder (and the user's), so a package is
        // looked up on the feeds of the projects that use it.
        foreach (var row in rows)
        {
            var folders = row.Usages.Count > 0
                ? row.Usages.Select(u => Path.GetDirectoryName(u.Project.ProjectPath)!)
                : row.Slots.Select(s => Path.GetDirectoryName(s.DeclaredIn)!);
            row.Feeds = folders.Distinct(StringComparer.Ordinal)
                .SelectMany(folder => configs.ForDirectory(folder).For(row.Id))
                .DistinctBy(f => f.Key)
                .ToList();
        }

        return rows;
    }

    private async Task LookUpAsync(int generation)
    {
        var pending = _allRows.Where(r => r.Lookup == LookupState.Pending).ToList();
        var done = 0;
        var failed = 0;
        LookupProgress = $"Checking feeds: 0 of {pending.Count}";
        await Task.WhenAll(pending.Select(async row =>
        {
            var lookup = await _source.GetPackageAsync(row.Id, row.Feeds);
            if (generation != _generation)
            {
                return;
            }

            lock (_signInFeeds)
            {
                foreach (var feed in lookup.NeedsSignIn.Where(f => _signInFeeds.All(x => x.Key != f.Key)))
                {
                    _signInFeeds.Add(feed);
                }
            }

            var info = lookup.Info;
            var error = lookup.Errors.Count == 0 ? null : string.Join(Environment.NewLine, lookup.Errors);
            row.SetInfo(info, info is not null ? LookupState.Found : error is not null ? LookupState.Failed : LookupState.NotFound, error);
            if (info is not null)
            {
                error = null;
            }

            row.Recompute(IncludePrerelease);
            done++;
            if (error is not null)
            {
                failed++;
            }

            LookupProgress = $"Checking feeds: {done} of {pending.Count}";
            if (ReferenceEquals(row, SelectedPackage))
            {
                ShowDetails(row);
            }
        }));

        if (generation != _generation)
        {
            return;
        }

        LookupProgress = failed == 0 ? string.Empty : $"{failed} package(s) couldn't be checked.";
        SignInText = _signInFeeds.Count == 0
            ? string.Empty
            : $"{string.Join(", ", _signInFeeds.Select(f => f.Name))} (Azure Artifacts) needs you to sign in before its packages can be checked.";
        RebuildList();
        UpdateSummary();
        var firstError = pending.Select(r => r.LookupError).OfType<string>().FirstOrDefault();
        StatusMessage = firstError is null
            ? $"Checked {pending.Count} package(s)."
            : $"Checked {pending.Count - failed} of {pending.Count} package(s). {firstError.Split(Environment.NewLine)[0]}";
    }

    private void UpdateSummary()
    {
        var used = _allRows.Where(r => SelectedProject?.Project is not { } p || r.UsedBy(p)).ToList();
        var parts = new List<string> { used.Count == 1 ? "1 package" : $"{used.Count} packages" };
        void Add(int n, string text)
        {
            if (n > 0)
            {
                parts.Add($"{n} {text}");
            }
        }

        Add(used.Count(r => r.IsVulnerable), "vulnerable");
        Add(used.Count(r => r.IsDeprecated), "deprecated");
        Add(used.Count(r => r.IsOutdated), "outdated");
        Add(used.Count(r => r.IsInconsistent), "with mixed versions");
        Summary = string.Join(" · ", parts);
    }

    partial void OnSelectedProjectChanged(ProjectItemViewModel? value)
    {
        RebuildList();
        UpdateSummary();
    }

    partial void OnPackageFilterTextChanged(string? value) => RebuildList();

    partial void OnFilterIndexChanged(int value) => RebuildList();

    partial void OnIncludePrereleaseChanged(bool value)
    {
        if (!_restoringSettings)
        {
            _settings.IncludePrerelease = value;
            _settingsStore.Save(_settings);
        }

        foreach (var row in _allRows)
        {
            row.Recompute(value);
        }

        RebuildList();
        UpdateSummary();
        if (SelectedPackage is { } selected)
        {
            ShowDetails(selected);
        }
    }

    partial void OnBulkLevelIndexChanged(int value)
    {
        if (!_restoringSettings)
        {
            _settings.BulkLevel = value;
            _settingsStore.Save(_settings);
        }
    }

    private void RebuildList()
    {
        var selected = SelectedPackage;
        var project = SelectedProject?.Project;
        Packages.Clear();
        foreach (var row in _allRows.Where(r => (project is null || r.UsedBy(project)) && r.Matches(PackageFilterText) && Passes(r)))
        {
            Packages.Add(row);
        }

        SelectedPackage = selected is not null && Packages.Contains(selected) ? selected : null;
    }

    private bool Passes(PackageRowViewModel row) => Filter switch
    {
        PackageFilter.NeedsAttention => row.NeedsAttention,
        PackageFilter.Outdated => row.IsOutdated,
        PackageFilter.Vulnerable => row.IsVulnerable,
        PackageFilter.Deprecated => row.IsDeprecated,
        PackageFilter.MixedVersions => row.IsInconsistent,
        _ => true,
    };

    // ---------------------------------------------------------------- details

    partial void OnSelectedPackageChanged(PackageRowViewModel? value)
    {
        if (value is null)
        {
            Slots.Clear();
            TargetVersions.Clear();
            SelectedTarget = null;
            CanAlign = false;
            return;
        }

        ShowDetails(value);
    }

    private void ShowDetails(PackageRowViewModel row)
    {
        DetailTitle = row.Id;
        var from = row.Info is { Sources.Count: > 0 } found ? $" · From {string.Join(", ", found.Sources)}" : string.Empty;
        DetailSubtitle = $"In use: {row.VersionsText} · Latest: {row.LatestText} · {row.ProjectsText}{from}";
        CanOpenNuGetOrg = row.FoundOnNuGetOrg;
        DetailNote = row.Lookup switch
        {
            LookupState.Pending => "Checking the feeds...",
            LookupState.NotFound when row.Feeds.Count == 0 =>
                "Package source mapping in NuGet.Config sends this package to no feed, so restore would fail too.",
            LookupState.NotFound => $"No feed has this package. Feeds checked: {row.FeedsText}. A private feed is checked when it is in a NuGet.Config next to the projects or in your user NuGet.Config, with its login under packageSourceCredentials.",
            LookupState.Failed => $"Couldn't check the feeds:{Environment.NewLine}{row.LookupError}",
            _ when row.LookupError is not null => $"Some feeds failed:{Environment.NewLine}{row.LookupError}",
            _ => null,
        };

        foreach (var slot in Slots)
        {
            slot.PropertyChanged -= OnSlotChanged;
        }

        Slots.Clear();
        foreach (var slot in row.Slots.OrderBy(s => s.Location?.FilePath ?? s.DeclaredIn, StringComparer.OrdinalIgnoreCase))
        {
            var sharedWith = slot.LocationKey is { } key
                ? _allRows.Where(r => !ReferenceEquals(r, row) && r.Slots.Any(s => s.LocationKey == key)).Select(r => r.Id).ToList()
                : [];
            var vm = new SlotViewModel(slot, row.Usages.Where(u => ReferenceEquals(u.Slot, slot)), _scannedRoot, row.Info, sharedWith);
            vm.PropertyChanged += OnSlotChanged;
            Slots.Add(vm);
        }

        var previousTarget = SelectedTarget;
        TargetVersions.Clear();
        if (row.Info is { } info)
        {
            var anyPre = row.Slots.Any(s => s.Version?.IsPrerelease == true);
            foreach (var version in VersionPicker.Candidates(info, null, IncludePrerelease || anyPre).OrderDescending())
            {
                TargetVersions.Add(version.ToString());
            }
        }

        SelectedTarget = previousTarget is not null && TargetVersions.Contains(previousTarget) && row.Slots.Count > 0
            ? previousTarget
            : row.Latest?.ToString();

        var versions = row.UsedSlots.Select(s => s.Version).OfType<NuGetVersion>().Distinct().ToList();
        CanAlign = row.IsInconsistent && versions.Count > 0 && row.Slots.Any(s => s.IsEditable);
        AlignText = CanAlign ? $"Use {versions.Max()} everywhere" : string.Empty;
        OnPropertyChanged(nameof(CanUpdateSelected));
    }

    private void OnSlotChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SlotViewModel.IsSelected))
        {
            OnPropertyChanged(nameof(CanUpdateSelected));
        }
    }

    [RelayCommand]
    private void UseLatest()
    {
        if (SelectedPackage?.Latest is { } latest)
        {
            SelectedTarget = latest.ToString();
        }
    }

    /// <summary>Writes the chosen version into every ticked place of the selected package.</summary>
    [RelayCommand]
    private async Task UpdateSelectedAsync()
    {
        if (SelectedPackage is not { } row || !NuGetVersion.TryParse(SelectedTarget, out var target))
        {
            return;
        }

        var chosen = Slots.Where(s => s is { IsSelected: true, IsEditable: true }).Select(s => s.Slot).ToList();
        var edits = chosen.Where(s => s.Version != target).Select(s => (Id: row.Id, Slot: s, Target: target)).ToList();
        if (edits.Count == 0)
        {
            StatusMessage = $"{row.Id} is already {target} there.";
            return;
        }

        await ApplyAsync(edits, $"Set {row.Id} to {target}");
    }

    /// <summary>Gives every place of the selected package the highest version in use.</summary>
    [RelayCommand]
    private async Task AlignAsync()
    {
        if (SelectedPackage is not { } row)
        {
            return;
        }

        var highest = row.UsedSlots.Select(s => s.Version).OfType<NuGetVersion>().Max();
        if (highest is null)
        {
            return;
        }

        var edits = row.Slots.Where(s => s.IsEditable && s.Version != highest).Select(s => (Id: row.Id, Slot: s, Target: highest)).ToList();
        await ApplyAsync(edits, $"Use {row.Id} {highest} everywhere");
    }

    /// <summary>Updates every outdated package in the list (after the filters) as far as the chosen level allows.</summary>
    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        var edits = new List<(string Id, VersionSlot Slot, NuGetVersion Target)>();
        foreach (var row in Packages.Where(r => r is { IsOutdated: true, Info: not null }))
        {
            foreach (var slot in row.UsedSlots.Where(s => s is { IsEditable: true, Version: not null }))
            {
                if (VersionPicker.Latest(row.Info!, slot.Version!, IncludePrerelease, BulkLevel) is { } target)
                {
                    edits.Add((row.Id, slot, target));
                }
            }
        }

        if (edits.Count == 0)
        {
            StatusMessage = $"Nothing to update within {LevelNames[(int)BulkLevel]}.";
            return;
        }

        await ApplyAsync(edits, $"Update {edits.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()} package(s)");
    }

    /// <summary>
    /// Plans the edits (one per place in a file: a property shared by several packages gets the lowest of their
    /// targets), asks, writes, then scans again.
    /// </summary>
    private async Task ApplyAsync(List<(string Id, VersionSlot Slot, NuGetVersion Target)> edits, string title)
    {
        var plan = PlanEdits(edits);
        if (plan.Count == 0)
        {
            StatusMessage = "Nothing to change.";
            return;
        }

        var files = plan.Select(p => p.Edit.Location.FilePath).Distinct(StringComparer.Ordinal).ToList();
        var text = new StringBuilder();
        foreach (var (edit, label) in plan.Take(12))
        {
            text.Append("• ").Append(label).AppendLine();
        }

        if (plan.Count > 12)
        {
            text.Append("• and ").Append(plan.Count - 12).AppendLine(" more");
        }

        text.AppendLine().Append(files.Count == 1 ? $"1 file: {Relative(files[0])}" : $"{files.Count} files: {string.Join(", ", files.Take(4).Select(Relative))}")
            .Append(files.Count > 4 ? $" and {files.Count - 4} more" : string.Empty)
            .Append(". Only the version text changes; formatting is kept.");
        if (Confirm is null || !await Confirm(title, text.ToString(), "Update"))
        {
            return;
        }

        try
        {
            VersionEditor.Apply(plan.Select(p => p.Edit));
        }
        catch (FileChangedOnDiskException ex)
        {
            StatusMessage = ex.Message;
            await ScanCoreAsync(lookUp: false);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusMessage = $"Update failed: {ex.Message}";
            return;
        }

        await ScanCoreAsync(lookUp: false);
        StatusMessage = $"Changed {plan.Count} version(s) in {files.Count} file(s). Run a restore/build to pick them up.";
    }

    internal static List<(VersionEdit Edit, string Label)> PlanEdits(IEnumerable<(string Id, VersionSlot Slot, NuGetVersion Target)> edits)
    {
        var plan = new List<(VersionEdit Edit, string Label)>();
        foreach (var group in edits.Where(e => e.Slot.Location is not null).GroupBy(e => e.Slot.LocationKey!, StringComparer.Ordinal))
        {
            var target = group.Min(e => e.Target)!;
            var first = group.First();
            if (first.Slot.Version == target)
            {
                continue;
            }

            var ids = string.Join(", ", group.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase));
            var label = first.Slot.PropertyName is { } property
                ? $"$({property}) ({ids}): {first.Slot.RawVersion} → {target}"
                : $"{ids}: {first.Slot.RawVersion} → {target}";
            plan.Add((new VersionEdit(first.Slot.Location!, target.ToString()), label));
        }

        return plan;
    }

    private string Relative(string path)
    {
        if (_scannedRoot is null)
        {
            return path;
        }

        var relative = Path.GetRelativePath(_scannedRoot, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    /// <summary>The nuget.org page of the selected package.</summary>
    public Uri? SelectedPackageUrl => SelectedPackage is { } row
        ? new Uri($"https://www.nuget.org/packages/{Uri.EscapeDataString(row.Id)}")
        : null;

    // ---------------------------------------------------------------- app updates

    private async Task CheckForAppUpdateQuietlyAsync()
    {
        try
        {
            var latest = await _updates.GetLatestReleaseAsync();
            if (latest is not null)
            {
                LatestVersion = latest.TagName;
                IsUpdateAvailable = _updates.IsUpdateAvailable(latest.Version);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            // Offline or rate limited: try again next start, or from the Help menu.
        }
    }

    [RelayCommand]
    private async Task CheckForAppUpdateAsync()
    {
        try
        {
            IsCheckingUpdate = true;
            StatusMessage = "Checking for app updates...";
            var latest = await _updates.GetLatestReleaseAsync();
            if (latest is null)
            {
                StatusMessage = "No release found for this OS.";
                IsUpdateAvailable = false;
                return;
            }

            LatestVersion = latest.TagName;
            IsUpdateAvailable = _updates.IsUpdateAvailable(latest.Version);
            StatusMessage = IsUpdateAvailable
                ? $"Update available: {latest.TagName}."
                : $"You're up to date ({AppVersion}).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            StatusMessage = $"Update check failed: {ex.Message}";
            IsUpdateAvailable = false;
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAndRunUpdateAsync()
    {
        try
        {
            IsBusy = true;
            var latest = await _updates.GetLatestReleaseAsync();
            if (latest is null || !_updates.IsUpdateAvailable(latest.Version))
            {
                StatusMessage = "No newer version to install.";
                return;
            }

            var progress = new Progress<double>(p => StatusMessage = $"Downloading {latest.TagName}... {p:P0}");
            var zipPath = await _updates.DownloadAssetAsync(latest.AssetDownloadUrl, progress);
            var extractedDir = _updates.ExtractToNewFolder(zipPath, latest.TagName);
            StatusMessage = _updates.StartUpdaterAndExit(extractedDir)
                ? "Updater launched. The app will close and restart after updating."
                : $"Update extracted to {extractedDir}, but the updater didn't start. Please update manually.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or InvalidOperationException or UnauthorizedAccessException)
        {
            StatusMessage = $"Update failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
