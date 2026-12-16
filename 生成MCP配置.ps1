[CmdletBinding()]
param([ValidateSet('Codex','Claude','VSCode')][string]$Client='Codex',[string]$Python,[switch]$Online)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'TCP平台\环境.ps1')
$python=(Resolve-BeyondPython -Preferred $Python)
if(!$python){throw '未找到 Python 3.10+：请先运行 部署.ps1，或安装 Python 后重试，或用 -Python 指定解释器。'}
$service=if($Online){'beyond-online-editor'}else{'beyond-offline-editor'}
$filename=if($Online){'online_mcp.py'}else{'server.py'}
$server=(Get-Item -LiteralPath (Join-Path $PSScriptRoot ("TCP平台\MCP\"+$filename))).FullName
$entry=[ordered]@{command=$python;args=@('-I','-X','utf8','-B',$server)}
if ($Client -eq 'Codex') {
    ('[mcp_servers.'+$service+']')
    'command = '+(ConvertTo-Json $python -Compress)
    'args = '+(ConvertTo-Json -InputObject $entry.args -Compress)
} elseif ($Client -eq 'VSCode') {
    @{servers=@{$service=$entry}} | ConvertTo-Json -Depth 5
} else {
    @{mcpServers=@{$service=$entry}} | ConvertTo-Json -Depth 5
}
