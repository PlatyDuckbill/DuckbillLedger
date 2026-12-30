#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$DalamudPath = $env:DALAMUD_HOME,
    [string]$ArtifactsPath
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'enter-dev.ps1') -DalamudPath $DalamudPath
$ledgerBuildRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location -LiteralPath $ledgerBuildRoot
try {
    $ledgerBuildArguments = @()
    $ledgerPluginDirectory = Join-Path $ledgerBuildRoot "src/DuckbillLedger.Plugin/bin/$Configuration"
    if ($ArtifactsPath) {
        $ledgerArtifacts = [IO.Path]::GetFullPath($ArtifactsPath, $ledgerBuildRoot)
        $ledgerBuildArguments = @('--artifacts-path', $ledgerArtifacts, "-p:DalamudLibPath=$env:DALAMUD_HOME")
        $ledgerPluginDirectory = Join-Path $ledgerArtifacts "bin/DuckbillLedger.Plugin/$($Configuration.ToLowerInvariant())"
    }
    & dotnet restore DuckbillLedger.slnx --locked-mode @ledgerBuildArguments
    if ($LASTEXITCODE -ne 0) { throw "Locked restore failed ($LASTEXITCODE)." }
    & dotnet build DuckbillLedger.slnx --no-restore -c $Configuration @ledgerBuildArguments
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
    & (Join-Path $ledgerBuildRoot 'tools/check-resources.ps1') -PluginPath (Join-Path $ledgerPluginDirectory 'DuckbillLedger.dll') -DalamudPath $env:DALAMUD_HOME -CheckPackage:($Configuration -eq 'Release')
} finally { Pop-Location }
