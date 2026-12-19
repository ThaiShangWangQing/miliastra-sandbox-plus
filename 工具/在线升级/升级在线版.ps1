#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Base,
    [string]$Destination,
    [string]$GameRoot,
    [switch]$PrepareOnly
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version 2
$version='7.3.0.49816948'
$baseName='Miliastra-Sandbox-Plus-v1.12.0'
$baseZip=$baseName+'-WPF-CN-7.3.0.49816948-win-x64.zip'
# Map each published v1.12.0 Windows ZIP to its exact internal manifest.
$baseManifests=@{
    '6b5fcbd2b8b99148e072251e375b3e7e2c6ca2b2a7d0744a6ef579db2e22bcf5' = '5e7e6fb9e9799cdbe7037beb6b2d48755333618f1ae3dac0c65afd6caea04d38'
    'ebd69b3cda19bad9cdc123e441a0a1e584aad4daa9fc00f023747869114d5ac6' = '1e9d355e134fcba2811900559c6998301735d0eb9ffa5450bc0e3f0cb5b9513e'
    '3fc17b86c1dd11a2e722caeae8924e0d47cae6709689c90012d2a7f39970f746' = '600eb95711cebaae88263c1272963ec215b09e77eefcc9af528f811a65572e9f'
}
$expectedRelease='7665ff4497514608d56aa39688ece682e7feaa211de7c71d65c0afe358b180f4'
function Read-UpgradeHash([string]$File) {
    $h=[Security.Cryptography.SHA256]::Create()
    try {
        $s=[IO.File]::OpenRead($File)
        try {return [BitConverter]::ToString($h.ComputeHash($s)).Replace('-','').ToLowerInvariant()}
        finally {$s.Dispose()}
    } finally {$h.Dispose()}
}
function Assert-ReleaseFile([string]$File,[string]$Expected) {
    if (![IO.File]::Exists($File) -or (Read-UpgradeHash $File) -ne $Expected) {
        throw "校验失败 $File。请使用原始 v1.12.0 Windows x64 ZIP 和完整的在线升级包。"
    }
}
function Relative-UpgradeFile([string]$Root,[string]$Name) {
    if (!$Name -or [IO.Path]::IsPathRooted($Name) -or $Name.Contains(':') -or $Name -match '(^|[\\/])\.\.?([\\/]|$)') {throw "无效的相对路径 $Name"}
    $file=[IO.Path]::GetFullPath([IO.Path]::Combine($Root,$Name))
    if (!$file.StartsWith($Root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw "路径超出目录 $Name"}
    return $file
}
function Copy-UpgradeFile([string]$Source,[string]$Target,[string]$Expected) {
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Target))
    [IO.File]::Copy($Source,$Target,$false)
    Assert-ReleaseFile $Target $Expected
}
function Read-UpgradeList([string]$Path) {
    $table=[ordered]@{}
    $items=(Get-Content -LiteralPath $Path -Raw -Encoding UTF8|ConvertFrom-Json).sha256
    foreach ($item in $items.psobject.Properties) {
        if($item.Value -notmatch '^[a-f0-9]{64}$' -or $table.Contains($item.Name)){throw "校验清单异常 $($item.Name)"}
        $table.Add($item.Name,$item.Value)
    }
    return $table
}
$patch=Join-Path $PSScriptRoot '增量'
$manifest=Join-Path $PSScriptRoot '增量清单.json'
if(!(Test-Path -LiteralPath $manifest -PathType Leaf)){throw '请解压完整的在线升级包，从解压后的目录执行升级在线版.cmd。'}
$updated=Read-UpgradeList $manifest
if(!$updated.Contains('启动在线编辑器.cmd') -or !$updated.Contains('TCP平台/WpfCanvas/bin/r1.12.0/MiliastraGameCanvas73.dll')){throw '升级包缺少在线组件。'}
foreach ($n in $updated.Keys) {Assert-ReleaseFile (Relative-UpgradeFile $patch $n) $updated[$n]}
if(!$Base){
    $dirs=@((Split-Path -Parent $PSScriptRoot),$PSScriptRoot,(Get-Location).Path)
    foreach ($dir in $dirs) {
        $candidate=Join-Path $dir $baseZip
        if(Test-Path -LiteralPath $candidate -PathType Leaf){$Base=$candidate;break}
    }
    if(!$Base){$Base=(Read-Host '输入 v1.12.0 原始 Windows x64 ZIP 路径或已解压的发行目录').Trim().Trim('"')}
}
if (!$Base) {throw '没有选择原发行包。'}
$item=Get-Item -LiteralPath $Base
$Base=$item.FullName
if(!$Destination){$Destination=Join-Path (Split-Path -Parent $Base) ($baseName+'-Online-r2')}
$dest=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination).TrimEnd('\')
if(Test-Path -LiteralPath $dest){throw "目标已存在，请指定新的空路径。保留现有目录 $dest"}
if ($dest.Contains(';')) {throw '项目路径中不能含分号。'}
if ($item.PSIsContainer -and $dest.StartsWith($Base.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw '请在旧工作包以外选择新路径。'}
for($dir=[IO.Directory]::GetParent($dest);$null -ne $dir;$dir=$dir.Parent) {
    if ([IO.File]::Exists([IO.Path]::Combine($dir.FullName,'beyond_pkg_version'))) {throw '请在游戏安装目录以外选择新路径。'}
}
if($item.PSIsContainer){
    $baseList=Join-Path $Base '文件清单.json'
    if (![IO.File]::Exists($baseList)) {throw '目录中找不到 v1.12.0 发行文件清单。'}
    $expectedManifest=Read-UpgradeHash $baseList
    if ($expectedManifest -notin $baseManifests.Values) {throw '目录清单不匹配。请使用 v1.12.0 官方仓库的 Windows x64 发行包。'}
    Assert-ReleaseFile (Join-Path $Base 'release.json') $expectedRelease
}else{
    Write-Output '正在核对 v1.12.0 ZIP…'
    $zipHash=Read-UpgradeHash $Base
    if (!$baseManifests.ContainsKey($zipHash)) {throw 'ZIP 校验失败。请使用 v1.12.0 官方仓库的 Windows x64 发行包。'}
    $expectedManifest=$baseManifests[$zipHash]
}
$stage=$dest+'.tmp-'+[guid]::NewGuid().ToString('N').Substring(0,8)
if(Test-Path -LiteralPath $stage){throw '临时目录冲突，请重试。'}
[void][IO.Directory]::CreateDirectory($stage)
try {
    if($item.PSIsContainer){$inputDir=$Base}
    else{
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($Base,$stage)
        $inputDir=Join-Path $stage $baseName
    }
    Assert-ReleaseFile (Join-Path $inputDir '文件清单.json') $expectedManifest
    Assert-ReleaseFile (Join-Path $inputDir 'release.json') $expectedRelease
    $hashes=Read-UpgradeList (Join-Path $inputDir '文件清单.json')
    $release=Get-Content -LiteralPath (Join-Path $inputDir 'release.json') -Encoding UTF8 -Raw|ConvertFrom-Json
    if ($release.wpfVersion -ne $version -or $release.version -ne '1.12.0'){throw '发行包版本不匹配。'}
    $out=if($item.PSIsContainer){$stage}else{$inputDir}
    Write-Output "正在准备并校验 $($hashes.Count) 个发行文件…"
    foreach ($n in @($hashes.Keys)){
        if($n -eq 'release.json' -or $updated.Contains($n)){continue}
        $from=Relative-UpgradeFile $inputDir $n
        $to=Relative-UpgradeFile $out $n
        if($item.PSIsContainer){Copy-UpgradeFile $from $to $hashes[$n]}
        else{Assert-ReleaseFile $to $hashes[$n]}
    }
    foreach ($n in $updated.Keys){
        $to=Relative-UpgradeFile $out $n
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
        [IO.File]::Copy((Relative-UpgradeFile $patch $n),$to,$true)
        Assert-ReleaseFile $to $updated[$n]
        $hashes[$n]=$updated[$n]
    }
    $release |Add-Member -NotePropertyName 'onlineRevision' -NotePropertyValue 'r2'
    $release |Add-Member -NotePropertyName 'onlineStart' -NotePropertyValue '启动在线编辑器.cmd'
    $release |Add-Member -NotePropertyName 'baseCommit' -NotePropertyValue $release.commit
    $release.psobject.Properties.Remove('commit')
    $release.psobject.Properties.Remove('tag')
    $utf8=[Text.UTF8Encoding]::new($false)
    $file=Join-Path $out 'release.json'
    [IO.File]::WriteAllText($file,($release|ConvertTo-Json -Depth 6),$utf8)
    $hashes['release.json']=Read-UpgradeHash $file
    [IO.File]::WriteAllText((Join-Path $out '文件清单.json'),([ordered]@{version='1.12.0';sha256=$hashes}|ConvertTo-Json -Depth 6),$utf8)
    $sourceCheck=[IO.Path]::GetFullPath($out)
    $targetCheck=[IO.Path]::GetFullPath($dest)
    if (($sourceCheck -ne $stage -and $sourceCheck -ne (Join-Path $stage $baseName)) -or
        ($targetCheck -ne $dest) -or (Test-Path -LiteralPath $targetCheck)) {throw '目录发生变化，停止升级。'}
    [IO.Directory]::Move($sourceCheck,$targetCheck)
    if($out -ne $stage -and ![IO.Directory]::EnumerateFileSystemEntries($stage).GetEnumerator().MoveNext()){[IO.Directory]::Delete($stage,$false)}
} catch {
    Write-Warning "未覆盖旧包。中间文件留在 $stage"
    throw
}
Write-Output "已创建增强版目录 $dest"
if (!$PrepareOnly) {
    # Run the original entry points with their normal script-level settings.
    Set-StrictMode -Off
    $deploy=Join-Path $dest '部署.ps1'
    if ($GameRoot) {& $deploy -GameRoot $GameRoot -SkipBuild -Verify} else {& $deploy -SkipBuild -Verify}
    if ($LASTEXITCODE -ne 0){throw '本机部署未完成。可在新目录重新运行首次部署.cmd。'}
    & (Join-Path $dest '启动在线编辑器.ps1') -Mode Check -GameRoot $GameRoot
    Write-Output '已完成。下次从新目录启动在线编辑器.cmd，离线仍用启动编辑器.cmd。'
}else{Write-Output '未执行部署。首次使用前请运行新目录中的首次部署.cmd。'}
