[CmdletBinding()]
param(
    [string]$LevelFile,
    [ValidateRange(0,65535)][int]$Port = 0,
    [string]$Uid,
    [string]$LevelId,
    [switch]$ListLevels,
    [switch]$Example,
    [string]$LogDirectory,
    [switch]$TraceSession=$true,
    [string]$Editor,
    [ValidateRange(1,2147483647)][int]$AfterEditorPid
)
$ErrorActionPreference = 'Stop'
$roomResume = $env:BEYOND_ROOM_RESUME
if ($roomResume) {
    # Only the new host needs the one-time invitation. In particular the
    # bootstrap, WPF worker, Python helpers and diagnostics must not inherit it.
    [Environment]::SetEnvironmentVariable('BEYOND_ROOM_RESUME',$null,'Process')
}
$bundle = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (!(Test-Path -LiteralPath (Join-Path $bundle '编辑器\BeyondEditor.exe'))) {
    $bundle = Join-Path $bundle '离线沙箱'
}
trap {
    $reason = $_.Exception.Message
    if ($roomResume) { $reason = $reason.Replace($roomResume,'[邀请已隐藏]') }
    try {
        if (!$LogDirectory) { $LogDirectory=Join-Path $bundle '运行日志' }
        $folder=[IO.Directory]::CreateDirectory($LogDirectory).FullName
        $file=Join-Path $folder ("启动失败-{0:yyyyMMdd-HHmmss}-{1}.log" -f (Get-Date),$PID)
        [IO.File]::WriteAllText($file,$reason,[Text.UTF8Encoding]::new($false))
        [Console]::Error.WriteLine("启动诊断已写入 $file")
    } catch { }
    break
}
if (($AfterEditorPid -or $roomResume) -and (!$LevelFile -or $ListLevels -or $Example)) {
    throw '切换编辑器时请只用 -LevelFile 指定协作关卡。'
}
# 环境解析：优先随包运行时，其次本机安装的 Python / .NET（见 TCP平台\环境.ps1）。
. (Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'TCP平台\环境.ps1')
if (!$Editor) { $Editor=Join-Path $bundle '编辑器\BeyondEditor.exe' }
if ($Example -and ($Uid -or $LevelFile -or $LevelId)) {throw '-Example 需要单独使用'}
if ($LevelFile -and $LevelId) {throw '请使用关卡路径或关卡编号之一'}
$sample=Join-Path $bundle '示例\1\Beyond_Local_Save_Level\1073741843\1073741843.gil'
function Select-IndexRow($rows,$label,$display) {
    if ($rows.Count -eq 1) { return $rows[0] }
    for($i=0;$i -lt $rows.Count;$i++){ Write-Host ("[{0}] {1}" -f ($i+1),(& $display $rows[$i])) }
    $answer=Read-Host "选择$label（输入序号）"
    $choice=0
    if (![int]::TryParse($answer,[ref]$choice) -or $choice -lt 1 -or $choice -gt $rows.Count){throw '选择无效'}
    return $rows[$choice-1]
}
if ($Example) { $LevelFile=$sample }
if (!$LevelFile -or $ListLevels) {
    $python = Resolve-BeyondPython
    if (!$python) { throw '未找到 Python 3.10+：请安装 Python，或把随包 运行环境\Python 放到本目录，或用 -LevelFile 直接指定存档。' }
    $index=& $python -I -X utf8 -B (Join-Path $PSScriptRoot '..\MCP\level_index.py')
    if ($LASTEXITCODE){throw '关卡索引读取失败'}
    $accounts=@(($index|ConvertFrom-Json).accounts | Where-Object { !$Uid -or $_.uid -eq $Uid })
    if ($ListLevels) {
        foreach($account in $accounts){
            if(!$account.levels.Count){[pscustomobject]@{Uid=$account.uid;LevelId='';Name='（无关卡）';LevelFile=''}}
            foreach($row in $account.levels){[pscustomobject]@{Uid=$account.uid;LevelId=$row.levelId;Name=$row.name;LevelFile=$row.levelPath}}
        }
        return
    }
    $usable=@($accounts | Where-Object { $_.levels.Count -gt 0 })
    if (!$usable.Count) {
        if($Uid -or $LevelId){throw '所选账号没有匹配的关卡'}
        if(!(Test-Path -LiteralPath $sample)){throw '未找到本机真机关卡，也没有随包示例。请先进入一次千星沙箱生成存档，或用 -LevelFile 指定 .gil。'}
        Write-Host '未找到本机真机关卡，打开随包示例。'
        $LevelFile=$sample
    } else {
        $account=Select-IndexRow $usable '玩家账号' {param($a)"UID $($a.uid)  ($($a.levels.Count) 个关卡)"}
        $rows=@($account.levels|Where-Object { !$LevelId -or $_.levelId -eq $LevelId })
        if(!$rows.Count){throw '该账号没有此关卡'}
        $entry=Select-IndexRow $rows '关卡' {param($l)"$($l.name)  [$($l.levelId)]"}
        $LevelFile=$entry.levelPath
        $Uid=$account.uid
    }
}
if(!$LogDirectory){$LogDirectory=Join-Path $bundle '运行日志'}
$LogDirectory=[IO.Directory]::CreateDirectory($LogDirectory).FullName
$portableDotnet = Join-Path $bundle '运行环境\dotnet'
if (Test-Path -LiteralPath $portableDotnet) { $env:DOTNET_ROOT_X64=$portableDotnet; $env:DOTNET_ROOT=$portableDotnet }
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot '..\..\运行环境\Python\python.exe')) { $env:BEYOND_MCP_DATA=Join-Path $bundle '数据' }
$LevelFile = (Get-Item -LiteralPath $LevelFile).FullName
$Editor = (Get-Item -LiteralPath $Editor).FullName
Assert-BeyondPreloadAssets -EditorDir (Split-Path -Parent $Editor) -Profile (Get-BeyondEditorProfile)
$serviceExe = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'bin\r3.25\NativeSession.exe')).FullName
$canvas = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..\WpfCanvas\bin\r1.16.0\OfflineCanvas.dll')).FullName
$match = [regex]::Match($LevelFile,'\\([0-9]+)\\Beyond_Local_Save_Level\\',[Text.RegularExpressions.RegexOptions]::IgnoreCase)
if ($Uid -and $match.Success -and $Uid -ne $match.Groups[1].Value){throw '指定 UID 与存档所在账号不一致'}
if (!$Uid) {
    if ($match.Success) { $Uid = $match.Groups[1].Value } else { $Uid='1' }
}
if ($Uid -notmatch '^[0-9]+$') { throw 'Uid 必须是数字。' }
function Get-BeyondActiveEditor {
    Get-Process -Name BeyondEditor -ErrorAction SilentlyContinue |
        Where-Object { $_.Threads.Count -gt 0 -or $_.HandleCount -gt 0 -or $_.MainWindowHandle -ne 0 }
}
if ($AfterEditorPid) {
    # Wait for the old editor to exit normally. Do not terminate it if an
    # unsaved-changes dialog remains open, or if the user cancels the switch.
    $until=[DateTime]::UtcNow.AddSeconds(45)
    do {
        $pending=@(Get-BeyondActiveEditor | Where-Object { $_.Id -eq $AfterEditorPid -or $_.Path -eq $Editor })
        if ($pending.Count -eq 0) { break }
        if ([DateTime]::UtcNow -ge $until) { throw '原编辑器尚未关闭，已取消本次切换。请处理保存提示后重试。' }
        Start-Sleep -Milliseconds 200
    } while ($true)
}
# Reuse a headless MCP host before asking Windows for a new loopback port.
$literalFile = [Regex]::Escape($LevelFile)
$fileArgument = '(?:^|\s)(?:"' + $literalFile + '"|' + $literalFile + ')(?=\s|$)'
$sameLevel = @(Get-CimInstance Win32_Process -Filter "Name='NativeSession.exe'" |
    Where-Object { $_.CommandLine -and $_.CommandLine -match $fileArgument })
if ($sameLevel.Count -gt 1) { throw '同一关卡已有多个本地宿主，请核对 editor_sessions 后保留一个写入会话。' }
if ($sameLevel.Count -eq 1) {
    if ($roomResume) { throw '协作关卡仍由旧宿主使用，无法交接邀请。请关闭该会话后重新加入。' }
    if ($sameLevel[0].ExecutablePath -ne $serviceExe) { throw '其他版本或目录的宿主已打开此关卡，请先保存并关闭旧实例。' }
    $ports = @(Get-NetTCPConnection -OwningProcess $sameLevel[0].ProcessId -LocalAddress 127.0.0.1 -State Listen -ErrorAction SilentlyContinue)
    if ($ports.Count -ne 1) { throw '已有同关卡宿主，暂时无法确认监听端口。请稍后重试。' }
    if ($Port -and $Port -ne $ports[0].LocalPort) {
        throw "此关卡已有宿主，请使用其端口 $($ports[0].LocalPort)。"
    }
    $Port = $ports[0].LocalPort
    Write-Output "复用同一关卡的 TCP 宿主 PID $($sameLevel[0].ProcessId)，端口 $Port。"
}
$listener = if ($Port) { Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $Port -State Listen -ErrorAction SilentlyContinue }
$service = $null
if ($listener) {
    $existing = Get-CimInstance Win32_Process -Filter "ProcessId=$($listener.OwningProcess)"
    if ($existing.ExecutablePath -ne $serviceExe -or !$existing.CommandLine -or $existing.CommandLine -notmatch $fileArgument) {
        throw "端口 $Port 已被其他服务或关卡占用。请省略 -Port 参数，让系统分配空闲端口。"
    }
    $service = Get-Process -Id $existing.ProcessId
}
function Get-EditorConnection {
    param([int]$ServiceId)
    $peers = @(Get-NetTCPConnection -RemoteAddress 127.0.0.1 -RemotePort $Port -State Established -ErrorAction SilentlyContinue)
    foreach ($peer in $peers) {
        $p = Get-CimInstance Win32_Process -Filter "ProcessId=$($peer.OwningProcess)"
        if ($p.ExecutablePath -eq $Editor -and $p.CommandLine -match "(?i)-sourcepid\s+$ServiceId(?:\s|$)") { return $p.ProcessId }
    }
}
function Connect-EditorLifetime {
    param([int]$ServiceId, [int]$EditorId)
    $worker = Get-Process -Id $EditorId
    $ticks = $worker.StartTime.ToUniversalTime().Ticks
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "NativeSession.Editor.$ServiceId", [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(5000)
        $bytes = [Text.Encoding]::ASCII.GetBytes(("{0} {1}" -f $EditorId,$ticks) + [char]10)
        $pipe.Write($bytes, 0, $bytes.Length)
        $pipe.Flush()
        $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::ASCII)
        try {
            $ack = $reader.ReadLineAsync()
            if (!$ack.Wait(5000) -or $ack.Result -ne 'OK') { throw 'TCP 平台未确认编辑器退出联动。' }
        } finally { $reader.Dispose() }
    } finally { $pipe.Dispose(); $worker.Dispose() }
    Write-Output "已连接 127.0.0.1:$Port  TCP PID $ServiceId  WPF PID $EditorId  $LevelFile（退出编辑器将自动关闭此服务）"
}
$runningEditor = Get-BeyondActiveEditor | Where-Object Path -eq $Editor
if ($runningEditor) {
    if ($service) {
        $connected = Get-EditorConnection $service.Id
        if ($connected) { Connect-EditorLifetime $service.Id $connected; return }
    }
    throw '请先在已打开的 WPF 编辑器保存并关闭窗口，再运行本命令。'
}
# WPF has a per-user singleton. Do not publish an offline port over a live game session.
if (Get-BeyondActiveEditor) {
    throw '已有其他千星沙箱窗口。请保存并正常关闭后再启动离线编辑器。'
}
$gamePort=Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\miHoYo\BeyondAssistEditor' -Name port_h2088097884 -ErrorAction SilentlyContinue
if ($gamePort -and (Get-Process -Name YuanShen -ErrorAction SilentlyContinue)) {
    $gameIds=@(Get-Process -Name YuanShen -ErrorAction SilentlyContinue|Select-Object -ExpandProperty Id)
    if (Get-NetTCPConnection -State Listen -LocalPort $gamePort -ErrorAction SilentlyContinue|Where-Object {$_.OwningProcess -in $gameIds}) {
        throw '当前游戏关卡仍拥有节点图连接。请先退出关卡编辑模式，或使用“启动在线编辑器.cmd”。'
    }
}
$startedHere = !$service
try {
    if ($startedHere) {
        $hostStart=[Diagnostics.ProcessStartInfo]::new()
        $hostStart.FileName=$serviceExe
        $hostStart.Arguments='"'+$LevelFile+'" '+$Port+' --publish-port'
        $hostStart.UseShellExecute=$false
        $hostStart.CreateNoWindow=$true
        if ($roomResume) { $hostStart.EnvironmentVariables['BEYOND_ROOM_RESUME']=$roomResume }
        if ($AfterEditorPid) { [void]$hostStart.EnvironmentVariables.Remove('DOTNET_STARTUP_HOOKS') }
        $hostStart.EnvironmentVariables['BEYOND_SESSION_LOGS']=$LogDirectory
        $hostStart.EnvironmentVariables['BEYOND_EDITOR_TRACE']=([int]$TraceSession.IsPresent).ToString()
        $launchUtc=[DateTime]::UtcNow
        $service=[Diagnostics.Process]::Start($hostStart)
        $deadline = (Get-Date).AddSeconds(30)
        do {
            if ($service.HasExited) {
                $reason = "TCP 服务启动失败，退出码 $($service.ExitCode)。"
                # PID 可能被复用，只报告本次启动写出的日志。
                $log = Get-ChildItem -LiteralPath $LogDirectory -Filter "NativeSession-*-$($service.Id).err.log" -File -ErrorAction SilentlyContinue |
                    Where-Object { $_.LastWriteTimeUtc -ge $launchUtc } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
                if ($log) {
                    $tail = Get-Content -LiteralPath $log.FullName -Encoding UTF8 -Tail 12 -ErrorAction SilentlyContinue
                    $reason += "`n$($log.FullName)`n" + ($tail -join "`n")
                }
                throw $reason
            }
            # The editor port is allocated atomically by Bind(127.0.0.1,0).
            # Use the host's published value and verify the owning PID. A
            # collaboration room can own a second listener in this process.
            $published=Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\miHoYo\BeyondAssistEditor' -Name port_h2088097884 -ErrorAction SilentlyContinue
            if ($published -gt 0 -and $published -le 65535 -and (!$Port -or $Port -eq $published)) {
                $ready=Get-NetTCPConnection -OwningProcess $service.Id -LocalAddress 127.0.0.1 -LocalPort $published -State Listen -ErrorAction SilentlyContinue
                if ($ready) { $Port=[int]$published; break }
            }
            Start-Sleep -Milliseconds 200
        } until ((Get-Date) -gt $deadline)
        if (!$ready) { throw '未检测到 TCP 服务在本机回环地址监听，请检查运行日志。' }
    }
    # A previous test server may have published a different port.
    [Microsoft.Win32.Registry]::SetValue('HKEY_CURRENT_USER\Software\miHoYo\BeyondAssistEditor','port_h2088097884',$Port,[Microsoft.Win32.RegistryValueKind]::DWord)
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.FileName=$Editor
    $start.WorkingDirectory=Split-Path -Parent $Editor
    $start.Arguments="-autoConnect -sourceapp genshin -sourcepid $($service.Id) -language 2 -uid $Uid -serverName cn_gf01"
    $start.UseShellExecute=$false
    [void]$start.EnvironmentVariables.Remove('BEYOND_ROOM_RESUME')
    $start.EnvironmentVariables['DOTNET_STARTUP_HOOKS']=$canvas
    $start.EnvironmentVariables['BEYOND_OFFLINE_LEVEL']=$LevelFile
    $start.EnvironmentVariables['BEYOND_OFFLINE_HOST_PID']=$service.Id.ToString()
    $start.EnvironmentVariables['BEYOND_OFFLINE_HOST_PORT']=$Port.ToString()
    $start.EnvironmentVariables['BEYOND_OFFLINE_VALIDATOR_DLL']=[IO.Path]::ChangeExtension($serviceExe,'.dll')
    $start.EnvironmentVariables['BEYOND_OFFLINE_ROOT']=$bundle
    $start.EnvironmentVariables['BEYOND_OFFLINE_DOTNET']=Resolve-BeyondDotnet
    $helperPython=Resolve-BeyondPython
    if ($helperPython) { $start.EnvironmentVariables['BEYOND_OFFLINE_PYTHON']=$helperPython }
    $start.EnvironmentVariables['BEYOND_OFFLINE_LOGS']=$LogDirectory
    [Diagnostics.Process]::Start($start).Dispose()
    $deadline = (Get-Date).AddSeconds(45)
    do {
        $connected = Get-EditorConnection $service.Id
        if (!$connected) { Start-Sleep -Milliseconds 300 }
    } until ($connected -or (Get-Date) -gt $deadline)
    if (!$connected) { throw '未检测到编辑器回连，请查看编辑器窗口和 Log\log.txt。' }
    Connect-EditorLifetime $service.Id $connected
} catch {
    if ($startedHere -and $service -and !$service.HasExited) { $service.Kill() }
    throw
}
