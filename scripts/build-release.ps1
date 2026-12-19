param(
    [string]$Configuration = "Release",
    [switch]$BuildInstaller
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root "release-current"
$temporaryRoot = Join-Path $root (".release-stage-" + [guid]::NewGuid().ToString("N"))
$buildArtifacts = Join-Path $temporaryRoot "artifacts"
$staging = Join-Path $temporaryRoot "publish"

$env:DEVICESYNC_APP_SOURCE = Join-Path $root "windows\src\DeviceSync.App"
dotnet test (Join-Path $root "windows\DeviceSync.sln") -c $Configuration `
    "-p:ArtifactsPath=$buildArtifacts"
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
dotnet publish (Join-Path $root "windows\src\DeviceSync.App\DeviceSync.App.csproj") `
    -c $Configuration -r win-x64 --self-contained true `
    "-p:ArtifactsPath=$buildArtifacts" -o $staging

if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $staging "DeviceSync.App.exe") -PathType Leaf)) {
    throw "Publish failed ($LASTEXITCODE)."
}
$backup = Join-Path $temporaryRoot "previous"
if (Test-Path -LiteralPath $publish) {
    Move-Item -LiteralPath $publish -Destination $backup
}
try {
    Move-Item -LiteralPath $staging -Destination $publish
} catch {
    if ((Test-Path -LiteralPath $backup) -and !(Test-Path -LiteralPath $publish)) {
        Move-Item -LiteralPath $backup -Destination $publish
    }
    throw
}
Remove-Item -LiteralPath $temporaryRoot -Recurse -Force -ErrorAction SilentlyContinue

if ($BuildInstaller) {
    $iscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) is required to build the installer." }
    & $iscc.Source (Join-Path $root "windows\installer\DeviceSync.iss")
    if ($LASTEXITCODE -ne 0) { throw "Installer failed ($LASTEXITCODE)." }
}

Get-FileHash (Join-Path $publish "DeviceSync.App.exe") -Algorithm SHA256
