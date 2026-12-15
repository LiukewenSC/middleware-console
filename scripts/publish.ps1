<#
.SYNOPSIS
  Build MiddlewareConsole and produce a distributable zip (exe + app\catalog.json).
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version 1.0.0
#>
param(
    [string]$Version = "",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

# Default version from nearest reachable git tag (fallback 1.0.0); -Version overrides.
if (-not $Version) {
    $Version = "1.0.0"
    try {
        $tag = & git -C $repo describe --tags --abbrev=0 2>$null
        if ($LASTEXITCODE -eq 0 -and $tag) {
            $candidate = $tag.Trim() -replace '^v', ''
            if ($candidate -match '^\d+\.\d+\.\d+(\.\d+)?$') { $Version = $candidate }
        }
    } catch { }
}
$publishDir = Join-Path $repo "artifacts\release"
$distDir = Join-Path $repo "artifacts\dist"
$zipPath = Join-Path $repo "artifacts\MiddlewareConsole-$Version-win-x64.zip"

if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
if (Test-Path $distDir) { Remove-Item -Recurse -Force $distDir }
New-Item -ItemType Directory -Force $publishDir, $distDir | Out-Null

Push-Location $repo
try {
    dotnet publish "src\MiddlewareConsole\MiddlewareConsole.csproj" -c $Configuration -o $publishDir --nologo "-p:Version=$Version"
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    $exe = Join-Path $publishDir "MiddlewareConsole.exe"
    if (-not (Test-Path $exe)) { throw "publish output is missing MiddlewareConsole.exe" }

    # Run status once so the app seeds app\catalog.json next to the exe.
    # Redirect output to make Start-Process -Wait really wait for this WinExe.
    # GUID temp names: parallel publish runs must not clobber each other's redirect files.
    $seedOut = Join-Path $env:TEMP ("mwconsole-seed-" + [System.Guid]::NewGuid().ToString("N") + ".out")
    $seedErr = Join-Path $env:TEMP ("mwconsole-seed-" + [System.Guid]::NewGuid().ToString("N") + ".err")
    try {
        $seedProc = Start-Process -FilePath $exe -ArgumentList 'status' -Wait -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $seedOut -RedirectStandardError $seedErr
        if ($seedProc.ExitCode -ne 0) { throw "seed status run failed with exit code $($seedProc.ExitCode)" }
    }
    finally {
        Remove-Item -Force $seedOut, $seedErr -ErrorAction SilentlyContinue
    }

    $catalog = Join-Path $publishDir "app\catalog.json"
    if (-not (Test-Path $catalog)) { throw "failed to seed app\catalog.json" }

    Copy-Item -Force $exe (Join-Path $distDir "MiddlewareConsole.exe")
    New-Item -ItemType Directory -Force (Join-Path $distDir "app") | Out-Null
    Copy-Item -Force $catalog (Join-Path $distDir "app\catalog.json")

    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Compress-Archive -Path (Join-Path $distDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host "[OK] package: $zipPath"
    Get-ChildItem (Join-Path $distDir "MiddlewareConsole.exe") |
        Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } }
    Get-Item $zipPath | Select-Object Name, @{ n = "MB"; e = { [math]::Round($_.Length / 1MB, 1) } }
}
finally {
    Pop-Location
}
