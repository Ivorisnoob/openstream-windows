# Install OpenStream for Windows

The Windows build is distributed as an **MSI** installer for Windows 11 x64, with a portable
zip as a fallback.

- Version: `0.1.0`
- Platform: Windows 11 (x64); ARM64 is not built yet
- Installer: `artifacts/installer/OpenStream-0.1.0-win-x64.msi`
- Portable: `artifacts/OpenStream-0.1.0-win-x64-portable.zip`
- Checksum: `OpenStream-0.1.0-win-x64.msi.sha256`

The installer is **per-user** and does not ask for administrator rights.

## Install

1. Download `OpenStream-0.1.0-win-x64.msi`.
2. Double-click it.
3. If SmartScreen says the publisher is unknown, choose **More info → Run anyway**. This build
   is not signed with a certificate; the warning is expected. An unsigned MSI still installs
   and uninstalls normally.
4. **Welcome** → Next.
5. **License** → read the MIT license, choose **I accept** → Next.
6. **Install folder**.
   - Default: `%LOCALAPPDATA%\Programs\OpenStream`
     (usually `C:\Users\<you>\AppData\Local\Programs\OpenStream`).
   - No administrator rights are needed.
   - Choose **Change** if you want it elsewhere, for example `D:\Apps\OpenStream`.
     The chosen folder must be writable by your user.
7. **Install** and wait for it to finish.
8. **Finish**. OpenStream is added to Start Menu and the desktop.

Then launch it from **Start → OpenStream**, or from the desktop shortcut.

## First run

Metadata comes from TMDB. Without a key the app cannot load Home, Search or title pages.

1. Get a free key at <https://www.themoviedb.org/settings/api>.
2. Open **Settings → Metadata**.
3. Paste the key and press **Save key**.

The key is stored in Windows Credential Manager, not in the settings file. If you only want to
try a development build, a `local.properties` file with `TMDB_API_KEY` in the project folder also
works, but a released install needs its own key.

## Where the app stores data

- App files: the folder you chose during install (default `%LOCALAPPDATA%\Programs\OpenStream`).
- Settings, Watch Later, history, progress, downloads and cache:
  `%LOCALAPPDATA%\OpenStream`.
- Uninstalling does **not** remove `%LOCALAPPDATA%\OpenStream`; this keeps your library if you
  reinstall or move machines. Delete that folder by hand if you want a completely clean removal.

## Uninstall

- **Settings → Apps → Installed apps → OpenStream → Uninstall**, or
- **Win+R** → `appwiz.cpl` → **OpenStream** → **Uninstall**.

The Start Menu folder and desktop shortcut are removed with the app.

## Portable version

If the MSI is blocked or you do not want an installed app:

1. Download `OpenStream-0.1.0-win-x64-portable.zip`.
2. Extract it anywhere you can write, for example `D:\Apps\OpenStream`.
3. Run `OpenStream.exe`.

There is no Start Menu entry and no uninstall entry; delete the folder to remove it.

## Verify the download

```powershell
Get-FileHash .\OpenStream-0.1.0-win-x64.msi -Algorithm SHA256
Get-Content .\OpenStream-0.1.0-win-x64.msi.sha256
```

The hashes should match.

## Troubleshooting

- **SmartScreen or "Unknown publisher"** — expected for this unsigned build. Use
  **More info → Run anyway**, or use the portable zip.
- **Home is empty and says TMDB needs a key** — add a key in **Settings → Metadata**.
- **OpenStream cannot find a source to play** — the source backends change often; check your
  connection and try another title. You can enable or disable sources in
  **Settings → Sources**.
- **Uninstall does not remove my library** — this is intentional. Remove
  `%LOCALAPPDATA%\OpenStream` to delete settings, history, Watch Later and downloads.
- **Installer fails with "folder is not writable"** — choose a folder you own, or
  `%LOCALAPPDATA%\Programs\OpenStream`.

## For developers

Build the installer:

```powershell
.\scripts\build-installer.ps1
```

It publishes the self-contained app, packages the portable zip, and builds:

```text
artifacts\installer\OpenStream-0.1.0-win-x64.msi
artifacts\installer\OpenStream-0.1.0-win-x64.msi.sha256
artifacts\OpenStream-0.1.0-win-x64-portable.zip
```
