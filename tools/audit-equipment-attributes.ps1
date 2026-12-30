param(
    [string]$KrPath = (Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev'),
    [string]$GlobalPath = (Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '../.cache/equipment-attribute-runtime.json')
)
$ErrorActionPreference = 'Stop'
# Static metadata/IL only. Never instantiate or execute game/Dalamud objects.
Add-Type -Path (Join-Path $KrPath 'Mono.Cecil.dll')
$ledgerEquipmentAudit = foreach ($ledgerRuntime in @(@{Name='KR';Path=$KrPath}, @{Name='Global';Path=$GlobalPath})) {
    foreach ($ledgerModule in @(
        @{Dll='Dalamud.dll';Types=@('Dalamud.Plugin.Services.IGameInventory','Dalamud.Game.Inventory.GameInventoryItem')},
        @{Dll='FFXIVClientStructs.dll';Types=@('FFXIVClientStructs.FFXIV.Client.Game.InventoryItem','FFXIVClientStructs.FFXIV.Client.Game.InventoryContainer')}
        @{Dll='Lumina.Excel.dll';Types=@('Lumina.Excel.Sheets.Item','Lumina.Excel.Sheets.Materia','Lumina.Excel.Sheets.Stain')}
    )) {
        $ledgerAssembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $ledgerRuntime.Path $ledgerModule.Dll))
        try {
            $ledgerEquipmentTypes = foreach($ledgerName in $ledgerModule.Types) {
                $ledgerType = $ledgerAssembly.MainModule.Types | Where-Object FullName -EQ $ledgerName
                if (-not $ledgerType) { throw "Missing type: $ledgerName" }
                $ledgerEquipmentMethods = foreach($ledgerMethod in $ledgerType.Methods) {
                    if ($ledgerMethod.Name -notmatch 'Materia|Stain|Glamour|GetInventoryItems|EquipSlotCategory|DyeCount|get_Item$|get_RowId$') { continue }
                    [pscustomobject]@{Signature=$ledgerMethod.FullName;Public=$ledgerMethod.IsPublic;Body=if($ledgerMethod.HasBody){@($ledgerMethod.Body.Instructions | ForEach-Object ToString)}else{@()}}
                }
                [pscustomobject]@{Name=$ledgerName;Methods=@($ledgerEquipmentMethods);Fields=@($ledgerType.Fields | Where-Object Name -Match 'Materia|materia|Stain|stain|Glamour|IsSymbolic|Container|Slot|Quantity|ItemId|Flags|Size|Loaded' | ForEach-Object { [pscustomobject]@{Name=$_.Name;Type=$_.FieldType.FullName;Public=$_.IsPublic} })}
            }
            [pscustomobject]@{Runtime=$ledgerRuntime.Name;Assembly=$ledgerAssembly.Name.FullName;Mvid=$ledgerAssembly.MainModule.Mvid;Types=@($ledgerEquipmentTypes)}
        } finally { $ledgerAssembly.Dispose() }
    }
}
$ledgerEquipmentJson = $ledgerEquipmentAudit | ConvertTo-Json -Depth 12
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputPath)))
[IO.File]::WriteAllText([IO.Path]::GetFullPath($OutputPath),$ledgerEquipmentJson)
$ledgerEquipmentAudit | ForEach-Object {
    [pscustomobject]@{Runtime=$_.Runtime;Assembly=$_.Assembly;Mvid=$_.Mvid;Types=$_.Types.Count;RelevantMethods=($_.Types.Methods|Measure-Object).Count}
} | Format-Table -AutoSize
