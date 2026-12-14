param(
    [Parameter(Position = 0)]
    [string]$Action,
    [Parameter(Position = 1)]
    [string]$Target
)

$ErrorActionPreference = 'Continue'
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

$Root = $PSScriptRoot
if (-not $Root) { $Root = Split-Path -Parent $MyInvocation.MyCommand.Path }

$MysqlHome = Join-Path $Root 'mysql'
$RedisHome = Join-Path $Root 'redis'
$EsHome    = Join-Path $Root 'elasticsearch'
$RabbitHome  = Join-Path $Root 'rabbitmq'
$ErlangHome  = Join-Path $Root 'erlang'
$RunDir    = Join-Path $Root 'run'
$LogDir    = Join-Path $Root 'logs'
$Launcher  = Join-Path $Root 'launch-hidden.vbs'
$WScript   = Join-Path $env:WINDIR 'System32\wscript.exe'

$MysqlPort = 3306
$RedisPort = 6379
$EsPort    = 9200
$RabbitPort = 5672
$RabbitMgmtPort = 15672

# 如果你修改了 MySQL root 密码，同步改这里
$MysqlUser = 'root'
$MysqlPassword = 'root'

# RabbitMQ 默认账号（rabbitmq\rabbitmq.conf 的 default_user/default_pass，
# 仅在全新数据目录首次启动时生效；改密码后已存在的数据不会自动变，见 README）
$RabbitUser = 'guest'
$RabbitPassword = 'guest'

$Services = [ordered]@{
    'mysql' = @{
        Key         = 'mysql'
        Name        = 'MySQL'
        Port        = $MysqlPort
        PortsText   = "$MysqlPort"
        ProcessName = 'mysqld'
        Home        = $MysqlHome
        Exe         = (Join-Path $MysqlHome 'bin\mysqld.exe')
        Args        = @("--defaults-file=$(Join-Path $MysqlHome 'my.ini')")
        PidFile     = (Join-Path $RunDir 'mysql.pid')
        LogFile     = (Join-Path $LogDir 'mysql-error.log')
        LogDir      = $null
        DataDir     = (Join-Path $Root 'data\mysql')
    }
    'redis' = @{
        Key         = 'redis'
        Name        = 'Redis'
        Port        = $RedisPort
        PortsText   = "$RedisPort"
        ProcessName = 'redis-server'
        Home        = $RedisHome
        Exe         = (Join-Path $RedisHome 'redis-server.exe')
        # MSYS2 构建：配置文件用相对路径，工作目录由 launch-hidden.vbs 设置
        Args        = @('db.conf')
        PidFile     = (Join-Path $RunDir 'redis.pid')
        LogFile     = (Join-Path $LogDir 'redis.log')
        LogDir      = $null
        DataDir     = (Join-Path $Root 'data\redis')
    }
    'rabbitmq' = @{
        Key         = 'rabbitmq'
        Name        = 'RabbitMQ'
        Port        = $RabbitPort
        PortsText   = "$RabbitPort/$RabbitMgmtPort"
        ProcessName = 'erl'
        Home        = $RabbitHome
        Exe         = (Join-Path $RabbitHome 'sbin\rabbitmq-server.bat')
        Args        = @()
        PidFile     = (Join-Path $RunDir 'rabbitmq.pid')
        LogFile     = (Join-Path $LogDir 'rabbitmq\rabbit@localhost.log')
        LogDir      = (Join-Path $LogDir 'rabbitmq')
        DataDir     = (Join-Path $Root 'data\rabbitmq')
    }
    'es' = @{
        Key         = 'es'
        Name        = 'Elasticsearch'
        Port        = $EsPort
        PortsText   = "$EsPort/9300"
        ProcessName = 'java'
        Home        = $EsHome
        Exe         = (Join-Path $EsHome 'bin\elasticsearch.bat')
        Args        = @()
        PidFile     = (Join-Path $RunDir 'elasticsearch.pid')
        LogFile     = (Join-Path $LogDir 'elasticsearch\console.out.log')
        LogDir      = (Join-Path $LogDir 'elasticsearch')
        DataDir     = (Join-Path $Root 'data\elasticsearch')
    }
}

function Write-Info {
    param([string]$Message)
    Write-Host "[INFO] $Message" -ForegroundColor Cyan
}

function Write-Ok {
    param([string]$Message)
    Write-Host "[ OK ] $Message" -ForegroundColor Green
}

function Write-Warn {
    param([string]$Message)
    Write-Host "[WARN] $Message" -ForegroundColor Yellow
}

function Write-Err {
    param([string]$Message)
    Write-Host "[FAIL] $Message" -ForegroundColor Red
}

function Test-Port {
    param([int]$Port)
    $listeners = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    foreach ($l in $listeners) {
        if ($l.Port -eq $Port) { return $true }
    }
    return $false
}

function Get-PortPid {
    param([int]$Port)
    $conn = Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($conn) { return [int]$conn.OwningProcess }
    return $null
}

function Get-SavedPid {
    param($Service)
    if (Test-Path -LiteralPath $Service.PidFile) {
        $raw = Get-Content -LiteralPath $Service.PidFile -ErrorAction SilentlyContinue | Select-Object -First 1
        $parsed = 0
        if ([int]::TryParse([string]$raw, [ref]$parsed)) { return $parsed }
    }
    return $null
}

function Remove-PidFile {
    param($Service)
    if (Test-Path -LiteralPath $Service.PidFile) {
        Remove-Item -LiteralPath $Service.PidFile -Force -ErrorAction SilentlyContinue
    }
}

# RabbitMQ 的 sbin\*.bat 靠环境变量定位 Erlang / 数据 / 配置。
# 只预置 RABBITMQ_BASE + RABBITMQ_CONF_ENV_FILE（其余变量在 rabbitmq-env-conf.bat 里），
# 仅作用于当前 db.ps1 进程，不写系统/用户环境变量。
function Set-RabbitEnv {
    $env:ERLANG_HOME = $ErlangHome
    $env:RABBITMQ_BASE = Join-Path $Root 'data\rabbitmq'
    $env:RABBITMQ_CONF_ENV_FILE = Join-Path $RabbitHome 'rabbitmq-env-conf.bat'
}

function Get-ServiceVersion {
    param([string]$Key)
    try {
        switch ($Key) {
            'mysql' {
                $out = (& (Join-Path $MysqlHome 'bin\mysqld.exe') --version 2>$null) -join "`n"
                if ($out -match 'Ver\s+([0-9.]+)') { return $Matches[1] }
            }
            'redis' {
                $out = (& (Join-Path $RedisHome 'redis-server.exe') --version 2>$null) -join "`n"
                if ($out -match 'v=([0-9.]+)') { return $Matches[1] }
            }
            'es' {
                $jar = Get-ChildItem (Join-Path $EsHome 'lib') -Filter 'elasticsearch-*.jar' -File -ErrorAction SilentlyContinue |
                    Select-Object -First 1
                if ($jar -and $jar.Name -match 'elasticsearch-([0-9.]+)\.jar') { return $Matches[1] }
            }
            'rabbitmq' {
                foreach ($d in (Get-ChildItem (Join-Path $RabbitHome 'plugins') -Directory -Filter 'rabbit-*' -ErrorAction SilentlyContinue)) {
                    if ($d.Name -match '^rabbit-([0-9.]+)$') { return $Matches[1] }
                }
            }
        }
    } catch { }
    return '-'
}

function Show-QuickInfo {
    param([string]$Key)
    switch ($Key) {
        'mysql' {
            Write-Host "        账号: root / root    测试库: test    端口: $MysqlPort" -ForegroundColor DarkGray
        }
        'redis' {
            Write-Host "        密码: 无            DB: 0-15    端口: $RedisPort" -ForegroundColor DarkGray
        }
        'rabbitmq' {
            Write-Host "        账号: guest/guest    管理台: http://127.0.0.1:$RabbitMgmtPort    端口: $RabbitPort/$RabbitMgmtPort" -ForegroundColor DarkGray
        }
        'es' {
            Write-Host "        认证: 无            端口: $EsPort/9300" -ForegroundColor DarkGray
        }
    }
}

function Show-ServiceLog {
    param($Service)
    Write-Host '---- 最近日志 ----' -ForegroundColor DarkGray
    $shown = $false
    if ($Service.LogFile -and (Test-Path -LiteralPath $Service.LogFile) -and
        -not (Test-Path -LiteralPath $Service.LogFile -PathType Container)) {
        Get-Content -LiteralPath $Service.LogFile -Tail 20 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Host $_ -ForegroundColor DarkGray }
        $shown = $true
    }
    if ($Service.LogDir -and (Test-Path -LiteralPath $Service.LogDir)) {
        $logs = Get-ChildItem -LiteralPath $Service.LogDir -Filter '*.log' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 2
        foreach ($log in $logs) {
            Write-Host "---- $($log.FullName)（最后 20 行）----" -ForegroundColor DarkGray
            Get-Content -LiteralPath $log.FullName -Tail 20 -ErrorAction SilentlyContinue |
                ForEach-Object { Write-Host $_ -ForegroundColor DarkGray }
            $shown = $true
        }
    }
    if (-not $shown) { Write-Host '(没有找到日志文件)' -ForegroundColor DarkGray }
}

function Wait-ServiceReady {
    param([string]$Key, [int]$TimeoutSec)
    $svc = $Services[$Key]
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        switch ($Key) {
            'mysql' {
                & (Join-Path $MysqlHome 'bin\mysqladmin.exe') --protocol=tcp -h 127.0.0.1 -P $MysqlPort -u $MysqlUser "-p$MysqlPassword" ping 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0) { return $true }
            }
            'redis' {
                $pong = & (Join-Path $RedisHome 'redis-cli.exe') -h 127.0.0.1 -p $RedisPort ping 2>$null
                if ($pong -match 'PONG') { return $true }
            }
            'rabbitmq' {
                try {
                    $pair = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${RabbitUser}:${RabbitPassword}"))
                    $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$RabbitMgmtPort/api/overview" -Headers @{ Authorization = "Basic $pair" } -UseBasicParsing -TimeoutSec 3
                    if ($resp.StatusCode -eq 200) { return $true }
                } catch { }
            }
            'es' {
                try {
                    $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$EsPort" -UseBasicParsing -TimeoutSec 3
                    if ($resp.StatusCode -eq 200) {
                        # HTTP 通了不代表分片恢复完，等到 yellow/green 再算启动成功
                        $health = Invoke-RestMethod -Uri "http://127.0.0.1:$EsPort/_cluster/health?wait_for_status=yellow&timeout=5s" -TimeoutSec 10
                        if ($health.status -eq 'yellow' -or $health.status -eq 'green') { return $true }
                    }
                } catch { }
            }
        }
        Start-Sleep -Milliseconds 1000
    }
    return $false
}

function Start-DbService {
    param([string]$Key)
    $svc = $Services[$Key]

    if (Test-Port $svc.Port) {
        $portPid = Get-PortPid $svc.Port
        $portProc = if ($portPid) { Get-Process -Id $portPid -ErrorAction SilentlyContinue } else { $null }
        if ($portProc -and $portProc.ProcessName -ne $svc.ProcessName) {
            Write-Err "$($svc.Name) 端口 $($svc.Port) 被 $($portProc.ProcessName) 占用，请先停止它"
            return $false
        }
        Write-Warn "$($svc.Name) 已在运行（端口 $($svc.Port)）"
        Show-QuickInfo $Key
        return $true
    }

    if (-not (Test-Path -LiteralPath $svc.Exe)) {
        Write-Err "$($svc.Name) 未安装：$($svc.Exe)"
        return $false
    }
    if (-not (Test-Path -LiteralPath $Launcher)) {
        Write-Err "缺少隐藏启动器：$Launcher"
        return $false
    }
    if (-not (Test-Path -LiteralPath $WScript)) {
        Write-Err "找不到 wscript.exe：$WScript"
        return $false
    }

    $oldPid = Get-SavedPid $svc
    if ($oldPid) {
        $oldProc = Get-Process -Id $oldPid -ErrorAction SilentlyContinue
        if ($oldProc -and $oldProc.ProcessName -eq $svc.ProcessName) {
            Write-Warn "$($svc.Name) 有残留进程（PID $oldPid），先清理"
            & taskkill.exe /PID $oldPid /T /F 2>$null | Out-Null
            Start-Sleep -Seconds 1
        }
    }
    Remove-PidFile $svc

    Write-Info "启动 $($svc.Name)..."
    if ($Key -eq 'es') {
        $esOut = Join-Path $svc.LogDir 'console.out.log'
        $esErr = Join-Path $svc.LogDir 'console.err.log'
        $esLauncher = Join-Path $RunDir 'es-launch.cmd'
        $lines = @(
            '@echo off',
            ('"' + $svc.Exe + '" >> "' + $esOut + '" 2>> "' + $esErr + '"')
        )
        Set-Content -LiteralPath $esLauncher -Value $lines -Encoding ASCII
        $launchArgs = @($svc.Home, $env:ComSpec, '/c', $esLauncher)
    } elseif ($Key -eq 'rabbitmq') {
        # server.bat 启动前必须预置 RABBITMQ_BASE，否则 rabbitmq-defaults.bat 会落回 %APPDATA%\RabbitMQ；
        # RABBITMQ_CONF_ENV_FILE 指向 rabbitmq\rabbitmq-env-conf.bat（其余变量在那里）。
        $rbOut = Join-Path $svc.LogDir 'console.out.log'
        $rbErr = Join-Path $svc.LogDir 'console.err.log'
        $rbLauncher = Join-Path $RunDir 'rabbitmq-launch.cmd'
        $lines = @(
            '@echo off',
            ('set RABBITMQ_BASE=' + (Join-Path $Root 'data\rabbitmq')),
            ('set RABBITMQ_CONF_ENV_FILE=' + (Join-Path $RabbitHome 'rabbitmq-env-conf.bat')),
            ('set ERLANG_HOME=' + $ErlangHome),
            ('"' + $svc.Exe + '" >> "' + $rbOut + '" 2>> "' + $rbErr + '"')
        )
        Set-Content -LiteralPath $rbLauncher -Value $lines -Encoding ASCII
        $launchArgs = @($svc.Home, $env:ComSpec, '/c', $rbLauncher)
    } else {
        $launchArgs = @($svc.Home, $svc.Exe) + $svc.Args
    }

    # 用 wscript 在隐藏窗口里启动，服务不挂在当前终端上；关闭终端不会杀服务
    & $WScript //nologo $Launcher @launchArgs 2>$null | Out-Null

    $timeout = 90
    if ($Key -eq 'es') { $timeout = 150 }

    if (Wait-ServiceReady $Key $timeout) {
        $realPid = Get-PortPid $svc.Port
        if ($realPid) { Set-Content -LiteralPath $svc.PidFile -Value $realPid -Encoding ASCII }
        $pidText = if ($realPid) { $realPid } else { '-' }
        Write-Ok "$($svc.Name) 启动成功（PID $pidText，端口 $($svc.PortsText)）"
        Show-QuickInfo $Key
        return $true
    }

    Write-Err "$($svc.Name) 启动超时"
    Show-ServiceLog $svc
    Stop-DbService $Key -Quiet | Out-Null
    return $false
}

function Stop-DbService {
    param([string]$Key, [switch]$Quiet)
    $svc = $Services[$Key]

    if (-not (Test-Port $svc.Port)) {
        Remove-PidFile $svc
        if (-not $Quiet) { Write-Warn "$($svc.Name) 未在运行" }
        return $true
    }

    $portPid = Get-PortPid $svc.Port
    if (-not $portPid) {
        Write-Err "$($svc.Name) 端口 $($svc.Port) 被占用，但找不到进程"
        return $false
    }
    $portProc = Get-Process -Id $portPid -ErrorAction SilentlyContinue
    if ($portProc -and $portProc.ProcessName -ne $svc.ProcessName) {
        Write-Err "$($svc.Name) 端口 $($svc.Port) 被 $($portProc.ProcessName) 占用，拒绝停止"
        return $false
    }

    if (-not $Quiet) { Write-Info "停止 $($svc.Name)..." }

    switch ($Key) {
        'mysql' {
            & (Join-Path $MysqlHome 'bin\mysqladmin.exe') --protocol=tcp -h 127.0.0.1 -P $MysqlPort -u $MysqlUser "-p$MysqlPassword" shutdown 2>$null | Out-Null
        }
        'redis' {
            & (Join-Path $RedisHome 'redis-cli.exe') -h 127.0.0.1 -p $RedisPort shutdown 2>$null | Out-Null
        }
        'rabbitmq' {
            Set-RabbitEnv
            & (Join-Path $RabbitHome 'sbin\rabbitmqctl.bat') stop 2>$null | Out-Null
        }
        'es' {
            & taskkill.exe /PID $portPid /T 2>$null | Out-Null
            Start-Sleep -Seconds 2
            if (Test-Port $EsPort) {
                & taskkill.exe /PID $portPid /T /F 2>$null | Out-Null
            }
        }
    }

    $deadline = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $deadline -and (Test-Port $svc.Port)) {
        Start-Sleep -Milliseconds 500
    }

    if (Test-Port $svc.Port) {
        $p = Get-PortPid $svc.Port
        $pProc = if ($p) { Get-Process -Id $p -ErrorAction SilentlyContinue } else { $null }
        if ($p -and $pProc -and $pProc.ProcessName -eq $svc.ProcessName) {
            & taskkill.exe /PID $p /T /F 2>$null | Out-Null
            Start-Sleep -Seconds 2
        }
    }

    if (Test-Port $svc.Port) {
        Write-Err "$($svc.Name) 停止失败，端口 $($svc.Port) 仍被占用"
        return $false
    }

    # 父进程可能仍在（例如 MySQL 的 Windows 包装进程），只清理自己的进程
    $savedPid = Get-SavedPid $svc
    if ($savedPid) {
        $savedProc = Get-Process -Id $savedPid -ErrorAction SilentlyContinue
        if ($savedProc -and $savedProc.ProcessName -eq $svc.ProcessName) {
            & taskkill.exe /PID $savedPid /T /F 2>$null | Out-Null
        }
    }

    Remove-PidFile $svc
    if (-not $Quiet) { Write-Ok "$($svc.Name) 已停止" }
    return $true
}

function Start-AllServices {
    $ok = $true
    foreach ($key in @('mysql', 'redis', 'rabbitmq', 'es')) {
        if (-not (Start-DbService $key)) { $ok = $false }
    }
    Show-Status
    return $ok
}

function Stop-AllServices {
    $ok = $true
    foreach ($key in @('es', 'rabbitmq', 'mysql', 'redis')) {
        if (-not (Stop-DbService $key)) { $ok = $false }
    }
    return $ok
}

function Show-Status {
    Write-Host ''
    Write-Host '============================================================' -ForegroundColor Cyan
    Write-Host '  C:\Java\DB 本地数据库' -ForegroundColor Cyan
    Write-Host '============================================================' -ForegroundColor Cyan

    $totalMB = 0
    $runningCount = 0

    foreach ($key in $Services.Keys) {
        $svc = $Services[$key]
        $running = Test-Port $svc.Port
        $statusText = '已停止'
        $statusColor = 'DarkGray'
        $mem = '-'
        $proc = $null
        $conflict = $false

        if ($running) {
            $portPid = Get-PortPid $svc.Port
            if ($portPid) { $proc = Get-Process -Id $portPid -ErrorAction SilentlyContinue }
            if ($proc -and $proc.ProcessName -ne $svc.ProcessName) {
                $conflict = $true
                $statusText = "端口冲突（$($proc.ProcessName)）"
                $statusColor = 'Red'
            } else {
                $statusText = '运行中'
                $statusColor = 'Green'
                $runningCount++
                if ($proc) {
                    $memMB = [math]::Round($proc.WorkingSet64 / 1MB, 0)
                    $mem = "$memMB MB"
                    $totalMB += $memMB
                }
            }
        }

        $version = Get-ServiceVersion $key

        Write-Host ''
        Write-Host ("[$($svc.Name)] ") -NoNewline -ForegroundColor Cyan
        Write-Host $statusText -ForegroundColor $statusColor
        Write-Host ("  版本: {0}    端口: {1}    内存: {2}" -f $version, $svc.PortsText, $mem)

        switch ($key) {
            'mysql' {
                Write-Host '  账号: root / root    测试库: test'
                Write-Host ("  连接: jdbc:mysql://127.0.0.1:$MysqlPort/test")
                Write-Host '  参数: useSSL=false&allowPublicKeyRetrieval=true&serverTimezone=Asia/Shanghai'
                Write-Host ("  CLI : mysql -h 127.0.0.1 -P $MysqlPort -u root -proot")
                Write-Host ("  数据: {0}" -f $svc.DataDir)
                Write-Host ("  日志: {0}" -f $svc.LogFile)
            }
            'redis' {
                Write-Host '  密码: 无            DB: 0-15'
                Write-Host ("  连接: redis://127.0.0.1:$RedisPort/0")
                Write-Host ("  CLI : redis-cli -h 127.0.0.1 -p $RedisPort")
                Write-Host ("  数据: {0}" -f $svc.DataDir)
                Write-Host ("  日志: {0}" -f $svc.LogFile)
            }
            'rabbitmq' {
                Write-Host '  账号: guest/guest    管理台同账号登录'
                Write-Host ("  连接: amqp://guest:guest@127.0.0.1:$RabbitPort/")
                Write-Host ("  管理台: http://127.0.0.1:$RabbitMgmtPort")
                Write-Host '  CLI : rabbitmq\sbin\rabbitmqctl.bat status（在 db.ps1 里自动带环境变量；手动用见 README）'
                Write-Host ("  数据: {0}" -f $svc.DataDir)
                Write-Host ("  日志: {0}" -f $svc.LogFile)
            }
            'es' {
                Write-Host '  认证: 无            cluster: local-dev'
                Write-Host ("  连接: http://127.0.0.1:$EsPort")
                if ($running -and -not $conflict) {
                    try {
                        $health = Invoke-RestMethod -Uri "http://127.0.0.1:$EsPort/_cluster/health?wait_for_status=yellow&timeout=3s" -TimeoutSec 5
                        $note = ''
                        if ($health.status -eq 'yellow') { $note = '（单节点副本未分配，正常）' }
                        Write-Host ("  健康: {0}{1}    nodes: {2}    unassigned: {3}" -f $health.status, $note, $health.number_of_nodes, $health.unassigned_shards) -ForegroundColor Green
                    } catch {
                        Write-Host '  健康: 检查失败' -ForegroundColor Yellow
                    }
                }
                Write-Host ("  数据: {0}" -f $svc.DataDir)
                Write-Host ("  日志: {0}" -f $svc.LogFile)
            }
        }

        if (-not $running) {
            Write-Host ("  启动: db.bat start {0}" -f $key) -ForegroundColor DarkGray
        }
    }

    Write-Host ''
    Write-Host '------------------------------------------------------------' -ForegroundColor DarkGray
    Write-Host ("运行中: {0} 个    合计内存: {1:N0} MB" -f $runningCount, $totalMB) -ForegroundColor Cyan
    Write-Host '停止全部: db.bat stop all    查看日志: C:\Java\DB\logs' -ForegroundColor DarkGray
    Write-Host ''
}

function Show-Usage {
    Write-Host @'
用法:
  db.bat                          打开交互菜单
  db.bat start mysql              启动 MySQL
  db.bat start redis              启动 Redis
  db.bat start rabbitmq           启动 RabbitMQ（rabbit / mq 同样可识别）
  db.bat start es                 启动 Elasticsearch
  db.bat start all                启动全部（启动完显示状态页）
  db.bat stop mysql|redis|rabbitmq|es|all  停止服务
  db.bat restart mysql|redis|rabbitmq|es|all
  db.bat status                   查看状态、版本、账号和连接地址
'@ -ForegroundColor Gray
}

function Resolve-Target {
    param([string]$Value)
    if (-not $Value) { return $null }
    switch ($Value.ToLowerInvariant()) {
        'mysql'         { return 'mysql' }
        'redis'         { return 'redis' }
        'rabbitmq'      { return 'rabbitmq' }
        'rabbit'        { return 'rabbitmq' }
        'mq'            { return 'rabbitmq' }
        'es'            { return 'es' }
        'elasticsearch' { return 'es' }
        'all'           { return 'all' }
        default         { return $null }
    }
}

function Interactive-Menu {
    while ($true) {
        Write-Host ''
        Write-Host '==============================================' -ForegroundColor Cyan
        Write-Host '  本地数据库管理  C:\Java\DB' -ForegroundColor Cyan
        Write-Host '==============================================' -ForegroundColor Cyan
        Write-Host '  MySQL   root/root      127.0.0.1:3306'
        Write-Host '  Redis   无密码         127.0.0.1:6379'
        Write-Host '  RabbitMQ guest/guest :5672  管理台 :15672'
        Write-Host '  ES      http://127.0.0.1:9200'
        Write-Host '----------------------------------------------'
        Write-Host '  1) 启动 MySQL        2) 停止 MySQL'
        Write-Host '  3) 启动 Redis        4) 停止 Redis'
        Write-Host '  5) 启动 RabbitMQ     6) 停止 RabbitMQ'
        Write-Host '  7) 启动 ES           8) 停止 ES'
        Write-Host '  9) 启动全部          10) 停止全部'
        Write-Host '  11) 查看状态/连接信息 0) 退出'
        Write-Host '----------------------------------------------'

        $choice = Read-Host '请选择'
        switch ($choice) {
            '1' { Start-DbService 'mysql' | Out-Null }
            '2' { Stop-DbService 'mysql' | Out-Null }
            '3' { Start-DbService 'redis' | Out-Null }
            '4' { Stop-DbService 'redis' | Out-Null }
            '5' { Start-DbService 'rabbitmq' | Out-Null }
            '6' { Stop-DbService 'rabbitmq' | Out-Null }
            '7' { Start-DbService 'es' | Out-Null }
            '8' { Stop-DbService 'es' | Out-Null }
            '9' { Start-AllServices | Out-Null }
            '10' { Stop-AllServices | Out-Null }
            '11' { Show-Status }
            '0' { return }
            default { Write-Warn '无效选项' }
        }

        if ($choice -ne '11') {
            Write-Host ''
            Read-Host '按回车返回菜单' | Out-Null
        }
    }
}

New-Item -ItemType Directory -Force -Path $RunDir, $LogDir, (Join-Path $LogDir 'elasticsearch'), (Join-Path $LogDir 'rabbitmq') | Out-Null

if ([string]::IsNullOrWhiteSpace($Action)) {
    Interactive-Menu
    exit 0
}

$Action = $Action.ToLowerInvariant()
if ($Action -eq 'status') {
    Show-Status
    exit 0
}
if ($Action -in @('help', '-h', '--help')) {
    Show-Usage
    exit 0
}

$targetKey = Resolve-Target $Target
if (-not $targetKey) {
    Show-Usage
    exit 1
}

$success = $true
switch ($Action) {
    'start' {
        if ($targetKey -eq 'all') { $success = Start-AllServices }
        else { $success = Start-DbService $targetKey }
    }
    'stop' {
        if ($targetKey -eq 'all') { $success = Stop-AllServices }
        else { $success = Stop-DbService $targetKey }
    }
    'restart' {
        if ($targetKey -eq 'all') {
            $success = Stop-AllServices
            if ($success) { $success = Start-AllServices }
        } else {
            $success = Stop-DbService $targetKey
            if ($success) { $success = Start-DbService $targetKey }
        }
    }
    default {
        Show-Usage
        exit 1
    }
}

if ($success) { exit 0 } else { exit 1 }
