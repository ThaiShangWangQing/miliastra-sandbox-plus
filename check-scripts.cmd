@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
set "MSP_ROOT=%~dp0"
set "MSP_CHECK=0"
set "MSP_SCRIPTS=部署.ps1=e5f11855fa94b83b6e7d87f0abad802f6560aa1cd12e3dd99f871a21f6f52d46;start.ps1=ce558ef73e8d680693653b3f0e79f9fbf092c0b268299a32796384347761461b;启动在线编辑器.ps1=155c90fd9c15c3eadb51570b437a8c3596e2a3d1fac70886a7dfda6f4bff63c2;生成MCP配置.ps1=a804d921c94f44c60d5d0b32d3e8e6a67b65a75122e1cfeef61d664322aeb70e;TCP平台/环境.ps1=a58ffa898832a21758cd257a0ad9394777d944ddf8351174190e0b19e636a4b3;TCP平台/在线会话.ps1=967c975c4a5487b12585d7d2dd10851e7e87fa90a7916857e327c54eeed158d5;TCP平台/原生路径还原-CSharp/启动离线编辑器.ps1=9b5d9b6f6561063c6e642ce9b8f45919b0d3d6c4a4369ea2349d41909a9f50e6;TCP平台/MCP/启动MCP.ps1=3128579bf5aa11b122f9423e4ea26b12add6b782f78eb90ae66ba1155ff41d10;TCP平台/MCP/安装MCP.ps1=7375476e646a8f15856b18871a91063fb573e19ca3799dfa3e91b7adf7f6c179"
set "MSP_LEGACY=工具/在线升级/升级在线版.ps1=b2a05625c6c84fbc948cffbe4515c9afa7fc2abee444ea52190363a0a39025d6"
if /i "%~1"=="--check" set "MSP_CHECK=1"
if /i "%~1"=="--legacy" set "MSP_SCRIPTS=%MSP_LEGACY%"
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS%" (
    echo 找不到系统 Windows PowerShell 5.1。 1>&2
    exit /b 5
)
rem Only inspect fixed project scripts. No downloaded PowerShell code runs in this step.
"%PS%" -NoLogo -NoProfile -Command ^
 "$ErrorActionPreference='Stop';" ^
 "if($ExecutionContext.SessionState.LanguageMode -ne 'FullLanguage'){Write-Error -ErrorAction Continue '当前 PowerShell 语言模式受限，请联系设备管理员。'; exit 4};" ^
 "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);" ^
 "try {" ^
 "  $policy=Get-ExecutionPolicy -List | Where-Object { $_.ExecutionPolicy -ne 'Undefined' } | Select-Object -First 1;" ^
 "  if($policy.ExecutionPolicy -in 'AllSigned','Restricted'){" ^
 "    [Console]::Error.WriteLine(('当前策略 {0}={1} 限制未签名脚本。请按设备管理要求处理，程序不会修改执行策略。' -f $policy.Scope,$policy.ExecutionPolicy)); exit 4" ^
 "  };" ^
 "  $root=$env:MSP_ROOT; $marked=@(); $utf8=[Text.UTF8Encoding]::new($false,$true);" ^
 "  if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($root)).DriveType -eq 'Network'){throw '请解压到本机磁盘后再启动。'};" ^
 "  function VerifyFile($path,$expected) {" ^
 "    $data=$utf8.GetString([IO.File]::ReadAllBytes($path)).Replace(([string][char]13+[char]10),[string][char]10);" ^
 "    $sha=[Security.Cryptography.SHA256]::Create();" ^
 "    try { $actual=[BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($data))).Replace('-','') } finally { $sha.Dispose() };" ^
 "    if($actual -ne $expected){throw ('脚本 SHA-256 与发行内容不符，已停止。请重新完整解压。文件 '+$path)}" ^
 "  };" ^
 "  foreach($entry in $env:MSP_SCRIPTS.Split(';')){" ^
 "    $name,$expected=$entry.Split('='); $path=$root;" ^
 "    foreach($part in $name.Split('/')){" ^
 "      $path=[IO.Path]::Combine($path,$part);" ^
 "      if([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint){throw ('脚本路径包含重解析点 '+$path)}" ^
 "    };" ^
 "    $stream=Get-Item -LiteralPath $path -Stream Zone.Identifier -ErrorAction SilentlyContinue;" ^
 "    if(!$stream){continue};" ^
 "    $zone=Get-Content -LiteralPath $path -Stream Zone.Identifier -Raw;" ^
 "    if($zone -notmatch '(?im)^\s*ZoneId\s*=\s*(\d+)\s*$'){throw ('无法识别下载标记 '+$name)};" ^
 "    if([int]$Matches[1] -lt 3){continue};" ^
 "    VerifyFile $path $expected; $marked+=@{path=$path;hash=$expected}" ^
 "  };" ^
 "  if(!$marked.Count){exit 0};" ^
 "  [Console]::Error.WriteLine('以下脚本带有下载标记，内容已与项目脚本清单核对。');" ^
 "  foreach($f in $marked){[Console]::Error.WriteLine($f.path)};" ^
 "  if($env:MSP_CHECK -eq '1'){[Console]::Error.WriteLine('请先从项目根目录运行 首次部署.cmd 核对来源。');exit 3};" ^
 "  [Console]::Error.WriteLine('请确认来源可信。完整包需核对 GitHub 发布页的 ZIP SHA-256，源码需核对对应提交。脚本清单不能代替签名。');" ^
 "  [Console]::Error.Write('仅解除上列脚本的下载标记并继续？输入 Y 确认，其他输入取消 [y/N] ');" ^
 "  if([Console]::ReadLine() -ne 'Y'){[Console]::Error.WriteLine('已取消，下载标记未更改。');exit 3};" ^
 "  foreach($f in $marked){VerifyFile $f.path $f.hash};" ^
 "  foreach($f in $marked){" ^
 "    Unblock-File -LiteralPath $f.path;" ^
 "    if(Get-Item -LiteralPath $f.path -Stream Zone.Identifier -ErrorAction SilentlyContinue){throw ('解除标记失败 '+$f.path)}" ^
 "  }; exit 0" ^
 "} catch { [Console]::Error.WriteLine($_.Exception.Message);exit 5 }"
exit /b %errorlevel%
