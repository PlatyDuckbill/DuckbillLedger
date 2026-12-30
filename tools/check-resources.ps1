#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PluginPath,
    [string]$DalamudPath = $env:DALAMUD_HOME,
    [switch]$CheckPackage
)
$ErrorActionPreference = 'Stop'
$ledgerCheckRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sourceDirectory = Join-Path $ledgerCheckRoot 'src/DuckbillLedger.Plugin/Localization'
$source = Get-Content -LiteralPath (Join-Path $sourceDirectory 'UiText.cs') -Raw
$block = [regex]::Match($source, '(?s)internal enum TextKey\s*\{([^}]+)\}')
if (-not $block.Success) { throw 'TextKey enum was not found.' }
$keys = @([regex]::Matches($block.Groups[1].Value, '\b[A-Za-z][A-Za-z0-9_]*\b') | ForEach-Object Value)
if ($keys.Count -eq 0 -or @($keys | Sort-Object -Unique).Count -ne $keys.Count) {
    throw 'TextKey must contain unique keys.'
}

function Read-Resx([string]$Path) {
    $document = [xml](Get-Content -LiteralPath $Path -Raw)
    $values = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $document.root.data) {
        if (-not $values.TryAdd([string]$entry.name, [string]$entry.value)) { throw "Duplicate resource: $($entry.name)" }
    }
    return $values
}
function Assert-Keys($Values, [string]$Label) {
    if ($Values.Count -ne $keys.Count) { throw "Unexpected resource count: $Label" }
    foreach ($key in $keys) {
        if (-not $Values.ContainsKey($key) -or [string]::IsNullOrWhiteSpace($Values[$key])) {
            throw "Missing/empty resource: $Label/$key"
        }
    }
}

$english = Read-Resx (Join-Path $sourceDirectory 'Strings.resx')
$korean = Read-Resx (Join-Path $sourceDirectory 'Strings.ko.resx')
Assert-Keys $english 'source/en'
Assert-Keys $korean 'source/ko'
if (-not $DalamudPath) { $DalamudPath = Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev' }
Add-Type -Path (Join-Path $DalamudPath 'Mono.Cecil.dll')

function Assert-Embedded([string]$AssemblyPath, [string]$ResourceName, $Expected) {
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly([IO.Path]::GetFullPath($AssemblyPath))
    try {
        $resource = @($assembly.MainModule.Resources | Where-Object Name -EQ $ResourceName)
        if ($resource.Count -ne 1) { throw "Expected one embedded resource: $ResourceName" }
        $reader = [Resources.ResourceReader]::new($resource[0].GetResourceStream())
        try {
            $actual = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
            foreach ($entry in $reader) { $actual.Add([string]$entry.Key, [string]$entry.Value) }
            Assert-Keys $actual $ResourceName
            foreach ($key in $keys) {
                if ($actual[$key] -cne $Expected[$key]) { throw "Embedded resource differs: $ResourceName/$key" }
            }
        } finally { $reader.Dispose() }
    } finally { $assembly.Dispose() }
}

$pluginDirectory = Split-Path -Parent ([IO.Path]::GetFullPath($PluginPath))
Assert-Embedded $PluginPath 'DuckbillLedger.Plugin.Localization.Strings.resources' $english
Assert-Embedded (Join-Path $pluginDirectory 'ko/DuckbillLedger.resources.dll') 'DuckbillLedger.Plugin.Localization.Strings.ko.resources' $korean

foreach ($name in @('DuckbillLedger.Core','DuckbillLedger.Infrastructure')) {
    $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $pluginDirectory ($name + '.dll')))
    try {
        $forbidden = @($assembly.MainModule.AssemblyReferences | Where-Object Name -Match 'Dalamud|FFXIVClientStructs|Lumina|ImGui')
        if ($forbidden.Count -ne 0) { throw "Game dependency crossed the layer boundary: $name" }
    } finally { $assembly.Dispose() }
}
$manifest = Get-Content -LiteralPath (Join-Path $pluginDirectory 'DuckbillLedger.json') -Raw | ConvertFrom-Json
if ($manifest.InternalName -ne 'DuckbillLedger' -or $manifest.DalamudApiLevel -ne 15) {
    throw 'Unexpected development manifest identity/API.'
}
if (@($manifest.Tags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -eq 0) {
    throw 'The development manifest must contain at least one nonempty tag.'
}
Write-Output "Resources: $($keys.Count) keys in English and Korean; embedded values match sources."
Write-Output 'Layer references and development manifest: PASS.'
foreach ($ledgerDependency in @('Microsoft.Data.Sqlite.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.batteries_v2.dll','SQLitePCLRaw.provider.e_sqlite3.dll','DuckbillLedger.sqlite3.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $pluginDirectory $ledgerDependency) -PathType Leaf)) {
        throw "Missing ledger runtime dependency: $ledgerDependency"
    }
}
$ledgerNugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$ledgerNativeSource = Join-Path $ledgerNugetRoot 'sqlite/3.53.4/runtimes/win-x64/native/e_sqlite3.dll'
if ((Get-FileHash -LiteralPath $ledgerNativeSource).Hash -cne (Get-FileHash -LiteralPath (Join-Path $pluginDirectory 'DuckbillLedger.sqlite3.dll')).Hash) {
    throw 'Packaged ledger native library differs from the locked SQLite 3.53.4 dependency.'
}
Write-Output 'Managed SQLite dependencies and product-specific native library: PASS.'
if ($CheckPackage) {
    $ledgerZipPath = Join-Path $pluginDirectory 'DuckbillLedger/latest.zip'
    $ledgerZip = [IO.Compression.ZipFile]::OpenRead($ledgerZipPath)
    try {
        $ledgerRequired = @('DuckbillLedger.dll','DuckbillLedger.Core.dll','DuckbillLedger.Infrastructure.dll',
            'DuckbillLedger.deps.json','DuckbillLedger.json','ko/DuckbillLedger.resources.dll',
            'Microsoft.Data.Sqlite.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.batteries_v2.dll',
            'SQLitePCLRaw.provider.e_sqlite3.dll','DuckbillLedger.sqlite3.dll')
        foreach ($ledgerRequiredFile in $ledgerRequired) {
            $ledgerEntry = @($ledgerZip.Entries | Where-Object { $_.FullName.Replace('\','/') -ceq $ledgerRequiredFile })
            if ($ledgerEntry.Count -ne 1) { throw "Missing/duplicate packaged dependency: $ledgerRequiredFile" }
            $ledgerEntryStream = $ledgerEntry[0].Open()
            try { $ledgerEntryHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($ledgerEntryStream)) }
            finally { $ledgerEntryStream.Dispose() }
            if ($ledgerEntryHash -cne (Get-FileHash -LiteralPath (Join-Path $pluginDirectory $ledgerRequiredFile)).Hash) {
                throw "Packaged dependency differs from the current build: $ledgerRequiredFile"
            }
        }
    } finally { $ledgerZip.Dispose() }
    Write-Output 'Release ZIP: 11 required runtime files match current build bytes.'
}
