# PackagesUI

> [!IMPORTANT]
> **PackagesUI is now part of [DevToolsHub](https://github.com/archteck/DevToolsHub)**, as the *NuGet packages* tool, and this repository is archived.
> The releases below still work, but new features and fixes only go to DevToolsHub. DevToolsHub reads your PackagesUI settings the first time you open the tool.

Desktop app (Avalonia, .NET 11) to see the NuGet packages of your .NET solutions in one place and keep them up to date: which ones are outdated, vulnerable or deprecated, which ones have different versions in different projects, and where each version is set. Pick a version and it is written into the project files for you, without touching anything else in them.

![Packages of two repositories, with a vulnerable package selected](docs/images/main.png)

## What it does

- **Finds your projects**: scans a folder (a solution, or a folder of repositories) for `.csproj`, `.fsproj` and `.vbproj` files, skipping `bin`, `obj`, `node_modules` and hidden folders.
- **Reads versions the way MSBuild does, from the files alone**: `PackageReference` items in the project and in `Directory.Build.props`/`.targets`, central package management (`Directory.Packages.props` with `PackageVersion`, `GlobalPackageReference` and `VersionOverride`), `PackageReference Update` items, and versions that come from a property such as `$(AvaloniaVersion)`. No restore or build needed.
- **Checks your feeds**: the latest version, known vulnerabilities (with severity and advisory links), deprecation (with the suggested replacement) and unlisted versions. It uses the package sources of your `NuGet.Config` files, so private feeds work too (see below); with no config it uses nuget.org's public API, which needs no account or key.
- **Shows what needs attention**: filter by *Outdated*, *Vulnerable*, *Deprecated* or *Mixed versions*, by project, or by name. *Prerelease* includes preview versions.
- **Updates versions**: pick a package, see every place that sets its version (which file, which line, used by which projects), tick the ones to change, choose a version and *Update*. *Use X everywhere* aligns mixed versions. *Update outdated in list* updates every outdated package shown, up to patch, minor or major versions.

![A version set by an MSBuild property](docs/images/property.png)

## How files are changed

PackagesUI replaces only the characters of the old version: comments, formatting, encoding, BOM and line endings stay exactly as they were, so the diff is one line per version. Before writing it checks that every file still has the old version where the scan saw it; if one changed in the meantime nothing is written and you are asked to scan again. It always shows what will change and asks first.

A version set by a property is changed where the property is defined. When one property sets the version of several packages (`$(AvaloniaVersion)` for Avalonia and Avalonia.Desktop), the app says so, and a bulk update gives it the lowest of their targets. Version ranges (`[1.0,2.0)`), floating versions (`1.*`), conditional properties and versions built from several properties are shown but left for you to edit by hand.

After an update, run a restore or build as usual to pick the new versions up.

![Updating every outdated package within minor versions](docs/images/bulk.png)

## Private feeds

PackagesUI reads the same `NuGet.Config` files as `dotnet restore`: your user config (`%AppData%\NuGet\NuGet.Config` on Windows, `~/.nuget/NuGet/NuGet.Config` on Linux and macOS) and every `nuget.config` from the drive root down to each project's folder. Each package is looked up on the feeds of the projects that use it, following `<clear />`, `disabledPackageSources` and `packageSourceMapping`.

For a feed that needs a login (Azure Artifacts, GitHub Packages, ...), put the username and a personal access token under `packageSourceCredentials`, as `dotnet nuget add source` does:

```xml
<packageSources>
  <add key="Company" value="https://pkgs.dev.azure.com/company/_packaging/feed/nuget/v3/index.json" />
</packageSources>
<packageSourceCredentials>
  <Company>
    <add key="Username" value="me" />
    <add key="ClearTextPassword" value="%COMPANY_NUGET_PAT%" />
  </Company>
</packageSourceCredentials>
```

- `ClearTextPassword` can hold the token or, better, an `%ENVIRONMENT_VARIABLE%`.
- On Windows the encrypted `Password` that `dotnet nuget add source --password` writes works too (it can only be read by the Windows user that saved it).
- `NuGetPackageSourceCredentials_<feed name>` environment variables (`Username=me;Password=...`) work as they do for NuGet.

### Azure Artifacts without a PAT

If you use the [Azure Artifacts Credential Provider](https://github.com/microsoft/artifacts-credprovider) (what `dotnet restore` uses for Azure DevOps feeds when NuGet.Config has no PAT), PackagesUI uses it too. It finds the provider where NuGet does: `NUGET_PLUGIN_PATHS`, or `~/.nuget/plugins/netcore/CredentialProvider.Microsoft` (and `netfx` on Windows).

- When an Azure DevOps feed (`pkgs.dev.azure.com`, `*.pkgs.visualstudio.com`) asks for a login, PackagesUI first asks the provider for its cached token without prompting. If that token is refused, it asks for a fresh one, just like `dotnet restore`.
- If the provider has no token yet, a *Sign in* banner appears. It runs the provider interactively: on Windows a sign-in window opens, and elsewhere the device code to enter at microsoft.com/devicelogin appears in the banner. Running `dotnet restore --interactive` once in a terminal works as well.
- The provider's own variables, such as `VSS_NUGET_EXTERNAL_FEED_ENDPOINTS`, work as usual.

The token is used in memory only: it is sent over HTTPS to the feed's own host and to no other host, and it is never written to the app's settings or shown in messages. A feed that refuses the login shows *Lookup failed* with the reason, and the packages that come from other feeds are still checked.

![A package from a private feed](docs/images/private-feed.png)

## Limits

- NuGet v3 feeds (a URL ending in `index.json`) and local folders. Old v2 feeds are not supported.
- Of the NuGet credential plugins, only the Azure Artifacts Credential Provider is used. For other feeds, put a PAT in `NuGet.Config`.
- Vulnerability and deprecation data come from the feed: nuget.org has them, most private feeds don't.
- `packages.config` projects and `dotnet tool` manifests are not read.
- Items inside `Choose`/`When` or with a `Condition` are listed and marked as conditional.

## Install

Download the zip for your OS from [Releases](https://github.com/archteck/PackagesUI/releases), unzip and run `PackagesUI`. The builds are self-contained: no .NET runtime needed. *Help > Check for updates* updates it in place.

## Build

```bash
git clone --recurse-submodules https://github.com/archteck/PackagesUI.git
cd PackagesUI
dotnet test
dotnet run --project src/PackagesUI
```

The updater and GitHub release code come from [AppKit](https://github.com/archteck/AppKit), a git submodule in `external/AppKit`.

## Release

Set `<Version>` in `src/PackagesUI/PackagesUI.csproj`, then push a `v*` tag (e.g. `v1.0.0`). The release workflow builds Windows, Linux and macOS zips and publishes them, even if one OS fails.

## License

MIT, see [LICENSE](LICENSE).
