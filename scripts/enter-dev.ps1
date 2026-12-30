#Requires -Version 7.0
[CmdletBinding()]
param([string]$DalamudPath = $env:DALAMUD_HOME)
$ErrorActionPreference = 'Stop'
if (-not $DalamudPath) {
    $DalamudPath = Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev'
}
$required = @('Dalamud.dll','Dalamud.Bindings.ImGui.dll','Dalamud.Bindings.ImPlot.dll',
    'Dalamud.Bindings.ImGuizmo.dll','Newtonsoft.Json.dll','Lumina.dll','Lumina.Excel.dll',
    'Serilog.dll','Microsoft.Extensions.ObjectPool.dll','Mono.Cecil.dll','FFXIVClientStructs.dll','InteropGenerator.Runtime.dll')
foreach ($name in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $DalamudPath $name) -PathType Leaf)) {
        throw "Incomplete Dalamud reference directory: missing $name."
    }
}
$env:DALAMUD_HOME = (Resolve-Path -LiteralPath $DalamudPath).Path
Write-Output "DALAMUD_HOME=$env:DALAMUD_HOME"
