# OpenStream for Windows

A native **WinUI 3 / Windows App SDK** client for OpenStream: movies, series and anime
from TMDB, played from the same source catalog the Android build uses.

It follows the Windows design standard set by the KODA Windows sibling: native Fluent
controls, Mica, a real title bar, `NavigationView`, dense catalog rows, covers as the only
decoration, and loading, empty and error states in the shape of the page they replace.

## Install

See **[INSTALL.md](INSTALL.md)** for the installer steps, where the app is installed,
uninstalling and the portable option.

In short: download `artifacts/installer/OpenStream-0.2.2-win-x64.msi`, double-click
it, and choose an install folder (default `%LOCALAPPDATA%\Programs\OpenStream`, no
administrator rights). The portable zip is also built.

## What is here

- **Home**, **Browse**, **Search**, title pages, **Watch Later**, **Calendar**, **History** and **Downloads**.
- **Player** built on libmpv, so MKV, HEVC, AV1, Dolby and DTS need nothing installed. Quality, sound language,
  subtitles (from the film, online or a file), dubs from other sources, volume boost to 300%, skip intro and credits,
  next episode, sleep timer.
- **Quiet by design**: the stream is looked for while a title page is being read, links are checked before use, and a
  dead one is replaced at the same position without a message.
- **Windows features**: a small window that stays on top, media keys, taskbar progress, drag and drop, and
  "Open with" for video files.

## Requirements

- Windows 11 (the app targets `net10.0-windows10.0.26100.0`, minimum build 22000).
- .NET 10 SDK.
- The Windows App SDK runtime is carried inside the app (`WindowsAppSDKSelfContained`), so
  an unpackaged build needs no separate runtime install.

## Build and run

```powershell
.\scripts\get-libmpv.ps1   # once: the player library, about 100 MB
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
artifacts\installer\OpenStream-0.2.2-win-x64.msi
artifacts\OpenStream-0.2.2-win-x64-portable.zip
```

The MSI is per-user: no administrator prompt, default install folder
`%LOCALAPPDATA%\Programs\OpenStream`, with a wizard that lets the user choose another
folder before installing, plus Start Menu and desktop shortcuts and an Installed apps entry.

## TMDB key

Looked for in this order: `TMDB_API_KEY` in the environment, a key saved in **Settings > Advanced** (kept in Windows
Credential Manager), the key built into a release, then a `local.properties` file in this folder or one above it.

`scripts/build-installer.ps1` reads the key from the Android project's `local.properties` (or `-KeyFile`) and builds it
into the app. It is never written in this repository. Like the one in the Android app, it can be extracted.

## Sources

`Assets/extensions.json` is the catalog. `StreamResolver` asks the enabled sources, `LinkProbe` checks that a link is
really a video, and `StreamFinder` runs one shared search per title and hands out the next best link when one fails.
`RemoteFile` reads plain files for the player: start and index together, and on again after a dropped connection.

HdHub is used first for films and series, and Anikoto for anime (`StreamResolution.FirstFor`). The languages a file has are
read from its name (`Languages.Mentioned`).

Stremio add-ons can be added in **Settings > Advanced**.

## Caching

Under `%LOCALAPPDATA%\OpenStream\cache`. Saved TMDB answers are shown at once and refreshed behind. Pictures are kept on
disk (up to 600 MB, the least used go first) and decoded ones in memory (`Helpers/Art.cs`).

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
| `Left` / `Right`, `J` / `L` | Back or ahead 10 seconds in the player |
| `Up` / `Down` | Volume |
| `N` | Next episode |
| `S` | Skip the intro or credits |
| `P` | Small window on top |
| `Ctrl+O` | Open a video file |
| `M` | Mute |
| `C` | Captions menu |
| `T` | Theater mode |
| `F` / `F11` | Full screen |
| `Esc` | Leave full screen or theater, then go back |

## Known gaps

- Not here yet from Android: the web players (Jett, Sova, Phoenix, Astra, Iso, Waylay), the anime engines Re:Anime,
  AnimeGG and AniPM, profiles, custom lists, casting, translations, statistics and new-episode notifications.
- Android's smooth motion, Anime4K looks, custom shaders and picture sliders are not here yet either.
- Adaptive (HLS) streams play but cannot be downloaded.
- The MSI is unsigned, so SmartScreen may warn on first run.

