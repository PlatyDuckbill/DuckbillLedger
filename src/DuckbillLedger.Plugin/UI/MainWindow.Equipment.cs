using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private WeakReference<DashboardSnapshot>? equipmentAttemptedSnapshot;
    private int equipmentContainer = EquipmentObservation.Container;
    private int? equipmentAttemptedContainer;

    private void DrawEquipment(LedgerBrowserState s)
    {
        browser.RefreshLiveView(capture.Status.Recording);
        ImGui.TextWrapped(T(TextKey.EquipmentNotice));
        ImGui.BeginDisabled(s.Busy);
        try
        {
            var selected = EquipmentObservation.Containers.IndexOf(equipmentContainer);
            var captions = EquipmentObservation.Containers.Select(type => Location(new("character", s.Character.ContentId, type), s)).ToArray();
            if (GameThemeChrome.Combo(T(TextKey.LocationBreakdown) + "###EquipmentContainer", ref selected, captions, captions.Length))
            {
                equipmentContainer = EquipmentObservation.Containers[selected]; equipmentAttemptedContainer = equipmentContainer;
                equipmentAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard);
                browser.LoadEquipment(domain: new("character", s.Character.ContentId, equipmentContainer)); return;
            }
            if (Button(TextKey.Refresh, "RefreshEquipment"))
            { equipmentAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); equipmentAttemptedContainer = equipmentContainer;
                browser.LoadEquipment(refresh: true, domain: new("character", s.Character.ContentId, equipmentContainer)); return; }
        }
        finally { ImGui.EndDisabled(); }
        if (s.Equipment is not { } page || page.Selection?.Container != equipmentContainer)
        {
            if (!s.Busy && s.Error is null && s.Dashboard is not null &&
                (!MatchesRequestSnapshot(equipmentAttemptedSnapshot, s.Dashboard) || equipmentAttemptedContainer != equipmentContainer))
            { equipmentAttemptedSnapshot = CaptureRequestSnapshot(s.Dashboard); equipmentAttemptedContainer = equipmentContainer;
                browser.LoadEquipment(domain: new("character", s.Character.ContentId, equipmentContainer)); }
            else if (!s.Busy) ImGui.TextWrapped(T(TextKey.ViewNotLoaded));
            return;
        }
        ImGui.TextWrapped($"{T(TextKey.EquipmentCurrent)} · {Location(page.Selection!.Value, s)} · {T(TextKey.ViewCommit)} #{page.Fence}");
        if (page.Current is { } current)
        {
            ImGui.TextUnformatted($"{current.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} · #{current.Commit}");
            if (current is { Applied: true, Available: true, Original: { } original }) DrawEquipmentValues(original, s);
            else ImGui.TextWrapped(T(TextKey.Unknown) + " · " + current.Reason);
        }
        else ImGui.TextWrapped(T(TextKey.NeverObserved));
        ImGui.Separator(); ImGui.TextWrapped(T(TextKey.EquipmentHistory));
        ImGui.BeginDisabled(s.Busy);
        try
        {
            if (Button(TextKey.FirstHistoryPage, "FirstEquipment")) { browser.NextEquipment(first: true); return; }
            ImGui.SameLine(); ImGui.BeginDisabled(page.Next is null);
            try { if (Button(TextKey.MoreRecords, "MoreEquipment")) { browser.NextEquipment(); return; } }
            finally { ImGui.EndDisabled(); }
            ImGui.SameLine(); if (Button(TextKey.ExportEquipment, "ExportEquipment")) browser.ExportEquipment(Path.Combine(configRoot, "exports", Stamp() + "-equipment.csv"));
        }
        finally { ImGui.EndDisabled(); }
        if (page.Rows.IsEmpty) ImGui.TextWrapped(T(TextKey.NoRecords));
        foreach (var row in page.Rows)
        {
            var status = row.Applied && row.Available ? row.IsBaseline ? T(TextKey.StartingHoldings) : T(TextKey.EquipmentSlotComparison) : T(TextKey.Unknown);
            if (!ImGui.TreeNode($"{row.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · #{row.Commit} · {status}###Equipment{row.Commit}")) continue;
            try
            {
                ImGui.TextWrapped(row.Reason); ImGui.TextWrapped(T(TextKey.EquipmentRawNotice));
                if (row.Original is { } original) DrawEquipmentValues(original, s); else ImGui.TextWrapped(T(TextKey.Unknown));
            }
            finally { ImGui.TreePop(); }
        }
    }

    private void DrawEquipmentValues(EquipmentObservation observation, LedgerBrowserState s)
    {
        if (!observation.Available) { ImGui.TextWrapped(T(TextKey.Unknown)); return; }
        var catalog = s.Purpose == LedgerPurpose.Character ? capture.EquipmentNames : null;
        if (catalog is not null) ImGui.TextWrapped(T(TextKey.EquipmentCurrentNamesNotice));
        foreach (var slot in observation.Slots)
        {
            ImGui.Separator();
            if (slot.IsNonEquipment) { ImGui.TextUnformatted($"{T(TextKey.EquipmentSlot)} {slot.Slot} · {T(TextKey.EquipmentNonGear)}"); continue; }
            if (slot.Asset is not { } asset)
            { ImGui.TextUnformatted($"{T(TextKey.EquipmentSlot)} {slot.Slot} · {T(TextKey.ConfirmedEmpty)}"); continue; }
            ImGui.TextWrapped($"{T(TextKey.EquipmentSlot)} {slot.Slot} · {AssetCaption(asset, $"Item {asset.Id}", s)}");
            if (slot.Attributes is not { } attributes) { ImGui.TextUnformatted(T(TextKey.Unknown)); continue; }
            ImGui.TextWrapped($"{T(TextKey.EquipmentMateria)}: {(attributes.Materia.IsDefault ? T(TextKey.Unknown) : string.Join(" / ", attributes.Materia))} · {T(TextKey.EquipmentGrades)}: {(attributes.Grades.IsDefault ? T(TextKey.Unknown) : string.Join(" / ", attributes.Grades))}");
            ImGui.TextUnformatted($"{T(TextKey.EquipmentStains)}: {(attributes.Stains.IsDefault ? T(TextKey.Unknown) : string.Join(" / ", attributes.Stains))} · {T(TextKey.EquipmentGlamour)}: {attributes.GlamourId}");
            if (catalog is null) continue;
            if (!attributes.Materia.IsDefault)
            {
                var labels = attributes.Materia.Select((type, index) => type == 0 ? "0" : catalog.MateriaItem(type, attributes.Grades[index]) is { } id
                    ? Name(new(DuckbillLedger.Core.AssetNamespace.Item, id), $"Item {id}", s) : T(TextKey.Unknown));
                ImGui.TextWrapped($"{T(TextKey.EquipmentMateriaNames)}: {string.Join(" / ", labels)}");
            }
            if (!attributes.Stains.IsDefault)
                ImGui.TextWrapped($"{T(TextKey.EquipmentStainNames)}: {string.Join(" / ", attributes.Stains.Select(id => id == 0 ? "0" :
                    catalog.StainNames?.GetValueOrDefault(id) is { } label && !string.IsNullOrWhiteSpace(label) ? label : T(TextKey.Unknown)))}");
            if (attributes.GlamourId != 0)
                ImGui.TextWrapped($"{T(TextKey.EquipmentGlamourName)}: {Name(new(DuckbillLedger.Core.AssetNamespace.Item, attributes.GlamourId), $"Item {attributes.GlamourId}", s)}");
        }
    }
}
