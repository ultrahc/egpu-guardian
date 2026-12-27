#requires -Version 5.1
<#
  eGPU Guardian v2.0 - A1707 Boot Camp eGPU hot-repair watchdog
  Zero third-party dependencies. PowerShell 5.1 + built-in PnP / WMI / nvidia-smi.
  Modes: Server (default) | Once | Status | Repair | InstallTask | UninstallTask
  v2.0: Code22 enable via pnputil, devnode rebuild + driver reinstall, TB reset,
        multi-round ready wait, step-by-step logging, resilient scheduled task.
#>
[CmdletBinding()]
param(
    [ValidateSet('Server', 'Once', 'Status', 'Repair', 'InstallTask', 'UninstallTask')]
    [string]$Mode = 'Server',
    [int]$Interval = 15,
    [int]$Port = 18765,
    [switch]$NoRepair,
    [switch]$SkipThunderboltReset
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Script:Root       = Split-Path -Parent $MyInvocation.MyCommand.Path
$Script:ScriptPath = $MyInvocation.MyCommand.Path
$Script:LogDir     = Join-Path $Script:Root 'logs'
$Script:StateFile  = Join-Path $Script:Root 'state.json'
$Script:LogJsonl   = Join-Path $Script:LogDir 'guardian.jsonl'
$Script:LogText    = Join-Path $Script:LogDir 'guardian.log'
$Script:Dashboard  = Join-Path $Script:Root 'dashboard.html'
$Script:IntervalSec = $Interval
$Script:Utf8NoBom  = New-Object System.Text.UTF8Encoding($false)

if (-not (Test-Path $Script:LogDir)) { New-Item -ItemType Directory -Path $Script:LogDir -Force | Out-Null }

function Write-Utf8File([string]$Path, [string]$Content, [bool]$Append = $false) {
    if ($Append) { [System.IO.File]::AppendAllText($Path, $Content + "`n", $Script:Utf8NoBom) }
    else         { [System.IO.File]::WriteAllText($Path, $Content, $Script:Utf8NoBom) }
}

function Write-Event([string]$Level, [string]$Action, [string]$Message, [object]$Detail = $null) {
    try {
        $ts = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        $rec = [ordered]@{ ts = $ts; level = $Level; action = $Action; message = $Message; detail = $Detail }
        Write-Utf8File -Path $Script:LogJsonl -Content ($rec | ConvertTo-Json -Compress -Depth 5) -Append $true
        Write-Utf8File -Path $Script:LogText  -Content ("[{0}] [{1}] {2} - {3}" -f $ts, $Level, $Action, $Message) -Append $true
    } catch { }
}

function Get-SmiInfo {
    $res = [ordered]@{
        ok = $false; name = ''; driver = ''; vram = ''; pciBus = ''
        linkGen = ''; linkWidth = ''; tempC = ''; utilPct = ''
    }
    try {
        $line = & nvidia-smi --query-gpu=name,driver_version,memory.total,pci.bus_id,pcie.link.gen.current,pcie.link.width.current,temperature.gpu,utilization.gpu --format=csv,noheader,nounits 2>$null | Select-Object -First 1
        if ($line -and $line -notmatch 'failed|permission|error') {
            $f = $line -split ',\s*'
            if ($f.Count -ge 8) {
                $res.ok = $true
                $res.name = $f[0].Trim(); $res.driver = $f[1].Trim(); $res.vram = $f[2].Trim()
                $res.pciBus = $f[3].Trim(); $res.linkGen = $f[4].Trim(); $res.linkWidth = $f[5].Trim()
                $res.tempC = $f[6].Trim(); $res.utilPct = $f[7].Trim()
            }
        }
    } catch { }
    return $res
}

function Get-GuardianState {
    $all = @(Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue)
    $gpuDevs = @($all | Where-Object {
        $_.DeviceID -match 'VEN_10DE' -and ($_.Name -match 'GeForce|RTX|GTX|Quadro|Tesla|NVIDIA|VGA' -or $_.PNPClass -eq 'Display')
    })
    $displayGpu = $gpuDevs | Where-Object { $_.PNPClass -eq 'Display' -or $_.Name -match 'GeForce|RTX|GTX|Quadro|Tesla|VGA' } | Select-Object -First 1

    $tbHost = @($all | Where-Object { $_.DeviceID -match 'VEN_8086&DEV_15D2' })
    $boxBridge = @($all | Where-Object { $_.DeviceID -match 'VEN_8086&DEV_1578&SUBSYS_00011458' })
    $smi = Get-SmiInfo

    $gpuPresent = ($null -ne $displayGpu)
    $code = if ($gpuPresent) { [int]$displayGpu.ConfigManagerErrorCode } else { -1 }
    $devStatus = if ($gpuPresent) { [string]$displayGpu.Status } else { 'Absent' }

    # 判据以 WMI 设备状态/故障码为准；nvidia-smi 仅作展示，避免驱动刚启动时误判
    $health = 'OK'
    $reason = 'eGPU 已正常枚举并加载'
    $actionHint = ''

    if (-not $gpuPresent) {
        if ($boxBridge.Count -gt 0) {
            $health = 'HARDWARE_ACTION_REQUIRED'
            $reason = '雷电链路与 eGPU 盒控制芯片在线，但盒内显卡未被枚举（盒内 PCIe 下游未训练）'
            $actionHint = '软件热修复无法替代盒内供电/PCIe 复位：给 eGPU 盒断电 30 秒（拔电源+拔雷电线），先上电等 5 秒再插雷电线；无需重启电脑。'
        } else {
            $health = 'FAULT'
            $reason = 'eGPU 显卡与盒端雷电桥均未被枚举（雷电链路或盒子供电异常）'
            $actionHint = '检查盒子电源、雷电 3 线与电脑另一 Thunderbolt 3 口；无需重启电脑。'
        }
    } elseif ($code -ne 0 -or $devStatus -ne 'OK') {
        $health = 'DEGRADED'
        $codeText = switch ($code) {
            1  { '设备无法启动(Code 1)' }
            18 { '驱动未正确安装(Code 18)' }
            22 { '设备被禁用(Code 22)' }
            28 { '未安装驱动(Code 28)' }
            31 { '驱动无法加载(Code 31)' }
            43 { '设备报错(Code 43)' }
            default { "故障码 $code" }
        }
        $reason = ("显卡已枚举但驱动/设备状态异常：{0}, Status={1}, nvidia-smi={2}" -f $codeText, $devStatus, $smi.ok)
        $actionHint = '可执行热修复：启用设备节点 + 重建设备树 + 重装 DriverStore 中的 NVIDIA 驱动。'
    }

    $state = [ordered]@{
        ts        = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        health    = $health
        reason    = $reason
        actionHint = $actionHint
        intervalSec = $Script:IntervalSec
        gpu = [ordered]@{
            present      = $gpuPresent
            name         = if ($gpuPresent) { $displayGpu.Name } else { '' }
            instanceId   = if ($gpuPresent) { $displayGpu.DeviceID } else { '' }
            status       = $devStatus
            problemCode  = $code
            driverVersion = $smi.driver
            vramMiB      = $smi.vram
            pciBus       = $smi.pciBus
            linkGen      = $smi.linkGen
            linkWidth    = $smi.linkWidth
            tempC        = $smi.tempC
            utilPct      = $smi.utilPct
            smiOk        = $smi.ok
        }
        thunderbolt = [ordered]@{
            hostControllers = $tbHost.Count
            boxBridge       = $boxBridge.Count
            hostOk          = (@($tbHost | Where-Object { $_.Status -eq 'OK' -and $_.ConfigManagerErrorCode -eq 0 }).Count -eq 2)
        }
    }
    Write-Utf8File -Path $Script:StateFile -Content ($state | ConvertTo-Json -Depth 6)
    return $state
}

function Invoke-PnpScan {
    & pnputil /scan-devices 2>&1 | Out-Null
    Start-Sleep -Seconds 2
}

function Wait-ForGpuReady([int]$Tries = 5) {
    for ($i = 0; $i -lt $Tries; $i++) {
        Start-Sleep -Seconds 3
        $s = Get-GuardianState
        if ($s.health -eq 'OK') { return $s }
    }
    return (Get-GuardianState)
}

function Get-NvidiaInfPath {
    $folder = Get-ChildItem 'C:\Windows\System32\DriverStore\FileRepository' -Filter 'nv_dispsi.inf*' -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($folder) { return (Join-Path $folder.FullName 'nv_dispsi.inf') }
    return $null
}

function Invoke-GuardianRepair {
    $steps = New-Object System.Collections.Generic.List[object]
    $start = Get-GuardianState

    if ($start.health -eq 'OK') {
        Write-Event 'INFO' 'REPAIR' 'eGPU 状态正常，无需修复' $start.gpu.name
        return [ordered]@{ success = $true; action = 'NONE'; message = 'eGPU 状态正常'; steps = @(); final = $start }
    }

    Write-Event 'WARN' 'FAULT_DETECTED' $start.reason @{ health = $start.health; code = $start.gpu.problemCode; boxBridge = $start.thunderbolt.boxBridge }

    # L0: PnP 重扫 + 多轮等待驱动就绪
    Invoke-PnpScan
    $s = Wait-ForGpuReady 3
    $steps.Add([ordered]@{ step = 'L0_PnP重扫'; result = $(if ($s.health -eq 'OK') { '恢复' } else { '未恢复' }) })
    Write-Event 'INFO' 'REPAIR_STEP' ("L0 PnP重扫 -> {0} (Code={1})" -f $s.health, $s.gpu.problemCode)
    if ($s.health -eq 'OK') { return (Complete-Repair $steps $start $s 'L0_PnP重扫') }

    # L1: 设备存在但异常 -> 启用 / 重建设备节点 + 重装驱动（不重启系统）
    if ($s.gpu.present) {
        $iid = $s.gpu.instanceId
        if ($s.gpu.problemCode -eq 22) {
            & pnputil /enable-device $iid 2>&1 | Out-Null
            $s = Wait-ForGpuReady 3
            Write-Event 'INFO' 'REPAIR_STEP' ("L1a pnputil启用设备 -> {0} (Code={1})" -f $s.health, $s.gpu.problemCode)
        }
        if ($s.health -ne 'OK' -and $s.gpu.present) {
            $inf = Get-NvidiaInfPath
            & pnputil /remove-device $s.gpu.instanceId 2>&1 | Out-Null
            if ($inf) { & pnputil /add-driver $inf /install 2>&1 | Out-Null }
            Invoke-PnpScan
            $s = Wait-ForGpuReady 3
            Write-Event 'INFO' 'REPAIR_STEP' ("L1b 重建设备节点+重装驱动 -> {0} (Code={1})" -f $s.health, $s.gpu.problemCode)
        }
        $steps.Add([ordered]@{ step = 'L1_设备启用与驱动重装'; result = $(if ($s.health -eq 'OK') { '恢复' } else { '未恢复' }) })
        if ($s.health -eq 'OK') { return (Complete-Repair $steps $start $s 'L1_设备启用与驱动重装') }
    }

    # L2: 热复位 Mac 端雷电控制器强制 PCIe 重新枚举（不重启系统）
    if (-not $SkipThunderboltReset -and $s.thunderbolt.hostControllers -gt 0) {
        $tbDevs = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match 'VEN_8086&DEV_15D2' })
        try {
            foreach ($d in $tbDevs) { Disable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false -ErrorAction Stop | Out-Null }
            Start-Sleep -Seconds 3
            foreach ($d in $tbDevs) { Enable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false -ErrorAction Stop | Out-Null }
            Start-Sleep -Seconds 5
            Invoke-PnpScan
            $s = Wait-ForGpuReady 4
            $steps.Add([ordered]@{ step = 'L2_雷电控制器热复位'; result = $(if ($s.health -eq 'OK') { '恢复' } else { '未恢复' }) })
            Write-Event 'INFO' 'REPAIR_STEP' ("L2 雷电控制器热复位 -> {0} (Code={1})" -f $s.health, $s.gpu.problemCode)
        } catch {
            $steps.Add([ordered]@{ step = 'L2_雷电控制器热复位'; result = '执行失败' })
            Write-Event 'WARN' 'REPAIR_STEP' ("L2 执行异常: {0}" -f $_.Exception.Message)
        }
        if ($s.health -eq 'OK') { return (Complete-Repair $steps $start $s 'L2_雷电控制器热复位') }
    }

    # L3: 硬件层告警 - 绝不引导重启电脑
    $final = [ordered]@{
        success  = $false
        action   = 'HARDWARE_ACTION_REQUIRED'
        message  = '软件级热修复已穷尽；故障位于 eGPU 盒内部 PCIe 下游或供电，需物理断盒电，无需重启电脑'
        steps    = @($steps.ToArray())
        final    = $s
        physical = @(
            '1) 拔 eGPU 盒电源适配器 + 拔 Thunderbolt 线，等待 30 秒放电',
            '2) 先单独给盒子上电等 5 秒，再插回 Thunderbolt 线（热插拔触发枚举）',
            '3) 若仍不识别：换另一 Thunderbolt 3 口 / 换 40Gbps 线；再不行开盒重插显卡或交叉换卡'
        )
    }
    Write-Event 'ERROR' 'REPAIR_INCOMPLETE' $final.message @{ steps = $final.steps; health = $s.health }
    return $final
}

function Complete-Repair($Steps, $Start, $Final, [string]$Action) {
    $msg = ("eGPU 已热恢复（{0}），未重启系统" -f $Action)
    Write-Event 'INFO' 'RECOVERED' $msg @{ action = $Action; gpu = $Final.gpu.name; driver = $Final.gpu.driverVersion; steps = @($Steps.ToArray()) }
    return [ordered]@{ success = $true; action = $Action; message = $msg; steps = @($Steps.ToArray()); final = $Final }
}

function Get-History([int]$N = 40) {
    if (-not (Test-Path $Script:LogJsonl)) { return @() }
    $lines = @(Get-Content -Path $Script:LogJsonl -Encoding UTF8 -ErrorAction SilentlyContinue | Where-Object { $_ -and $_.Trim() } | Select-Object -Last $N)
    $out = New-Object System.Collections.Generic.List[object]
    foreach ($l in $lines) {
        try { $out.Add(($l -replace '^\uFEFF', '' | ConvertFrom-Json)) } catch { }
    }
    return @($out.ToArray())
}

function ConvertTo-JsonUtf8($Obj) {
    return ($Obj | ConvertTo-Json -Depth 8 -Compress)
}

function Send-ResponseBody($Res, [byte[]]$Bytes, [string]$ContentType, [bool]$IsHead) {
    $Res.ContentType = $ContentType
    $Res.ContentLength64 = $Bytes.Length
    if (-not $IsHead) { $Res.OutputStream.Write($Bytes, 0, $Bytes.Length) }
}

function Handle-HttpRequest($Context) {
    $req = $Context.Request
    $res = $Context.Response
    $isHead = ($req.HttpMethod -eq 'HEAD')
    $res.Headers.Add('Cache-Control', 'no-store')
    $path = $req.Url.AbsolutePath
    $query = $req.Url.Query
    try {
        if ($path -eq '/' -or $path -eq '/dashboard.html') {
            if (Test-Path $Script:Dashboard) {
                $bytes = [System.IO.File]::ReadAllBytes($Script:Dashboard)
                Send-ResponseBody $res $bytes 'text/html; charset=utf-8' $isHead
            } else { $res.StatusCode = 404 }
        }
        elseif ($path -eq '/api/status') {
            $st = Get-GuardianState
            $payload = [ordered]@{ state = $st; history = @(Get-History 12) }
            $bytes = $Script:Utf8NoBom.GetBytes((ConvertTo-JsonUtf8 $payload))
            Send-ResponseBody $res $bytes 'application/json; charset=utf-8' $isHead
        }
        elseif ($path -eq '/api/history') {
            $n = 60
            if ($query -match 'n=(\d+)') { $n = [Math]::Min(200, [Math]::Max(1, [int]$Matches[1])) }
            $hist = @(Get-History $n)
            $bytes = $Script:Utf8NoBom.GetBytes((ConvertTo-JsonUtf8 $hist))
            Send-ResponseBody $res $bytes 'application/json; charset=utf-8' $isHead
        }
        elseif ($path -eq '/api/repair' -and $req.HttpMethod -eq 'POST') {
            $r = Invoke-GuardianRepair
            $bytes = $Script:Utf8NoBom.GetBytes((ConvertTo-JsonUtf8 $r))
            Send-ResponseBody $res $bytes 'application/json; charset=utf-8' $isHead
        }
        elseif ($path -eq '/api/interval' -and $req.HttpMethod -eq 'POST') {
            $reader = New-Object System.IO.StreamReader($req.InputStream, $Script:Utf8NoBom)
            $body = $reader.ReadToEnd()
            if ($body -match 'sec=(\d+)') {
                $Script:IntervalSec = [Math]::Min(600, [Math]::Max(5, [int]$Matches[1]))
            }
            $bytes = $Script:Utf8NoBom.GetBytes((ConvertTo-JsonUtf8 @{ intervalSec = $Script:IntervalSec }))
            Send-ResponseBody $res $bytes 'application/json; charset=utf-8' $isHead
        }
        elseif ($path -eq '/api/shutdown' -and $req.HttpMethod -eq 'POST') {
            $bytes = $Script:Utf8NoBom.GetBytes('{"ok":true}')
            Send-ResponseBody $res $bytes 'application/json; charset=utf-8' $isHead
            try { $res.OutputStream.Close() } catch { }
            Write-Event 'INFO' 'STOP' '守护服务已手动停止'
            return $false
        }
        else { $res.StatusCode = 404 }
    } catch {
        try {
            $res.StatusCode = 500
            $msg = $Script:Utf8NoBom.GetBytes((ConvertTo-JsonUtf8 @{ error = $_.Exception.Message }))
            Send-ResponseBody $res $msg 'application/json; charset=utf-8' $isHead
        } catch { }
    }
    try { $res.OutputStream.Close() } catch { }
    return $true
}

function Start-GuardianServer {
    try {
        $listener = New-Object System.Net.HttpListener
        $listener.Prefixes.Add("http://127.0.0.1:$Port/")
        try { $listener.Start() } catch {
            Write-Host "启动监听失败（端口 $Port 可能被占用）：$($_.Exception.Message)" -ForegroundColor Red
            return
        }
        Write-Host "eGPU Guardian v2.0 已启动 => http://127.0.0.1:$Port/" -ForegroundColor Green
        Write-Host "巡检间隔 $Script:IntervalSec 秒 | 自动热修复=$(-not $NoRepair) | 日志 $Script:LogDir" -ForegroundColor Gray
        Write-Event 'INFO' 'START' ("守护 v2.0 启动 port={0} interval={1}s autoRepair={2}" -f $Port, $Script:IntervalSec, (-not $NoRepair))

        $pending = $listener.BeginGetContext($null, $null)
        $lastCheck = Get-Date
        $lastRepair = (Get-Date).AddMinutes(-10)
        $lastHeartbeat = (Get-Date).AddMinutes(-10)
        $running = $true

        while ($running) {
            if ($pending.IsCompleted) {
                $ctx = $listener.EndGetContext($pending)
                $running = Handle-HttpRequest $ctx
                if ($running) { $pending = $listener.BeginGetContext($null, $null) }
            }
            if ($running -and (((Get-Date) - $lastCheck).TotalSeconds -ge $Script:IntervalSec)) {
                $lastCheck = Get-Date
                $st = Get-GuardianState
                if ($st.health -eq 'OK') {
                    if (((Get-Date) - $lastHeartbeat).TotalMinutes -ge 10) {
                        Write-Event 'INFO' 'HEARTBEAT' ("eGPU 正常: {0} / {1} / {2}C" -f $st.gpu.name, $st.gpu.driverVersion, $st.gpu.tempC)
                        $lastHeartbeat = Get-Date
                    }
                } elseif (-not $NoRepair -and (((Get-Date) - $lastRepair).TotalSeconds -ge 60)) {
                    $lastRepair = Get-Date
                    Invoke-GuardianRepair | Out-Null
                }
            }
            Start-Sleep -Milliseconds 250
        }
        $listener.Stop()
        $listener.Close()
    } catch {
        Write-Event 'ERROR' 'UNHANDLED' ("守护主循环异常: {0}" -f $_.Exception.Message)
        throw
    }
}

function Install-ScheduledTask {
    $taskName = 'eGPU Guardian'
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ("-NoProfile -ExecutionPolicy Bypass -File `"{0}`" -Mode Server" -f $Script:ScriptPath)
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Days 365) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'A1707 Boot Camp eGPU 状态监测与热修复守护 v2.0' -Force | Out-Null
    Write-Host "已注册登录自启计划任务：$taskName（异常自动重启 3 次）" -ForegroundColor Green
}

function Uninstall-ScheduledTask {
    Unregister-ScheduledTask -TaskName 'eGPU Guardian' -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host '已移除计划任务：eGPU Guardian' -ForegroundColor Yellow
}

switch ($Mode) {
    'Once'           { $s = Get-GuardianState; $s | ConvertTo-Json -Depth 6 }
    'Status'         { $s = Get-GuardianState; $s | ConvertTo-Json -Depth 6 }
    'Repair'         { (Invoke-GuardianRepair) | ConvertTo-Json -Depth 8 }
    'Server'         { Start-GuardianServer }
    'InstallTask'    { Install-ScheduledTask }
    'UninstallTask'  { Uninstall-ScheduledTask }
}
