<#
.SYNOPSIS
  One-click build of all 4 distribution variants into artifacts\build\<Version>\.

.DESCRIPTION
  Artifacts:
    MiddlewareConsole-<Version>-portable.zip          Green/portable (exe + app\catalog.json; components download on demand)
    MiddlewareConsole-<Version>-portable-bundled.zip  Green + bundled mirrors (_downloads with all component zips, SHA256-verified, offline installs)
    MiddlewareConsole-<Version>-setup.exe             Installer (NSIS, per-user, selectable directory, shortcuts + uninstaller)
    MiddlewareConsole-<Version>-setup-bundled.exe     Installer + bundled mirrors
  Also writes SHA256SUMS.txt. NSIS portable is auto-downloaded to artifacts\tools when missing (gitignored).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\build-all.ps1
  powershell -ExecutionPolicy Bypass -File scripts\build-all.ps1 -Version 1.1.0 -SkipBundledDownloads
#>
param(
    [string]$Version = "",
    [string]$Configuration = "Release",
    [switch]$SkipBundledDownloads,
    [switch]$SkipInstaller,
    [string]$MakensisPath = ""
)

$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot

# Default version comes from the nearest reachable git tag (e.g. v1.1.0 -> 1.1.0),
# falling back to 1.0.0 when git/tags are unavailable. Pass -Version to override.
if (-not $Version) {
    $Version = "1.0.0"
    try {
        $tag = & git -C $repo describe --tags --abbrev=0 2>$null
        if ($LASTEXITCODE -eq 0 -and $tag) {
            $candidate = $tag.Trim() -replace '^v', ''
            if ($candidate -match '^\d+\.\d+\.\d+(\.\d+)?$') { $Version = $candidate }
        }
    } catch { }
    Write-Host "Version resolved from git tag: $Version (use -Version to override)"
}
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw "Version must be x.y.z or x.y.z.w: $Version" }
$viVersion = if (($Version.Split('.').Count) -eq 3) { "$Version.0" } else { $Version }
$buildRoot = Join-Path $repo "artifacts\build\$Version"
$cacheDir = Join-Path $repo "artifacts\cache\downloads"
$toolsDir = Join-Path $repo "artifacts\tools"
$distDir = Join-Path $repo "artifacts\dist"
New-Item -ItemType Directory -Force $buildRoot, $cacheDir, $toolsDir | Out-Null

function Get-FileSha256([string]$Path) { (Get-FileHash -Path $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# -- 1. Build main program (reuse publish.ps1: publish + one status run to seed catalog) --
Write-Host "== [1/4] Building MiddlewareConsole $Version ($Configuration) =="
& (Join-Path $PSScriptRoot "publish.ps1") -Version $Version -Configuration $Configuration
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { throw "publish.ps1 failed (exit $LASTEXITCODE)" }
$exe = Join-Path $distDir "MiddlewareConsole.exe"
$catalogPath = Join-Path $distDir "app\catalog.json"
if (-not (Test-Path $exe) -or -not (Test-Path $catalogPath)) { throw "dist output missing: $distDir" }
$catalog = Get-Content $catalogPath -Raw | ConvertFrom-Json

# -- 2. (Optional) Pre-download all component packages into cache, SHA256-verified --
$bundledFiles = @()
if (-not $SkipBundledDownloads) {
    Write-Host "== [2/4] Pre-downloading component packages (catalog SHA256 verified) =="
    $reuseDirs = @(
        (Join-Path $repo "runtime\test-runtime\_downloads"),
        (Join-Path $repo "runtime\nacos-test-runtime\_downloads")
    )
    foreach ($entry in $catalog.components) {
        $fileName = Split-Path ([Uri]$entry.urls[0]).AbsolutePath -Leaf
        $expected = $entry.sha256.ToLowerInvariant()
        $dest = Join-Path $cacheDir $fileName
        $ok = $false
        foreach ($candidate in (@($dest) + ($reuseDirs | ForEach-Object { Join-Path $_ $fileName }))) {
            if ((Test-Path $candidate) -and (Get-FileSha256 $candidate) -eq $expected) {
                if ($candidate -ne $dest) { Copy-Item -Force $candidate $dest }
                $ok = $true; break
            }
        }
        if (-not $ok) {
            $downloaded = $false
            foreach ($url in $entry.urls) {
                $part = "$dest.part"
                Write-Host "  downloading $($entry.id) <- $url"
                & curl.exe --progress-bar -L --fail --connect-timeout 20 --speed-limit 10240 --speed-time 30 --retry 2 --retry-all-errors --retry-delay 3 -o $part $url
                if ($LASTEXITCODE -eq 0 -and (Test-Path $part) -and (Get-FileSha256 $part) -eq $expected) {
                    Move-Item -Force $part $dest; $downloaded = $true; break
                }
                if (Test-Path $part) { Remove-Item -Force $part }
                Write-Host "  source failed or hash mismatch, trying next source"
            }
            if (-not $downloaded) { throw "component download/verify failed: $($entry.id) ($fileName)" }
        }
        Write-Host "  OK $($entry.id) $fileName $((Get-Item $dest).Length) bytes"
        $bundledFiles += $dest
    }
} else {
    Write-Host "== [2/4] Skipping pre-download (-SkipBundledDownloads) =="
}

# -- 3. Green/portable zips (slim / bundled) --
Write-Host "== [3/4] Packaging portable zips =="
function New-Stage([string]$StageDir, [bool]$WithDownloads) {
    if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
    New-Item -ItemType Directory -Force $StageDir, (Join-Path $StageDir "app") | Out-Null
    Copy-Item -Force $exe (Join-Path $StageDir "MiddlewareConsole.exe")
    Copy-Item -Force $catalogPath (Join-Path $StageDir "app\catalog.json")
    if ($WithDownloads) {
        $dl = Join-Path $StageDir "_downloads"
        New-Item -ItemType Directory -Force $dl | Out-Null
        foreach ($f in $script:bundledFiles) { Copy-Item -Force $f $dl }
    }
}
$slimStage = Join-Path $buildRoot "portable"
New-Stage $slimStage $false
$portableZip = Join-Path $buildRoot "MiddlewareConsole-$Version-portable.zip"
if (Test-Path $portableZip) { Remove-Item -Force $portableZip }
Compress-Archive -Path (Join-Path $slimStage "*") -DestinationPath $portableZip -CompressionLevel Optimal
Write-Host "  $portableZip"

$bundledStage = $null
if (-not $SkipBundledDownloads) {
    $bundledStage = Join-Path $buildRoot "portable-bundled"
    New-Stage $bundledStage $true
    $bundledZip = Join-Path $buildRoot "MiddlewareConsole-$Version-portable-bundled.zip"
    if (Test-Path $bundledZip) { Remove-Item -Force $bundledZip }
    Compress-Archive -Path (Join-Path $bundledStage "*") -DestinationPath $bundledZip -CompressionLevel Optimal
    Write-Host "  $bundledZip"
}

# -- 4. Installers (NSIS) --
if (-not $SkipInstaller) {
    Write-Host "== [4/4] Building installers (NSIS) =="
    function Resolve-Makensis {
        if ($MakensisPath) {
            if (Test-Path $MakensisPath) { return (Resolve-Path $MakensisPath).Path }
            throw "MakensisPath not found: $MakensisPath"
        }
        $cmd = Get-Command makensis.exe -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
        $existing = Get-ChildItem $toolsDir -Recurse -Filter makensis.exe -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($existing) { return $existing.FullName }
        $zip = Join-Path $toolsDir "nsis-3.11.zip"
        if (-not (Test-Path $zip)) {
            Write-Host "  downloading NSIS portable (3.11) ..."
            & curl.exe --progress-bar -L --fail --connect-timeout 20 --speed-limit 10240 --speed-time 30 --retry 2 --retry-all-errors --retry-delay 3 -o $zip "https://downloads.sourceforge.net/project/nsis/NSIS%203/3.11/nsis-3.11.zip"
            if ($LASTEXITCODE -ne 0) { throw "NSIS portable download failed; pre-install NSIS and pass -MakensisPath, or use -SkipInstaller" }
        }
        $extractDir = Join-Path $toolsDir "nsis-3.11"
        if (Test-Path $extractDir) { Remove-Item -Recurse -Force $extractDir }
        Expand-Archive -Path $zip -DestinationPath $extractDir
        $found = Get-ChildItem $extractDir -Recurse -Filter makensis.exe | Select-Object -First 1
        if (-not $found) { throw "makensis.exe not found after extracting NSIS portable" }
        return $found.FullName
    }

    $makensis = Resolve-Makensis
    $nsi = Join-Path $repo "packaging\nsis\middlewareconsole.nsi"
    $icon = Join-Path $repo "src\MiddlewareConsole\app.ico"
    function Build-Setup([string]$SourceDir, [string]$OutFile, [bool]$Bundled) {
        $makensisArgs = @(
            "-DVERSION=$Version", "-DVI_VERSION=$viVersion",
            "-DSOURCE_DIR=$SourceDir", "-DOUTFILE=$OutFile"
        )
        if (Test-Path $icon) { $makensisArgs += "-DICON_FILE=$icon" }
        if ($Bundled) { $makensisArgs += "-DBUNDLED=1" }
        $makensisArgs += $nsi
        Write-Host "  makensis -> $(Split-Path $OutFile -Leaf)"
        & $makensis @makensisArgs
        if ($LASTEXITCODE -ne 0) { throw "makensis failed: $OutFile (exit $LASTEXITCODE)" }
    }
    Build-Setup $slimStage (Join-Path $buildRoot "MiddlewareConsole-$Version-setup.exe") $false
    if ($bundledStage) {
        Build-Setup $bundledStage (Join-Path $buildRoot "MiddlewareConsole-$Version-setup-bundled.exe") $true
    }
} else {
    Write-Host "== [4/4] Skipping installers (-SkipInstaller) =="
}

# -- Summary: SHA256SUMS + artifact list --
$artifacts = Get-ChildItem $buildRoot -File | Where-Object Name -like "MiddlewareConsole-$Version-*" | Sort-Object Name
$lines = foreach ($a in $artifacts) { "$(Get-FileSha256 $a.FullName)  $($a.Name)" }
$lines | Set-Content -Path (Join-Path $buildRoot "SHA256SUMS.txt") -Encoding ascii
Write-Host ""
Write-Host "[OK] Build complete: $buildRoot"
foreach ($a in $artifacts) {
    Write-Host ("  {0}  ({1:N1} MB)" -f $a.Name, ($a.Length / 1MB))
}
Write-Host "  SHA256SUMS.txt"
