using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Catalog;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Localization;

namespace DuckbillLedger.Plugin.UI;

internal sealed partial class MainWindow
{
    private string selectedAssetKey="";

    private static string HoldingKey(AssetHoldingTotal holding) =>
        LedgerKeys.Asset(holding.Asset) + (holding.IsCurrency ? "/currency" : "/item");

    private bool DrawAssetRefresh(LedgerBrowserState s)
    {
        // Holdings and locations share the same controller as the money dashboard.
        // Keep a pinned query intact when the user visits one of these tabs.
        if (s.Dashboard is not { } view || s.HistoryReturn is null && !s.InspectingMoney)
            return ViewCanRefresh() && browser.RefreshLiveView(capture.Status.Recording);
        var notice = s.SourceReview is not null ? TextKey.PinnedSourceReview :
            s.UnresolvedReview is not null ? TextKey.PinnedUnresolved :
            s.HistoryReturn is not null ? TextKey.PinnedRelated :
            s.PeriodComparison is not null ? TextKey.PinnedMoneyComparison :
            s.WalletBalances is not null ? TextKey.PinnedWallet : TextKey.PinnedMoneyChart;
        ViewParagraph(string.Format(System.Globalization.CultureInfo.CurrentCulture,T(notice),view.Fence));
        ImGui.BeginDisabled(s.Busy || s.Restore is not null);
        try
        {
            if (Button(TextKey.RevisitInspection,"RevisitInspection"))
                historyReturnTab = s.HistoryReturn is not null || s.GilReview is not null ? "History" : "Dashboard";
        }
        finally { ImGui.EndDisabled(); }
        ImGui.Separator();
        return false;
    }

    private void DrawHoldingsView(LedgerBrowserState s)
    {
        if (DrawAssetRefresh(s)) s=s with{Busy=true};
        ViewHelp(TextKey.AssetTotalsNotice);
        if(s.Dashboard is not { } dashboard){assets.SetSource("",[],true);assetSourceKey=assetSearch=selectedAssetKey="";return;}
        var source=$"{s.Path}|{dashboard.Dataset:N}|{dashboard.Revision:N}|{s.Purpose}";
        if(source!=assetSourceKey){assetSourceKey=source;assetSearch=selectedAssetKey="";}
        if(s.AssetTotals.IsDefaultOrEmpty&&!dashboard.Holdings.IsEmpty)
        {
            ImGui.TextWrapped(T(TextKey.OperationFailed)+" "+s.ViewError);
            foreach(var holding in dashboard.Holdings.Take(200))
            {ImGui.TextWrapped(AssetCaption(holding.Asset,holding.Name,s));DrawHoldingLocation(holding,s);}
            return;
        }
        assets.SetSource(source,s.AssetTotals,s.Purpose==LedgerPurpose.Offline);
        if(s.ViewError is not null)ImGui.TextWrapped(T(TextKey.OperationFailed)+" "+s.ViewError);
        if(dashboard.Holdings.IsEmpty)ImGui.TextWrapped(T(!dashboard.Coverage.IsEmpty&&dashboard.Coverage.All(c=>c.Coverage==DomainCoverage.LastKnown)?TextKey.ConfirmedEmpty:TextKey.NoObservedHoldings));
        if(ViewInput(TextKey.AssetSearch,"AssetSearch",ref assetSearch,256))assets.Search(assetSearch);
        if(Button(TextKey.AssetSearchClear,"ClearAssetSearch")){assetSearch="";assets.Search("");}
        if(ImGui.IsItemHovered())ImGui.SetTooltip(T(TextKey.AssetSearchNotice));
        var page=assets.State;
        if(page.Busy&&page.Items.IsEmpty){ImGui.TextWrapped(T(TextKey.AssetNamesLoading));return;}
        if(page.Error is not null){ImGui.TextWrapped(T(TextKey.OperationFailed)+" "+page.Error);return;}
        ImGui.TextDisabled($"{T(TextKey.AssetMatches)} {page.Matched:N0}/{page.Total:N0} · {page.Page+1:N0}/{Math.Max(1,(page.Matched+SavedAssetBrowser.PageSize-1)/SavedAssetBrowser.PageSize):N0}");
        ImGui.BeginDisabled(page.Page==0);
        try{if(Button(TextKey.AssetPagePrevious,"AssetPrevious")){assets.Move(-1);return;}}finally{ImGui.EndDisabled();}
        ViewSameLine(TextKey.AssetPageNext);ImGui.BeginDisabled((page.Page+1)*SavedAssetBrowser.PageSize>=page.Matched);
        try{if(Button(TextKey.AssetPageNext,"AssetNext")){assets.Move(1);return;}}finally{ImGui.EndDisabled();}
        var widths=ViewWidths("Assets",page,()=>new[]
        {
            ViewFit(TextKey.RelatedHistory,9,[T(TextKey.RelatedHistory)],button:true),
            ViewFit(TextKey.Assets,17,page.Items.Select(row=>FormatAssetName(row.Holding.Asset,row.Name))),
            ViewFit(TextKey.KnownLocationTotal,10,page.Items.Select(row=>row.Holding.KnownQuantity?.ToString("N0")??T(TextKey.Unknown))),
            ViewFit(TextKey.ViewState,11,page.Items.Select(row=>T(row.Holding.Incomplete?TextKey.IncompleteCoverage:TextKey.LastKnown))),
            ViewColumn(TextKey.Locations,2),
        });
        // Each name has a second line for its unit. Reserve both lines even for
        // a two-row result so the second selection isn't under the scrollbar.
        if(ImGui.BeginTable("AssetRows",5,ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH,
            new(0,ViewTableHeight(page.Items.Length*2,10)),widths.Sum()+ImGui.GetStyle().CellPadding.X*10))
        {
            try
            {
                var headers=new[]{TextKey.RelatedHistory,TextKey.Assets,TextKey.KnownLocationTotal,TextKey.ViewState,TextKey.Locations};
                ImGui.TableSetupScrollFreeze(1,1);for(var i=0;i<headers.Length;i++)ImGui.TableSetupColumn(T(headers[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
                // Act after the last row. Leaving early dropped the rows below for a frame and moved the scroll position.
                AssetHoldingTotal? history=null;
                foreach(var row in page.Items)
                {
                    var holding=row.Holding;var key=HoldingKey(holding);ImGui.PushID(key);
                    try
                    {
                        ImGui.TableNextRow();ImGui.TableNextColumn();
                        ImGui.BeginDisabled(s.Busy);
                        try{if(Button(TextKey.RelatedHistory,"AssetRelated"))history=holding;}finally{ImGui.EndDisabled();}
                        ImGui.TableNextColumn();
                        if(ImGui.Selectable(FormatAssetName(holding.Asset,row.Name)+"###AssetSelect",selectedAssetKey==key))selectedAssetKey=selectedAssetKey==key?"":key;
                        if(ImGui.IsItemHovered())ImGui.SetTooltip(FormatAssetName(holding.Asset,row.Name)+" · "+UnitLabel(holding.IsCurrency));
                        ImGui.TextDisabled(UnitLabel(holding.IsCurrency));
                        ImGui.TableNextColumn();ImGui.TextUnformatted(holding.KnownQuantity?.ToString("N0")??T(TextKey.Unknown));
                        ImGui.TableNextColumn();ViewQuality(T(holding.Incomplete?TextKey.IncompleteCoverage:TextKey.LastKnown),holding.Incomplete);
                        ImGui.TableNextColumn();ImGui.TextUnformatted(holding.Locations.Length.ToString("N0"));
                    }
                    finally{ImGui.PopID();}
                }
                if(history is not null){OpenRelatedHistory(s,s.Filter.ForAsset(history.Asset,history.IsCurrency),HistoryOrigin.Assets);return;}
            }
            finally{ImGui.EndTable();}
        }
        var selected=page.Items.FirstOrDefault(r=>HoldingKey(r.Holding)==selectedAssetKey);
        ImGui.Spacing();
        if(selected is null){ImGui.TextWrapped(T(TextKey.ViewSelectAsset));return;}
        ImGui.PushTextWrapPos(0);
        try{ImGui.TextColored(LedgerColors.Accent,FormatAssetName(selected.Holding.Asset,selected.Name)+" · "+UnitLabel(selected.Holding.IsCurrency));}
        finally{ImGui.PopTextWrapPos();}
        var shown=BeginViewPanel("AssetLocations",new(0,ViewTableHeight(selected.Holding.Locations.Length,7)));
        try{if(shown)foreach(var location in selected.Holding.Locations)DrawHoldingLocation(location,s);}
        finally{EndViewPanel();}
    }

    private CharacterCaptureScopeSnapshot? liveScope,liveScopeOf;
    private System.Collections.Immutable.ImmutableArray<uint> liveScopeAbsent=[];

    // The same object is returned until something changes, because the column widths follow it.
    private CharacterCaptureScopeSnapshot? ScopeNow(LedgerBrowserState s)
    {
        if(s.CaptureScope is not { } scope)return null;
        var status=capture.Status;
        var live=status.Recording.Phase==RecordingPhase.Ready&&status.Recording.Path==s.Path;
        var absent=CharacterCaptureScope.AbsentWallets(live?status.Readback:null);
        if(!ReferenceEquals(liveScopeOf,scope)||!liveScopeAbsent.SequenceEqual(absent))
        {liveScopeOf=scope;liveScopeAbsent=absent;liveScope=CharacterCaptureScope.WithAbsentWallets(scope,s.Character,absent);}
        return liveScope;
    }

    private string ScopeAbsent(CharacterCaptureScopeSnapshot scope)=>(scope.LastSeen>0?$" · {T(TextKey.ScopeLastSeen)} {scope.LastSeen}":"")+(scope.NotInGame>0?$" · {T(TextKey.ScopeNotInGame)} {scope.NotInGame}":"");

    private void DrawCoverageView(LedgerBrowserState s)
    {
        if (DrawAssetRefresh(s)) s=s with{Busy=true};
        ViewHelp(TextKey.ScopeNotice);
        if(s.Dashboard is not { } dashboard)return;
        var current=ScopeNow(s);
        if(current is { Supported: >0 } scope)
            ImGui.TextWrapped($"{T(TextKey.ScopeSupported)} {scope.Supported} · {T(TextKey.LastKnown)} {scope.LastKnown} · {T(TextKey.CoverageGap)} {scope.Gaps-scope.LastSeen} · {T(TextKey.NeverObserved)} {scope.NeverObserved} · {T(TextKey.Unverified)} {scope.Unverified}{ScopeAbsent(scope)}");
        else ImGui.TextWrapped(T(TextKey.ScopeOutsideRegistry));
        IEnumerable<CaptureScopeDomain> domains=current is { } registered?registered.Domains:
            dashboard.Coverage.Select(c=>new CaptureScopeDomain(c.Domain,false,c.Coverage switch{DomainCoverage.LastKnown=>ScopeObservation.LastKnown,DomainCoverage.Gap=>ScopeObservation.Gap,_=>ScopeObservation.Unverified},c));
        ImGui.Checkbox(T(TextKey.ScopeAttentionOnly)+"###LocationsAttention",ref scopeAttentionOnly);
        var rows=domains.Where(r=>!scopeAttentionOnly||r.NeedsReview).ToArray();
        string LocationName(CaptureScopeDomain row) => Location(row.Domain,s)+(row.Supported?"":" · "+T(TextKey.ScopeOutsideRegistry));
        TextKey ObservationLabel(CaptureScopeDomain row) => row.LastSeen?TextKey.ScopeLastSeen:row.Observation switch{ScopeObservation.LastKnown=>TextKey.LastKnown,ScopeObservation.Gap=>TextKey.CoverageGap,ScopeObservation.Unverified=>TextKey.Unverified,ScopeObservation.NotInGame=>TextKey.ScopeNotInGame,_=>TextKey.NeverObserved};
        var widths=ViewWidths(scopeAttentionOnly?"LocationsAttention":"Locations",(object?)current??dashboard,()=>new[]
        {
            // The empty-list message uses the first column, so keep its room.
            rows.Length==0?ViewColumn(TextKey.RelatedHistory,9):ViewFit(TextKey.RelatedHistory,9,[T(TextKey.RelatedHistory)],button:true),
            ViewFit(TextKey.Locations,19,rows.Select(LocationName)),
            ViewFit(TextKey.ViewState,12,rows.Select(row=>T(ObservationLabel(row)))),
            ViewFit(TextKey.ViewCommit,12,rows.Select(row=>row.Stored is { } saved?$"#{saved.Commit}":T(TextKey.Unknown))),
        });
        if(!ImGui.BeginTable("LocationRows",4,ImGuiTableFlags.ScrollX|ImGuiTableFlags.ScrollY|ImGuiTableFlags.RowBg|ImGuiTableFlags.BordersInnerH,
            new(0,ViewTableHeight(rows.Length,18)),widths.Sum()+ImGui.GetStyle().CellPadding.X*8))return;
        try
        {
            var headers=new[]{TextKey.RelatedHistory,TextKey.Locations,TextKey.ViewState,TextKey.ViewCommit};ImGui.TableSetupScrollFreeze(1,1);
            for(var i=0;i<4;i++)ImGui.TableSetupColumn(T(headers[i]),ImGuiTableColumnFlags.WidthFixed,widths[i]);ImGui.TableHeadersRow();
            // Act after the last row. Leaving early dropped the rows below for a frame and moved the scroll position.
            LedgerDomain? history=null;
            foreach(var row in rows)
            {
                ImGui.PushID(row.Domain.ToString());
                try
                {
                    ImGui.TableNextRow();ImGui.TableNextColumn();ImGui.BeginDisabled(s.Busy);
                    try{if(Button(TextKey.RelatedHistory,"LocationHistory"))history=row.Domain;}finally{ImGui.EndDisabled();}
                    var location=LocationName(row);
                    ImGui.TableNextColumn();ImGui.TextUnformatted(location);
                    if(ImGui.IsItemHovered())ImGui.SetTooltip(location+"\n"+(row.LastSeen?T(TextKey.ScopeLastSeenNotice)+"\n":"")+(row.Stored is { } saved?$"{T(TextKey.ViewCommit)} #{saved.Commit}\n{saved.Reason}":T(row.Observation==ScopeObservation.NotInGame?TextKey.ScopeNotInGameNotice:TextKey.NeverObservedNotice)));
                    ImGui.TableNextColumn();ViewQuality(T(ObservationLabel(row)),row.NeedsReview);
                    ImGui.TableNextColumn();ImGui.TextUnformatted(row.Stored is { } stored?$"#{stored.Commit}":T(TextKey.Unknown));
                }
                finally{ImGui.PopID();}
            }
            if(rows.Length==0){ImGui.TableNextRow();ImGui.TableNextColumn();ImGui.TextWrapped(T(TextKey.NoScopeAttention));}
            if(history is not null)OpenRelatedHistory(s,s.Filter.ForLocation(history.ToString()!),HistoryOrigin.Locations);
        }
        finally{ImGui.EndTable();}
    }
}
