# 本包共用的环境解析：先找随包运行时（运行环境），再找本机安装的 Python / .NET。
# 用法：在脚本开头点引用（. (Join-Path $PSScriptRoot '环境.ps1')），只定义函数，不产生副作用。
# 注意：本文件必须保存为带 BOM 的 UTF-8，否则 Windows PowerShell 5.1 会按 ANSI 解码而破坏中文注释。

function Get-BeyondBundle {
    # 本文件位于 <包根>\TCP平台\环境.ps1，包根即其上一级目录。
    if ($PSScriptRoot) { return (Split-Path $PSScriptRoot -Parent) }
    return (Split-Path (Split-Path $PSCommandPath -Parent) -Parent)
}

function Get-BeyondPythonVersion {
    # 返回 Python 版本号（如 311）；不可用或低于要求时返回 0。
    param([string]$Exe)
    if (!$Exe -or !(Test-Path -LiteralPath $Exe)) { return 0 }
    try {
        $text = & $Exe -c "import sys;sys.stdout.write(str(sys.version_info[0]*100+sys.version_info[1]))" 2>$null
        if ($LASTEXITCODE -ne 0) { return 0 }
        $value = 0
        if (![int]::TryParse(([string]$text).Trim(), [ref]$value)) { return 0 }
        return $value
    } catch { return 0 }
}

function Resolve-BeyondPython {
    # 依次尝试 -Preferred、运行环境\Python、%LOCALAPPDATA% 下由 安装MCP.ps1 建的虚拟环境、PATH。
    param([string]$Preferred, [int]$MinimumVersion = 310)
    $bundle = Get-BeyondBundle
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($Preferred) { [void]$candidates.Add($Preferred) }
    [void]$candidates.Add((Join-Path $bundle '运行环境\Python\python.exe'))
    [void]$candidates.Add((Join-Path $env:LOCALAPPDATA 'BeyondEditorMCP\python-v1\Scripts\python.exe'))
    foreach ($candidate in $candidates) {
        if ((Get-BeyondPythonVersion $candidate) -ge $MinimumVersion) { return (Get-Item -LiteralPath $candidate).FullName }
    }
    foreach ($name in @('python.exe', 'python', 'py')) {
        $command = Get-Command $name -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($command -and (Get-BeyondPythonVersion $command.Source) -ge $MinimumVersion) { return $command.Source }
    }
    return $null
}

function Resolve-BeyondDotnet {
    # 解析用于“执行” .NET 程序的 dotnet：-Preferred → 运行环境\dotnet → PATH。不校验 SDK。
    param([string]$Preferred)
    $bundle = Get-BeyondBundle
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($Preferred) { [void]$candidates.Add($Preferred) }
    [void]$candidates.Add((Join-Path $bundle '运行环境\dotnet\dotnet.exe'))
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return (Get-Item -LiteralPath $candidate).FullName }
    }
    $command = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    return $null
}

function Get-BeyondDotnetSdkMajor {
    # 返回该 dotnet 自带的最高 SDK 主版本号；只有运行时、没有 SDK 时返回 0。
    param([string]$Exe)
    if (!$Exe -or !(Test-Path -LiteralPath $Exe)) { return 0 }
    try {
        $lines = & $Exe --list-sdks 2>$null
        if ($LASTEXITCODE -ne 0 -or !$lines) { return 0 }
        $major = 0
        foreach ($line in @($lines)) {
            $match = [regex]::Match([string]$line, '^\s*(\d+)\.')
            if ($match.Success) {
                $value = [int]$match.Groups[1].Value
                if ($value -gt $major) { $major = $value }
            }
        }
        return $major
    } catch { return 0 }
}

function Resolve-BeyondDotnetSdk {
    # 解析能构建本包工程的 dotnet：NativeSession 目标 net10.0-windows，需要 SDK 10 及以上。
    param([string]$Preferred, [int]$MinimumMajor = 10)
    $bundle = Get-BeyondBundle
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($Preferred) { [void]$candidates.Add($Preferred) }
    [void]$candidates.Add((Join-Path $bundle '运行环境\dotnet\dotnet.exe'))
    $command = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { [void]$candidates.Add($command.Source) }
    foreach ($candidate in $candidates) {
        if ((Get-BeyondDotnetSdkMajor $candidate) -ge $MinimumMajor) { return (Get-Item -LiteralPath $candidate).FullName }
    }
    return $null
}

function Get-BeyondEditorProfile {
    # 读取 WpfCanvas\editor-profile.json（绑定版本、混淆符号名与编辑器指纹）。
    $bundle = Get-BeyondBundle
    $path = Join-Path $bundle 'TCP平台\WpfCanvas\editor-profile.json'
    if (!(Test-Path -LiteralPath $path)) { return $null }
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Get-BeyondDeploymentHash {
    param([string]$LiteralPath, [ValidateSet('SHA256','MD5')][string]$Algorithm)
    $hasher = if ($Algorithm -eq 'MD5') { [System.Security.Cryptography.MD5]::Create() } else { [System.Security.Cryptography.SHA256]::Create() }
    try {
        $stream = [System.IO.File]::OpenRead($LiteralPath)
        try { $digest = $hasher.ComputeHash($stream) } finally { $stream.Dispose() }
        [pscustomobject]@{ Hash = [BitConverter]::ToString($digest).Replace('-', '') }
    } finally { $hasher.Dispose() }
}

function Assert-BeyondPreloadAssets {
    # WPF 在连接前依次解压这两个图片包。md5 取自对应版本的 beyond_pkg_version，
    # 离线启动时无需访问游戏目录，也不依赖 Get-FileHash。
    param([string]$EditorDir, $Profile, [switch]$Official)
    $repair = if ($Official) { '请先通过官方启动器修复游戏文件。' } else { '请关闭编辑器，重新运行部署脚本并加上 -Force。' }
    $keys = [ordered]@{'assets.bin'='assetsMd5'; 'beyondeditorassets.bin'='editorAssetsMd5'}
    foreach ($name in $keys.Keys) {
        $key = $keys[$name]
        if (!$Profile -or $Profile.PSObject.Properties.Name -notcontains $key -or $Profile.$key -notmatch '^[a-fA-F0-9]{32}$') {
            throw "缺少预加载资源 $name 的版本校验值，请更新 editor-profile.json。"
        }
        $path = Join-Path $EditorDir ('Resource\BeyondAssets\' + $name)
        try { $actual = (Get-BeyondDeploymentHash -LiteralPath $path -Algorithm MD5).Hash }
        catch { throw "无法读取 WPF 预加载资源 $path。$repair $($_.Exception.GetBaseException().Message)" }
        if ($actual -ne $Profile.$key) {
            throw "WPF 预加载资源校验失败 $path，预期 $($Profile.$key)，实测 $actual。$repair"
        }
    }
}
