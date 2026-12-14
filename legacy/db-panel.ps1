param(
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

[System.Windows.Forms.Application]::EnableVisualStyles()

# 快速读取本机 TCP 监听端口与对应 PID（Get-NetTCPConnection 太慢）
if (-not ('JavaDbTcpTable' -as [type])) {
    Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class JavaDbTcpTable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    public static Dictionary<int, int> GetListeners()
    {
        var result = new Dictionary<int, int>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (size <= 0) return result;

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            uint ret = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
            if (ret != 0) return result;

            int count = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf(typeof(MIB_TCPROW_OWNER_PID));
            IntPtr row = IntPtr.Add(buffer, 4);
            for (int i = 0; i < count; i++)
            {
                var entry = (MIB_TCPROW_OWNER_PID)Marshal.PtrToStructure(row, typeof(MIB_TCPROW_OWNER_PID));
                if (entry.State == 2) // MIB_TCP_STATE_LISTEN
                {
                    int port = ((int)(entry.LocalPort & 0xFF) << 8) | (int)((entry.LocalPort >> 8) & 0xFF);
                    result[port] = (int)entry.OwningPid;
                }
                row = IntPtr.Add(row, rowSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }
}
'@
}

$Root = $PSScriptRoot
if (-not $Root) { $Root = Split-Path -Parent $MyInvocation.MyCommand.Path }
$DbScript = Join-Path $Root 'db.ps1'
$LogDir = Join-Path $Root 'logs'

if (-not (Test-Path -LiteralPath $DbScript)) {
    [System.Windows.Forms.MessageBox]::Show("找不到 $DbScript", 'C:\Java\DB', 'OK', 'Error') | Out-Null
    exit 1
}

# ---------------- 颜色 / 字体 ----------------
$ColorBack        = [System.Drawing.Color]::FromArgb(243, 245, 247)
$ColorCard        = [System.Drawing.Color]::White
$ColorText        = [System.Drawing.Color]::FromArgb(40, 44, 52)
$ColorMuted       = [System.Drawing.Color]::FromArgb(120, 128, 138)
$ColorGreen       = [System.Drawing.Color]::FromArgb(30, 150, 80)
$ColorRed         = [System.Drawing.Color]::FromArgb(205, 55, 55)
$ColorAmber       = [System.Drawing.Color]::FromArgb(196, 130, 20)
$ColorGray        = [System.Drawing.Color]::FromArgb(160, 166, 174)
$ColorStart       = [System.Drawing.Color]::FromArgb(38, 148, 90)
$ColorStartHover  = [System.Drawing.Color]::FromArgb(32, 132, 78)
$ColorLight       = [System.Drawing.Color]::FromArgb(246, 247, 249)
$ColorLightHover  = [System.Drawing.Color]::FromArgb(232, 235, 239)
$ColorBorder      = [System.Drawing.Color]::FromArgb(210, 214, 220)
$ColorDisabled    = [System.Drawing.Color]::FromArgb(233, 235, 238)
$ColorDisabledTxt = [System.Drawing.Color]::FromArgb(168, 173, 180)

$FontBase    = [System.Drawing.Font]::new('Microsoft YaHei UI', 9)
$FontTitle   = [System.Drawing.Font]::new('Microsoft YaHei UI', 14, [System.Drawing.FontStyle]::Bold)
$FontSub     = [System.Drawing.Font]::new('Microsoft YaHei UI', 8.5)
$FontService = [System.Drawing.Font]::new('Microsoft YaHei UI', 10.5, [System.Drawing.FontStyle]::Bold)
$FontDesc    = [System.Drawing.Font]::new('Microsoft YaHei UI', 8.5)
$FontStatus  = [System.Drawing.Font]::new('Microsoft YaHei UI', 9)
$FontButton  = [System.Drawing.Font]::new('Microsoft YaHei UI', 9)
$FontTip     = [System.Drawing.Font]::new('Microsoft YaHei UI', 8)

$script:Ops = @{}
$script:ToolTip = New-Object System.Windows.Forms.ToolTip
$script:ToolTip.AutoPopDelay = 8000

# ---------------- 单实例 ----------------
$mutex = $null
if (-not $SelfTest) {
    try {
        $mutex = [System.Threading.Mutex]::new($false, 'Local\JavaDB.ControlPanel')
        if (-not $mutex.WaitOne(0)) {
            [System.Windows.Forms.MessageBox]::Show('数据库控制面板已经在运行，请在任务栏中查看。', 'C:\Java\DB', 'OK', 'Information') | Out-Null
            exit 0
        }
    } catch { }
}

# ---------------- 服务定义 ----------------
$script:ServiceDefs = @(
    [pscustomobject]@{
        Key   = 'mysql'
        Name  = 'MySQL'
        Port  = 3306
        Proc  = 'mysqld'
        Desc  = '127.0.0.1:3306 · root/root'
        Hint  = '启动约 2~5 秒；停止时优雅关闭'
        UI    = $null
    }
    [pscustomobject]@{
        Key   = 'redis'
        Name  = 'Redis'
        Port  = 6379
        Proc  = 'redis-server'
        Desc  = '127.0.0.1:6379 · 无密码'
        Hint  = '启动约 1~2 秒；停止时 AOF 落盘'
        UI    = $null
    }
    [pscustomobject]@{
        Key   = 'rabbitmq'
        Name  = 'RabbitMQ'
        Port  = 5672
        Proc  = 'erl'
        Desc  = '5672 · guest/guest · :15672'
        Hint  = '启动约 5~20 秒；管理台 :15672；Erlang VM(erl.exe)'
        UI    = $null
    }
    [pscustomobject]@{
        Key   = 'es'
        Name  = 'Elasticsearch'
        Port  = 9200
        Proc  = 'java'
        Desc  = 'http://127.0.0.1:9200'
        Hint  = '启动约 20~60 秒；停止为结束进程'
        UI    = $null
    }
)

# ---------------- 工具函数 ----------------
function Set-Message {
    param([string]$Text, [System.Drawing.Color]$Color)
    if ($script:ResultLabel) {
        $script:ResultLabel.Text = $Text
        $script:ResultLabel.ForeColor = $Color
    }
}

function Get-PortInfo {
    param([int]$Port)
    $info = [pscustomobject]@{ Listening = $false; Process = $null }
    $ownerPid = 0
    $listeners = [JavaDbTcpTable]::GetListeners()
    if ($listeners.TryGetValue($Port, [ref]$ownerPid)) {
        $info.Listening = $true
        $info.Process = Get-Process -Id $ownerPid -ErrorAction SilentlyContinue
    }
    return $info
}

function Style-Button {
    param(
        [System.Windows.Forms.Button]$Button,
        [System.Drawing.Color]$BackColor,
        [System.Drawing.Color]$HoverColor,
        [System.Drawing.Color]$ForeColor,
        [bool]$Border = $false
    )
    $Button.FlatStyle = [System.Windows.Forms.FlatStyle]::Flat
    $Button.FlatAppearance.BorderSize = $(if ($Border) { 1 } else { 0 })
    $Button.FlatAppearance.BorderColor = $ColorBorder
    $Button.FlatAppearance.MouseOverBackColor = $HoverColor
    $Button.BackColor = $BackColor
    $Button.ForeColor = $ForeColor
    $Button.Font = $FontButton
    $Button.Cursor = [System.Windows.Forms.Cursors]::Hand
    $Button.UseVisualStyleBackColor = $false
}

# ---------------- 启动 / 停止操作 ----------------
function Start-DbOperation {
    param([string]$Action, [string]$Target)

    if ($script:Ops.Count -gt 0) { return }

    $svc = $script:ServiceDefs | Where-Object { $_.Key -eq $Target } | Select-Object -First 1
    $targetName = if ($svc) { $svc.Name } else { '全部服务' }

    if ($Action -eq 'start' -and $svc) {
        if ((Get-PortInfo $svc.Port).Listening) {
            Set-Message "$targetName 已在运行" $ColorGreen
            Update-StatusUI
            return
        }
    }

    $argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$DbScript`" $Action $Target"
    try {
        $proc = Start-Process -FilePath 'powershell.exe' -ArgumentList $argLine -WindowStyle Hidden -PassThru
    } catch {
        Set-Message "启动控制进程失败：$($_.Exception.Message)" $ColorRed
        return
    }

    $script:Ops[$Target] = [pscustomobject]@{
        Action  = $Action
        Target  = $Target
        Process = $proc
        Started = Get-Date
    }

    $verb = if ($Action -eq 'start') { '启动' } else { '停止' }
    Set-Message "正在$verb$targetName，请稍候..." $ColorAmber
    Update-StatusUI
}

function Complete-Operations {
    if ($script:Ops.Count -eq 0) { return }

    foreach ($key in @($script:Ops.Keys)) {
        $op = $script:Ops[$key]
        if (-not $op) { continue }

        $finished = $false
        try {
            $finished = $op.Process.HasExited
        } catch {
            $finished = $true
        }

        if (-not $finished) {
            $elapsed = ((Get-Date) - $op.Started).TotalSeconds
            if ($elapsed -gt 600) {
                try { $op.Process.Kill() } catch { }
                $finished = $true
            }
        }
        if (-not $finished) { continue }

        $script:Ops.Remove($key)

        $code = $null
        try { $code = $op.Process.ExitCode } catch { }
        $failedSuffix = if ($null -ne $code -and $code -ne 0) { "（退出码 $code，详情见日志）" } else { '' }

        if ($op.Target -eq 'all') {
            $count = 0
            foreach ($s in $script:ServiceDefs) {
                if ((Get-PortInfo $s.Port).Listening) { $count++ }
            }
            $total = $script:ServiceDefs.Count
            if ($op.Action -eq 'start') {
                if ($count -eq $total) { Set-Message "全部服务启动完成（$count/$total）" $ColorGreen }
                else { Set-Message "部分服务启动失败（$count/$total），请查看日志$failedSuffix" $ColorRed }
            } else {
                if ($count -eq 0) { Set-Message '全部服务已停止' $ColorGreen }
                else { Set-Message "有 $count 个服务未能停止，请查看日志$failedSuffix" $ColorRed }
            }
            continue
        }

        $svc = $script:ServiceDefs | Where-Object { $_.Key -eq $op.Target } | Select-Object -First 1
        if (-not $svc) { continue }
        $running = (Get-PortInfo $svc.Port).Listening
        if ($op.Action -eq 'start') {
            if ($running) { Set-Message "$($svc.Name) 启动成功" $ColorGreen }
            else { Set-Message "$($svc.Name) 启动失败，请查看日志$failedSuffix" $ColorRed }
        } else {
            if (-not $running) { Set-Message "$($svc.Name) 已停止" $ColorGreen }
            else { Set-Message "$($svc.Name) 停止失败，请查看日志$failedSuffix" $ColorRed }
        }
    }
}

function Update-StatusUI {
    Complete-Operations

    $anyOp = $script:Ops.Count -gt 0
    $runningCount = 0

    foreach ($svc in $script:ServiceDefs) {
        $ui = $svc.UI
        if (-not $ui) { continue }

        $info = Get-PortInfo $svc.Port
        $running = $info.Listening
        $owner = $info.Process
        $ours = [bool]($running -and $owner -and ($owner.ProcessName -eq $svc.Proc))
        if ($ours) { $runningCount++ }

        $op = if ($script:Ops.ContainsKey($svc.Key)) { $script:Ops[$svc.Key] }
              elseif ($script:Ops.ContainsKey('all')) { $script:Ops['all'] }
              else { $null }

        if ($op -and $op.Action -eq 'stop') {
            $text = '停止中...'
            $color = $ColorAmber
        } elseif ($ours) {
            $memMB = [math]::Round($owner.WorkingSet64 / 1MB, 0)
            $text = "运行中 · $memMB MB"
            $color = $ColorGreen
            if ($op) { $text = '运行中' }
        } elseif ($op -and $op.Action -eq 'start') {
            $text = '启动中...'
            $color = $ColorAmber
        } elseif ($running) {
            $otherName = if ($owner) { $owner.ProcessName } else { '未知进程' }
            $text = "端口冲突（$otherName）"
            $color = $ColorRed
        } else {
            $text = '已停止'
            $color = $ColorGray
        }

        $ui.Status.Text = $text
        $ui.Status.ForeColor = $color
        $ui.Dot.ForeColor = $color

        $startEnabled = -not $anyOp -and -not $running
        $stopEnabled = -not $anyOp -and $ours
        $ui.StartButton.Enabled = $startEnabled
        $ui.StopButton.Enabled = $stopEnabled

        if ($startEnabled) {
            $ui.StartButton.BackColor = $ColorStart
            $ui.StartButton.ForeColor = [System.Drawing.Color]::White
            $ui.StartButton.FlatAppearance.MouseOverBackColor = $ColorStartHover
        } else {
            $ui.StartButton.BackColor = $ColorDisabled
            $ui.StartButton.ForeColor = $ColorDisabledTxt
        }

        if ($stopEnabled) {
            $ui.StopButton.BackColor = $ColorLight
            $ui.StopButton.ForeColor = $ColorText
            $ui.StopButton.FlatAppearance.MouseOverBackColor = $ColorLightHover
        } else {
            $ui.StopButton.BackColor = $ColorDisabled
            $ui.StopButton.ForeColor = $ColorDisabledTxt
        }
    }

    $startAllEnabled = -not $anyOp -and ($runningCount -lt $script:ServiceDefs.Count)
    $stopAllEnabled = -not $anyOp -and ($runningCount -gt 0)

    $script:StartAllButton.Enabled = $startAllEnabled
    if ($startAllEnabled) {
        $script:StartAllButton.BackColor = $ColorStart
        $script:StartAllButton.ForeColor = [System.Drawing.Color]::White
        $script:StartAllButton.FlatAppearance.MouseOverBackColor = $ColorStartHover
    } else {
        $script:StartAllButton.BackColor = $ColorDisabled
        $script:StartAllButton.ForeColor = $ColorDisabledTxt
    }

    $script:StopAllButton.Enabled = $stopAllEnabled
    if ($stopAllEnabled) {
        $script:StopAllButton.BackColor = $ColorLight
        $script:StopAllButton.ForeColor = $ColorRed
        $script:StopAllButton.FlatAppearance.MouseOverBackColor = $ColorLightHover
    } else {
        $script:StopAllButton.BackColor = $ColorDisabled
        $script:StopAllButton.ForeColor = $ColorDisabledTxt
    }
}

# ---------------- 窗体 ----------------
$Form = New-Object System.Windows.Forms.Form
$Form.Text = '本地数据库控制面板 - C:\Java\DB'
$Form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
$Form.ClientSize = [System.Drawing.Size]::new(560, 536)
$Form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::FixedSingle
$Form.MaximizeBox = $false
$Form.BackColor = $ColorBack
$Form.Font = $FontBase
$Form.AutoScaleMode = [System.Windows.Forms.AutoScaleMode]::Dpi
$Form.AutoScaleDimensions = [System.Drawing.SizeF]::new(96, 96)

try {
    $iconPath = Join-Path $Root 'mysql\bin\mysqld.exe'
    if (Test-Path -LiteralPath $iconPath) {
        $Form.Icon = [System.Drawing.Icon]::ExtractAssociatedIcon($iconPath)
    }
} catch { }

$title = New-Object System.Windows.Forms.Label
$title.Text = '本地数据库控制面板'
$title.Font = $FontTitle
$title.ForeColor = $ColorText
$title.AutoSize = $true
$title.Location = [System.Drawing.Point]::new(16, 12)
$Form.Controls.Add($title)

$subtitle = New-Object System.Windows.Forms.Label
$subtitle.Text = 'MySQL · Redis · RabbitMQ · Elasticsearch   |   C:\Java\DB'
$subtitle.Font = $FontSub
$subtitle.ForeColor = $ColorMuted
$subtitle.AutoSize = $true
$subtitle.Location = [System.Drawing.Point]::new(17, 42)
$Form.Controls.Add($subtitle)

$cardIndex = 0
foreach ($svc in $script:ServiceDefs) {
    $card = New-Object System.Windows.Forms.Panel
    $card.Size = [System.Drawing.Size]::new(528, 78)
    $card.Location = [System.Drawing.Point]::new(16, 68 + $cardIndex * 88)
    $card.BackColor = $ColorCard
    $Form.Controls.Add($card)

    $dot = New-Object System.Windows.Forms.Label
    $dot.Text = [string][char]0x25CF
    $dot.Font = [System.Drawing.Font]::new('Segoe UI', 10)
    $dot.ForeColor = $ColorGray
    $dot.AutoSize = $true
    $dot.Location = [System.Drawing.Point]::new(13, 13)
    $card.Controls.Add($dot)

    $name = New-Object System.Windows.Forms.Label
    $name.Text = $svc.Name
    $name.Font = $FontService
    $name.ForeColor = $ColorText
    $name.AutoSize = $true
    $name.Location = [System.Drawing.Point]::new(34, 10)
    $card.Controls.Add($name)

    $desc = New-Object System.Windows.Forms.Label
    $desc.Text = $svc.Desc
    $desc.Font = $FontDesc
    $desc.ForeColor = $ColorMuted
    $desc.AutoSize = $false
    $desc.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
    $desc.Size = [System.Drawing.Size]::new(205, 20)
    $desc.Location = [System.Drawing.Point]::new(155, 10)
    $card.Controls.Add($desc)

    $status = New-Object System.Windows.Forms.Label
    $status.Text = '检查中...'
    $status.Font = $FontStatus
    $status.ForeColor = $ColorMuted
    $status.AutoSize = $false
    $status.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
    $status.Size = [System.Drawing.Size]::new(326, 20)
    $status.Location = [System.Drawing.Point]::new(34, 38)
    $card.Controls.Add($status)

    $startButton = New-Object System.Windows.Forms.Button
    $startButton.Text = '启动'
    $startButton.Size = [System.Drawing.Size]::new(68, 30)
    $startButton.Location = [System.Drawing.Point]::new(368, 24)
    $startButton.Tag = $svc.Key
    Style-Button -Button $startButton -BackColor $ColorStart -HoverColor $ColorStartHover -ForeColor ([System.Drawing.Color]::White)
    $startButton.Add_Click({
        param($sender, $e)
        Start-DbOperation -Action 'start' -Target ([string]$sender.Tag)
    })
    $card.Controls.Add($startButton)

    $stopButton = New-Object System.Windows.Forms.Button
    $stopButton.Text = '停止'
    $stopButton.Size = [System.Drawing.Size]::new(68, 30)
    $stopButton.Location = [System.Drawing.Point]::new(444, 24)
    $stopButton.Tag = $svc.Key
    Style-Button -Button $stopButton -BackColor $ColorLight -HoverColor $ColorLightHover -ForeColor $ColorText -Border $true
    $stopButton.Add_Click({
        param($sender, $e)
        Start-DbOperation -Action 'stop' -Target ([string]$sender.Tag)
    })
    $card.Controls.Add($stopButton)

    $svc.UI = @{
        Dot         = $dot
        Status      = $status
        StartButton = $startButton
        StopButton  = $stopButton
    }

    $script:ToolTip.SetToolTip($startButton, "启动 $($svc.Name)：$($svc.Hint)")
    $script:ToolTip.SetToolTip($stopButton, "停止 $($svc.Name)（调用 db.ps1 正常关闭）")

    $cardIndex++
}

$script:StartAllButton = New-Object System.Windows.Forms.Button
$script:StartAllButton.Text = '全部启动'
$script:StartAllButton.Size = [System.Drawing.Size]::new(110, 32)
$script:StartAllButton.Location = [System.Drawing.Point]::new(16, 422)
Style-Button -Button $script:StartAllButton -BackColor $ColorStart -HoverColor $ColorStartHover -ForeColor ([System.Drawing.Color]::White)
$script:StartAllButton.Add_Click({ Start-DbOperation -Action 'start' -Target 'all' })
$Form.Controls.Add($script:StartAllButton)

$script:StopAllButton = New-Object System.Windows.Forms.Button
$script:StopAllButton.Text = '全部停止'
$script:StopAllButton.Size = [System.Drawing.Size]::new(110, 32)
$script:StopAllButton.Location = [System.Drawing.Point]::new(134, 422)
Style-Button -Button $script:StopAllButton -BackColor $ColorLight -HoverColor $ColorLightHover -ForeColor $ColorRed -Border $true
$script:StopAllButton.Add_Click({ Start-DbOperation -Action 'stop' -Target 'all' })
$Form.Controls.Add($script:StopAllButton)

$script:RefreshButton = New-Object System.Windows.Forms.Button
$script:RefreshButton.Text = '刷新状态'
$script:RefreshButton.Size = [System.Drawing.Size]::new(90, 32)
$script:RefreshButton.Location = [System.Drawing.Point]::new(252, 422)
Style-Button -Button $script:RefreshButton -BackColor $ColorLight -HoverColor $ColorLightHover -ForeColor $ColorText -Border $true
$script:RefreshButton.Add_Click({
    Update-StatusUI
    Set-Message '状态已刷新' $ColorMuted
})
$Form.Controls.Add($script:RefreshButton)

$script:LogButton = New-Object System.Windows.Forms.Button
$script:LogButton.Text = '打开日志'
$script:LogButton.Size = [System.Drawing.Size]::new(90, 32)
$script:LogButton.Location = [System.Drawing.Point]::new(350, 422)
Style-Button -Button $script:LogButton -BackColor $ColorLight -HoverColor $ColorLightHover -ForeColor $ColorText -Border $true
$script:LogButton.Add_Click({
    if (Test-Path -LiteralPath $LogDir) {
        Start-Process -FilePath 'explorer.exe' -ArgumentList $LogDir | Out-Null
    } else {
        Set-Message '日志目录还不存在' $ColorMuted
    }
})
$Form.Controls.Add($script:LogButton)

$script:ResultLabel = New-Object System.Windows.Forms.Label
$script:ResultLabel.Text = '就绪，点击右侧按钮启动或停止服务'
$script:ResultLabel.Font = $FontStatus
$script:ResultLabel.ForeColor = $ColorMuted
$script:ResultLabel.AutoSize = $false
$script:ResultLabel.TextAlign = [System.Drawing.ContentAlignment]::MiddleLeft
$script:ResultLabel.Size = [System.Drawing.Size]::new(528, 20)
$script:ResultLabel.Location = [System.Drawing.Point]::new(16, 466)
$Form.Controls.Add($script:ResultLabel)

$tip = New-Object System.Windows.Forms.Label
$tip.Text = '服务由 db.ps1 在后台隐藏运行，关闭本窗口不会停止数据库。' + "`r`n" + '日志目录：C:\Java\DB\logs'
$tip.Font = $FontTip
$tip.ForeColor = $ColorMuted
$tip.AutoSize = $false
$tip.TextAlign = [System.Drawing.ContentAlignment]::TopLeft
$tip.Size = [System.Drawing.Size]::new(528, 34)
$tip.Location = [System.Drawing.Point]::new(16, 490)
$Form.Controls.Add($tip)

$Timer = New-Object System.Windows.Forms.Timer
$Timer.Interval = 1500
$Timer.Add_Tick({ Update-StatusUI })

# ---------------- 启动 ----------------
if ($SelfTest) {
    try {
        Update-StatusUI
        $Form.Dispose()
        Write-Output 'PANEL_SELFTEST_OK'
        exit 0
    } catch {
        Write-Output ('PANEL_SELFTEST_FAILED: ' + $_.Exception.Message)
        exit 1
    }
}

$Form.Add_Shown({
    Update-StatusUI
    $Form.Activate()
    $Timer.Start()
})

[void]$Form.ShowDialog()
