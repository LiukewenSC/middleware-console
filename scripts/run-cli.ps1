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
# GUID 命名直接生成 .cmd，不留 GetTempFileName 的空 .tmp 残文件。
$cmdFile = Join-Path $env:TEMP ("mwcli-" + [System.Guid]::NewGuid().ToString("N") + ".cmd")

function ConvertTo-QuotedArgument([string]$arg) {
    if ($null -eq $arg -or $arg.Length -eq 0) { return '""' }
    if ($arg -notmatch '[\s"]') { return $arg }
    $escaped = [regex]::Replace($arg, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

# .cmd 文件内 %VAR% 会被 cmd 先行展开，字面百分号必须写成 %%。
function Quote-ForCmd([string]$value) {
    return (ConvertTo-QuotedArgument $value).Replace('%', '%%')
}

try {
    $argLine = ''
    if ($null -ne $CliArgs -and $CliArgs.Length -gt 0) {
        $argLine = (($CliArgs | ForEach-Object { Quote-ForCmd $_ }) -join ' ')
    }
    $lines = @(
        '@echo off',
        "start `"`" /wait $(Quote-ForCmd $exePath) $argLine > $(Quote-ForCmd $outFile) 2> $(Quote-ForCmd $errFile)",
        'exit /b %ERRORLEVEL%'
    )
    # 用系统 ANSI 代码页写 .cmd（与 cmd.exe 读取编码一致）：ASCII 会把中文路径变成 ?。
    [System.IO.File]::WriteAllText($cmdFile, (($lines -join "`r`n") + "`r`n"), [System.Text.Encoding]::Default)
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
