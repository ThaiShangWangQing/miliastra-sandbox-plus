[CmdletBinding()]
param([ValidateSet('Codex','Claude','VSCode')][string]$Client='Codex')
$ErrorActionPreference='Stop'
$python=(Get-Item -LiteralPath (Join-Path $PSScriptRoot '运行环境\Python\python.exe')).FullName
$server=(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'TCP平台\MCP\server.py')).FullName
$entry=[ordered]@{command=$python;args=@('-I','-X','utf8','-B',$server)}
if ($Client -eq 'Codex') {
    '[mcp_servers.beyond-offline-editor]'
    'command = '+(ConvertTo-Json $python -Compress)
    'args = '+(ConvertTo-Json -InputObject $entry.args -Compress)
} elseif ($Client -eq 'VSCode') {
    @{servers=@{'beyond-offline-editor'=$entry}} | ConvertTo-Json -Depth 5
} else {
    @{mcpServers=@{'beyond-offline-editor'=$entry}} | ConvertTo-Json -Depth 5
}
