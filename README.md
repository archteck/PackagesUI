# PackagesUI

Desktop app (Avalonia, .NET 11) to see the NuGet packages of your .NET solutions in one place and keep them up to date: which ones are outdated, vulnerable or deprecated, which ones have different versions in different projects, and where each version is set. Pick a version and it is written into the project files for you, without touching anything else in them.

![Packages of two repositories, with a vulnerable package selected](docs/images/main.png)

## What it does

- **Finds your projects**: scans a folder (a solution, or a folder of repositories) for `.csproj`, `.fsproj` and `.vbproj` files, skipping `bin`, `obj`, `node_modules` and hidden folders.
- **Reads versions the way MSBuild does, from the files alone**: `PackageReference` items in the project and in `Directory.Build.props`/`.targets`, central package management (`Directory.Packages.props` with `PackageVersion`, `GlobalPackageReference` and `VersionOverride`), `PackageReference Update` items, and versions that come from a property such as `$(AvaloniaVersion)`. No restore or build needed.
- **Checks nuget.org**: the latest version, known vulnerabilities (with severity and advisory links), deprecation (with the suggested replacement) and unlisted versions, from nuget.org's public API. No account, key or token.
- **Shows what needs attention**: filter by *Outdated*, *Vulnerable*, *Deprecated* or *Mixed versions*, by project, or by name. *Prerelease* includes preview versions.
- **Updates versions**: pick a package, see every place that sets its version (which file, which line, used by which projects), tick the ones to change, choose a version and *Update*. *Use X everywhere* aligns mixed versions. *Update outdated in list* updates every outdated package shown, up to patch, minor or major versions.

![A version set by an MSBuild property](docs/images/property.png)

## How files are changed

PackagesUI replaces only the characters of the old version: comments, formatting, encoding, BOM and line endings stay exactly as they were, so the diff is one line per version. Before writing it checks that every file still has the old version where the scan saw it; if one changed in the meantime nothing is written and you are asked to scan again. It always shows what will change and asks first.

A version set by a property is changed where the property is defined. When one property sets the version of several packages (`$(AvaloniaVersion)` for Avalonia and Avalonia.Desktop), the app says so, and a bulk update gives it the lowest of their targets. Version ranges (`[1.0,2.0)`), floating versions (`1.*`), conditional properties and versions built from several properties are shown but left for you to edit by hand.

After an update, run a restore or build as usual to pick the new versions up.

![Updating every outdated package within minor versions](docs/images/bulk.png)

## Limits

- Only nuget.org is checked: packages from a private feed show as *Not on nuget.org*.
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
