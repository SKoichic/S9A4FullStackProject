#requires -Version 7.2
param(
    [Parameter(Mandatory)][string]$Intermediate,
    [Parameter(Mandatory)][string]$Output,
    [string]$Tool
)
# 兼容原版目录的脚本名，不再维护第二份合并器构建逻辑。
& (Join-Path $PSScriptRoot 'BuildMerger.ps1') @PSBoundParameters
