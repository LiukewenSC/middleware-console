<#
.SYNOPSIS
  运行 MiddlewareConsole CLI 并捕获输出与退出码。
  仅用于不会留下后台子进程的命令（status/install/repair/remove/repair-paths/help）。
  启停类命令请用 run-cli.ps1（start /wait），再用本脚本查 status。
#>
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$CliArgs
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$outFile = [System.IO.Path]::GetTempFileName()
$errFile = [System.IO.Path]::GetTempFileName()
try {
    $p = Start-Process -FilePath (Resolve-Path $Exe).Path -ArgumentList $CliArgs -Wait -PassThru `
        -RedirectStandardOutput $outFile -RedirectStandardError $errFile -WindowStyle Hidden
    $out = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8)
    $err = [System.IO.File]::ReadAllText($errFile, [System.Text.Encoding]::UTF8)
    if ($out.Length -gt 0) { [Console]::Out.Write($out) }
    if ($err.Length -gt 0) { [Console]::Error.Write($err) }
    exit $p.ExitCode
}
finally {
    Remove-Item -Force $outFile, $errFile -ErrorAction SilentlyContinue
}
