# Architecture

Godot Launcher is split into a UI-free core library and an Avalonia application shell. The core holds
everything that talks to the network, the disk or child processes; the shell only renders state and
forwards commands.

```
src/
  GodotLauncher.Core/        net10.0 class library, no UI dependencies
    Models/                  versions, releases, installations, download assets
    Catalog/                 versions.yml parser, fallbacks, cache, normalization
    Assets/                  per-platform download slug resolution
    Downloads/               resumable HTTP downloads with verification
    Install/                 zip extraction, installation and registry
    Launch/                  detached editor process launching
    Settings/                TOML model, parser and store
    Storage/                 paths, atomic writes, rolling file log
  GodotLauncher.App/         Avalonia 11 desktop application
    Services/                composition root, tray, single instance, autostart
    Downloads/               download queue and item view models
    Mvvm/                    base view models and dialog host
    ViewModels/              projects, explore, installed, settings, shell
    Views/                   XAML views and code-behind
    Styles/                  theme resources and control styles
    Localization/            JSON catalogues and generated string groups
tests/
  GodotLauncher.Core.Tests/  xUnit tests for the core library
tools/
  generate_icons.py          regenerates the application icon
  capture_window.ps1         Win32 screenshot helper used during development
  click_window.ps1           Win32 click helper used during development
```

The core is referenced by the app, never the other way around. Tests exercise the core through the same
public API the app uses, and use a small in-process HTTP server (`TestHttpServer`) plus a stub
`HttpMessageHandler` instead of the public internet.

## Startup

`Program` parses `--background` and `--bench`, creates the data layout, opens the log, and takes the
single-instance lock. If another instance is running, it signals it to show its window and exits.
Otherwise Avalonia is started and `App` builds the object graph:

1. `AppServices` loads `config.toml`, builds the localization service, HTTP clients, catalog cache,
   catalog service, asset resolver, downloader, installer, installation library and download manager.
2. The cached catalog is read from disk on a worker thread and assigned before the window is created.
3. The installation library is loaded the same way.
4. `MainWindow` is created and shown. Version cards, the tray icon and secondary pages are deferred to
   `DispatcherPriority.Background` work so the first frame is not blocked.
5. A background catalog refresh runs, and a 30 minute timer refreshes again when
   `refresh_interval_hours` allows it.

No network call happens before the first frame. Every operation that touches the network or a long file
runs on a worker thread; view models marshal results back with `Dispatcher.UIThread`.

## Catalog

`CatalogService` tries sources in order and stops at the first success:

1. `versions.yml` from the `godot-website` repository (primary, includes all channels and patch
   releases).
2. The HTML archive page at `godotengine.org/download/archive/` (emergency fallback, scraped with a
   generated regex).

Each source is conditional: the stored `ETag` is sent as `If-None-Match` for the source that produced
the cached catalog, and a `304` keeps the cached copies. A failed refresh never discards a good cache,
and a response that shrinks by more than half is rejected as likely truncated. Set differences produce
the ids shown with a `NEW` badge.

`VersionsYmlParser` emits one `GodotVersion` per top-level entry **and** one per nested `releases:`
entry, because the nested names (`dev7`, `rc1`, `beta5`, …) are the download ids. Normalization sorts
newest first by numeric version, stage (`dev < beta < rc < stable`) and stage number, deduplicates by id
and drops entries without a usable name.

## Downloads and installation

`AssetResolver` turns a version, edition and architecture into ordered candidate URLs:
`downloads.godotengine.org` with the official platform slug first, then the matching
`godot-builds` GitHub release asset. Candidate slugs include both current and legacy names
(`win64.exe.zip`, `windows_arm64.exe.zip`, `linux.x86_64.zip`, `x11.64.zip`, `macos.universal.zip`,
`osx.universal.zip`, …) and every candidate is probe-checked with `HEAD` before use.

The download pipeline is:

1. Resolve the asset URL.
2. Download to `<destination>.part`, resuming with a `Range` header when a partial file exists.
3. Retry transient failures (HTTP 408/429/5xx, IO errors) with backoff.
4. Verify the SHA-256 digest when one is known; otherwise verify the final size.
5. Extract into `staging/<id>-<edition>-<guid>`, rejecting absolute paths, traversal, symlinks and
   zip-slip entries.
6. Locate the editor executable, move the staging directory into place and register the installation.
7. Delete the archive and staging directory.

The .NET archives put their payload one level deep (`Godot_v4.8-beta1_mono_win64/...`), so the
executable finder searches the archive root and one nested level, and the installer unwraps a staging
directory that holds a single folder. Managed installs therefore land flattened in `dotnet/<version>` with
`GodotSharp/` beside the executable.

Leftover `.part` files are kept, so asking for the same download again after a restart resumes it.
Staging directories older than an hour are removed at startup instead of accumulating.

Launchers that installed .NET editors before this layout existed move `mono/` to `dotnet/` on startup
and rewrite the affected registry paths, so nothing has to be reinstalled.

The registry (`installed.json`) records one entry per version, edition and architecture, including the
executable path relative to the install directory, size on disk, source, hash, pinned/alias flags, last
launch time and default flag. Writes are atomic (temporary file plus replace). A corrupt registry is
renamed to `installed.json.corrupt-<timestamp>` and rebuilt empty instead of blocking startup.

Uninstalling can delete the files as well. The checkbox is an explicit request, so it applies to imported
editors too, but `Installer.IsSafeDeletionTarget` refuses drive roots, the user profile and the launcher's
own folders. Files are deleted before the record is dropped: when Windows reports a locked executable the
uninstall stops, keeps the entry and shows the reason, so closing the editor and trying again works.


## Launching

`EditorLauncher` validates the executable, swaps to the `_console.exe` sibling when console output is
requested, prepends per-version arguments, and starts the process detached
(`DETACHED_PROCESS`/`CREATE_NEW_PROCESS_GROUP` on Windows, `setsid` on Unix) without waiting for exit.
The launcher then applies the configured after-launch behaviour: hide to tray (default), stay visible or
quit. `last_launched` is written asynchronously.

## Blog

`BlogClient` scrapes the public archive at `https://godotengine.org/blog/`. Each page contains 24
`article-card` blocks; the parser keys off that markup, resolves relative links against the blog host,
and throws `BlogException` when a page has no cards so a redesign fails loudly instead of showing an
empty list. The page count is discovered once with a binary search over a bounded page range, and the
result is cached in `BlogViewModel` so paging back and forth does not hit the network again. Covers are
decoded to 320 px wide bitmaps, cached by URL and loaded four at a time. Posts open in the default
browser; the page itself never navigates away from the launcher.

## Shell

- `MainWindowViewModel` owns navigation, the status/banner line, counts, the downloads drawer and the
  dialog host. Pages are view models created once; their views are created on first navigation. The
  banner only appears for release channels whose notification setting is enabled.
- `DownloadManager` runs at most `concurrent_downloads` jobs (1–4, default 2) from a FIFO queue. Items
  are deduplicated per version/edition/architecture and survive cancellation and retry. Changing the
  setting applies to the running queue immediately.
- The install location in Settings is applied to `AppPaths.InstallRoot` when it is saved: new editors
  go to `<root>/std` and `<root>/dotnet`, while existing installations keep their absolute paths. An
  unusable folder (for example a file path or a protected directory) is rejected, the previous root
  stays active and the settings page explains why. The default root is the data directory.
- `TrayService` builds a native tray menu (show, launch default, recent five, refresh, settings, exit)
  and rebuilds it when the language, settings or installation list changes. If the platform has no tray,
  closing the window quits instead.
- Because a tray application has no window to reveal a failure, the shell logs every exit path with a
  reason (`tray menu`, `after launching an editor`, `benchmark`), writes a heartbeat every five minutes
  (pid, uptime, memory, threads, visibility, tray availability) and handles UI-thread exceptions so a
  single faulty callback cannot end the process. A silent disappearance with no `Application exit` line
  in `launcher.log` therefore means the process was terminated from outside the runtime.
- `SingleInstance` uses a named mutex plus an auto-reset event on Windows and a loopback TCP listener on
  Unix; the second process signals "show" and exits.
- `AutostartService` writes the per-user autostart entry for the current platform when enabled.
- `LocalizationService` discovers `Localization/*.json` from the assembly. Each file carries
  `Language.Code` and `Language.Name`, and navigation strings come from groups such as `Explore.*`.
  `Strings` exposes typed groups so views never bind to raw keys. Changing the language swaps the whole
  `Strings` snapshot and raises change notifications.

## Theming

`Styles/Theme.axaml` defines semantic brushes under `ThemeDictionaries` for `Light`, `Dark` and the
extra `Liquid Glass` variant (translucent panels over an ambient gradient, declared in
`Styles/AppThemes.cs` because XAML cannot name custom variants). Views only reference semantic
resources, so switching `RequestedThemeVariant` restyles everything without restarting. Channel
accents (stable green, RC blue, beta orange, dev grey) are separate resources used by the pill
badges.

## Tests

`tests/GodotLauncher.Core.Tests` covers catalog parsing and fallback behaviour, normalization and
sorting, slug resolution, the downloader (resume, retry, fallback, checksum mismatch), zip extraction
and zip-slip rejection, executable discovery (including .NET archives nested in a folder), installation
and the registry, the std/dotnet folder split and its migration, library persistence and preview
cleanup, TOML parsing and corrupt-file recovery, proxy parsing, update checks with the rate-limit
fallback, launching, and the rolling log.

`tests/GodotLauncher.App.Tests` runs view models headlessly (Avalonia.Headless.XUnit) and guards the
localization catalogs: both languages must define the same keys and placeholders, every string exposed
by `Strings` must exist, and switching the language has to re-render computed messages such as the
update status and license line. It also covers the proxy address visibility rule, the project import
flow (matching editor, missing-version warning, rejected folder) and the default projects page.

`dotnet test GodotLauncher.slnx` runs both suites on Windows and Linux in CI.

## Projects

Projects are plain `project.godot` files. `GodotProjectFile` reads the INI subset Godot writes
(`config_version`, `application/config/name`, `run/main_scene`, `config/features`) and derives the engine
version from the first feature entry, falling back to the major version implied by `config_version`.

`ProjectStore` keeps `projects.json` next to `installed.json`:

```json
{ "schemaVersion": 1, "projects": [ { "path": "C:/games/demo", "name": "Demo", "versionText": "4.8", "editorId": "4.8-beta1|standard|x64" } ] }
```

The list is sorted by last opened time. `AppServices.FindEditorForProject` resolves the editor in three
steps: the explicitly selected `editorId`, then the newest installed editor with the same major/minor
version (stable preferred), then the default editor when the project version is unknown. A parsed version
with no match leaves the row without an editor so the UI can warn instead of silently picking something
else.

Opening a project calls `EditorLauncher.LaunchProject`, which builds arguments in this order: `--path
<project> --editor`, the installation's launch preset, then the user arguments of the row. The editor is
still started detached, exactly like a plain launch.

## Network and updates

`ProxySupport.CreateClient` builds every `HttpClient` from `LauncherSettings.Proxy` (`System`, `None`,
`Custom` plus `ProxyUrl`) using `SocketsHttpHandler`. Changing the proxy in settings recreates the catalog
client, the download client and the update checker, because HTTP clients and their connection pools are
immutable once used.

Network failures never open a modal dialog. `AppServices.NetworkIssue` holds the last failure message and
the shell renders it as a thin banner above the page with a button that jumps to the network settings.

`UpdateChecker` calls `GET /repos/Shaun-Fong/GodotLauncher/releases/latest` and compares the tag with the
running assembly version. A `404` means "no published release" and is treated as up to date. When the
anonymous API quota is exhausted (403/429), the checker falls back to the public release page
(`github.com/<owner>/<repo>/releases/latest`), reads the tag from the redirect target and builds the asset
URLs from the known file names — that path is not rate limited per address. The app checks once in the
background at startup and the About panel always offers a manual check.

The update button in About is a single control: its label switches to the live download speed, the
progress bar fills inside it, a second click cancels the download (the `.part` file stays for a resume),
and a finished archive is applied immediately — the launcher shuts down, the script replaces the files and
starts the new version without another click.

`UpdateInstaller` applies a downloaded archive without leaving the app in a broken state: it probes the
install folder for write access, writes a temporary `apply.cmd` (or `apply.sh`), and starts it detached.
The script waits for the launcher process to exit, unpacks the archive, copies the files over the install
directory, starts the launcher again and removes the temporary folder and the archive.
