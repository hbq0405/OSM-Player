param(
    [string]$Configuration = "Release",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $Root "src\OsmDesktop\OsmDesktop.csproj"
$MpvDll = Join-Path $Root "native\mpv-2.dll"

if (-not (Test-Path $MpvDll)) {
    throw "缺少 native\mpv-2.dll，请先放入 win-x64 版本的 libmpv (mpv-2.dll)。"
}

$OutDir = Join-Path $Root "dist\OSM-Desktop-win-x64"
if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }

$sc = if ($SelfContained) { "true" } else { "false" }
dotnet publish $Project -c $Configuration -r win-x64 --self-contained $sc -o $OutDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$ZipPath = Join-Path $Root "dist\OSM-Desktop-win-x64.zip"
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
Compress-Archive -Path (Join-Path $OutDir "*") -DestinationPath $ZipPath
$Hash = (Get-FileHash -Algorithm SHA256 $ZipPath).Hash
Write-Host "Build OK: $ZipPath"
Write-Host "SHA256:   $Hash"
