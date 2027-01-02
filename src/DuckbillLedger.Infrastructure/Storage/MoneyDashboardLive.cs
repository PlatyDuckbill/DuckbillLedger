using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public enum MoneyDashboardMode { Unavailable, Following, Paused, Snapshot, Inspecting, Busy, Stopped, Error, Interrupted }
public sealed record MoneyDashboardLiveStatus(MoneyDashboardMode Mode, bool PendingSavedChanges, bool PeriodChanged = false);

public sealed partial class LedgerBrowser
{
    /// <summary>Managed recorder/browser metadata only. Does not start a query or read disk/game objects.</summary>
    public MoneyDashboardLiveStatus MoneyDashboardStatus(CharacterRecordingStatus recording, bool enabled = true, bool inspecting = false)
    {
        lock (gate)
        {
            var saved = SavedView(recording);
            if (stopped || saved is null || state.Purpose != LedgerPurpose.Character || state.Dashboard is not { } view ||
                state.MoneyFlow is not { } money || money.Dataset != view.Dataset || money.Revision != view.Revision || money.Fence != view.Fence ||
                state.Character != saved.Session.Character || !string.Equals(state.Path, saved.Path, StringComparison.OrdinalIgnoreCase))
                return new(MoneyDashboardMode.Unavailable, false);
            var pending = state.LiveSession != saved.Session.Id || saved.Storage.LastCommit > view.Fence || saved.Storage.CleanShutdown != view.CleanShutdown;
            var currentRange = state.UsesDefaultPeriod || state.MoneyPeriod is { } preset && MoneyPeriods.Follows(preset);
            var current = currentRange && state.Filter.ItemId is null && state.Filter.ExactAsset is null && state.Filter.Domain is null && state.Filter.Confidence is null &&
                state.Filter.Cause is null && state.Filter.Named is null && !state.Filter.GapsOnly && !state.Filter.UnresolvedMoneyOnly;
            var periodChanged = current && MoneyPeriodChanged(state);
            if (state.Busy) return new(MoneyDashboardMode.Busy, pending, periodChanged);
            if (state.Error is not null) return new(MoneyDashboardMode.Error, pending, periodChanged);
            if (!enabled) return new(MoneyDashboardMode.Paused, pending, periodChanged);
            if (!current)
                return new(MoneyDashboardMode.Snapshot, pending);
            if (inspecting || state.Restore is not null || state.InspectingMoney || state.HistoryReturn is not null)
                return new(MoneyDashboardMode.Inspecting, pending, periodChanged);
            if (recording.Phase != RecordingPhase.Stopped)
                return new(MoneyDashboardMode.Following, pending, periodChanged);
            return new(saved.Storage.CleanShutdown && !saved.Storage.HasPendingWrites
                ? MoneyDashboardMode.Stopped : MoneyDashboardMode.Interrupted, pending, periodChanged);
        }
    }

    /// <summary>Visible current dashboard only. The committed-status throttle (see LiveRefreshInterval)
    /// is shared with holdings/location refresh. Never interrupts a user operation.</summary>
    public bool RefreshMoneyDashboard(CharacterRecordingStatus recording, bool enabled = true, bool inspecting = false)
    {
        lock (gate)
        {
            var status = MoneyDashboardStatus(recording, enabled, inspecting);
            return (status.PendingSavedChanges || status.PeriodChanged) && (status.Mode is MoneyDashboardMode.Following or MoneyDashboardMode.Stopped or MoneyDashboardMode.Interrupted) &&
                RefreshSavedView(recording, status.PeriodChanged, withChart: true);
        }
    }

    public bool TryFollowMoneyDashboard(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.Purpose != LedgerPurpose.Character) return false;
            FollowMoneyDashboard();
            return true;
        }
    }

    public void FollowMoneyDashboard() => Start(async (s, token) =>
    {
        if (s.Path is null || s.Purpose != LedgerPurpose.Character || s.Restore is not null)
            throw new InvalidOperationException("Open a character ledger and finish its restore preview first.");
        return await LoadAsync(s with { Filter = new(s.Filter.Range), UsesDefaultPeriod = true, MoneyPeriod = null }, token).ConfigureAwait(false);
    });

    /// <summary>Ends related history, inspections and every condition, but keeps the period.</summary>
    public bool TryShowWholePeriod(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected)) return false;
            Start((s, token) =>
            {
                var back = s.HistoryReturn;
                return LoadAsync(s with { Filter = new((back?.Filter ?? s.Filter).Range), HistoryReturn = null,
                    UsesDefaultPeriod = back?.UsesDefaultPeriod ?? s.UsesDefaultPeriod, MoneyPeriod = back is null ? s.MoneyPeriod : back.MoneyPeriod }, token);
            });
            return true;
        }
    }

    /// <summary>Conditions are kept only when they are given. They must not name a period of their own.</summary>
    public void SelectMoneyPeriod(MoneyPeriodPreset preset, HistoryFilter? conditions = null) => Start(async (s, token) =>
    {
        if (s.Path is null || s.Restore is not null) throw new InvalidOperationException("Open a ledger and finish its restore preview first.");
        int months; lock (gate) months = defaultMonths;
        var range = MoneyPeriods.Range(preset, timeProvider.GetUtcNow(), timeProvider.LocalTimeZone, months, SessionStart(s));
        return await LoadAsync(s with { Filter = conditions is null ? new(range) : conditions with { Range = range }, HistoryReturn = null, UsesDefaultPeriod = preset == MoneyPeriodPreset.DefaultRecent, MoneyPeriod = preset }, token).ConfigureAwait(false);
    });

    private bool MoneyPeriodChanged(LedgerBrowserState s)
    {
        var now = timeProvider.GetUtcNow(); var zone = timeProvider.LocalTimeZone;
        if (TimeZoneInfo.ConvertTime(s.Filter.Range.ToUtc, zone).Date != TimeZoneInfo.ConvertTime(now, zone).Date) return true;
        return (s.MoneyPeriod is MoneyPeriodPreset.Today or MoneyPeriodPreset.ThisWeek or MoneyPeriodPreset.ThisMonth or MoneyPeriodPreset.ThisSession) &&
            MoneyPeriods.Range(s.MoneyPeriod.Value, now, zone, defaultMonths, SessionStart(s)).FromUtc != s.Filter.Range.FromUtc;
    }

    private static ClosedRecording? SavedView(CharacterRecordingStatus recording) =>
        recording.Phase == RecordingPhase.Ready && recording.Path is { } path && recording.Storage is { } storage
            ? new(recording.Session, path, storage)
            : recording.Phase == RecordingPhase.Stopped ? recording.LastClosed : null;
}
