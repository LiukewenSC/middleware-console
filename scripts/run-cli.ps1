<#
.SYNOPSIS
  运行 MiddlewareConsole CLI 并返回其真实退出码。
  用 cmd 的 `start /wait`：只等 exe 本身，不会像 Start-Process -Wait 那样等它拉起的后台组件。
.EXAMPLE
  powershell -File scripts\run-cli.ps1 -Exe runtime\test-runtime\MiddlewareConsole.exe status
#>
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$CliArgs
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$exePath = (Resolve-Path $Exe).Path
$outFile = [System.IO.Path]::GetTempFileName()
$errFile = [System.IO.Path]::GetTempFileName()
$cmdFile = [System.IO.Path]::GetTempFileName() + ".cmd"

function Quote([string]$value) {
    if ($value.Length -eq 0) { return '""' }
    return '"' + ($value -replace '"', '\"') + '"'
}

try {
    $argLine = ($CliArgs | ForEach-Object { Quote $_ }) -join ' '
    $lines = @(
        '@echo off',
        "start `"`" /wait $(Quote $exePath) $argLine > $(Quote $outFile) 2> $(Quote $errFile)",
        'exit /b %ERRORLEVEL%'
    )
    Set-Content -LiteralPath $cmdFile -Value $lines -Encoding ASCII
    $p = Start-Process -FilePath 'cmd.exe' -ArgumentList '/c', $cmdFile -PassThru -WindowStyle Hidden
    $p.WaitForExit()
    $out = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8)
    $err = [System.IO.File]::ReadAllText($errFile, [System.Text.Encoding]::UTF8)
    if ($out.Length -gt 0) { [Console]::Out.Write($out) }
    if ($err.Length -gt 0) { [Console]::Error.Write($err) }
    exit $p.ExitCode
}
finally {
    Remove-Item -Force $outFile, $errFile, $cmdFile -ErrorAction SilentlyContinue
}
