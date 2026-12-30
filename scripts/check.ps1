#Requires -Version 7.0
[CmdletBinding()]
param([ValidateRange(1,10000000)][int]$BenchmarkCount = 100000, [string]$ArtifactsPath)
$ErrorActionPreference = 'Stop'
$ledgerCheckRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location -LiteralPath $ledgerCheckRoot
try {
    & (Join-Path $PSScriptRoot 'build.ps1') -Configuration Debug -ArtifactsPath $ArtifactsPath
    foreach ($ledgerCheckProject in @('DuckbillLedger.Checks','DuckbillLedger.StorageChecks')) {
        $ledgerCheckPath = "tools/$ledgerCheckProject/$ledgerCheckProject.csproj"
        & dotnet restore $ledgerCheckPath --locked-mode
        if ($LASTEXITCODE -ne 0) { throw "Locked check restore failed: $ledgerCheckProject" }
        if ($ledgerCheckProject -eq 'DuckbillLedger.StorageChecks') {
            & dotnet run --project $ledgerCheckPath -c Release --no-restore -- --benchmark $BenchmarkCount
        } else {
            & dotnet run --project $ledgerCheckPath -c Release --no-restore
        }
        if ($LASTEXITCODE -ne 0) { throw "Offline checks failed: $ledgerCheckProject" }
    }
} finally { Pop-Location }
