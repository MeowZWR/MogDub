using System;
using System.Threading;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MogDub.Core;
using MogDub.UI;

namespace MogDub;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/mogdub";
    private const int SyncIntervalFrames = 30;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;
    private readonly ICommandManager commandManager;
    private readonly IFramework framework;
    private readonly IChatGui chatGui;

    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly OnlineTranslationService onlineService;
    private readonly TextRecorder recorder;
    private readonly PluginContextTracker contextTracker;
    private readonly PluginCommandService commandService;
    private readonly ImGuiHookManager hookManager;
    private readonly DtrBarTranslator dtrBarTranslator;
    private readonly ContextMenuTranslator contextMenuTranslator;
    private readonly NamePlateTranslator namePlateTranslator;
    private readonly WindowSystem windowSystem;
    private readonly DiagnosticWindow diagnosticWindow;
    private readonly MainWindow mainWindow;

    private int frameCounter;
    private int pendingContextSync;
    private bool disposed;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IPluginLog log,
        IGameInteropProvider interopProvider,
        ICommandManager commandManager,
        IFramework framework,
        IChatGui chatGui,
        IObjectTable objectTable,
        IDtrBar dtrBar,
        IContextMenu contextMenu,
        INamePlateGui namePlateGui)
    {
        this.pluginInterface = pluginInterface;
        this.log = log;
        this.commandManager = commandManager;
        this.framework = framework;
        this.chatGui = chatGui;

        this.configuration = this.pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        this.configuration.Initialize(this.pluginInterface);

        var configDir = this.pluginInterface.GetPluginConfigDirectory();

        this.repository = new TranslationRepository(configDir, this.configuration, msg => this.log.Warning(msg));

        this.onlineService = new OnlineTranslationService(
            this.configuration,
            this.repository,
            this.log,
            () => Interlocked.Exchange(ref this.pendingContextSync, 1));

        this.recorder = new TextRecorder(objectTable);
        this.contextTracker = new PluginContextTracker(this.pluginInterface, this.configuration, this.repository, this.log);
        this.commandService = new PluginCommandService(
            this.pluginInterface,
            this.commandManager,
            this.contextTracker,
            this.repository,
            this.log);
        this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
        this.repository.ReloadAll();
        this.repository.StartWatching();
        this.hookManager = new ImGuiHookManager(this.configuration, this.recorder, interopProvider, this.log);
        this.dtrBarTranslator = new DtrBarTranslator(
            dtrBar,
            this.configuration,
            this.repository,
            this.recorder,
            this.log);
        this.contextMenuTranslator = new ContextMenuTranslator(
            contextMenu,
            this.pluginInterface,
            this.contextTracker,
            this.configuration,
            this.repository,
            this.recorder,
            this.log);
        this.namePlateTranslator = new NamePlateTranslator(
            namePlateGui,
            this.pluginInterface,
            this.contextTracker,
            this.configuration,
            this.repository,
            this.recorder,
            this.log);

        this.windowSystem = new WindowSystem("MogDub");
        this.diagnosticWindow = new DiagnosticWindow(
            this.configuration,
            this.repository,
            this.onlineService,
            this.contextTracker,
            this.hookManager,
            this.dtrBarTranslator,
            this.contextMenuTranslator,
            this.namePlateTranslator);
        this.mainWindow = new MainWindow(
            this.configuration,
            this.repository,
            this.onlineService,
            this.recorder,
            this.contextTracker,
            this.commandService,
            this.hookManager,
            this.dtrBarTranslator,
            this.contextMenuTranslator,
            this.namePlateTranslator,
            this.diagnosticWindow,
            this.log);
        this.windowSystem.AddWindow(this.mainWindow);
        this.windowSystem.AddWindow(this.diagnosticWindow);

        this.commandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "打开 MogDub 莫古同传主窗口；支持参数: on | off | record | reload | diag",
        });

        this.pluginInterface.UiBuilder.Draw += this.DrawUi;
        this.pluginInterface.UiBuilder.OpenMainUi += this.OpenMainUi;
        this.pluginInterface.UiBuilder.OpenConfigUi += this.OpenMainUi;
        this.pluginInterface.UiBuilder.DefaultFontChanged += this.OnDefaultFontChanged;
        this.framework.Update += this.OnFrameworkUpdate;

        // Background silent manifest refresh + auto-update check (never blocks main thread)
        this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: false);

        var hookStatuses = this.hookManager.GetHookStatuses();
        var healthyHooks = 0;
        for (var i = 0; i < hookStatuses.Count; i++)
        {
            if (hookStatuses[i].IsHealthy)
            {
                healthyHooks++;
            }
        }

        this.log.Information(
            $"[MogDub] 初始化完成: ContextTracker={(this.contextTracker.IsHealthy ? "Healthy" : this.contextTracker.StatusMessage)}, " +
            $"Dtr={(this.dtrBarTranslator.IsHealthy ? "Healthy" : this.dtrBarTranslator.StatusMessage)}, " +
            $"ContextMenu={(this.contextMenuTranslator.IsHealthy ? "Healthy" : this.contextMenuTranslator.StatusMessage)}, " +
            $"NamePlate={(this.namePlateTranslator.IsHealthy ? "Healthy" : this.namePlateTranslator.StatusMessage)}, " +
            $"DiscoveredPlugins={this.contextTracker.GetDiscoveredPlugins().Count}, " +
            $"Hooks={healthyHooks}/{hookStatuses.Count}, " +
            $"Translations={this.repository.GetAllPluginInfos().Count}");
    }

    private void OnCommand(string command, string args)
    {
        var subCommand = args.Trim();
        if (string.IsNullOrEmpty(subCommand))
        {
            this.mainWindow.Toggle();
            return;
        }

        if (string.Equals(subCommand, "on", StringComparison.OrdinalIgnoreCase))
        {
            this.configuration.GlobalEnabled = true;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
            this.chatGui.Print("[MogDub 莫古同传] 全局汉化已开启。");
            return;
        }

        if (string.Equals(subCommand, "off", StringComparison.OrdinalIgnoreCase))
        {
            this.configuration.GlobalEnabled = false;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
            this.chatGui.Print("[MogDub 莫古同传] 全局汉化已紧急关闭。");
            return;
        }

        if (string.Equals(subCommand, "record", StringComparison.OrdinalIgnoreCase))
        {
            if (this.configuration.RecordingEnabled)
            {
                var previousTarget = this.configuration.RecordingTargetPlugin;
                this.configuration.RecordingEnabled = false;
                this.configuration.RecordingTargetPlugin = null;
                this.configuration.Save();
                var targetInfo = string.IsNullOrWhiteSpace(previousTarget) ? string.Empty : $"（{previousTarget}）";
                this.chatGui.Print($"[MogDub 莫古同传] 已停止运行时文本录制{targetInfo}。");
            }
            else if (!string.IsNullOrWhiteSpace(this.configuration.RecordingTargetPlugin))
            {
                this.configuration.RecordingEnabled = true;
                this.configuration.Save();
                this.chatGui.Print($"[MogDub 莫古同传] 已开始录制 {this.configuration.RecordingTargetPlugin}。");
            }
            else
            {
                this.chatGui.Print("[MogDub 莫古同传] 当前未指定录制目标插件，请打开 /mogdub 窗口切换至「译制模式」为指定插件点击录制。");
            }

            return;
        }

        if (string.Equals(subCommand, "reload", StringComparison.OrdinalIgnoreCase))
        {
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.repository.ReloadAll();
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
            this.chatGui.Print("[MogDub 莫古同传] 已重载全部插件翻译词典，并触发后台刷新在线索引。");
            return;
        }

        if (string.Equals(subCommand, "diag", StringComparison.OrdinalIgnoreCase))
        {
            this.diagnosticWindow.Toggle();
            return;
        }

        this.mainWindow.Toggle();
    }

    private void DrawUi()
    {
        // Re-apply DTR translations after all plugins' Framework.Update handlers have finished,
        // so plugins that overwrite IDtrBarEntry.Text every frame (e.g. LazyLoot) don't clobber translations.
        this.dtrBarTranslator.Update();
        this.windowSystem.Draw();
    }

    private void OpenMainUi()
    {
        this.mainWindow.IsOpen = true;
    }

    private void OnDefaultFontChanged()
    {
        GlyphGuard.InvalidateCache();
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        PluginContextTracker.ResetThreadContext();
        ImGuiHookManager.ResetThreadState();
        this.repository.ProcessDeferredDisposals();
        this.repository.CheckGracePeriodExpirations();
        this.recorder.UpdatePlayerNameCache(this.configuration.RecordingEnabled);
        this.dtrBarTranslator.Update();

        if (Interlocked.Exchange(ref this.pendingContextSync, 0) != 0)
        {
            this.frameCounter = 0;
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
            return;
        }

        this.frameCounter++;
        if (this.frameCounter >= SyncIntervalFrames)
        {
            this.frameCounter = 0;
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
        }
    }

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;

        this.commandManager.RemoveHandler(CommandName);
        this.framework.Update -= this.OnFrameworkUpdate;
        this.pluginInterface.UiBuilder.Draw -= this.DrawUi;
        this.pluginInterface.UiBuilder.OpenMainUi -= this.OpenMainUi;
        this.pluginInterface.UiBuilder.OpenConfigUi -= this.OpenMainUi;
        this.pluginInterface.UiBuilder.DefaultFontChanged -= this.OnDefaultFontChanged;

        // Strictly ordered teardown: onlineService -> native translators -> hooks -> contextTracker -> repository -> UI
        this.onlineService.Dispose();
        this.namePlateTranslator.Dispose();
        this.contextMenuTranslator.Dispose();
        this.dtrBarTranslator.Dispose();
        this.hookManager.Dispose();
        try
        {
            foreach (var item in this.recorder.GetAllObservedSnapshots())
            {
                this.repository.MergeObservedCaptureCache(
                    item.InternalName,
                    item.PluginVersion,
                    item.ObservedTexts,
                    item.PatternSamples);
            }
        }
        catch
        {
            // Ignore best-effort flush errors during plugin teardown
        }

        this.contextTracker.Dispose();
        this.repository.Dispose();
        this.windowSystem.RemoveAllWindows();
        this.mainWindow.Dispose();
        this.diagnosticWindow.Dispose();
    }
}
