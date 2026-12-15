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
function ConvertTo-QuotedArgument([string]$arg) {
    if ($null -eq $arg -or $arg.Length -eq 0) { return '""' }
    if ($arg -notmatch '[\s"]') { return $arg }
    $escaped = [regex]::Replace($arg, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

$outFile = [System.IO.Path]::GetTempFileName()
$errFile = [System.IO.Path]::GetTempFileName()
try {
    $argLine = ''
    if ($null -ne $CliArgs -and $CliArgs.Length -gt 0) {
        $argLine = ($CliArgs | ForEach-Object { ConvertTo-QuotedArgument $_ }) -join ' '
    }
    $startParams = @{
        FilePath = (Resolve-Path $Exe).Path
        Wait = $true
        PassThru = $true
        RedirectStandardOutput = $outFile
        RedirectStandardError = $errFile
        WindowStyle = 'Hidden'
    }
    if ($argLine.Length -gt 0) { $startParams.ArgumentList = $argLine }
    $p = Start-Process @startParams
    $out = [System.IO.File]::ReadAllText($outFile, [System.Text.Encoding]::UTF8)
    $err = [System.IO.File]::ReadAllText($errFile, [System.Text.Encoding]::UTF8)
    if ($out.Length -gt 0) { [Console]::Out.Write($out) }
    if ($err.Length -gt 0) { [Console]::Error.Write($err) }
    exit $p.ExitCode
}
finally {
    Remove-Item -Force $outFile, $errFile -ErrorAction SilentlyContinue
}
