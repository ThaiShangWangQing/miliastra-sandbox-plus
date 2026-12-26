[CmdletBinding()]
param([string]$LevelFile,[string]$Uid,[ValidateRange(0,65535)][int]$Port=0,[string]$LevelId,[switch]$ListLevels,[switch]$Example,[ValidateRange(1,2147483647)][int]$AfterEditorPid)
$ErrorActionPreference='Stop'
$launch=Join-Path $PSScriptRoot 'TCP平台\原生路径还原-CSharp\启动离线编辑器.ps1'
& $launch @PSBoundParameters
