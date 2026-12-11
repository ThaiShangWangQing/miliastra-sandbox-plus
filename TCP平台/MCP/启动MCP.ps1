[CmdletBinding()]
param([ValidateSet('stdio','http')][string]$Transport='stdio',[ValidateRange(1,65535)][int]$Port=8765)
$ErrorActionPreference = 'Stop'
$interpreter = Join-Path $PSScriptRoot '..\..\运行环境\Python\python.exe'
if (!(Test-Path -LiteralPath $interpreter)) { $interpreter=Join-Path $env:LOCALAPPDATA 'BeyondEditorMCP/python-v1/Scripts/python.exe' }
if (!(Test-Path -LiteralPath $interpreter)) { throw '请先运行同目录中的 安装MCP.ps1' }
& $interpreter -X utf8 (Join-Path $PSScriptRoot 'server.py') --transport $Transport --port $Port
exit $LASTEXITCODE
