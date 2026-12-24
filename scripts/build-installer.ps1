<#
.SYNOPSIS
  Builds the self-contained OpenStream publish folder, the portable zip and the MSI.

.DESCRIPTION
  The MSI is per-user: no administrator prompt, default install folder
  %LOCALAPPDATA%\Programs\OpenStream, with a Start Menu shortcut, a desktop
  shortcut and an entry in Installed apps. The wizard lets the user change the
  folder before installing.

.EXAMPLE
  .\scripts\build-installer.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$Output
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $repo 'artifacts' }

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue)?.Source
if (-not $dotnet -and (Test-Path 'F:\Tools\koda\dotnet\dotnet.exe')) {
    $dotnet = 'F:\Tools\koda\dotnet\dotnet.exe'
}
if (-not $dotnet) { throw 'dotnet not found on PATH. Install the .NET 10 SDK.' }

$project = Join-Path $repo 'src\OpenStream.Desktop\OpenStream.Desktop.csproj'
$publish = Join-Path $Output "publish\$Runtime"
$msiFolder = Join-Path $Output 'installer'
$platform = if ($Runtime -eq 'win-arm64') { 'arm64' } else { 'x64' }

[xml]$projectXml = Get-Content $project
$version = (($projectXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version)
if (-not $version) { $version = '0.1.0' }
$msiVersion = if (($version -split '\.').Count -lt 4) { "$version.0" } else { $version }

Write-Host "==> Publishing OpenStream $version ($Runtime, self-contained)"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
& $dotnet publish $project `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:Platform=$platform `
    -p:WindowsAppSDKSelfContained=true `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publish `
    --nologo `
    -v:minimal
if ($LASTEXITCODE -ne 0) { throw "publish failed ($LASTEXITCODE)" }

$exe = Join-Path $publish 'OpenStream.exe'
if (-not (Test-Path $exe)) { throw "publish output is missing OpenStream.exe: $publish" }
if (-not (Test-Path (Join-Path $publish 'Assets\icon.ico'))) {
    throw "publish output is missing Assets\icon.ico: $publish"
}

New-Item -ItemType Directory -Force -Path $msiFolder | Out-Null
$zip = Join-Path $Output "OpenStream-$version-$Runtime-portable.zip"
Write-Host "==> Packaging $zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publish,
    $zip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

$wix = (Get-Command wix -ErrorAction SilentlyContinue)?.Source
if (-not $wix -and (Test-Path 'F:\Tools\koda\wix\wix.exe')) {
    $wix = 'F:\Tools\koda\wix\wix.exe'
}
if (-not $wix) {
    throw 'WiX not found. Install WiX 5: dotnet tool install --global wix --version 5.0.2'
}

# The wizard comes from WixToolset.UI.wixext. Install it user-globally so the
# repository is not polluted with a local .wix cache. The call is idempotent.
& $wix extension add WixToolset.UI.wixext/5.0.2 -g 2>$null | Out-Null

$msi = Join-Path $msiFolder "OpenStream-$version-$Runtime.msi"
Write-Host "==> Packaging $msi"
Push-Location $repo
try {
    & $wix build "installer\OpenStream.wxs" `
        -arch $platform `
        -ext WixToolset.UI.wixext `
        -d "PublishDir=$publish" `
        -d "ProductVersion=$msiVersion" `
        -o $msi
    if ($LASTEXITCODE -ne 0) { throw "WiX build failed ($LASTEXITCODE)" }
}
finally {
    Pop-Location
}

Get-FileHash $msi -Algorithm SHA256 | ForEach-Object {
    "$($_.Hash)  $(Split-Path $msi -Leaf)"
} | Set-Content ($msi + '.sha256')

Write-Host ''
Write-Host 'Artifacts:'
Get-ChildItem $Output -Recurse -File -Include *.msi, *.zip, *.sha256 |
    ForEach-Object { '    {0}  ({1:N1} MB)' -f $_.FullName, ($_.Length / 1MB) }
