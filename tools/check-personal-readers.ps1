[CmdletBinding()]
param(
    [string]$PluginPath = 'src/DuckbillLedger.Plugin/bin/Debug/DuckbillLedger.dll',
    [string]$OutputPath = '.cache/personal-readers-current.json'
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev/Mono.Cecil.dll')
function Require([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }
$ledgerSdkRows = foreach ($ledgerRuntime in @('XIVLauncherKR','XIVLauncher')) {
    $ledgerSdkPath = Join-Path $env:APPDATA "$ledgerRuntime/addon/Hooks/dev/FFXIVClientStructs.dll"
    $ledgerAssembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($ledgerSdkPath)
    try {
        $ledgerCabinet = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet')
        $ledgerUi = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.UI.UIState')
        $ledgerMirage = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.MirageManager')
        Require ($null -ne $ledgerCabinet -and $null -ne $ledgerUi -and $null -ne $ledgerMirage) 'Missing personal source public types.'
        $ledgerRequiredMethods = @(
            @{ Type=$ledgerCabinet; Name='IsCabinetLoaded'; Return='System.Boolean'; Args='' },
            @{ Type=$ledgerCabinet; Name='IsItemInCabinet'; Return='System.Boolean'; Args='System.UInt32' },
            @{ Type=$ledgerUi; Name='Instance'; Return=$ledgerUi.FullName+'*'; Args='' },
            @{ Type=$ledgerMirage; Name='Instance'; Return=$ledgerMirage.FullName+'*'; Args='' },
            @{ Type=$ledgerMirage; Name='IsSetSlotUnlocked'; Return='System.Boolean'; Args='System.UInt32,System.Int32' },
            @{ Type=$ledgerMirage; Name='get_PrismBoxItemIds'; Return='System.Span`1<System.UInt32>'; Args='' },
            @{ Type=$ledgerMirage; Name='get_PrismBoxStain0Ids'; Return='System.Span`1<System.Byte>'; Args='' },
            @{ Type=$ledgerMirage; Name='get_PrismBoxStain1Ids'; Return='System.Span`1<System.Byte>'; Args='' }
        )
        $ledgerSignatures = foreach ($ledgerRequirement in $ledgerRequiredMethods) {
            $ledgerMethod = @($ledgerRequirement.Type.Methods | Where-Object {
                $_.Name -eq $ledgerRequirement.Name -and $_.IsPublic -and $_.ReturnType.FullName -eq $ledgerRequirement.Return -and
                (($_.Parameters | ForEach-Object { $_.ParameterType.FullName }) -join ',') -eq $ledgerRequirement.Args
            })
            Require ($ledgerMethod.Count -eq 1) "Missing/ambiguous public contract: $ledgerRuntime $($ledgerRequirement.Type.FullName).$($ledgerRequirement.Name)"
            $ledgerMethod[0].FullName
        }
        Require (@($ledgerUi.Fields | Where-Object { $_.Name -eq 'Cabinet' -and $_.IsPublic -and $_.FieldType.FullName -eq $ledgerCabinet.FullName }).Count -eq 1) 'Missing player UIState.Cabinet field.'
        Require (@($ledgerMirage.Fields | Where-Object { $_.Name -eq 'PrismBoxLoaded' -and $_.IsPublic -and $_.FieldType.FullName -eq 'System.Boolean' }).Count -eq 1) 'Missing dresser loaded flag.'
        $ledgerPurchase = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.UI.Info.LastPurchasedMarketboardItem')
        Require ((($ledgerPurchase.Fields | Where-Object IsPublic | Where-Object Name -in 'ItemId','Quantity','UnitPrice','TotalTax','IsHqItem' | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'ItemId UInt32,Quantity UInt32,UnitPrice UInt32,TotalTax UInt32,IsHqItem Boolean') 'The record of the last market purchase changed.'
        $ledgerRepair = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRepair')
        Require (@($ledgerRepair.Fields | Where-Object { $_.Name -eq 'TotalRepairCost' -and $_.IsPublic -and $_.FieldType.FullName -eq 'System.Int32' }).Count -eq 1) 'The total of the repair list changed.'
        $ledgerCoffer = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure')
        Require ((($ledgerCoffer.Fields | Where-Object IsPublic | Where-Object Name -in 'State','Flags' | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'State TreasureState,Flags TreasureFlags') 'The state of a coffer changed.'
        Require (@($ledgerCoffer.Methods | Where-Object { $_.Name -eq 'get_LootableItemIds' -and $_.IsPublic -and $_.ReturnType.FullName -eq 'System.Span`1<System.UInt32>' }).Count -eq 1) 'The items of a coffer changed.'
        Require ((($ledgerCoffer.NestedTypes | Where-Object Name -eq 'TreasureState').Fields | Where-Object Name -eq 'Unopened').Constant -eq 0 -and (($ledgerCoffer.NestedTypes | Where-Object Name -eq 'TreasureFlags').Fields | Where-Object Name -eq 'Opened').Constant -eq 1) 'The states of a coffer changed.'
        Require (@($ledgerCoffer.Fields | Where-Object { $_.Name -eq 'CofferKind' -and $_.IsPublic }).Count -eq 1 -and (($ledgerCoffer.NestedTypes | Where-Object Name -eq 'TreasureKind').Fields | Where-Object Name -eq 'TreasureHunt').Constant -eq 4) 'The kind of a coffer changed.'
        $ledgerWallets = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager')
        Require (((($ledgerWallets.Methods | Where-Object { $_.IsPublic -and $_.Name -in 'HasItem','GetItemCount' } | ForEach-Object { $_.ReturnType.Name + ' ' + $_.Name + '(' + (($_.Parameters | ForEach-Object { $_.ParameterType.Name }) -join ',') + ')' }) | Sort-Object) -join ';') -eq 'Boolean HasItem(UInt32);UInt32 GetItemCount(UInt32)') 'The other currencies changed.'
        $ledgerCrescent = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.PublicContentOccultCrescent')
        $ledgerCrescentState = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.OccultCrescentState')
        Require (@($ledgerCrescent.Fields | Where-Object { $_.IsPublic -and $_.Name -eq 'StateLoaded' -and $_.FieldType.FullName -eq 'System.Boolean' }).Count -eq 1 -and (($ledgerCrescentState.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'Silver','Gold' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name } | Sort-Object) -join ',') -eq 'Gold UInt16,Silver UInt16') 'The currencies of Occult Crescent changed.'
        $ledgerHud = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentWKSHud').NestedTypes | Where-Object Name -eq 'HudInfo'
        Require ((($ledgerHud.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'State','CosmoCredits','CosmoCreditsMax','ZoneCredits','ZoneCreditsMax','ZoneCreditsItemId' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name + ' ' + $_.Offset }) -join ',') -eq 'State Byte 0,CosmoCredits Int32 8,CosmoCreditsMax Int32 12,ZoneCredits Int32 20,ZoneCreditsMax Int32 24,ZoneCreditsItemId Int32 28') 'The display of cosmic exploration changed.'
        $ledgerBozja = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.PublicContentBozja'); $ledgerBozjaState = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.BozjaState')
        Require ((($ledgerBozja.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'State','StateInitialized' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'State BozjaState,StateInitialized Boolean' -and (($ledgerBozjaState.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'CurrentExperience','NeededExperience' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'CurrentExperience UInt32,NeededExperience UInt32') 'The Bozja state changed.'
        $ledgerLost = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.UI.Agent.MycItem'); $ledgerLostBox = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMycItemBox')
        Require ((($ledgerLost.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'ActionId','Count' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'ActionId Int32,Count Int32' -and @($ledgerLostBox.Fields | Where-Object { $_.IsPublic -and $_.Name -eq 'ItemBoxData' -and $_.FieldType.Name -eq 'MycItemBoxData*' }).Count -eq 1) 'The lists of the lost actions changed.'
        $ledgerActions = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.ActionManager'); $ledgerTimer = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.RecastDetail')
        Require ((($ledgerActions.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'CastActionType','CastActionId','CastTimeElapsed','CastTimeTotal' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'CastActionType ActionType,CastActionId UInt32,CastTimeElapsed Single,CastTimeTotal Single' -and (($ledgerTimer.Fields | Where-Object { $_.IsPublic -and $_.Name -in 'IsActive','Elapsed','Total' } | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'IsActive Boolean,Elapsed Single,Total Single' -and (($ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.ActionType').Fields | Where-Object Name -eq 'Item').Constant -eq 2)) 'The cast or the timer of an item changed.'
        $ledgerEnemy = $ledgerAssembly.MainModule.GetType('FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara')
        Require ((($ledgerEnemy.Fields | Where-Object IsPublic | Where-Object Name -in 'CombatTagType','CombatTaggerId' | ForEach-Object { $_.Name + ' ' + $_.FieldType.Name }) -join ',') -eq 'CombatTagType Byte,CombatTaggerId GameObjectId') 'Who fought an enemy is read in another way.'
        $ledgerLoaded = $ledgerCabinet.Methods | Where-Object Name -eq 'IsCabinetLoaded'
        Require ($ledgerLoaded.HasBody -and @($ledgerLoaded.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ldfld' -and $_.Operand.Name -eq 'State' }).Count -eq 1 -and
            @($ledgerLoaded.Body.Instructions | Where-Object { $_.OpCode.Name -eq 'ceq' }).Count -eq 1) 'Cabinet loaded predicate changed; review managed IL.'
        @{ Runtime=$ledgerRuntime; Path=$ledgerSdkPath; Assembly=$ledgerAssembly.Name.FullName; Mvid=$ledgerAssembly.MainModule.Mvid.ToString(); Contracts=$ledgerSignatures }
    } finally { $ledgerAssembly.Dispose() }
}
$ledgerPlugin = [Mono.Cecil.AssemblyDefinition]::ReadAssembly([IO.Path]::GetFullPath($PluginPath))
try {
    $ledgerReaders = foreach ($ledgerName in @('CharacterCabinetReader','CharacterDresserReader','RetainerHoldingsReader','MarketPurchaseReader','RepairListReader','CofferReader','SaddlebagReader','EnemyReader','WalletReader','BozjaReader','ItemUseReader')) {
        $ledgerType = $ledgerPlugin.MainModule.GetType("DuckbillLedger.Plugin.Capture.$ledgerName")
        Require ($null -ne $ledgerType) "Missing personal reader $ledgerName"
        Require (@($ledgerType.Fields | Where-Object { $_.FieldType.IsPointer -or $_.FieldType.FullName -match 'FFXIVClientStructs|Dalamud\.' -and $_.FieldType.FullName -ne 'Dalamud.Plugin.Services.IGameGui' }).Count -eq 0) "Native/SDK state retained on $ledgerName"
        $ledgerMethods = @(@($ledgerType) + @($ledgerType.NestedTypes) | ForEach-Object { $_.Methods })
        $ledgerCalls = @($ledgerMethods | Where-Object HasBody | ForEach-Object { $_.Body.Instructions } | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] } | ForEach-Object Operand)
        $ledgerNativeCalls = @($ledgerCalls | Where-Object { $_.DeclaringType.FullName.StartsWith('FFXIVClientStructs.') } | ForEach-Object { $_.DeclaringType.FullName+'::'+$_.Name } | Sort-Object -Unique)
        $ledgerAllowed = if ($ledgerName -eq 'CharacterCabinetReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.UI.UIState::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet::IsCabinetLoaded',
            'FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet::IsItemInCabinet'
        ) } elseif ($ledgerName -eq 'MarketPurchaseReader') { @(
            'FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyItemSearch::Instance'
        ) } elseif ($ledgerName -eq 'SaddlebagReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::Instance'
        ) } elseif ($ledgerName -eq 'CofferReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.Object.Treasure::get_LootableItemIds'
        ) } elseif ($ledgerName -eq 'BozjaReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.PublicContentBozja::GetInstance',
            'FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.BozjaState::get_HolsterActions',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMycItemBox::Instance',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMycItemBox::IsAgentActive',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.MycItemBoxData::get_ItemCaches',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.MycItemBoxData::get_ItemHolsters',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.MycItemCategory::get_Items'
        ) } elseif ($ledgerName -eq 'WalletReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager::HasItem',
            'FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager::GetItemCount',
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::GetInventoryItemCount',
            'FFXIVClientStructs.FFXIV.Client.Game.WKS.WKSManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentWKSHud::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.PublicContentOccultCrescent::GetInstance',
            'FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.PublicContentOccultCrescent::GetMKDData',
            'FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.OccultCrescentMKDData::get_CurrencyItemIds'
        ) } elseif ($ledgerName -eq 'ItemUseReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.ActionManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.ActionManager::GetRecastGroup',
            'FFXIVClientStructs.FFXIV.Client.Game.ActionManager::GetRecastGroupDetail'
        ) } elseif ($ledgerName -eq 'EnemyReader') { @(
        ) } elseif ($ledgerName -eq 'RepairListReader') { @(
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRepair::Instance',
            'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRepair::IsAgentActive'
        ) } elseif ($ledgerName -eq 'RetainerHoldingsReader') { @(
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::GetInventoryContainer',
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::GetGil',
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::GetRetainerGil',
            'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.RetainerManager::get_Retainers',
            'FFXIVClientStructs.FFXIV.Client.Game.RetainerManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.RetainerManager/Retainer::get_NameString',
            'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderModule::IsRetainerCurrent',
            'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory::get_CrystalQuantities',
            'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory::get_EquippedItemIds',
            'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory::get_ItemCount',
            'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory::get_ItemIds',
            'FFXIVClientStructs.FFXIV.Client.UI.UIModule::GetItemFinderModule',
            'FFXIVClientStructs.Interop.Pointer`1<FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory>::get_Value',
            'FFXIVClientStructs.STD.StdMap`2<System.UInt64,FFXIVClientStructs.Interop.Pointer`1<FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory>>::get_LongCount',
            'FFXIVClientStructs.STD.StdMap`2<System.UInt64,FFXIVClientStructs.Interop.Pointer`1<FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory>>::TryGetValue'
        ) } else { @(
            'FFXIVClientStructs.FFXIV.Client.Game.MirageManager::Instance',
            'FFXIVClientStructs.FFXIV.Client.Game.MirageManager::IsSetSlotUnlocked',
            'FFXIVClientStructs.FFXIV.Client.Game.MirageManager::get_PrismBoxItemIds',
            'FFXIVClientStructs.FFXIV.Client.Game.MirageManager::get_PrismBoxStain0Ids',
            'FFXIVClientStructs.FFXIV.Client.Game.MirageManager::get_PrismBoxStain1Ids'
        ) }
        Require (@($ledgerNativeCalls | Where-Object { $_ -notin $ledgerAllowed }).Count -eq 0) "Unreviewed ClientStructs calls on $ledgerName"
        Require (@($ledgerAllowed | Where-Object { $_ -notin $ledgerNativeCalls }).Count -eq 0) "Missing named readback on $ledgerName"
        Require (@($ledgerMethods | Where-Object HasBody | ForEach-Object { $_.Body.Instructions } | Where-Object { $_.OpCode.Name -eq 'calli' }).Count -eq 0) "Own native function pointer invocation on $ledgerName"
        $ledgerCallers = @($ledgerPlugin.MainModule.Types | ForEach-Object { $_.Methods } | Where-Object HasBody | Where-Object {
            @($_.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.DeclaringType.FullName -eq $ledgerType.FullName -and $_.Operand.Name -in 'Read','TryRead' }).Count -gt 0
        })
        Require ($ledgerCallers.Count -eq 1 -and $ledgerCallers[0].DeclaringType.FullName -eq 'DuckbillLedger.Plugin.Capture.CharacterCapture') "Unexpected readback caller/lifetime on $ledgerName"
        @{ Reader=$ledgerType.FullName; NativeCalls=$ledgerNativeCalls; Caller=$ledgerCallers[0].FullName; RetainedFields=@($ledgerType.Fields | ForEach-Object { $_.FieldType.FullName }) }
    }
    $ledgerResult = @{ At=[DateTimeOffset]::Now.ToString('o'); Plugin=[IO.Path]::GetFullPath($PluginPath); Version=$ledgerPlugin.Name.Version.ToString(); Sdk=$ledgerSdkRows; Readers=$ledgerReaders;
        Scope='Static public SDK shapes and product IL only; no native/game execution, address availability, runtime lifetime or frame-cost validation' }
} finally { $ledgerPlugin.Dispose() }
$ledgerDestination = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ledgerDestination))
$ledgerResult | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $ledgerDestination -Encoding utf8
"Personal readers: KR/Global public contracts; named readonly calls; no retained native/SDK fields or own calli; capture callers PASS."
