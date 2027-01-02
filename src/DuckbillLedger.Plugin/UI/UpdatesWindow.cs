using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

/// <summary>What changed in each version. It has the shape of the same window in the other Duckbill plugins.</summary>
internal sealed class UpdatesWindow(UiText text, Action seen) : Window("DuckbillLedger###DuckbillLedger.Updates")
{
    private bool shown, toTop;

    public override void PreDraw()
    {
        WindowName = text.Get(TextKey.UpdatesTitle) + "###DuckbillLedger.Updates";
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        SizeConstraints = new() { MinimumSize = new Vector2(360, 300), MaximumSize = new Vector2(float.MaxValue) };
        Size ??= new Vector2(640, 580); SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnOpen() { shown = false; toTop = true; }
    // A window that was never drawn, or a plugin that was only unloaded, does not count as read.
    public override void OnClose() { if (shown) seen(); }

    public override void Draw()
    {
        using var content = GameThemeChrome.Content();
        GameThemeChrome.WindowSurface();
        var english = text.LanguageCode == "en";
        if (ImGui.BeginChild("###UpdatesContent", new Vector2(0, -ImGui.GetFrameHeightWithSpacing())))
        {
            if (toTop) { ImGui.SetScrollY(0); toTop = false; }
            ImGui.TextUnformatted(Format(TextKey.UpdatesCurrent, ReleaseHistory.Current));
            ImGui.Spacing();
            foreach (var note in ReleaseHistory.Entries)
            {
                ImGui.SetNextItemOpen(note == ReleaseHistory.Entries[0], ImGuiCond.Once);
                if (!GameThemeChrome.Disclosure(Format(TextKey.UpdatesVersion, note.Version) + "###Update" + note.Version)) continue;
                ImGui.TextDisabled(note.Date is { } date ? Format(TextKey.UpdatesPublished, date) : text.Get(TextKey.UpdatesDevelopment));
                ImGui.Spacing();
                ImGui.PushTextWrapPos(0);
                try { GameThemeChrome.FeatureTitle(english ? note.TitleEnglish : note.TitleKorean); } finally { ImGui.PopTextWrapPos(); }
                ImGui.Spacing();
                foreach (var line in english ? note.English : note.Korean) GameThemeChrome.Note(line);
                var other = english ? note.OtherEnglish : note.OtherKorean;
                if (other.Length > 0) GameThemeChrome.SectionLabel(text.Get(TextKey.UpdatesOther));
                foreach (var line in other) GameThemeChrome.Note(line);
                ImGui.Spacing();
            }
            shown = true;
        }
        ImGui.EndChild();
        if (GameThemeChrome.Button(text.Get(TextKey.UpdatesConfirm) + "###UpdatesConfirm")) IsOpen = false;
    }

    private string Format(TextKey key, object value) => string.Format(CultureInfo.CurrentCulture, text.Get(key), value);
}
