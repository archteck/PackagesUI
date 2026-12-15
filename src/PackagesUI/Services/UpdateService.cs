using ArchTeck.AppKit.Updates;

namespace PackagesUI.Services;

/// <summary>App updates from GitHub releases, through the shared AppKit updater.</summary>
public sealed class UpdateService : IUpdateService
{
    private readonly GitHubReleaseUpdater _updater = new(new UpdateOptions(
        RepoOwner: "archteck",
        RepoName: "PackagesUI",
        AppName: "PackagesUI",
        UpdaterName: "PackagesUIUpdater",
        MainExecutableName: "PackagesUI"));

    public Task<ReleaseInfo?> GetLatestReleaseAsync(CancellationToken ct = default) => _updater.GetLatestReleaseAsync(ct);

    public bool IsUpdateAvailable(Version latest) => GitHubReleaseUpdater.IsUpdateAvailable(latest);

    public Task<string> DownloadAssetAsync(string url, IProgress<double>? progress = null, CancellationToken ct = default) =>
        _updater.DownloadAssetAsync(url, progress, ct);

    public string ExtractToNewFolder(string zipPath, string? versionLabel = null) =>
        GitHubReleaseUpdater.ExtractToNewFolder(zipPath, versionLabel);

    public bool StartUpdaterAndExit(string extractedDir)
    {
        if (!_updater.StartUpdater(extractedDir).Started)
        {
            return false;
        }

        (Avalonia.Application.Current?.ApplicationLifetime as
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        return true;
    }
}
