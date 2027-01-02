using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DuckbillLedger.Core;
using DuckbillLedger.Plugin.Localization;
using DuckbillLedger.Plugin.UI;
using DuckbillLedger.Plugin.Diagnostics;
using DuckbillLedger.Infrastructure.Storage;
using DuckbillLedger.Plugin.Capture;
using DuckbillLedger.Plugin.Catalog;
using DuckbillLedger.Infrastructure.Catalog;

namespace DuckbillLedger.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/duckbillledger";
    private const string ShortCommand = "/dbld";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly UiText text = new();
    private readonly WindowSystem windows = new("DuckbillLedger");
    private readonly MainWindow main;
    private readonly LedgerBrowser browser;
    private readonly CharacterCapture capture;
    private readonly AssetNameCache names;
    private readonly PlaceNames places;
    private readonly ObservationProbe probe;
    private readonly DiagnosticsWindow diagnostics;
    private readonly UpdatesWindow updates;
    private readonly ServerBar serverBar;
    private readonly CommandInfo commandInfo;
    private readonly bool readOnlyConfiguration;
    private bool commandRegistered, automaticRecording;
    private bool shortCommandRegistered;
    private bool disposed;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commands, IPluginLog log,
        IFramework framework, IPlayerState player, IClientState client, ICondition conditions, IDataManager data, IGameGui gui,
        IGameInteropProvider interop, ITextureProvider textures, IDtrBar dtr)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.log = log;

        var loaded = pluginInterface.GetPluginConfig();
        var config = loaded as Configuration ?? new Configuration();
        readOnlyConfiguration = loaded is not null && loaded is not Configuration || !config.HasSupportedVersion;
        var recovered = !config.Preferences.IsValid;
        var preferences = config.Preferences.Normalized();
        text.SetLanguage(preferences.Language);
        // Someone who installs the plugin now has no older version to compare with.
        var firstInstall = loaded is null && !(Directory.Exists(pluginInterface.ConfigDirectory.FullName) && Directory.EnumerateFileSystemEntries(pluginInterface.ConfigDirectory.FullName).Any());

        probe = new(pluginInterface, framework, player, log);
        diagnostics = new(text, probe);
        SqliteRuntime.ConfigureNativeDirectory(pluginInterface.AssemblyLocation.DirectoryName
            ?? throw new InvalidOperationException("The registered DuckbillLedger plugin directory is unavailable."));
        var operationLog = log;
        capture = new(pluginInterface, framework, player, client, conditions, log, pluginInterface.ConfigDirectory.FullName, probe.MarkExternalInventoryUse, data, gui, interop);
        serverBar = new(dtr, framework, client, player, log, text, capture, ToggleMain) { Period = preferences.ServerBar };
        browser = new(preferences.DefaultHistoryMonths,
            exception => operationLog.Error(exception, "DuckbillLedger: saved-ledger operation failed"), includeCaptureScope: true,
            saveAnnotation: capture.SaveAnnotationAsync, saveLink: capture.SaveLinkAsync, sessionStart: serverBar.Since);
        var gameNames = new GameAssetNames(data);
        names = new(gameNames.Lookup, exception => operationLog.Error(exception, "DuckbillLedger: item name lookup failed"));
        places = new(gameNames.Place, exception => operationLog.Error(exception, "DuckbillLedger: place name lookup failed"));
        main = new(text, preferences, readOnlyConfiguration, recovered, SavePreferences, OpenDiagnostics, browser, capture, names, places, new GameIcons(data, textures), pluginInterface.ConfigDirectory.FullName);
        updates = new(text, main.MarkUpdatesSeen); main.ShowUpdates = OpenUpdates;
        automaticRecording = preferences.AutomaticRecording;
        if (firstInstall) main.MarkUpdatesSeen();
        commandInfo = new CommandInfo(OnCommand) { HelpMessage = text.Get(TextKey.CommandHelp) };

        try
        {
            probe.Initialize();
            serverBar.Start();
            capture.Initialize();
            // Waits for a loaded character. An unreadable configuration may have turned this off.
            if (automaticRecording && !readOnlyConfiguration) capture.Request(true);
            if (!commands.AddHandler(Command, commandInfo))
                throw new InvalidOperationException("DuckbillLedger command already registered: " + Command);
            commandRegistered = true;
            shortCommandRegistered = commands.AddHandler(ShortCommand, commandInfo);
            if (!shortCommandRegistered) log.Warning("DuckbillLedger: alias {Command} is already registered; use {Primary}", ShortCommand, Command);
            windows.AddWindow(main);
            windows.AddWindow(diagnostics);
            windows.AddWindow(updates);
            pluginInterface.UiBuilder.Draw += Draw;
            pluginInterface.UiBuilder.OpenMainUi += OpenMain;
            pluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
            if (readOnlyConfiguration) log.Warning("DuckbillLedger: unsupported configuration; preferences are read-only");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnCommand(string command, string arguments)
    {
        if (disposed) return;
        if (arguments.Trim().Equals("config", StringComparison.OrdinalIgnoreCase)) main.OpenSettings();
        else if (arguments.Trim().Equals("changelog", StringComparison.OrdinalIgnoreCase)) OpenUpdates();
        else if (arguments.Trim().Equals("probe", StringComparison.OrdinalIgnoreCase)) OpenDiagnostics();
        else main.IsOpen = !main.IsOpen;
    }

    private void ToggleMain() { if (!disposed) main.IsOpen = !main.IsOpen; }
    private void OpenMain() { if (!disposed) main.IsOpen = true; }
    private void OpenSettings() { if (!disposed) main.OpenSettings(); }
    private void OpenUpdates() { if (!disposed) updates.IsOpen = true; }
    private void OpenDiagnostics() { if (!disposed) diagnostics.IsOpen = true; }
    private void Draw()
    {
        if (disposed) return;
        using var theme = main.BeginTheme();
        windows.Draw();
    }

    private bool SavePreferences(Preferences preferences)
    {
        if (disposed || readOnlyConfiguration || !preferences.IsValid) return false;
        try
        {
            pluginInterface.SavePluginConfig(Configuration.From(preferences));
            text.SetLanguage(preferences.Language); serverBar.Period = preferences.ServerBar;
            if (preferences.AutomaticRecording != automaticRecording) capture.Request(automaticRecording = preferences.AutomaticRecording);
            commandInfo.HelpMessage = text.Get(TextKey.CommandHelp);
            return true;
        }
        catch (Exception exception)
        {
            log.Error(exception, "DuckbillLedger: preference save failed");
            return false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        pluginInterface.UiBuilder.Draw -= Draw;
        pluginInterface.UiBuilder.OpenMainUi -= OpenMain;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        // One part that fails to end must not keep the others, or the next load would find them still there.
        End(probe.Dispose);
        End(serverBar.Dispose);
        End(capture.Dispose);
        // Owned jobs finish cancellation/drain with managed values and their SQLite connections.
        End(() => _ = browser.StopAsync());
        End(() => _ = main.StopAssetBrowsingAsync());
        End(() => _ = names.DisposeAsync());
        End(() => _ = places.DisposeAsync());
        if (shortCommandRegistered) End(() => commands.RemoveHandler(ShortCommand));
        if (commandRegistered) End(() => commands.RemoveHandler(Command));
        End(windows.RemoveAllWindows);
    }

    private void End(Action part)
    {
        try { part(); } catch (Exception exception) { log.Error(exception, "DuckbillLedger: a part did not end cleanly"); }
    }
}
