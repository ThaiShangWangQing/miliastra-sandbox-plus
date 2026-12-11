[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$portable=Join-Path $PSScriptRoot '..\..\运行环境\Python\python.exe'
if (Test-Path -LiteralPath $portable) {
    & $portable -I -B -X utf8 -c "import mcp,editor_tools;print('MCP',len(editor_tools.TOOLS),'tools')"
    if ($LASTEXITCODE) { throw '随包 MCP 运行环境校验失败' }
    Write-Output '本目录已自带运行环境。可用根目录的 生成MCP配置.ps1 输出客户端配置。'
    return
}
$environmentPath = Join-Path $env:LOCALAPPDATA 'BeyondEditorMCP/python-v1'
$interpreter = Join-Path $environmentPath 'Scripts/python.exe'
if (!(Test-Path -LiteralPath $interpreter)) {
    python -m venv $environmentPath
    if ($LASTEXITCODE) { throw '无法创建 Python 环境' }
}
& $interpreter -m pip install -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE) { throw 'MCP 依赖安装失败' }
$project = Join-Path (Split-Path $PSScriptRoot -Parent) '原生路径还原-CSharp'
dotnet build (Join-Path $project 'NativeSession.csproj') -c Release -o (Join-Path $project 'bin/r3.20') --nologo
if ($LASTEXITCODE) { throw '离线宿主构建失败' }
$canvas=Join-Path (Split-Path $PSScriptRoot -Parent) 'WpfCanvas'
dotnet build (Join-Path $canvas 'WpfCanvas.csproj') -c Release -o (Join-Path $canvas 'bin/r1.10.1') --nologo
if ($LASTEXITCODE) { throw 'WPF 画布组件构建失败' }
Write-Host "MCP command: $interpreter"
Write-Host "MCP args: -X utf8 $(Join-Path $PSScriptRoot 'server.py')"
