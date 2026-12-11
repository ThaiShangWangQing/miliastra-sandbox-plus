[CmdletBinding()]
param([string]$LevelFile,[string]$Uid,[ValidateRange(1,65535)][int]$Port=14893,[string]$LevelId,[switch]$ListLevels,[switch]$Example)
$ErrorActionPreference='Stop'
$launch=Join-Path $PSScriptRoot 'TCP平台\原生路径还原-CSharp\启动离线编辑器.ps1'
& $launch @PSBoundParameters
