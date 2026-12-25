[CmdletBinding()]
param(
    [ValidateSet('Auto','Game','Connect','Check')][string]$Mode='Auto',
    [string]$GameRoot,
    [ValidatePattern('^[1-9][0-9]{0,9}$')][string]$Uid,
    [ValidatePattern('^cn_[a-z0-9_]+$')][string]$ServerName='cn_gf01'
)
$ErrorActionPreference='Stop'
$bundle=$PSScriptRoot
. (Join-Path $bundle 'TCP平台\环境.ps1')
. (Join-Path $bundle 'TCP平台\在线会话.ps1')
function Find-BeyondCNInstallation {
    if ($GameRoot) {
        if (!(Test-Path -LiteralPath (Join-Path $GameRoot 'YuanShen.exe') -PathType Leaf)) {throw '请指定包含 YuanShen.exe 的国服游戏目录。'}
        return (Get-Item -LiteralPath $GameRoot).FullName
    }
    $paths=@()
    foreach ($active in @(Get-Process -Name YuanShen -ErrorAction SilentlyContinue)) {
        if ($active.Path) { $paths += Split-Path -Parent $active.Path }
    }
    $key='HKCU:\Software\miHoYo\HYP\hk4e_cn'
    if(Test-Path -LiteralPath $key){$paths+=(Get-ItemProperty -LiteralPath $key).GameInstallPath}
    foreach ($drive in (Get-PSDrive -PSProvider FileSystem)){
        foreach($dir in 'Genshin Impact Game','Genshin Impact Game CN','原神'){$paths+=Join-Path $drive.Root $dir}
    }
    foreach($dir in $paths){
        if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'YuanShen.exe') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $dir 'beyond_pkg_version') -PathType Leaf)){return (Get-Item -LiteralPath $dir).FullName}
    }
    throw '未找到国服游戏安装。请使用 -GameRoot 指定游戏根目录。'
}
$install=Find-BeyondCNInstallation
$gameExe=Join-Path $install 'YuanShen.exe'
$official=Join-Path $install 'BeyondAssets\BeyondAssistEditor\BeyondEditor.exe'
$copy=Join-Path $bundle '编辑器\BeyondEditor.exe'
$canvasDir=Join-Path $bundle 'TCP平台\WpfCanvas\bin\r1.16.0'
$runtime=Resolve-BeyondDotnet
$helper=Resolve-BeyondPython
$validator=Join-Path $bundle 'TCP平台\原生路径还原-CSharp\bin\r3.25\NativeSession.dll'
foreach($path in @($official,$validator,(Join-Path $canvasDir 'OfflineCanvas.dll'),(Join-Path $canvasDir 'MiliastraGameRouter73.dll'),(Join-Path $canvasDir 'MiliastraGameCanvas73.dll'),(Join-Path $canvasDir 'editor-profile.json'))){
    if (!(Test-Path -LiteralPath $path -PathType Leaf)){throw "缺少 $path，请先完成项目部署。"}
}
if (!$runtime -or !$helper){throw '缺少运行环境。请使用完整工作包或按项目说明部署。'}
foreach($component in @('MiliastraGameRouter73','MiliastraGameCanvas73','OfflineCanvas')){
    $binary=Join-Path $canvasDir ($component+'.dll')
    if ([Reflection.AssemblyName]::GetAssemblyName($binary).Name -cne $component){
        throw "程序集身份不正确 $component。请使用同一份完整发行包重新部署，不能直接重命名旧版 DLL。"
    }
}
$profile=Get-Content -LiteralPath (Join-Path $canvasDir 'editor-profile.json') -Encoding utf8 -Raw|ConvertFrom-Json
$version=Get-Content -LiteralPath (Join-Path $install 'config.ini') -Encoding utf8 |Where-Object {$_ -match '^\s*wpf_version\s*='}|Select-Object -First 1
if (!$version -or ('CN '+($version -split '=',2)[1].Trim()) -ne $profile.testedVersion){throw "千星沙箱版本不匹配。当前扩展适配 $($profile.testedVersion)，本机 $version。"}
# The system can retain a process entry after its last thread has exited.
$games=@(Get-Process -Name YuanShen -ErrorAction SilentlyContinue | Where-Object { $_.Threads.Count -gt 0 -or $_.HandleCount -gt 0 -or $_.MainWindowHandle -ne 0 })
if ($Mode -eq 'Auto') {if($games.Count){$Mode='Connect'}else{$Mode='Game'}}
$target=if($Mode -eq 'Connect'){$copy}else{$official}
if (!(Test-Path -LiteralPath $target -PathType Leaf)){throw '连接现有游戏需要先部署项目中的 WPF 副本。'}
$checks=@($official)
if ($Mode -eq 'Connect' -or ($Mode -eq 'Check' -and (Test-Path -LiteralPath $copy))) {$checks+=$copy}
foreach($path in $checks){
    $dll=[IO.Path]::ChangeExtension($path,'.dll')
    $md5=(Get-BeyondDeploymentHash -LiteralPath $dll -Algorithm MD5).Hash
    if($md5 -ne $profile.editorDllMd5){throw "千星沙箱指纹不匹配 $dll，请更新项目。"}
    Assert-BeyondPreloadAssets -EditorDir (Split-Path -Parent $path) -Profile $profile -Official:($path -eq $official)
    foreach($component in @('MiliastraGameCanvas73.dll','OfflineCanvas.dll')){
        $result=& $runtime (Join-Path $canvasDir $component) --check-editor $dll (Join-Path $canvasDir 'editor-profile.json')
        if ($LASTEXITCODE -ne 0 -or !($result|ConvertFrom-Json).compatible){throw "扩展符号不兼容 $component $result"}
    }
}
if($Mode -eq 'Check'){
    [pscustomobject]@{Version=$profile.testedVersion;Game=$gameExe;Editor=$official;InstalledCopy=($checks.Count -eq 2);GameRunning=($games.Count -gt 0);Compatible=$true}
    return
}
if(Get-Process -Name BeyondEditor -ErrorAction SilentlyContinue){throw '已有千星沙箱窗口。请保存并关闭该窗口后再试，不会强行结束现有会话。'}
if($Mode -eq 'Game' -and $games.Count){throw '游戏已在运行。若要随游戏菜单加载扩展，请退出游戏后使用本入口。也可在关卡中尝试 -Mode Connect。'}
$psi=New-BeyondOnlineStart -Root $bundle -GameExe $gameExe -Editor $target -CanvasDir $canvasDir -Runtime $runtime -Python $helper -Validator $validator -Fingerprint $profile.editorDllMd5
if($Mode -eq 'Game'){
    $psi.FileName=$gameExe
    $psi.WorkingDirectory=$install
    try {$child=[Diagnostics.Process]::Start($psi)}
    catch {throw "启动失败。若系统要求提升权限，请右键以管理员身份运行本入口。$($_.Exception.GetBaseException().Message)"}
    Write-Output "已启动游戏 PID $($child.Id)。进入千星奇域编辑关卡，按平常方式打开节点图编辑器。首次打开后在项目的 运行日志\在线 检查加载记录。"
    $child.Dispose()
    return
}
if ($games.Count -gt 1) {
    # Match the local editor service to its owner. Never choose by process order.
    $registered = Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\miHoYo\BeyondAssistEditor' -Name port_h2088097884 -ErrorAction SilentlyContinue
    $owners = @()
    if ($registered -gt 0 -and $registered -le 65535) {
        $owners = @(Get-NetTCPConnection -LocalPort $registered -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess)
    }
    $games = @($games | Where-Object { $_.Path -eq $gameExe -and $_.Id -in $owners })
}
if ($games.Count -ne 1 -or $games[0].Path -ne $gameExe){throw '未确认唯一的匹配游戏进程。请核对权限及关卡的节点图连接。'}
$gameProcess=$games[0]
$port=Get-BeyondPublishedPort -Owner $gameProcess.Id
if(!$Uid){
    $levels=Join-Path $env:USERPROFILE 'AppData\LocalLow\miHoYo\原神\BeyondLocal'
    $accounts=@(Get-ChildItem -LiteralPath $levels -Directory -ErrorAction SilentlyContinue|Where-Object {$_.Name -match '^[1-9][0-9]{0,9}$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'Beyond_Local_Save_Level'))})
    if($accounts.Count -eq 1){$Uid=$accounts[0].Name}else{$Uid=Read-Host '请输入当前游戏账号的 UID'}
}
if($Uid -notmatch '^[1-9][0-9]{0,9}$' -or [uint64]$Uid -gt [uint32]::MaxValue){throw 'UID 格式错误。'}
$psi.FileName=$target
$psi.WorkingDirectory=Split-Path -Parent $target
$psi.Arguments="-autoConnect -sourceapp genshin -sourcepid $($gameProcess.Id) -language 2 -uid $Uid -serverName $ServerName"
if($gameProcess.HasExited -or (Get-BeyondPublishedPort -Owner $gameProcess.Id) -ne $port){throw '游戏会话已改变，请重新连接。'}
$child=[Diagnostics.Process]::Start($psi)
$child.Dispose()
$deadline=(Get-Date).AddSeconds(80)
do {
    Start-Sleep -Milliseconds 800
    foreach ($item in (Get-NetTCPConnection -RemoteAddress 127.0.0.1 -RemotePort $port -State Established -ErrorAction SilentlyContinue)){
        $worker=Get-Process -Id $item.OwningProcess -ErrorAction SilentlyContinue
        if ($worker -and $worker.Path -eq $target -and !$gameProcess.HasExited) {
            $pipe='MiliastraOnline-'+$worker.Id
            if([IO.Directory]::GetFiles('\\.\pipe\') -contains ('\\.\pipe\'+$pipe)){
                Write-Output "在线 WPF PID $($worker.Id) 已连接本机游戏 PID $($gameProcess.Id)，端口 $port，画布扩展已加载。"
                return
            }
        }
    }
}while((Get-Date) -lt $deadline -and !$gameProcess.HasExited)
throw '未同时确认游戏连接与扩展加载。请检查 运行日志\在线 及项目中 编辑器\Log\log.txt。不会结束游戏或其他窗口。'
