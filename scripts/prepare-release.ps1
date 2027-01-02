#Requires -Version 7.4
# Turns a finished Release build into the three files a GitHub release needs:
# DuckbillLedger-<version>.zip, its .sha256 and release.json. Uploads nothing and changes nothing else.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [string]$OutputDirectory,
    # Older Dalamud installations refuse a plugin that was built against a newer Dalamud.dll.
    [version]$OldestDalamud = '15.0.3.6'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ledgerRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ledgerBuild = [IO.Path]::GetFullPath($BuildDirectory, $ledgerRoot)
$ledgerRepo = 'https://github.com/PlatyDuckbill/DuckbillLedger'

# Everything that ships. A new dependency must be added here and in THIRD-PARTY-NOTICES.txt.
$ledgerFiles = @('DuckbillLedger.dll','DuckbillLedger.Core.dll','DuckbillLedger.Core.pdb','DuckbillLedger.Infrastructure.dll',
    'DuckbillLedger.Infrastructure.pdb','DuckbillLedger.deps.json','DuckbillLedger.json','ko/DuckbillLedger.resources.dll',
    'Microsoft.Data.Sqlite.dll','SQLitePCLRaw.core.dll','SQLitePCLRaw.batteries_v2.dll','SQLitePCLRaw.provider.e_sqlite3.dll',
    'DuckbillLedger.sqlite3.dll','images/icon.png','LICENSE.txt','THIRD-PARTY-NOTICES.txt') | Sort-Object
# The DuckbillLedger folder is the SDK's own package.
$ledgerBuilt = @(Get-ChildItem -LiteralPath $ledgerBuild -Recurse -File |
    ForEach-Object { [IO.Path]::GetRelativePath($ledgerBuild, $_.FullName).Replace('\','/') } |
    Where-Object { -not $_.StartsWith('DuckbillLedger/') } | Sort-Object)
$ledgerDifference = @(Compare-Object $ledgerFiles $ledgerBuilt | ForEach-Object {
    ($_.SideIndicator -eq '<=' ? 'missing: ' : 'unexpected: ') + $_.InputObject })
if ($ledgerDifference.Count) { throw "Build files differ from the release list. $($ledgerDifference -join '; ')" }

$ledgerManifest = Get-Content -LiteralPath (Join-Path $ledgerBuild 'DuckbillLedger.json') -Raw | ConvertFrom-Json -AsHashtable
$ledgerVersion = [string]$ledgerManifest.AssemblyVersion
if ($ledgerVersion -notmatch '^\d+\.\d+\.\d+\.\d+$' -or $ledgerManifest.InternalName -cne 'DuckbillLedger' -or
    $ledgerManifest.DalamudApiLevel -ne 15 -or $ledgerManifest.RepoUrl -cne $ledgerRepo) { throw 'Unexpected manifest identity.' }
if ($ledgerManifest.IconUrl -cne "https://raw.githubusercontent.com/PlatyDuckbill/DuckbillLedger/v$ledgerVersion/assets/duckbillledger-icon.png") {
    throw 'The icon address must use the tag of this version.' }
if ([Reflection.AssemblyName]::GetAssemblyName((Join-Path $ledgerBuild 'DuckbillLedger.dll')).Version.ToString() -cne $ledgerVersion) {
    throw 'The manifest and the DLL have different versions.' }
$ledgerImage = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead((Join-Path $ledgerBuild 'DuckbillLedger.dll')))
try {
    $ledgerReader = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($ledgerImage)
    $ledgerNeeds = foreach ($ledgerHandle in $ledgerReader.AssemblyReferences) {
        $ledgerReference = $ledgerReader.GetAssemblyReference($ledgerHandle)
        if ($ledgerReader.GetString($ledgerReference.Name) -ceq 'Dalamud') { $ledgerReference.Version } }
} finally { $ledgerImage.Dispose() }
if ($ledgerNeeds -gt $OldestDalamud) { throw "This build needs Dalamud $ledgerNeeds. Build it against $OldestDalamud (docs/BETA-RELEASE.md)." }
if (-not (Get-Content -LiteralPath (Join-Path $ledgerRoot 'CHANGELOG.md') -Raw).Contains("## $ledgerVersion ")) {
    throw "CHANGELOG.md has no entry for $ledgerVersion." }
# The window inside the plugin must start with this version, under the same title and with its day.
$ledgerNote = @(Get-Content -LiteralPath (Join-Path $ledgerRoot 'src/DuckbillLedger.Plugin/ReleaseHistory.json') -Raw | ConvertFrom-Json)[0]
if ($ledgerNote.Version -cne $ledgerVersion -or -not $ledgerNote.Date) { throw "ReleaseHistory.json must start with $ledgerVersion and its date." }
if (-not (Get-Content -LiteralPath (Join-Path $ledgerRoot 'CHANGELOG.md') -Raw).Contains("## $ledgerVersion · $($ledgerNote.TitleKorean)")) {
    throw "CHANGELOG.md and ReleaseHistory.json have different titles for $ledgerVersion." }

# The build PC's folder and user name must not be published. The main DLL keeps its source list compressed.
$ledgerPrivate = @($env:USERNAME, $ledgerRoot, $ledgerRoot.Replace('\','/')) | Where-Object { $_ }
foreach ($ledgerFile in $ledgerFiles) {
    $ledgerBytes = [IO.File]::ReadAllBytes((Join-Path $ledgerBuild $ledgerFile))
    $ledgerTexts = @([Text.Encoding]::Latin1.GetString($ledgerBytes), [Text.Encoding]::Unicode.GetString($ledgerBytes), [Text.Encoding]::UTF8.GetString($ledgerBytes))
    if ($ledgerFile -like 'DuckbillLedger*.dll' -and $ledgerFile -notlike '*sqlite3*') {
        $ledgerImage = [Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($ledgerBytes))
        try {
            foreach ($ledgerEntry in $ledgerImage.ReadDebugDirectory() | Where-Object Type -EQ 'EmbeddedPortablePdb') {
                $ledgerSymbols = $ledgerImage.ReadEmbeddedPortablePdbDebugDirectoryData($ledgerEntry)
                try {
                    $ledgerReader = $ledgerSymbols.GetMetadataReader()
                    $ledgerTexts += foreach ($ledgerDocument in $ledgerReader.Documents) { $ledgerReader.GetString($ledgerReader.GetDocument($ledgerDocument).Name) }
                } finally { $ledgerSymbols.Dispose() }
            }
        } finally { $ledgerImage.Dispose() }
    }
    foreach ($ledgerText in $ledgerTexts) { foreach ($ledgerWord in $ledgerPrivate) {
        if ($ledgerText.Contains($ledgerWord, [StringComparison]::OrdinalIgnoreCase)) { throw "A name or folder of this PC is inside $ledgerFile." } } }
}

if (-not $OutputDirectory) { $OutputDirectory = "artifacts/public/$ledgerVersion-$(Get-Date -Format yyyyMMdd-HHmmss)" }
$ledgerOutput = [IO.Path]::GetFullPath($OutputDirectory, $ledgerRoot)
if (Test-Path -LiteralPath $ledgerOutput) { throw "Never overwrite a prepared release: $ledgerOutput" }
[void](New-Item -ItemType Directory -Path $ledgerOutput)
$ledgerName = "DuckbillLedger-$ledgerVersion.zip"
$ledgerZipPath = Join-Path $ledgerOutput $ledgerName
$ledgerZip = [IO.Compression.ZipFile]::Open($ledgerZipPath, 'Create')
try {
    foreach ($ledgerFile in $ledgerFiles) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($ledgerZip, (Join-Path $ledgerBuild $ledgerFile), $ledgerFile, 'Optimal')
    }
} finally { $ledgerZip.Dispose() }
$ledgerZip = [IO.Compression.ZipFile]::OpenRead($ledgerZipPath)
try {
    if ($ledgerZip.Entries.Count -ne $ledgerFiles.Count) { throw 'Unexpected ZIP contents.' }
    foreach ($ledgerFile in $ledgerFiles) {
        $ledgerStream = $ledgerZip.GetEntry($ledgerFile).Open()
        try { $ledgerHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($ledgerStream)) } finally { $ledgerStream.Dispose() }
        if ($ledgerHash -cne (Get-FileHash -LiteralPath (Join-Path $ledgerBuild $ledgerFile)).Hash) { throw "ZIP content differs: $ledgerFile" }
    }
    $ledgerSize = ($ledgerZip.Entries | Measure-Object Length -Sum).Sum
} finally { $ledgerZip.Dispose() }

$ledgerZipHash = (Get-FileHash -LiteralPath $ledgerZipPath).Hash.ToLowerInvariant()
$ledgerUrl = "$ledgerRepo/releases/download/v$ledgerVersion/$ledgerName"
$ledgerManifest.DownloadLinkInstall = $ledgerUrl
$ledgerManifest.DownloadLinkUpdate = $ledgerUrl
$ledgerManifest.LastUpdate = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$ledgerManifest.IsHide = $false
$ledgerManifest.IsTestingExclusive = $false
$ledgerUtf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText("$ledgerZipPath.sha256", "$ledgerZipHash  $ledgerName`n", $ledgerUtf8)
[IO.File]::WriteAllText((Join-Path $ledgerOutput 'release.json'), ($ledgerManifest | ConvertTo-Json -Depth 20).Replace("`r`n","`n") + "`n", $ledgerUtf8)
"Prepared $ledgerZipPath ($($ledgerFiles.Count) files, $ledgerSize bytes, ZIP $((Get-Item -LiteralPath $ledgerZipPath).Length) bytes, SHA-256 $ledgerZipHash). Nothing has been published."
