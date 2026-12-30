using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private bool openBalances;
    private int balancePeriod = (int)StatisticsPeriod.Day;
    private string balanceAsset = "", balanceDomain = "", balanceSourceKey = "";
    private string? balanceInputError;
    private WeakReference<DashboardSnapshot>? walletScrollSource;
    private WeakReference<OriginalLookup>? walletEvidenceFocus, balanceEvidenceFocus;
    private float walletReturnScroll;
    private bool walletOpening;

    private static string BalanceSourceKey(LedgerBrowserState s) => $"{s.Path}/{s.Character}/{s.Purpose}/{s.Dashboard?.Dataset}/{s.Dashboard?.Revision}";

    private void OpenWalletBalances(LedgerBrowserState s)
    {
        if (s.Dashboard is not { } view || !browser.TryLoadWalletBalances(s, StatisticsPeriod.Day)) return;
        walletScrollSource = new(view);
        walletReturnScroll = ImGui.GetScrollY();
        walletOpening = true;
    }

    private bool ShowWalletBalances(LedgerBrowserState s)
    {
        var sameView = walletScrollSource is { } source && source.TryGetTarget(out var original) &&
            ReferenceEquals(s.Dashboard, original);
        if (s.WalletBalances is not { WalletOnly: true } page)
        {
            if (!s.Busy && walletScrollSource is not null)
            {
                if (sameView && !walletOpening) ImGui.SetScrollY(walletReturnScroll);
                walletScrollSource = null;
                walletOpening = false;
            }
            return false;
        }
        if (s.Dashboard is not { } view || s.MoneyFlow is not { } money ||
            view.Dataset != page.Dataset || view.Revision != page.Revision || view.Fence != page.Fence ||
            page.Range != s.Filter.Range || !page.MatchesWallet(money, s.Character))
        { ViewParagraph(T(TextKey.ViewNotLoaded)); return true; }
        if (walletOpening && sameView) { ImGui.SetScrollY(0); walletOpening = false; }
        if (!ImGui.BeginTable("WalletBalanceContent", 1, ImGuiTableFlags.NoPadOuterX,
            new(-ImGui.GetStyle().ScrollbarSize-2,0))) return true;
        try
        {
            ImGui.TableNextColumn();
            ImGui.BeginDisabled(s.Busy || s.Restore is not null);
            try
            {
                if (Button(TextKey.ReturnDashboard,"BackFromWallet")) { browser.TryCloseWalletBalances(s); return true; }
                ViewSameLine(TextKey.WalletBalanceHistory);
                ImGui.TextUnformatted(T(TextKey.WalletBalanceHistory));
                var period = (int)page.Period;
                if (ViewCombo(TextKey.StatisticsPeriod, "WalletPeriod", ref period,
                    [T(TextKey.StatisticsDay),T(TextKey.StatisticsWeek),T(TextKey.StatisticsMonth)]))
                { browser.TryLoadWalletBalances(s,(StatisticsPeriod)period); return true; }
            }
            finally { ImGui.EndDisabled(); }
            ViewParagraph(T(TextKey.WalletBalanceNotice));
            var first = page.Points[0];
            var last = page.Points[^1];
            ViewParagraph($"{first.AsOfLocal:yyyy-MM-dd HH:mm zzz} ~ {last.AsOfLocal:yyyy-MM-dd HH:mm zzz} · #{page.Fence}");
            ViewParagraph($"{T(TextKey.WalletWindowStart)}  {WalletAmount(first)}");
            ViewParagraph($"{T(TextKey.WalletWindowEnd)}  {WalletAmount(last)}");
            if (last.CanInspect)
            {
                ImGui.BeginDisabled(s.Busy || s.Restore is not null);
                try
                {
                    if (Button(TextKey.WalletEndEvidence, "WalletEndEvidence"))
                    { browser.TryOpenBalanceOriginal(s, last, wallet: true); return true; }
                }
                finally { ImGui.EndDisabled(); }
            }
            DrawBalanceResults(s, page);
        }
        finally { ImGui.EndTable(); }
        return true;
    }

    private string WalletAmount(HistoricalBalancePoint point) =>
        point.Quantity is { } n && point.IsCurrency == true && point.Status == HistoricalBalanceStatus.LastKnown
            ? $"{n:N0} {T(TextKey.GilUnit)}" : $"{T(TextKey.Unknown)} · {BalanceStatus(point)}";

    private void DrawHistoricalBalances(LedgerBrowserState s)
    {
        ViewHelp(TextKey.HistoricalBalanceNotice);
        var source = BalanceSourceKey(s);
        if (balanceSourceKey != source)
        { balanceSourceKey = source; balanceAsset = balanceDomain = ""; balanceInputError = null; }
        var blocked = s.Busy || s.Restore is not null || s.Dashboard is null;
        ImGui.BeginDisabled(blocked);
        try
        {
            ImGui.TextDisabled(T(TextKey.BalanceSelection));ImGui.SetNextItemWidth(-1);
            var selectedHolding=s.Dashboard?.Holdings.FirstOrDefault(h=>LedgerKeys.Asset(h.Asset)==balanceAsset&&h.Domain.ToString()==balanceDomain);
            var caption=selectedHolding is null?T(TextKey.BalanceSelectLocation):AssetCaption(selectedHolding.Asset,selectedHolding.Name,s)+" · "+UnitLabel(selectedHolding.IsCurrency)+" · "+Location(selectedHolding.Domain,s);
            if (GameThemeChrome.BeginCombo("###BalanceSelection",caption))
            {
                try
                {
                    foreach (var holding in s.Dashboard?.Holdings ?? [])
                    {
                        var key = LedgerKeys.Asset(holding.Asset);
                        if (ImGui.Selectable($"{AssetCaption(holding.Asset, holding.Name, s)} · {UnitLabel(holding.IsCurrency)} · {Location(holding.Domain, s)}###BalancePick/{holding.Domain}/{key}",
                            balanceAsset == key && balanceDomain == holding.Domain.ToString()))
                        { balanceAsset = key; balanceDomain = holding.Domain.ToString(); balanceInputError = null; }
                    }
                }
                finally { ImGui.EndCombo(); }
            }
            // Explicit keys also allow an asset removed by a later complete baseline to be queried.
            if(GameThemeChrome.Disclosure(T(TextKey.ViewExplicitKeys)+"###BalanceKeys"))
            {
                ViewInput(TextKey.BalanceAssetKey,"BalanceAsset",ref balanceAsset,160);
                ViewInput(TextKey.DomainFilter,"BalanceDomain",ref balanceDomain,160);
            }
            var periods = new[] { T(TextKey.StatisticsDay), T(TextKey.StatisticsWeek), T(TextKey.StatisticsMonth) };
            ViewCombo(TextKey.StatisticsPeriod,"BalancePeriod",ref balancePeriod,periods);
            if (Button(TextKey.LoadHistoricalBalances, "LoadBalances") && LoadBalances(s)) return;
            ViewSameLine(TextKey.Refresh);
            if (Button(TextKey.Refresh, "RefreshBalances") && LoadBalances(s, refresh: true)) return;
        }
        finally { ImGui.EndDisabled(); }
        if (balanceInputError is not null) ImGui.TextWrapped(balanceInputError);
        if (s.HistoricalBalances is not { } page || page.Points.IsDefaultOrEmpty || s.Dashboard is not { } saved ||
            page.Dataset != saved.Dataset || page.Revision != saved.Revision || page.Fence != saved.Fence || page.Range != s.Filter.Range)
        { ImGui.TextWrapped(T(s.Busy ? TextKey.Working : TextKey.ViewNotLoaded)); return; }
        // Render the applied page's selection, independently of editable drafts above.
        ImGui.TextWrapped($"{T(TextKey.BalanceSelection)}: {AssetCaption(page.Asset, page.Points[^1].Name, s)} · {Location(page.Domain, s)} · {T(page.Period switch { StatisticsPeriod.Day => TextKey.StatisticsDay, StatisticsPeriod.Week => TextKey.StatisticsWeek, _ => TextKey.StatisticsMonth })} · {page.TimeZone} · #{page.Fence}");
        ImGui.TextWrapped($"{page.Points[0].AsOfLocal:yyyy-MM-dd HH:mm zzz} ~ {page.Points[^1].AsOfLocal:yyyy-MM-dd HH:mm zzz}");
        DrawBalanceResults(s, page);
    }

    private void DrawBalanceResults(LedgerBrowserState s, HistoricalBalancePage page)
    {
        var blocked = s.Busy || s.Restore is not null;
        ImGui.BeginDisabled(blocked);
        try
        {
            if (Button(TextKey.FirstStatistics, "FirstBalances")) { browser.TryNextHistoricalBalances(s, first: true, wallet: page.WalletOnly); return; }
            ViewSameLine(TextKey.OlderStatistics); ImGui.BeginDisabled(page.OlderWindowToUtc is null);
            try { if (Button(TextKey.OlderStatistics, "OlderBalances")) { browser.TryNextHistoricalBalances(s, wallet: page.WalletOnly); return; } }
            finally { ImGui.EndDisabled(); }
            if (!page.NewerWindowEnds.IsEmpty)
            {
                ViewSameLine(TextKey.NewerWindow);
                if (Button(TextKey.NewerWindow, "NewerBalances"))
                { browser.TryNextHistoricalBalances(s, wallet: page.WalletOnly, newer: true); return; }
            }
            ViewSameLine(TextKey.ExportHistoricalBalances);
            if (Button(TextKey.ExportHistoricalBalances, "ExportBalances"))
            { browser.TryExportHistoricalBalances(s, Path.Combine(configRoot, "exports", Stamp() + (page.WalletOnly ? "-gil-balances.csv" : "-balances.csv")), page.WalletOnly); return; }
        }
        finally { ImGui.EndDisabled(); }
        ViewParagraph(T(TextKey.BalancePlotNotice));
        var units = page.Points.Where(p => p.Quantity.HasValue).Select(p => p.IsCurrency).Distinct().OrderDescending().ToArray();
        if (units.Length > 1) ViewParagraph(T(TextKey.BalanceSeparateUnits));
        if (units.Length == 0) DrawBalancePlot(s, page, null, 0);
        else foreach (var unit in units) DrawBalancePlot(s, page, unit, units.Length);
        DrawBalanceOriginal(s, page);
        if(!GameThemeChrome.Disclosure(T(TextKey.BalancePoints)+"###BalancePoints"))return;
        string Quantity(HistoricalBalancePoint point)=>page.WalletOnly && point.Quantity is not null ? WalletAmount(point) : BalanceAmount(point);
        string Number(HistoricalBalancePoint point)=>point.Commit is { } commit ? $"#{commit}" : T(TextKey.Unknown);
        string Observed(HistoricalBalancePoint point)=>point.ObservedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")??T(TextKey.Unknown);
        var widths=ViewWidths("Balances",page,()=>new[]
        {
            Math.Max(ViewFit(TextKey.ViewCommit,10,page.Points.Select(Number)),
                page.Points.Any(p=>p.CanInspect)?ViewFit(TextKey.ViewCommit,10,[T(TextKey.BalanceInspect)],button:true):0),
            ViewFit(TextKey.ViewTime,25,page.Points.Select(p=>$"{p.AsOfLocal:yyyy-MM-dd HH:mm zzz}")),
            // Quantities wrap four pixels before the column edge.
            ViewFit(TextKey.ViewQuantity,18,page.Points.Select(Quantity))+4,
            ViewFit(TextKey.ViewState,20,page.Points.Select(BalanceStatus)),
            ViewFit(TextKey.BalanceObservedAt,25,page.Points.Select(Observed)),
        });
        if(!ImGui.BeginTable("HistoricalBalanceRows",5,ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH,
            new(0,ViewTableHeight(page.Points.Length*2,12)),widths.Sum()+ImGui.GetStyle().CellPadding.X*10))return;
        try
        {
            var headings=new[]{TextKey.ViewCommit,TextKey.ViewTime,TextKey.ViewQuantity,TextKey.ViewState,TextKey.BalanceObservedAt};ImGui.TableSetupScrollFreeze(1,1);
            for(var i=0;i<5;i++)ImGui.TableSetupColumn(T(headings[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
            var visible=ViewRows("Balances",widths,page.Points.Length);
            // Act after the last row. Leaving early dropped the rows below for a frame and moved the scroll position.
            HistoricalBalancePoint? inspect=null;
            for(var index=0;index<page.Points.Length;index++)
            {
                if(!visible.Next(index))continue;
                var point=page.Points[^(index+1)];
                ImGui.TextUnformatted(Number(point));
                if(point.CanInspect)
                {
                    ImGui.PushID(point.AsOfUtc.UtcTicks.ToString());
                    ImGui.BeginDisabled(blocked);
                    try { if(Button(TextKey.BalanceInspect,"InspectBalance"))inspect=point; }
                    finally { ImGui.EndDisabled(); ImGui.PopID(); }
                }
                ImGui.TableNextColumn();ImGui.TextUnformatted($"{point.AsOfLocal:yyyy-MM-dd HH:mm zzz}");
                ImGui.TableNextColumn();ViewParagraph(Quantity(point));
                ImGui.TableNextColumn();ViewQuality(BalanceStatus(point),point.Status!=HistoricalBalanceStatus.LastKnown);
                if(ImGui.IsItemHovered())ImGui.SetTooltip(BalancePointText(point,page.WalletOnly));
                ImGui.TableNextColumn();ImGui.TextUnformatted(Observed(point));
            }
            if(inspect is not null)browser.TryOpenBalanceOriginal(s,inspect,page.WalletOnly);
        }
        finally{ImGui.EndTable();}
    }

    private string BalanceStatus(HistoricalBalancePoint point)=>T(point.Status switch
    {
        HistoricalBalanceStatus.LastKnown=>TextKey.LastKnown,HistoricalBalanceStatus.NeverObserved=>TextKey.NeverObserved,
        HistoricalBalanceStatus.Gap=>TextKey.CoverageGap,HistoricalBalanceStatus.Unverified=>TextKey.Unverified,
        HistoricalBalanceStatus.DifferentUnit=>TextKey.WalletDifferentUnit,HistoricalBalanceStatus.UnprovenUnit=>TextKey.WalletUnprovenUnit,
        HistoricalBalanceStatus.ClockConflict=>TextKey.BalanceClockConflict,_=>TextKey.BalanceMissingOriginal,
    })+(point.IsBaseline?" · "+T(TextKey.StartingHoldings):"");

    private bool LoadBalances(LedgerBrowserState s, bool refresh = false)
    {
        try
        {
            var asset = LedgerKeys.ParseAsset(balanceAsset.Trim());
            var location = LedgerKeys.ParseDomain(balanceDomain.Trim());
            if (!asset.IsValid || !location.IsValid || location.Kind == "character" && location.OwnerId != s.Character.ContentId ||
                LedgerKeys.Asset(asset) != balanceAsset.Trim() || !string.Equals(location.ToString(), balanceDomain.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException();
            balanceInputError = null;
            return browser.TryLoadHistoricalBalances(s, asset, location, (StatisticsPeriod)balancePeriod, refresh);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException or OverflowException)
        { balanceInputError = T(TextKey.InvalidFilter); return false; }
    }

    private string BalanceAmount(HistoricalBalancePoint point, bool wallet = false) => point.Quantity is { } quantity
        ? wallet && point.IsCurrency == true ? $"{quantity:N0} {T(TextKey.GilUnit)}" : $"{UnitLabel(point.IsCurrency)} {quantity:N0}" : T(TextKey.Unknown);

    private string BalancePointText(HistoricalBalancePoint point, bool wallet = false) =>
        $"{point.AsOfLocal:yyyy-MM-dd HH:mm zzz} · {BalanceAmount(point, wallet)} · {BalanceStatus(point)}";

    private void DrawBalanceOriginal(LedgerBrowserState s, HistoricalBalancePage page)
    {
        if ((page.WalletOnly ? s.WalletOriginal : s.BalanceOriginal) is not { } lookup || lookup.Dataset != page.Dataset || lookup.Revision != page.Revision ||
            lookup.Fence != page.Fence || !page.Points.Any(p => p.CanInspect && p.Commit == lookup.Commit)) return;
        ImGui.Separator();
        ImGui.TextUnformatted($"{T(TextKey.ViewRecordDetails)} · #{lookup.Commit}");
        // A second unit plot or a large font can put the requested record below
        // the fold. Reveal it once, then leave scrolling entirely to the user.
        ref var focus = ref (page.WalletOnly ? ref walletEvidenceFocus : ref balanceEvidenceFocus);
        if (focus is null || !focus.TryGetTarget(out var shownOriginal) || !ReferenceEquals(lookup, shownOriginal))
        {
            focus = new(lookup);
            var top = ImGui.GetWindowPos().Y;
            var room = top + ImGui.GetWindowHeight() - ImGui.GetItemRectMax().Y;
            if (room < ImGui.GetFrameHeight() * 5 || ImGui.GetItemRectMin().Y < top + ImGui.GetFrameHeight())
                ImGui.SetScrollHereY(.18f);
        }
        ViewSameLine(TextKey.CloseBalanceEvidence);
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try { if (Button(TextKey.CloseBalanceEvidence, "CloseBalanceOriginal")) { browser.TryCloseBalanceOriginal(s,page.WalletOnly); return; } }
        finally { ImGui.EndDisabled(); }
        if (lookup.Detail is not { } detail || detail.Item.Commit != lookup.Commit)
        { ViewParagraph(T(TextKey.OriginalNumberMissing)); return; }
        var sample = page.Points.First(p => p.CanInspect && p.Commit == lookup.Commit);
        ViewParagraph($"{BalanceAmount(sample, page.WalletOnly)} · {BalanceStatus(sample)}");
        var shown = BeginViewPanel("BalanceOriginal", new(0, Math.Max(ImGui.GetFrameHeight()*5, ImGui.GetFontSize()*13)));
        try
        {
            if (!shown) return;
            ViewParagraph($"{detail.Item.ObservedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");
            DrawObservationDetail(detail, s with { NearbyCauseLogs = lookup.Logs });
        }
        finally { EndViewPanel(); }
    }

    private void DrawBalancePlot(LedgerBrowserState s, HistoricalBalancePage page, bool? unit, int charts)
    {
        var maximum = page.Points.Where(p => p.IsCurrency == unit).Select(p => p.Quantity ?? 0).DefaultIfEmpty().Max();
        var title = charts > 0 ? $"{(page.WalletOnly ? T(TextKey.GilUnit) : UnitLabel(unit))} · " + (maximum == 0 ? "0" : $"0 ~ {maximum:N0}") : T(TextKey.BalanceNoKnownValues);
        ImGui.TextUnformatted(title);
        var origin = ImGui.GetCursorScreenPos();
        var height = charts > 1 ? Math.Max(84, ImGui.GetFontSize()*4) : Math.Max(110, ImGui.GetFontSize()*8);
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), height + (charts > 1 ? 0 : CalendarPlot.LabelSpace));
        var active = !s.Busy && s.Restore is null;
        var clicked = ImGui.InvisibleButton("###HistoricalBalancePlot" + (unit switch { true => "Currency", false => "Item", _ => "Other" }), size);
        var draw = ImGui.GetWindowDrawList();
        var plot = new CalendarPlot(origin, size, ImGui.GetFontSize());
        var known = ImGui.GetColorU32(LedgerColors.Income);
        var unknown = ImGui.GetColorU32(LedgerColors.Expense);
        var selectedColor = ImGui.GetColorU32(ImGuiCol.Text);
        if (page.WindowToUtc <= page.WindowFromUtc) return;
        plot.Axis(page.Points, static p => p.AsOfLocal, page.Points[^1].AsOfLocal);
        var mouse = ImGui.GetMousePos();
        var hitTest = ImGui.IsItemHovered() && plot.InDataArea(mouse.Y);
        var radius = Math.Clamp(plot.Width / page.Points.Length * .38f, 1.25f, 3);
        HistoricalBalancePoint? hovered = null;
        var highlight = Vector2.Zero;
        var closest = Math.Max(10, ImGui.GetFontSize());
        foreach (var point in page.Points)
        {
            var x = plot.TimeX(point.AsOfUtc, page.WindowFromUtc, page.WindowToUtc);
            var y = plot.Bottom - (point.Quantity is { } q && maximum > 0 ? (float)((decimal)q / maximum) * plot.Height : 0);
            var belongs = point.Quantity is null || point.IsCurrency == unit;
            var distance = Math.Abs(mouse.X - x);
            // A closer sample in another unit remains a gap in this plot.
            if (hitTest && distance < closest)
            {
                closest = distance;
                hovered = belongs ? point : null;
                highlight = new(x, y);
            }
            if (!belongs) continue;
            if (point.Quantity is not null) draw.AddCircleFilled(new(x, y), radius, known);
            else
            {
                draw.AddLine(new(x - radius, y - radius), new(x + radius, y + radius), unknown);
                draw.AddLine(new(x - radius, y + radius), new(x + radius, y - radius), unknown);
            }
            if ((page.WalletOnly ? s.WalletOriginal : s.BalanceOriginal) is { } selection && point.CanInspect && point.Commit == selection.Commit)
                draw.AddCircle(new(x,y), radius + 2, selectedColor);
        }
        if (hovered is not { } selected) return;
        plot.Highlight(highlight.X, highlight.X);
        draw.AddCircle(highlight, radius + 3, selectedColor);
        ImGui.BeginTooltip();
        try
        {
            ImGui.TextUnformatted(BalancePointText(selected, page.WalletOnly));
            if (selected.ObservedAt is { } at) ImGui.TextUnformatted($"{at.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} · #{selected.Commit}");
            if (active && selected.CanInspect) ImGui.TextDisabled(T(TextKey.BalanceInspect));
        }
        finally { ImGui.EndTooltip(); }
        if (active && clicked && selected.CanInspect) browser.TryOpenBalanceOriginal(s, selected, page.WalletOnly);
    }
}
