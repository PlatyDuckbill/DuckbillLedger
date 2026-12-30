param(
    [string]$PluginPath = (Join-Path $PSScriptRoot '../src/DuckbillLedger.Plugin/bin/Debug/DuckbillLedger.dll'),
    [string]$KrPath = (Join-Path $env:APPDATA 'XIVLauncherKR/addon/Hooks/dev'),
    [string]$GlobalPath = (Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'),
    [string]$OutputPath = (Join-Path $PSScriptRoot '../.cache/retainer-hook-abi.json')
)
$ErrorActionPreference = 'Stop'
# Static metadata/managed IL only. Never loads game/Dalamud/product assemblies for execution.
Add-Type -Path (Join-Path $KrPath 'Mono.Cecil.dll')
$ledgerHookProduct = [Mono.Cecil.AssemblyDefinition]::ReadAssembly([IO.Path]::GetFullPath($PluginPath))
try {
    $ledgerHookType = $ledgerHookProduct.MainModule.Types | Where-Object FullName -eq 'DuckbillLedger.Plugin.Capture.RetainerReceiveProbe'
    if (-not $ledgerHookType) { throw 'Receive probe is missing.' }
    $ledgerHookMap = @(
        @{ Handler='HandleInventoryItemPacket'; Delegate='ItemHandler'; Detour='ItemDetour' },
        @{ Handler='HandleInventoryItemUpdatePacket'; Delegate='ItemHandler'; Detour='UpdateDetour' },
        @{ Handler='HandleInventoryItemCurrencyPacket'; Delegate='CurrencyHandler'; Detour='CurrencyDetour' },
        @{ Handler='HandleInventoryItemSymbolicPacket'; Delegate='SymbolicHandler'; Detour='SymbolicDetour' }
    )
    $ledgerResults = foreach ($ledgerRuntime in @(@{Name='KR';Path=$KrPath}, @{Name='Global';Path=$GlobalPath})) {
        $ledgerNative = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $ledgerRuntime.Path 'FFXIVClientStructs.dll'))
        try {
            $ledgerDispatcher = $ledgerNative.MainModule.Types | Where-Object FullName -eq 'FFXIVClientStructs.FFXIV.Client.Network.PacketDispatcher'
            foreach ($ledgerHookSpec in $ledgerHookMap) {
                $ledgerHandler = @($ledgerDispatcher.Methods | Where-Object Name -eq $ledgerHookSpec.Handler)
                $ledgerDelegate = $ledgerHookType.NestedTypes | Where-Object Name -eq $ledgerHookSpec.Delegate
                $ledgerInvoke = $ledgerDelegate.Methods | Where-Object Name -eq 'Invoke'
                $ledgerConvention = $ledgerDelegate.CustomAttributes | Where-Object { $_.AttributeType.FullName -eq 'System.Runtime.InteropServices.UnmanagedFunctionPointerAttribute' }
                if ($ledgerHandler.Count -ne 1 -or -not $ledgerHandler[0].IsStatic -or
                    $ledgerHandler[0].ReturnType.FullName -ne 'System.Void' -or
                    $ledgerInvoke.ReturnType.FullName -ne 'System.Void' -or
                    (($ledgerHandler[0].Parameters.ParameterType.FullName -join ',') -ne ($ledgerInvoke.Parameters.ParameterType.FullName -join ',')) -or
                    $ledgerConvention.ConstructorArguments[0].Value -ne 2) { throw "Handler/delegate ABI differs: $($ledgerRuntime.Name) $($ledgerHookSpec.Handler)" }
                $ledgerDetour = $ledgerHookType.Methods | Where-Object Name -eq $ledgerHookSpec.Detour
                $ledgerOriginalCalls = @($ledgerDetour.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'get_OriginalDisposeSafe' })
                $ledgerInvokes = @($ledgerDetour.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'Invoke' })
                $ledgerOriginalInFinally = @($ledgerDetour.Body.ExceptionHandlers | Where-Object {
                    $_.HandlerType -eq 'Finally' -and $ledgerOriginalCalls.Count -eq 1 -and
                    $_.HandlerStart.Offset -le $ledgerOriginalCalls[0].Offset -and
                    ($null -eq $_.HandlerEnd -or $ledgerOriginalCalls[0].Offset -lt $_.HandlerEnd.Offset)
                }).Count -gt 0
                if ($ledgerOriginalCalls.Count -ne 1 -or $ledgerInvokes.Count -ne 1 -or
                    -not $ledgerOriginalInFinally) { throw "Original forwarding/finally differs: $($ledgerHookSpec.Detour)" }
                $ledgerPacketName = $ledgerInvoke.Parameters[1].ParameterType.ElementType.FullName
                $ledgerPacket = $ledgerNative.MainModule.Types | Where-Object FullName -eq $ledgerPacketName
                [pscustomobject]@{
                    Runtime=$ledgerRuntime.Name; ClientStructs=$ledgerNative.Name.Version.ToString()
                    Handler=$ledgerHandler[0].FullName; Delegate=$ledgerInvoke.FullName; CallingConvention='Cdecl/x64'
                    OriginalCalls=1; OriginalInFinally=$ledgerOriginalInFinally
                    PacketSize=$ledgerPacket.ClassSize
                    PacketFields=@($ledgerPacket.Fields | Where-Object { $_.IsPublic -and -not $_.IsStatic } | ForEach-Object { '{0} {1}@{2}' -f $_.FieldType,$_.Name,$_.Offset })
                    Scope='Static ABI and managed forwarding shape only; native execution/unload not tested'
                }
            }
        } finally { $ledgerNative.Dispose() }
    }
    $ledgerCtor = $ledgerHookType.Methods | Where-Object Name -eq '.ctor'
    $ledgerUpdate = $ledgerHookType.Methods | Where-Object Name -eq 'Update'
    $ledgerCtorInstall = @($ledgerCtor.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'HookFromAddress' })
    $ledgerLazyInstall = @($ledgerUpdate.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.Name -eq 'HookFromAddress' })
    if ($ledgerCtorInstall.Count -ne 0 -or $ledgerLazyInstall.Count -ne 4) { throw 'Hook creation is not confined to the explicit update path.' }
    $ledgerOutputFullPath = [IO.Path]::GetFullPath($OutputPath)
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ledgerOutputFullPath)) | Out-Null
    ConvertTo-Json -InputObject @($ledgerResults) -Depth 8 | Set-Content -LiteralPath $ledgerOutputFullPath -Encoding utf8
    'Retainer receive ABI: KR/Global four handlers PASS; original forwarding/finally PASS; no constructor hook creation PASS.'
    "Audit written: $ledgerOutputFullPath"
} finally { $ledgerHookProduct.Dispose() }
