# OpenStream for Windows

A native **WinUI 3 / Windows App SDK** client for OpenStream: movies, series and anime
from TMDB, streamed through the same source catalog the Android build uses.

It follows the Windows design standard set by the KODA Windows sibling: native Fluent
controls, Mica, a real title bar, `NavigationView`, dense catalog rows, covers as the only
decoration, and loading, empty and error states in the shape of the page they replace.

## Install

See **[INSTALL.md](INSTALL.md)** for the installer steps, where the app is installed, the
TMDB key it needs on first launch, uninstalling and the portable option.

In short: download `artifacts/installer/OpenStream-0.1.0-win-x64.msi`, double-click
it, and choose an install folder (default `%LOCALAPPDATA%\Programs\OpenStream`, no
administrator rights). The portable zip is also built.

## What is here

- **Home** with a trending hero, Continue watching, a ranked Top 10, new episodes, popular
  films and series, anime, and a critically acclaimed row.
- **Browse** by film or series, genre and sort.
- **Search** as you type, with recent searches and a type filter.
- **Title pages** with backdrop, cast, seasons and episodes, trailers, ratings, facts,
  Watch Later, downloads and similar titles.
- **Player** with one `MediaPlayer` for the app, a mini bar that keeps playing while you
  browse, source and quality switching, subtitles from the source, skip, volume, theater
  mode and window full screen.
- **Watch Later**, **History** and **Downloads** kept locally, and **Settings** with a real
  search over every setting.
- The official catalog's direct Videasy engine (still named `vidking-direct` in the catalog)
  is ported to C#: seed, encrypted payload, sources and subtitles.

## Requirements

- Windows 11 (the app targets `net10.0-windows10.0.26100.0`, minimum build 22000).
- .NET 10 SDK.
- The Windows App SDK runtime is carried inside the app (`WindowsAppSDKSelfContained`), so
  an unpackaged build needs no separate runtime install.

## Build and run

```powershell
dotnet build src\OpenStream.Desktop\OpenStream.Desktop.csproj -p:Platform=x64
dotnet test tests\OpenStream.Core.Tests\OpenStream.Core.Tests.csproj
```

The unpackaged app lands in:

```text
src\OpenStream.Desktop\bin\x64\Debug\net10.0-windows10.0.26100.0\OpenStream.exe
```

Build the installer (and portable zip):

```powershell
.\scripts\build-installer.ps1
```

It publishes the self-contained app and writes:

```text
artifacts\installer\OpenStream-0.1.0-win-x64.msi
artifacts\OpenStream-0.1.0-win-x64-portable.zip
```

The MSI is per-user: no administrator prompt, default install folder
`%LOCALAPPDATA%\Programs\OpenStream`, with a wizard that lets the user choose another
folder before installing, plus Start Menu and desktop shortcuts and an Installed apps entry.

## TMDB key

Metadata needs a TMDB key. OpenStream resolves it in this order:

1. `TMDB_API_KEY` or `OPENSTREAM_TMDB_KEY` in the environment.
2. A key saved from **Settings > Metadata** in Windows Credential Manager.
3. A `local.properties` file (`TMDB_API_KEY`) in this folder or one above it. This is a
   development convenience only.
4. TMDB's shared `DEMO_KEY`, which is heavily rate limited.

Get a free key at <https://www.themoviedb.org/settings/api>.

The key is never written to the settings JSON. Settings stores everything else in
`%LOCALAPPDATA%\OpenStream\settings.json`. Set `OPENSTREAM_DATA` to run the app against a
different data folder.

## Sources

`Assets/extensions.json` is the official catalog. On Windows the `vidking-direct` engine is
implemented in `OpenStream.Core`; the other engines in the catalog (anime sites, web embeds
and Stremio add-ons) are listed in Settings but marked unavailable until they are ported.

The old `api.speedracelight.com` routes are dead. The direct engine now uses the current
Videasy backend (`api.wecollege.net` seed plus city lanes such as `miami`, `boise`,
`vegas`), with the same locally ported payload cipher. Override the base with
`OPENSTREAM_VIDEASY_API` if it moves again. Each catalog provider maps to a lane:
Yoru → `miami`, Cypher → `boise`, Breach → `vegas`, Neon → `oakland`, Vyse → `austin`.

Streams are resolved by every enabled source in parallel with a 25 second per-source
timeout. Failures are shown in the player's error details instead of becoming a modal.

## Downloads

Downloads are real files in `%LOCALAPPDATA%\OpenStream\downloads`. They use an HTTP Range
request to pause and resume, and play from disk without the network. Only direct file
sources can be downloaded; HLS/DASH streams play in the player but are not half-downloaded.

## Layout

```text
src/OpenStream.Core       domain models, TMDB, settings/library, source catalog, Vidking, downloads
src/OpenStream.Desktop    WinUI 3 shell, pages, controls and playback
tests/OpenStream.Core.Tests
```

The app never talks to TMDB or a source directly: pages read state and forward intent, the
core services own the network and the files, and playback lives in one service.

## Keyboard

| Key | Action |
| --- | --- |
| `Ctrl+F` | Focus search |
| `Ctrl+B` | Show or hide the sidebar |
| `Ctrl+H` | Home |
| `Ctrl+R` | Refresh the current page |
| `Space` | Play or pause |
| `Alt+Left` | Back |
| `J` / `L` | Back or ahead 10 seconds in the player |
| `M` | Mute |
| `C` | Captions menu |
| `T` | Theater mode |
| `F` / `F11` | Full screen |
| `Esc` | Leave full screen or theater, then go back |

## Known gaps

- Source engines other than `vidking-direct` are not ported yet.
- DASH manifests are skipped; HLS and direct MP4 are played.
- HLS streams are not downloadable, so downloads are usually unavailable.
- The Windows app has no casting or TV mode yet.
- The MSI is unsigned, so SmartScreen may warn on first run.
