# 新设备一键部署：定位已安装的千星沙箱编辑器 → 按游戏清单复制并校验 → 准备 Python/.NET → 构建 → 生成文件清单。
# 游戏侧清单 beyond_pkg_version 由官方启动器维护，逐行记录 BeyondAssets/BeyondAssistEditor 下每个文件的 md5，
# 因此它既是“需要复制的文件全集”，也是“这份编辑器是否与 editor-profile.json 绑定版本一致”的判据。
[CmdletBinding()]
param(
    [string]$GameRoot,
    [string]$EditorSource,
    [string]$NodeDefs,
    [string]$Catalogs,
    [string]$Python,
    [string]$Dotnet,
    [string]$Version,
    [switch]$SkipEditor,
    [switch]$SkipBuild,
    [switch]$Verify,
    [switch]$Force,
    [switch]$InstallMcp,
    [ValidateSet('Codex', 'Claude', 'VSCode')][string]$Client = 'Codex'
)
$ErrorActionPreference = 'Stop'

$ROOT = $PSScriptRoot
. (Join-Path $ROOT 'TCP平台\环境.ps1')

$EDITOR_DIR = Join-Path $ROOT '编辑器'
$HOST_DIR = Join-Path $ROOT 'TCP平台\原生路径还原-CSharp'
$CANVAS_DIR = Join-Path $ROOT 'TCP平台\WpfCanvas'
$CANVAS_OUT = Join-Path $CANVAS_DIR 'bin\r1.16.0'
$HOST_OUT = Join-Path $HOST_DIR 'bin\r3.25'
$MANIFEST_FILE = Join-Path $ROOT '文件清单.json'
$CATALOG_FILES = @('BaseCatalog.pb', 'OfficialObjects.pb', 'EntityCatalog.tsv')
$EDITOR_PREFIX = 'BeyondAssets/BeyondAssistEditor/'
$NOTES = New-Object System.Collections.Generic.List[string]

function Write-Step([string]$Text) { Write-Host ('[*] ' + $Text) -ForegroundColor Cyan }
function Write-Ok([string]$Text) { Write-Host ('    ' + $Text) -ForegroundColor Green }
function Write-Note([string]$Text) { Write-Host ('    ' + $Text) -ForegroundColor Yellow; [void]$NOTES.Add($Text) }
function Fail([string]$Text) { Write-Host ('[x] ' + $Text) -ForegroundColor Red; exit 1 }

function Get-EditorManifest([string]$Root) {
    <# 读取 beyond_pkg_version，返回编辑器文件全集与 md5。#>
    $file = Join-Path $Root 'beyond_pkg_version'
    if (!(Test-Path -LiteralPath $file)) { return $null }
    $manifest = @{ Files = New-Object System.Collections.Generic.List[string]; Md5 = @{}; Size = @{} }
    foreach ($line in (Get-Content -LiteralPath $file -Encoding UTF8)) {
        if (!$line) { continue }
        $row = $null
        try { $row = $line | ConvertFrom-Json } catch { continue }
        if (!$row -or !$row.remoteName -or !$row.remoteName.StartsWith($EDITOR_PREFIX)) { continue }
        $relative = $row.remoteName.Substring($EDITOR_PREFIX.Length).Replace('/', '\')
        if (!$relative -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or ($relative.Split('\') -contains '..')) {
            Fail '游戏清单含有无效相对路径。'
        }
        if ($manifest.Md5.ContainsKey($relative)) { continue }
        [void]$manifest.Files.Add($relative)
        $manifest.Md5[$relative] = ([string]$row.md5).ToLowerInvariant()
        $manifest.Size[$relative] = [int64]$row.fileSize
    }
    if ($manifest.Files.Count -eq 0) { return $null }
    return $manifest
}

function Get-ManifestRoot([string]$EditorDir) {
    <# 从编辑器目录向上找到带 beyond_pkg_version 的游戏根。#>
    if (!$EditorDir -or !(Test-Path -LiteralPath $EditorDir)) { return $null }
    $dir = Get-Item -LiteralPath $EditorDir
    for ($i = 0; $i -lt 4 -and $dir; $i++) {
        if (Test-Path -LiteralPath (Join-Path $dir.FullName 'beyond_pkg_version')) { return $dir.FullName }
        $dir = $dir.Parent
    }
    return $null
}

function Find-GameRoot {
    <# 依次尝试：参数 → 启动器登记 → 常见安装位置。#>
    $candidates = New-Object System.Collections.Generic.List[string]
    if ($GameRoot) { [void]$candidates.Add($GameRoot) }
    if ($EditorSource) {
        $root = Get-ManifestRoot $EditorSource
        if ($root) { [void]$candidates.Add($root) }
    }
    foreach ($key in @('HKCU:\Software\miHoYo\HYP\hk4e_cn', 'HKCU:\Software\miHoYo\HYP\hk4e_global')) {
        if (Test-Path $key) {
            $value = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue).GameInstallPath
            if ($value) { [void]$candidates.Add([string]$value) }
        }
    }
    foreach ($drive in (Get-PSDrive -PSProvider FileSystem | Select-Object -ExpandProperty Root)) {
        foreach ($name in @('Genshin Impact Game', 'Genshin Impact Game CN', 'Genshin Impact', '原神')) {
            [void]$candidates.Add((Join-Path $drive $name))
        }
    }
    foreach ($candidate in $candidates) {
        if (!$candidate) { continue }
        if (!(Test-Path -LiteralPath $candidate)) { continue }
        if (Test-Path -LiteralPath (Join-Path $candidate 'beyond_pkg_version')) { return (Get-Item -LiteralPath $candidate).FullName }
    }
    return $null
}

function Test-EditorTrees([string]$Dir, $Manifest) {
    <# 只核对 md5 与文件是否齐全，返回 @{ Missing = n; Mismatch = @() }。#>
    $missing = 0
    $firstMissing = $null
    $mismatch = New-Object System.Collections.Generic.List[string]
    foreach ($relative in $Manifest.Files) {
        $path = Join-Path $Dir $relative
        if (!(Test-Path -LiteralPath $path)) { $missing++; if (!$firstMissing) { $firstMissing=$relative }; continue }
        $expected = $Manifest.Md5[$relative]
        if ($expected) {
            $actual = (Get-BeyondDeploymentHash -LiteralPath $path -Algorithm MD5).Hash.ToLowerInvariant()
            if ($actual -ne $expected) { [void]$mismatch.Add($relative) }
        }
    }
    return @{ Missing = $missing; FirstMissing = $firstMissing; Mismatch = $mismatch }
}

function Copy-Editor([string]$Source, $Manifest) {
    <# 复制到临时目录，校验 BeyondEditor.dll 与清单一致后再切换，保留旧副本可回滚。#>
    $stage = Join-Path $ROOT '编辑器-部署中'
    if (Test-Path -LiteralPath $stage) { $stage += '-' + [Guid]::NewGuid().ToString('N') }
    Write-Step ('复制编辑器 ' + $Source)
    $arguments = @($Source, $stage, '/E', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP',
        '/XJ', '/XF', '*.orig', '*.before-hook', '*.orig.current', '/XD', 'Log', '_旧宿主备份_*')
    & robocopy @arguments | Out-Null
    $code = $LASTEXITCODE
    if ($code -ge 8) { Fail ("robocopy 复制失败，退出码 $code") }
    # 本机安装目录可能残留旧版扩展（OfflineCanvas.dll、CanvasHookRouter.dll 等，均不在游戏清单内）。
    # 编辑器会优先加载自己目录里的这份，导致部署后实际运行的是旧扩展，因此按清单裁剪。
    $keep = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $Manifest.Files) { [void]$keep.Add($relative) }
    $stray = 0
    foreach ($file in @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force)) {
        $relative = $file.FullName.Substring($stage.Length + 1)
        if ($relative.StartsWith('Log\', [StringComparison]::OrdinalIgnoreCase)) { continue }
        if (!$keep.Contains($relative)) { Remove-Item -LiteralPath $file.FullName -Force; $stray++ }
    }
    if ($stray -gt 0) { Write-Ok ('已移除清单外的残留文件 ' + $stray + ' 个') }
    # 安装目录可能被旧实验改过（例如 hostfxr.dll 被替换、原文件改名为 hostfxr_real.dll）。
    # 按清单 md5 校验，并用同目录里的 .before-hook / _real / .orig 备份还原成官方内容。
    Write-Step '按游戏清单校验编辑器文件'
    $repaired = 0
    $unknown = New-Object System.Collections.Generic.List[string]
    $previousHosts = @(Get-ChildItem -LiteralPath $EditorSource -Directory -Filter '_旧宿主备份_*' |
        Where-Object { !($_.Attributes -band [IO.FileAttributes]::ReparsePoint) })
    foreach ($relative in $Manifest.Files) {
        $target = Join-Path $stage $relative
        $expected = $Manifest.Md5[$relative]
        if (!$expected) { continue }
        if ((Test-Path -LiteralPath $target -PathType Leaf) -and
            (Get-BeyondDeploymentHash -LiteralPath $target -Algorithm MD5).Hash.ToLowerInvariant() -eq $expected) { continue }
        $parent = Split-Path $relative -Parent
        $sourceDirectory = if ($parent) { Join-Path $EditorSource $parent } else { $EditorSource }
        $name = Split-Path $target -Leaf
        $stem = [System.IO.Path]::GetFileNameWithoutExtension($name)
        $extension = [System.IO.Path]::GetExtension($name)
        $candidates = @(
            (Join-Path $sourceDirectory ($name + '.before-hook')),
            (Join-Path $sourceDirectory ($stem + '_real' + $extension)),
            (Join-Path $sourceDirectory ($name + '.orig')),
            (Join-Path $sourceDirectory ($name + '.orig.current'))
        )
        $restored = $false
        foreach ($previousHost in $previousHosts) {
            $candidates += (Join-Path $previousHost.FullName $relative)
        }
        foreach ($candidate in $candidates) {
            if (!(Test-Path -LiteralPath $candidate)) { continue }
            if ((Get-BeyondDeploymentHash -LiteralPath $candidate -Algorithm MD5).Hash.ToLowerInvariant() -ne $expected) { continue }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            Copy-Item -LiteralPath $candidate -Destination $target -Force
            $restored = $true
            $repaired++
            break
        }
        if (!$restored) { [void]$unknown.Add($relative) }
    }
    if ($repaired -gt 0) { Write-Ok ('已用安装目录内的官方副本还原 ' + $repaired + ' 个被改动的文件') }
    # 在切换目录之前挡住损坏的资源，保留原副本。
    Assert-BeyondPreloadAssets -EditorDir $stage -Profile $profileData -Official
    if ($unknown.Count -gt 0) {
        Write-Note ('以下文件与本机游戏清单 md5 不一致且无法还原，部署后可能无法启动：' + (($unknown | Select-Object -First 5) -join '、') + '。请先用官方启动器修复游戏文件。')
    }
    $expected = $Manifest.Md5['BeyondEditor.dll']
    if ($expected) {
        $actual = (Get-BeyondDeploymentHash -LiteralPath (Join-Path $stage 'BeyondEditor.dll') -Algorithm MD5).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { Fail ('复制后的 BeyondEditor.dll 与游戏清单 md5 不一致（' + $actual + ' ≠ ' + $expected + '）') }
        Write-Ok ('BeyondEditor.dll md5 ' + $actual + ' 与游戏清单一致')
    }
    if ($Verify) {
        Write-Step '按游戏清单逐个核对复制结果（较慢）'
        $result = Test-EditorTrees $stage $Manifest
        if ($result.Missing -gt 0 -or $result.Mismatch.Count -gt 0) {
            $first = if ($result.FirstMissing) { $result.FirstMissing } else { $result.Mismatch | Select-Object -First 1 }
            Fail ('编辑器复制结果与清单不一致：缺少 ' + $result.Missing + ' 个，md5 不同 ' + $result.Mismatch.Count + ' 个（首个：' + $first + '）')
        }
        Write-Ok ('已核对 ' + $Manifest.Files.Count + ' 个文件')
    }
    if (!(Test-Path -LiteralPath (Join-Path $stage 'Log'))) { New-Item -ItemType Directory -Path (Join-Path $stage 'Log') -Force | Out-Null }
    if (Test-Path -LiteralPath $EDITOR_DIR) {
        $backup = Join-Path $ROOT ('TCP平台\版本备份\部署前-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        New-Item -ItemType Directory -Path $backup -Force | Out-Null
        Move-Item -LiteralPath $EDITOR_DIR -Destination (Join-Path $backup '编辑器')
        Write-Ok ('旧编辑器已备份到 ' + $backup)
    }
    Move-Item -LiteralPath $stage -Destination $EDITOR_DIR
    Write-Ok ('编辑器已就位：' + $EDITOR_DIR)
}

function Enter-NodeDefs([string]$SourceDir) {
    <# 节点定义索引不在游戏清单里，缺失时编辑器无法列出节点。优先用随仓库发布的那份。#>
    $target = Join-Path $EDITOR_DIR 'Resource\Json\Beyond\node_defs.json'
    if (Test-Path -LiteralPath $target) { Write-Ok '节点定义索引已存在：Resource\Json\Beyond\node_defs.json'; return }
    $bundled = Join-Path $ROOT '数据\编辑器补充\node_defs.json'
    foreach ($candidate in @($NodeDefs, (Join-Path $SourceDir 'Resource\Json\Beyond\node_defs.json'), $bundled)) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            Copy-Item -LiteralPath $candidate -Destination $target -Force
            Write-Ok ('已补入节点定义索引：' + $candidate)
            return
        }
    }
    Write-Note '缺少 Resource\Json\Beyond\node_defs.json（节点定义索引）：请用 -NodeDefs <文件> 指定，或把该文件放到 数据\编辑器补充\ 后再部署。'
}

function Enter-Catalogs {
    <# 内容校验/官方对象库依赖三个内嵌数据文件；仓库已附带，缺失时可用 -Catalogs 从别处补。#>
    $missing = @()
    foreach ($name in $CATALOG_FILES) {
        if (!(Test-Path -LiteralPath (Join-Path $HOST_DIR $name))) { $missing += $name }
    }
    $lua = Join-Path $HOST_DIR 'LuaCompiler\BeyondLuaSyntax.dll'
    if (!(Test-Path -LiteralPath $lua)) { $missing += 'LuaCompiler\BeyondLuaSyntax.dll' }
    if ($missing.Count -eq 0) { Write-Ok '目录数据齐全（内容校验资源可用）'; return }
    $bundled = Join-Path $ROOT '数据\编辑器补充'
    foreach ($directory in @($Catalogs, $bundled)) {
        if (!$directory -or !(Test-Path -LiteralPath $directory)) { continue }
        foreach ($name in $CATALOG_FILES) {
            $source = Join-Path $directory $name
            if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $HOST_DIR $name) -Force }
        }
        $luaSource = Join-Path $directory 'BeyondLuaSyntax.dll'
        if (Test-Path -LiteralPath $luaSource) {
            New-Item -ItemType Directory -Path (Join-Path $HOST_DIR 'LuaCompiler') -Force | Out-Null
            Copy-Item -LiteralPath $luaSource -Destination $lua -Force
        }
    }
    $left = @()
    foreach ($name in $CATALOG_FILES) { if (!(Test-Path -LiteralPath (Join-Path $HOST_DIR $name))) { $left += $name } }
    if (!(Test-Path -LiteralPath $lua)) { $left += 'LuaCompiler\BeyondLuaSyntax.dll' }
    if ($left.Count -eq 0) { Write-Ok '已补入目录数据'; return }
    Write-Note ('缺少 ' + ($left -join '、') + '：宿主仍可构建，但内容校验与官方对象库会降级；可用 -Catalogs <目录> 指定这些文件。')
}

function Invoke-Build([string]$Sdk) {
    Write-Step ('构建 WpfCanvas → ' + $CANVAS_OUT)
    & $Sdk build (Join-Path $CANVAS_DIR 'WpfCanvas.csproj') -c Release -o $CANVAS_OUT --nologo
    if ($LASTEXITCODE -ne 0) { Fail 'WpfCanvas 构建失败' }
    & $Sdk build (Join-Path $CANVAS_DIR 'WpfCanvas.csproj') -c Release -p:GameEditor=true -o $CANVAS_OUT --nologo
    if ($LASTEXITCODE -ne 0) { Fail '在线画布扩展构建失败' }
    & $Sdk build (Join-Path $CANVAS_DIR 'HookRouter\HookRouter.csproj') -c Release -o $CANVAS_OUT --nologo
    if ($LASTEXITCODE -ne 0) { Fail '在线编辑器入口构建失败' }
    Write-Step ('构建 NativeSession → ' + $HOST_OUT)
    & $Sdk build (Join-Path $HOST_DIR 'NativeSession.csproj') -c Release -o $HOST_OUT --nologo
    if ($LASTEXITCODE -ne 0) { Fail 'NativeSession 构建失败' }
    Write-Ok '构建完成'
}

function Test-Compatibility([string]$Runtime) {
    <# 用构建产物按 editor-profile.json 校验编辑器符号，避免版本不一致时带病运行。#>
    $dll = Join-Path $CANVAS_OUT 'OfflineCanvas.dll'
    $profile = Join-Path $CANVAS_OUT 'editor-profile.json'
    $editor = Join-Path $EDITOR_DIR 'BeyondEditor.exe'
    $target = Join-Path $EDITOR_DIR 'BeyondEditor.dll'
    if (!(Test-Path -LiteralPath $dll) -or !(Test-Path -LiteralPath $profile)) { Write-Note '缺少 OfflineCanvas.dll 或 editor-profile.json，跳过兼容性校验'; return }
    if (!(Test-Path -LiteralPath $target)) { Fail ('缺少 ' + $target) }
    Write-Step '校验编辑器与 editor-profile.json 的符号绑定'
    $output = & $Runtime $dll '--check-editor' $target $profile 2>&1
    $code = $LASTEXITCODE
    $text = ($output | Out-String).Trim()
    if ($code -eq 0) { Write-Ok '符号校验通过'; return }
    Write-Host $text -ForegroundColor DarkYellow
    Fail '编辑器符号校验未通过：该设备的千星沙箱版本与 editor-profile.json 不一致，需要更新 editor-profile.json 后再部署。'
}

function New-FileManifest([string]$Label) {
    <# 生成整包 sha256 清单；编辑器目录由 beyond_pkg_version 校验，这里不重复记录。#>
    Write-Step '生成 文件清单.json'
    $skipPrefixes = @('运行日志\', 'TCP平台\版本备份\', '编辑器\', '运行环境\', '.git\', '.vs\', 'bin\', 'obj\')
    $entries = [ordered]@{}
    $files = Get-ChildItem -LiteralPath $ROOT -Recurse -File -Force | Where-Object {
        $relative = $_.FullName.Substring($ROOT.Length + 1)
        if ($relative -eq '文件清单.json') { return $false }
        foreach ($prefix in $skipPrefixes) { if ($relative.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $false } }
        if ($relative -match '\\(bin|obj|\.git|\.vs|__pycache__)\\' -or $relative -match '\.py[co]$') { return $false }
        return $true
    }
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($ROOT.Length + 1) -replace '\\', '/'
        $entries[$relative] = (Get-BeyondDeploymentHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    if (!$Label) {
        if (Test-Path -LiteralPath $MANIFEST_FILE) {
            try { $Label = (Get-Content -LiteralPath $MANIFEST_FILE -Raw -Encoding UTF8 | ConvertFrom-Json).version } catch { $Label = $null }
        }
        if (!$Label) { $Label = '1.16.0-beta.1' }
    }
    $payload = [ordered]@{ version = $Label; sha256 = $entries }
    # 与项目内其他生成脚本一致：UTF-8 不带 BOM，verify_files.py / update_editor.py 直接按 utf8 读取。
    $json = $payload | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($MANIFEST_FILE, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Ok ('已记录 ' + $entries.Count + ' 个文件（可用 verify_files.py 复核）')
}

try {
    Write-Host '=== 千星沙箱离线扩展 · 一键部署 ===' -ForegroundColor White
    if (![Environment]::Is64BitOperatingSystem) { Fail '需要 64 位 Windows' }
    $profileData = Get-BeyondEditorProfile
    if (!$profileData) { Fail '缺少 TCP平台\WpfCanvas\editor-profile.json' }
    Write-Ok ('绑定版本：' + $profileData.testedVersion)

    # 1. .NET 与 Python
    if ($SkipBuild) {
        foreach ($file in @((Join-Path $HOST_OUT 'NativeSession.exe'), (Join-Path $HOST_OUT 'NativeSession.dll'),
                (Join-Path $CANVAS_OUT 'OfflineCanvas.dll'), (Join-Path $CANVAS_OUT 'editor-profile.json'),
                (Join-Path $CANVAS_OUT 'MiliastraGameCanvas73.dll'), (Join-Path $CANVAS_OUT 'MiliastraGameRouter73.dll'))) {
            if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
                Fail ('缺少预编译文件 ' + $file + '。请从 Releases 下载 Windows x64 发行包，或用 SDK 从源码构建。')
            }
        }
    } else {
        $sdk = Resolve-BeyondDotnetSdk -Preferred $Dotnet
        if (!$sdk) { Fail '需要 .NET 10 SDK 或更高版本（NativeSession 目标 net10.0-windows），请安装后重试：https://dotnet.microsoft.com/download' }
        Write-Ok ('构建用 dotnet：' + $sdk + '（SDK ' + (Get-BeyondDotnetSdkMajor $sdk) + '）')
    }
    $runtime = Resolve-BeyondDotnet -Preferred $Dotnet
    if ($SkipBuild -and !$runtime) { Fail '未找到发行包中的 .NET 运行环境。请完整解压 ZIP。' }
    $py = Resolve-BeyondPython -Preferred $Python
    if ($py) { Write-Ok ('Python：' + $py) } else { Write-Note '未找到 Python 3.10+：关卡索引与 MCP 不可用（可安装 Python 后重跑，或用 -Python 指定解释器）' }

    # 2. 游戏安装与清单
    $game = Find-GameRoot
    if (!$EditorSource -and $game) { $EditorSource = Join-Path $game 'BeyondAssets\BeyondAssistEditor' }
    if (!$EditorSource -or !(Test-Path -LiteralPath $EditorSource)) { Fail '未找到已安装的千星沙箱编辑器，请用 -GameRoot 或 -EditorSource 指定' }
    $sourceRoot = Get-ManifestRoot $EditorSource
    $manifest = if ($sourceRoot) { Get-EditorManifest $sourceRoot } else { $null }
    if (!$manifest) { Fail ('未在 ' + $EditorSource + ' 的上级目录找到 beyond_pkg_version，无法核对编辑器文件') }
    Write-Ok ('游戏清单：' + $manifest.Files.Count + ' 个编辑器文件')

    $fingerprint = $manifest.Md5['BeyondEditor.dll']
    if ($profileData.PSObject.Properties.Name -contains 'editorDllMd5' -and $profileData.editorDllMd5) {
        if ($fingerprint -ne ([string]$profileData.editorDllMd5).ToLowerInvariant()) {
            Fail ('编辑器 md5 与 editor-profile.json 不一致：本机 ' + $fingerprint + '，绑定 ' + $profileData.editorDllMd5 + '。该设备的千星沙箱版本不同，请更新 editor-profile.json。')
        }
        Write-Ok ('编辑器指纹一致：' + $fingerprint)
    } else {
        Write-Note ('editor-profile.json 未记录 editorDllMd5，本次仅跳过指纹校验（本机 md5 ' + $fingerprint + '）')
    }

    # 3. 复制编辑器
    $deployed = Join-Path $EDITOR_DIR 'BeyondEditor.exe'
    $already = $false
    if (!$Force -and (Test-Path -LiteralPath (Join-Path $EDITOR_DIR 'BeyondEditor.dll'))) {
        $current = (Get-BeyondDeploymentHash -LiteralPath (Join-Path $EDITOR_DIR 'BeyondEditor.dll') -Algorithm MD5).Hash.ToLowerInvariant()
        if ($current -eq $fingerprint) { $already = $true }
    }
    if ($SkipEditor -and !(Test-Path -LiteralPath $deployed)) { Fail '-SkipEditor 需要已存在 编辑器\BeyondEditor.exe' }
    if ($SkipEditor -or $already) {
        try { Assert-BeyondPreloadAssets -EditorDir $EDITOR_DIR -Profile $profileData }
        catch {
            if ($SkipEditor) { throw }
            Write-Host $_.Exception.Message -ForegroundColor Yellow
            Write-Step '正在重新校验并部署编辑器，原副本将在切换前备份。'
            $already = $false
        }
    }
    if ($SkipEditor) {
        Write-Ok '按要求跳过编辑器复制'
    } elseif ($already -and $Verify) {
        $existing = Test-EditorTrees $EDITOR_DIR $manifest
        if ($existing.Missing -or $existing.Mismatch.Count) { Fail '原有副本与当前清单不一致。请在新目录中解压并重新部署。' }
        Write-Ok '现有编辑器已通过清单复核。'
    } elseif ($already) {
        Write-Ok '编辑器已部署且与游戏清单一致，跳过复制（-Force 可强制重建）'
    } else {
        if (Get-Process -Name BeyondEditor -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $deployed }) {
            Fail '请先保存并关闭该目录的编辑器，再重新部署。'
        }
        Copy-Editor $EditorSource $manifest
    }
    if (Test-Path -LiteralPath $EDITOR_DIR) { Enter-NodeDefs $EditorSource }

    # 4. 目录数据
    Enter-Catalogs

    # 5. 构建与兼容性校验
    if (!$SkipBuild) { Invoke-Build $sdk } else { Write-Ok '按要求跳过构建' }
    if (!$runtime) { Fail '未找到可执行 .NET 的 dotnet（运行环境\dotnet 或 PATH）' }
    Test-Compatibility $runtime

    # 6. MCP（可选）
    if ($InstallMcp) {
        if (!$py) { Fail '-InstallMcp 需要 Python 3.10+' }
        $venv = $py
        if ($py -notlike '*\BeyondEditorMCP\python-v1\*' -and $py -notlike '*\运行环境\Python\*') {
            $environmentPath = Join-Path $env:LOCALAPPDATA 'BeyondEditorMCP\python-v1'
            if (!(Test-Path -LiteralPath (Join-Path $environmentPath 'Scripts\python.exe'))) {
                Write-Step ('创建 Python 环境 ' + $environmentPath)
                & $py -m venv $environmentPath
                if ($LASTEXITCODE -ne 0) { Fail '创建 Python 环境失败' }
            }
            $venv = Join-Path $environmentPath 'Scripts\python.exe'
        }
        if ($venv -eq (Join-Path $ROOT '运行环境\Python\python.exe')) {
            Write-Step '校验随包 MCP 依赖'
            & $venv -I -B -X utf8 -c "import mcp,editor_tools"
        } else {
            Write-Step '安装 MCP 依赖'
            & $venv -m pip install -r (Join-Path $ROOT 'TCP平台\MCP\requirements.txt')
        }
        if ($LASTEXITCODE -ne 0) { Fail 'MCP 依赖安装失败' }
        Write-Ok 'MCP 依赖已安装'
        Write-Step ('生成 ' + $Client + ' 的 MCP 配置')
        & (Join-Path $ROOT '生成MCP配置.ps1') -Client $Client
    }

    # 7. 整包清单
    if ($SkipBuild -and (Test-Path -LiteralPath (Join-Path $ROOT 'release.json')) -and (Test-Path -LiteralPath $MANIFEST_FILE)) {
        Write-Ok '保留发行版原始文件清单。'
    } else {
        New-FileManifest $Version
    }

    Write-Host ''
    Write-Host '=== 部署完成 ===' -ForegroundColor Green
    Write-Host ('  编辑器：' + $EDITOR_DIR)
    Write-Host ('  入口：  ' + (Join-Path $ROOT '启动编辑器.cmd') + ' -LevelId <关卡编号>')
    if ($py) {
        Write-Host '  关卡列表：.\启动编辑器.cmd -ListLevels'
    } else {
        Write-Host '  关卡列表：需要先安装 Python 3.10+，或直接 .\启动编辑器.cmd -LevelFile <存档.gil>'
    }
    if (@(Get-ChildItem -LiteralPath $ROOT -Directory -Filter '示例' -ErrorAction SilentlyContinue).Count -eq 0) {
        Write-Host '  提示：未随包提供示例关卡，请使用本机已有关卡（未登录过千星沙箱时会没有可选项）。'
    }
    if ($NOTES.Count -gt 0) {
        Write-Host ''
        Write-Host '=== 仍需注意 ===' -ForegroundColor Yellow
        foreach ($note in $NOTES) { Write-Host ('  · ' + $note) -ForegroundColor Yellow }
    }
} catch {
    Fail ($_.Exception.Message)
}
