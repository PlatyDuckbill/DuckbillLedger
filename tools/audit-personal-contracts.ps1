param([string]$OutputPath = '.cache/personal-contracts.json')
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev/Mono.Cecil.dll')
$ledgerPersonalRows = foreach ($ledgerRuntime in @(@{Name='KR';Path=(Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev')},@{Name='Global';Path=(Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev')})) {
    foreach ($ledgerDll in @('Dalamud.dll','FFXIVClientStructs.dll')) {
        $ledgerAssembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $ledgerRuntime.Path $ledgerDll))
        try {
            foreach ($ledgerType in $ledgerAssembly.MainModule.Types | Where-Object { $_.FullName -match 'InventoryBuddy|Cabinet|CurrencyManager|MirageManager|PrismBox|AgentMirage|Agent.*Mail|StdVector`1$|UIState$|GameInventoryType$|InventoryItemMovedArgs$|InventoryItemRemovedArgs$|InventoryEventArgs$|IUnlockState$' }) {
                [pscustomobject]@{Runtime=$ledgerRuntime.Name;Assembly=$ledgerAssembly.Name.FullName;Mvid=$ledgerAssembly.MainModule.Mvid;Type=$ledgerType.FullName;
                    Fields=@($ledgerType.Fields | Where-Object IsPublic | ForEach-Object { [pscustomobject]@{Name=$_.Name;Type=$_.FieldType.FullName;Constant=$_.Constant} });
                    Methods=@($ledgerType.Methods | Where-Object { $_.IsPublic -and $_.Name -notmatch '^set_|Withdraw|Store|Send|Update|Refresh' } | ForEach-Object {
                        [pscustomobject]@{Signature=$_.FullName;Body=if($_.HasBody){@($_.Body.Instructions | ForEach-Object ToString)}else{@()}}
                    })}
            }
        } finally { $ledgerAssembly.Dispose() }
    }
}
$ledgerOutput = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ledgerOutput))
$ledgerPersonalRows | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ledgerOutput -Encoding utf8
$ledgerPersonalRows | Select-Object Runtime,Type | Format-Table -AutoSize
