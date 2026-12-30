using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core.Diagnostics;
using DuckbillLedger.Plugin.Diagnostics;
using DuckbillLedger.Plugin.Localization;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.UI;

/// <summary>Draw only formats/copies managed snapshots. It never reads game objects or writes files.</summary>
internal sealed class DiagnosticsWindow(UiText text, ObservationProbe probe) : Window("DuckbillLedger M0###DuckbillLedger.Probe")
{
    private string report = string.Empty;
    private long lastRefresh;
    private bool copied;
    private ProbeMode lastMode;

    public override void PreDraw()
    {
        WindowName = text.Get(TextKey.ProbeTitle) + "###DuckbillLedger.Probe";
        SizeConstraints = new() { MinimumSize = new Vector2(520, 380), MaximumSize = new Vector2(float.MaxValue) };
        Size ??= new Vector2(880, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        using var content = GameThemeChrome.Content();
        GameThemeChrome.WindowSurface();
        ImGui.TextWrapped(text.Get(TextKey.ProbeIntro));
        ImGui.TextWrapped(text.Get(TextKey.ProbeSteps));
        if (GameThemeChrome.Button(text.Get(TextKey.ProbeBaseline) + "###Baseline")) { probe.Request(ProbeMode.Baseline); copied = false; }
        ImGui.SameLine();
        if (GameThemeChrome.Button(text.Get(TextKey.ProbeObserve) + "###Observe")) { probe.Request(ProbeMode.Observe); copied = false; }
        ImGui.SameLine();
        if (GameThemeChrome.Button(text.Get(TextKey.ProbeStop) + "###Stop")) { probe.Request(ProbeMode.Stopped); copied = false; }

        if (Environment.TickCount64 - lastRefresh >= 1000 || report.Length == 0) Refresh();
        var modeKey = lastMode switch
        {
            ProbeMode.Baseline => TextKey.ProbeModeBaseline,
            ProbeMode.Observe => TextKey.ProbeModeObserve,
            _ => TextKey.ProbeModeStopped,
        };
        ImGui.TextUnformatted(text.Get(modeKey));
        ImGui.TextWrapped(text.Get(TextKey.ProbeResidentNotice));
        ImGui.TextWrapped(text.Get(TextKey.ProbeMetricsNotice));
        if (GameThemeChrome.Button(text.Get(TextKey.ProbeRefresh) + "###Refresh")) Refresh();
        ImGui.SameLine();
        if (GameThemeChrome.Button(text.Get(TextKey.ProbeCopy) + "###Copy"))
        {
            Refresh();
            ImGui.SetClipboardText(report);
            copied = true;
        }
        if (copied) { ImGui.SameLine(); ImGui.TextUnformatted(text.Get(TextKey.ProbeCopied)); }
        ImGui.Separator();
        var visible = ImGui.BeginChild("###Report", Vector2.Zero, false, ImGuiWindowFlags.HorizontalScrollbar);
        try { if (visible) ImGui.TextUnformatted(report); }
        finally { ImGui.EndChild(); }
    }

    private void Refresh()
    {
        var snapshot = probe.Snapshot();
        lastMode = snapshot.Mode;
        // Environment identity is diagnostic metadata, never an activation guard.
        report = "Plugin=" + typeof(Plugin).Assembly.GetName().Version +
            "; Dalamud=" + typeof(IGameInventory).Assembly.GetName().Version +
            "; ClientStructs=" + typeof(InventoryManager).Assembly.GetName().Version + "\n" +
            ProbeReport.Create(snapshot);
        lastRefresh = Environment.TickCount64;
    }
}
