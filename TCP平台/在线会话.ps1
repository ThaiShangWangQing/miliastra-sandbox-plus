# Called only by the online launcher. No registry changes and no desktop-wide hooks.
function Get-BeyondPublishedPort {
    param([Parameter(Mandatory)][int]$Owner)
    $port=Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\miHoYo\BeyondAssistEditor' -Name port_h2088097884 -ErrorAction SilentlyContinue
    if($port -lt 1 -or $port -gt 65535 -or !(Get-NetTCPConnection -LocalPort $port -State Listen -OwningProcess $Owner -ErrorAction SilentlyContinue)){
        throw '游戏尚未发布节点图服务，或登记端口已失效。请从项目入口启动游戏，进入关卡后用游戏菜单打开节点图。'
    }
    return [int]$port
}
function New-BeyondOnlineStart {
    param([string]$Root,[string]$GameExe,[string]$Editor,[string]$CanvasDir,
          [string]$Runtime,[string]$Python,[string]$Validator,[string]$Fingerprint)
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.UseShellExecute=$false
    $vars=$start.EnvironmentVariables
    foreach ($key in @('BEYOND_OFFLINE_LEVEL','BEYOND_OFFLINE_HOST_PID','BEYOND_OFFLINE_HOST_PORT','BEYOND_PLUS_MODE','BEYOND_PLUS_LOCALLOW')) {
        $vars.Remove($key)
    }
    $vars['BEYOND_PLUS_EDITOR']=[IO.Path]::GetFullPath($Editor)
    $vars['BEYOND_PLUS_SOURCE']=[IO.Path]::GetFullPath($GameExe)
    $vars['BEYOND_PLUS_MD5']=$Fingerprint
    $vars['BEYOND_OFFLINE_VALIDATOR_DLL']=$Validator
    $vars['BEYOND_OFFLINE_ROOT']=$Root
    $vars['BEYOND_OFFLINE_DOTNET']=$Runtime
    $vars['BEYOND_OFFLINE_PYTHON']=$Python
    $vars['BEYOND_OFFLINE_LOGS']=[IO.Directory]::CreateDirectory((Join-Path $Root '运行日志\在线')).FullName
    $router=[IO.Path]::GetFullPath((Join-Path $CanvasDir 'MiliastraGameRouter73.dll'))
    if($router.Contains(';')){throw '扩展路径不能包含分号。'}
    $prior=$vars['DOTNET_STARTUP_HOOKS']
    if ($prior) {$vars['BEYOND_PLUS_PREVIOUS_HOOKS']=$prior} else {$vars.Remove('BEYOND_PLUS_PREVIOUS_HOOKS')}
    $vars['DOTNET_STARTUP_HOOKS']=(@($prior,$router)|Where-Object {$_}) -join ';'
    return $start
}
