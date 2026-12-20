[CmdletBinding()]
param([ValidateSet('stdio','http')][string]$Transport='stdio',[ValidateRange(1,65535)][int]$Port=8765)
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot -Parent) '环境.ps1')
$portable = Join-Path (Get-BeyondBundle) '运行环境\Python\python.exe'
$venv = Join-Path $env:LOCALAPPDATA 'BeyondEditorMCP\python-v1\Scripts\python.exe'
if (Test-Path -LiteralPath $portable) { $interpreter = (Get-Item -LiteralPath $portable).FullName }
elseif (Test-Path -LiteralPath $venv) { $interpreter = (Get-Item -LiteralPath $venv).FullName }
else { $interpreter = Resolve-BeyondPython }
if (!$interpreter) { throw '未找到 MCP 运行环境：请先运行 安装MCP.ps1，或部署时加 -InstallMcp。' }
& $interpreter -B -X utf8 (Join-Path $PSScriptRoot 'server.py') --transport $Transport --port $Port
exit $LASTEXITCODE
