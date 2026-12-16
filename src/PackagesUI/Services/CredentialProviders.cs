using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ArchTeck.AppKit.Tools;

namespace PackagesUI.Services;

/// <summary>Gets a login for a feed from somewhere other than NuGet.Config (a credential provider).</summary>
public interface IFeedCredentialProvider
{
    /// <summary>True when a provider is installed, so the app can offer it.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// A login for the feed without asking the user (a cached token), or null when there is none.
    /// <paramref name="isRetry"/> asks for a fresh token because the last one was refused.
    /// </summary>
    Task<FeedCredentials?> GetAsync(Uri feed, bool isRetry, CancellationToken ct = default);

    /// <summary>
    /// Signs in interactively (a browser window, or a device code shown through <paramref name="message"/>),
    /// then returns the login, or null when it failed.
    /// </summary>
    Task<FeedCredentials?> SignInAsync(Uri feed, Action<string> message, CancellationToken ct = default);
}

/// <summary>
/// Runs the Azure Artifacts Credential Provider (microsoft/artifacts-credprovider) in its stand-alone mode, the
/// way <c>dotnet restore</c> gets a token for an Azure DevOps feed with no PAT in NuGet.Config. It is found where
/// NuGet looks for plugins: NUGET_PLUGIN_PATHS, then ~/.nuget/plugins/netcore (and netfx on Windows).
/// The token it prints is read from its output and kept in memory only.
/// </summary>
public sealed class AzureArtifactsCredentialProvider(Func<string, string?>? environment = null, string? home = null)
    : IFeedCredentialProvider
{
    private const string Name = "CredentialProvider.Microsoft";

    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;
    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private (string FileName, string? Dll)? _found;
    private bool _searched;

    public bool IsAvailable => Find() is not null;

    /// <summary>The provider's executable, or (dotnet, dll) for the framework-dependent build.</summary>
    internal (string FileName, string? Dll)? Find()
    {
        if (_searched)
        {
            return _found;
        }

        _searched = true;
        var candidates = new List<string>();
        if (_environment("NUGET_PLUGIN_PATHS") is { Length: > 0 } paths)
        {
            candidates.AddRange(paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => Path.GetFileNameWithoutExtension(p).Equals(Name, StringComparison.OrdinalIgnoreCase)));
        }

        var plugins = _environment("NUGET_NETCORE_PLUGIN_PATHS") is { Length: > 0 } netcorePaths
            ? netcorePaths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        candidates.AddRange(plugins.Where(p => Path.GetFileNameWithoutExtension(p).Equals(Name, StringComparison.OrdinalIgnoreCase)));

        var root = Path.Combine(_home, ".nuget", "plugins");
        var netcore = Path.Combine(root, "netcore", Name);
        candidates.Add(Path.Combine(netcore, OperatingSystem.IsWindows() ? Name + ".exe" : Name));
        candidates.Add(Path.Combine(netcore, Name + ".dll"));
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(root, "netfx", Name, Name + ".exe"));
        }

        foreach (var candidate in candidates.Where(File.Exists))
        {
            _found = candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? (DotnetTools.ResolveDotnet(), candidate)
                : (candidate, null);
            return _found;
        }

        return null;
    }

    /// <summary>Whether the provider handles this feed: Azure DevOps hosts, as the provider itself checks by default.</summary>
    public static bool IsAzureArtifacts(Uri feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        var host = feed.Host;
        return host.Equals("pkgs.dev.azure.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".pkgs.visualstudio.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".pkgs.dev.azure.com", StringComparison.OrdinalIgnoreCase);
    }

    public Task<FeedCredentials?> GetAsync(Uri feed, bool isRetry, CancellationToken ct = default) =>
        RunAsync(feed, interactive: false, isRetry, message: null, TimeSpan.FromSeconds(60), ct);

    public Task<FeedCredentials?> SignInAsync(Uri feed, Action<string> message, CancellationToken ct = default) =>
        RunAsync(feed, interactive: true, isRetry: true, message, TimeSpan.FromMinutes(10), ct);

    private async Task<FeedCredentials?> RunAsync(Uri feed, bool interactive, bool isRetry, Action<string>? message,
        TimeSpan timeout, CancellationToken ct)
    {
        if (Find() is not { } tool)
        {
            return null;
        }

        var start = new ProcessStartInfo
        {
            FileName = tool.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (tool.Dll is { } dll)
        {
            start.ArgumentList.Add(dll);
            DotnetTools.Prepare(start);
        }

        start.ArgumentList.Add("-Uri");
        start.ArgumentList.Add(feed.ToString());
        if (!interactive)
        {
            start.ArgumentList.Add("-NonInteractive");
        }

        if (isRetry)
        {
            start.ArgumentList.Add("-IsRetry");
        }

        start.ArgumentList.Add("-OutputFormat");
        start.ArgumentList.Add("Json");
        start.ArgumentList.Add("-Verbosity");
        start.ArgumentList.Add("Information");

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }

        process.StandardInput.Close();
        // Logs (and device code instructions) come on stderr; stdout carries only the JSON with the token.
        var errors = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(ct) is { } line)
            {
                if (line.Trim().Length > 0)
                {
                    message?.Invoke(line.Trim());
                }
            }
        }, ct);
        var output = process.StandardOutput.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(errors, output);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            return null;
        }

        return process.ExitCode == 0 ? Parse(await output) : null;
    }

    /// <summary>Reads {"Username": "...", "Password": "..."} from the provider's output.</summary>
    internal static FeedCredentials? Parse(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (!line.StartsWith('{'))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var password = root.TryGetProperty("Password", out var p) ? p.GetString() : null;
                if (string.IsNullOrEmpty(password))
                {
                    continue;
                }

                var username = root.TryGetProperty("Username", out var u) ? u.GetString() : null;
                return new FeedCredentials(string.IsNullOrEmpty(username) ? "VssSessionToken" : username, password);
            }
            catch (JsonException)
            {
            }
        }

        return null;
    }
}
