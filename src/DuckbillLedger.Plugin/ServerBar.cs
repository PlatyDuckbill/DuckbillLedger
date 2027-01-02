using System.Diagnostics;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Capture;
using DuckbillLedger.Plugin.Localization;
using DuckbillLedger.Plugin.UI;

namespace DuckbillLedger.Plugin;

/// <summary>Knows since when the character is in the game, and keeps one amount in the server info bar. Both look at numbers that are
/// already there; the ledger itself is read on another thread, and only after something was saved.</summary>
internal sealed class ServerBar : IDisposable
{
    private const string Title = "DuckbillLedger";
    // Kept by the game's process, so a new session begins with a login and not with a new load of the plugin.
    private const string LoginData = "DuckbillLedger.Login";
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500), Retry = TimeSpan.FromSeconds(5);
    private readonly IDtrBar bar;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IPlayerState player;
    private readonly IPluginLog log;
    private readonly UiText text;
    private readonly CharacterCapture capture;
    private readonly Action pressed;
    private readonly LoginTime login = new(AppDomain.CurrentDomain.GetData(LoginData) as string);
    private readonly MoneyGlance glance;
    private IDtrBarEntry? entry;
    private MoneyGlanceValue? shown;
    private string? language;
    private long lastLook, lastTry;
    private bool entryFailed, started, disposed;

    public ServerBar(IDtrBar bar, IFramework framework, IClientState client, IPlayerState player, IPluginLog log, UiText text, CharacterCapture capture, Action pressed)
    {
        this.bar = bar; this.framework = framework; this.client = client; this.player = player; this.log = log; this.text = text; this.capture = capture; this.pressed = pressed;
        glance = new(exception => log.Error(exception, "DuckbillLedger: the amount for the server info bar could not be read"));
    }

    public ServerBarPeriod Period { get; set; }

    public DateTimeOffset? Since(CharacterKey character) => login.Since(character);

    /// <summary>Before the recorder starts, so that the login is known when its ledger opens.</summary>
    public void Start()
    {
        if (started || disposed) return;
        client.Login += LoggedIn; framework.Update += Update; started = true;
    }

    private void LoggedIn() => login.LoggedIn(DateTimeOffset.UtcNow);

    private void Update(IFramework _)
    {
        if (disposed) return;
        if (client.IsLoggedIn && player.IsLoaded && player.ContentId != 0 && login.Seen(new(GameRegion.Korea, player.ContentId), DateTimeOffset.UtcNow))
            AppDomain.CurrentDomain.SetData(LoginData, login.Kept);
        if (lastLook != 0 && Stopwatch.GetElapsedTime(lastLook) < Step) return;
        lastLook = Stopwatch.GetTimestamp();
        if (Period == ServerBarPeriod.Off) { Hide(); return; }
        var recording = capture.Recording; var since = recording.Phase == RecordingPhase.Ready ? login.Since(recording.Session.Character) : null;
        glance.Follow(recording, Period == ServerBarPeriod.ThisSession && since is not null ? MoneyPeriodPreset.ThisSession : MoneyPeriodPreset.Today, since);
        if (recording.Phase != RecordingPhase.Ready || glance.Value is not { } value) { Hide(); return; }
        Show(value);
    }

    private void Show(MoneyGlanceValue value)
    {
        if (entry is null && !Find()) return;
        if (value == shown && language == text.LanguageCode) return;
        entry!.Text = ServerBarText.Line(text, value) + (char)SeIconChar.Gil; entry.Tooltip = ServerBarText.Tooltip(text, value); entry.Shown = true;
        shown = value; language = text.LanguageCode;
    }

    private void Hide()
    {
        if (entry is null || shown is null) return;
        entry.Shown = false; shown = null;
    }

    // Right after the plugin was loaded again, its old entry can still be there for a moment.
    private bool Find()
    {
        if (lastTry != 0 && Stopwatch.GetElapsedTime(lastTry) < Retry) return false;
        lastTry = Stopwatch.GetTimestamp();
        try
        {
            entry = bar.Get(Title); entry.Shown = false; entry.OnClick = _ => { if (!disposed) pressed(); };
            return true;
        }
        catch (Exception exception)
        {
            if (!entryFailed) log.Warning(exception, "DuckbillLedger: the server info bar is not available yet");
            entryFailed = true; return false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (started) { client.Login -= LoggedIn; framework.Update -= Update; }
        _ = glance.StopAsync();
        entry?.Remove();
    }
}
