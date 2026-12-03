$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'player.lock.json') -Raw | ConvertFrom-Json
$cache = Join-Path $PSScriptRoot 'cache'
$native = Join-Path $root 'native'
New-Item -ItemType Directory -Force -Path $cache, $native | Out-Null

$archive = Join-Path $cache ([System.IO.Path]::GetFileName($lock.url))
if (-not (Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest -Uri $lock.url -OutFile $archive
}
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $lock.sha256.ToLowerInvariant()) {
    throw "mpv archive SHA-256 mismatch: expected $($lock.sha256), got $hash"
}

$expanded = Join-Path $cache $lock.build
New-Item -ItemType Directory -Force -Path $expanded | Out-Null
$sevenZip = Get-Command 7z -ErrorAction SilentlyContinue
if ($sevenZip) {
    & $sevenZip.Source x $archive "-o$expanded" -y | Out-Null
} else {
    $extractor = Join-Path $cache '7zr.exe'
    if (-not (Test-Path -LiteralPath $extractor)) {
        Invoke-WebRequest -Uri 'https://www.7-zip.org/a/7zr.exe' -OutFile $extractor
    }
    & $extractor x $archive "-o$expanded" -y | Out-Null
}
if ($LASTEXITCODE -ne 0) { throw "Failed to extract libmpv archive." }

$dll = Get-ChildItem -LiteralPath $expanded -Recurse -Filter 'libmpv-2.dll' | Select-Object -First 1
if (-not $dll) { $dll = Get-ChildItem -LiteralPath $expanded -Recurse -Filter 'mpv-2.dll' | Select-Object -First 1 }
if (-not $dll) { throw "libmpv-2.dll not found in archive." }

Copy-Item -LiteralPath $dll.FullName -Destination (Join-Path $native 'mpv-2.dll') -Force
Write-Host "Staged mpv-2.dll ($($lock.build)) SHA256=$hash"
