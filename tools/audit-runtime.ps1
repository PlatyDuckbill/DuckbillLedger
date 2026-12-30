param(
    [string]$KrPath = (Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev'),
    [string]$GlobalPath = (Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '../.cache/runtime-audit.json')
)
$ErrorActionPreference = 'Stop'
# Metadata/managed IL only. Does not load or execute game/Dalamud assemblies.
Add-Type -Path (Join-Path $KrPath 'Mono.Cecil.dll')
$targets = @{
    'Dalamud.dll' = @(
        'Dalamud.Plugin.Services.IGameInventory',
        'Dalamud.Plugin.Services.IGameGui',
        'Dalamud.Plugin.Services.IGameInteropProvider',
        'Dalamud.Hooking.Hook`1',
        'Dalamud.Hooking.Internal.ReloadedHook`1',
        'Dalamud.Hooking.Internal.SafetyHookHook`1',
        'Dalamud.Game.NativeWrapper.AtkUnitBasePtr',
        'Dalamud.Game.NativeWrapper.UIModulePtr',
        'Dalamud.Plugin.Services.IFramework',
        'Dalamud.Plugin.Services.IPlayerState',
        'Dalamud.Plugin.Services.IClientState',
        'Dalamud.Plugin.Services.ICondition',
        'Dalamud.Game.ClientState.Conditions.ConditionFlag',
        'Dalamud.Plugin.Services.IChatGui',
        'Dalamud.Game.Inventory.GameInventory',
        'Dalamud.Game.Inventory.GameInventoryPluginScoped',
        'Dalamud.Game.Inventory.GameInventoryType',
        'Dalamud.Game.Inventory.GameInventoryItem',
        'Dalamud.Game.Inventory.InventoryEventArgTypes.InventoryEventArgs',
        'Dalamud.Game.Inventory.InventoryEventArgTypes.InventoryItemChangedArgs',
        'Dalamud.Game.Chat.ILogMessage',
        'Dalamud.Game.Chat.ILogMessageEntity',
        'Dalamud.Utility.ItemUtil',
        'Dalamud.Utility.ItemKind',
        'Dalamud.Game.Chat.LogMessageParameterList',
        'Dalamud.Game.Gui.ChatGui'
    )
    'FFXIVClientStructs.dll' = @(
        'FFXIVClientStructs.FFXIV.Client.Game.InventoryManager',
        'FFXIVClientStructs.FFXIV.Client.Game.InventoryContainer',
        'FFXIVClientStructs.FFXIV.Client.Game.InventoryItem',
        'FFXIVClientStructs.FFXIV.Client.Game.InventoryType',
        'FFXIVClientStructs.FFXIV.Client.Game.RetainerManager',
        'FFXIVClientStructs.FFXIV.Client.Game.ServerRequestCallbackManager',
        'FFXIVClientStructs.FFXIV.Client.Game.ServerRequestCallbackInterface',
        'FFXIVClientStructs.FFXIV.Client.Game.CurrencyManager',
        'FFXIVClientStructs.FFXIV.Client.Game.MirageManager',
        'FFXIVClientStructs.FFXIV.Client.Game.UI.Cabinet',
        'FFXIVClientStructs.FFXIV.Client.Game.WKS.WKSContentInventoryContainer',
        'FFXIVClientStructs.FFXIV.Client.Game.WKS.WKSContentInventoryItem',
        'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainer',
        'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainerList',
        'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainerItemTransfer',
        'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainerItemTransferData',
        'FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentRetainerTask',
        'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderModule',
        'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemFinderRetainerInventory',
        'FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemOrderModule',
        'FFXIVClientStructs.FFXIV.Client.UI.UIModule',
        'FFXIVClientStructs.FFXIV.Client.UI.UIModuleInterface',
        'FFXIVClientStructs.FFXIV.Client.UI.Arrays.InventoryRetainerNumberArray',
        'FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyItemSearch',
        'FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher',
        'FFXIVClientStructs.FFXIV.Client.Network.NetworkModulePacketReceiverCallback',
        'FFXIVClientStructs.FFXIV.Client.Game.Network.InventoryItemPacket',
        'FFXIVClientStructs.FFXIV.Client.Game.Network.InventoryItemCurrencyPacket',
        'FFXIVClientStructs.FFXIV.Client.Game.Network.InventoryItemSymbolicPacket'
    )
}
$bodyNames = @('.ctor', '.cctor', 'Dalamud.IInternalDisposableService.DisposeService', 'OnFrameworkUpdate', 'OnAgentUpdate', 'GetReadOnlySpanOfInventory',
    'GetInventoryItems', 'Equals', 'get_Item', 'get_OldItemState', 'get_ContainerType',
    'get_InventorySlot', 'get_Quantity', 'get_Address', 'GetActiveRetainer', 'GetRetainerCount',
    'UpdateDetour', 'GetGil', 'get_ItemId', 'get_BaseItemId', 'get_IsHq', 'get_IsCollectable',
    'GetBaseItemId', 'GetItemId', 'GetQuantity', 'GetFlags', 'TryGetIntParameter', 'GetBaseId',
    'get_SourceEntity', 'get_TargetEntity', 'get_LogMessageId', 'get_IsPlayer', 'get_Name', 'get_HomeWorldId',
    'IsRetainerCurrent', 'GetRetainerGil', 'GetItemFinderModule', 'Instance', 'get_ItemIds', 'get_ItemCount',
    'ProcessPacket', 'OnReceivePacket', 'get_Original', 'get_OriginalDisposeSafe', 'Enable', 'Disable', 'Dispose',
    'GetGoldSaucerCoin', 'GetWolfMarks', 'GetAlliedSeals', 'GetCompanySeals', 'GetTomestoneCount')
$result = foreach ($runtime in @(@{Name='KR';Path=$KrPath}, @{Name='Global';Path=$GlobalPath})) {
    foreach ($dll in @('Dalamud.dll', 'FFXIVClientStructs.dll')) {
        $path = Join-Path $runtime.Path $dll
        $assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($path)
        try {
            $types = foreach ($name in $targets[$dll]) {
                $type = $assembly.MainModule.Types | Where-Object FullName -EQ $name
                if (-not $type) { [pscustomobject]@{ Name=$name; Missing=$true }; continue }
                $nested = foreach ($child in $type.NestedTypes) {
                    if ($child.Name -in @('Retainer', 'ItemInfo', 'SpecialItemInfo', 'ContentItemInfo', 'ItemFlags')) {
                        [pscustomobject]@{
                            Name=$child.FullName
                            Fields=@($child.Fields | Where-Object IsPublic | ForEach-Object { $_.FullName })
                            Constants=@($child.Fields | Where-Object HasConstant | ForEach-Object { '{0}={1}' -f $_.Name,$_.Constant })
                        }
                    }
                }
                [pscustomobject]@{
                    Name=$name; Missing=$false
                    Fields=@($type.Fields | Where-Object IsPublic | ForEach-Object { $_.FullName })
                    Layout=@($type.Fields | Where-Object { $_.IsPublic -and -not $_.IsStatic } | ForEach-Object { '{0}: offset={1}' -f $_.FullName,$_.Offset })
                    Constants=@($type.Fields | Where-Object HasConstant | ForEach-Object { '{0}={1}' -f $_.Name,$_.Constant })
                    Properties=@($type.Properties | ForEach-Object { '{0} {1}' -f $_.PropertyType,$_.Name })
                    Events=@($type.Events | ForEach-Object { '{0} {1}' -f $_.EventType,$_.Name })
                    Methods=@($type.Methods | Where-Object { $_.IsPublic -or $_.Name -in $bodyNames } | ForEach-Object { $_.FullName })
                    Bodies=@($type.Methods | Where-Object { $_.HasBody -and $_.Name -in $bodyNames } | ForEach-Object {
                        [pscustomobject]@{ Method=$_.FullName; Instructions=@($_.Body.Instructions | ForEach-Object ToString) }
                    })
                    Nested=@($nested)
                }
            }
            [pscustomobject]@{
                Runtime=$runtime.Name; Assembly=$dll; Version=$assembly.Name.Version.ToString()
                Mvid=$assembly.MainModule.Mvid.ToString(); Sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
                Types=@($types)
            }
        } finally { $assembly.Dispose() }
    }
}
$parent = Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))
New-Item -ItemType Directory -Path $parent -Force | Out-Null
ConvertTo-Json -InputObject @($result) -Depth 15 | Set-Content -LiteralPath $OutputPath -Encoding utf8
$result | Select-Object Runtime,Assembly,Version,Sha256 | Format-Table -AutoSize
Write-Output ('Audit written: ' + [IO.Path]::GetFullPath($OutputPath))
