using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed partial class MainWindow : Window, IDisposable
{
    private enum CardRunState
    {
        Active,
        Standby,
        Disabled,
    }

    private const float CardRightIconBtnBaseWidth = 26f;
    private const string StandbyTooltip = "目标插件当前未运行，处于待机状态，未加载词库内存。";

    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly OnlineTranslationService onlineService;
    private readonly TextRecorder recorder;
    private readonly PluginContextTracker contextTracker;
    private readonly PluginCommandService commandService;
    private readonly ImGuiHookManager hookManager;
    private readonly DtrBarTranslator dtrBarTranslator;
    private readonly DiagnosticWindow diagnosticWindow;
    private readonly IPluginLog log;
    private readonly HashSet<uint> hoveredIconIds = new();
    private readonly ConcurrentDictionary<string, byte> activeStaticScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> cachedBackupCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly LightlessAtmosphere lightlessAtmosphere = new();
    private readonly StatusNoticeManager noticeManager = new();

    private UiThemeScope activeThemeScope;
    private UiThemeStyle activeFrameStyle = UiThemeStyle.Dalamud;

    private string pluginSearchFilter = string.Empty;
    private string? expandedPluginName;
    private string? pressedHeaderPluginName;
    private uint pressedNameLeftId;
    private uint pressedNameRightId;
    private string? pendingRemovePlugin;
    private bool focusRemoveConfirmWindow;
    private bool positionRemoveConfirmWindow;
    private Vector2 removeConfirmAnchorPos;
    private bool removeAlsoDeleteOfficialFile = true;
    private bool removeAlsoArchiveUserOverride = true;
    private int importDialogActive;
    private int isPublishingTranslation;

    public MainWindow(
        Configuration configuration,
        TranslationRepository repository,
        OnlineTranslationService onlineService,
        TextRecorder recorder,
        PluginContextTracker contextTracker,
        PluginCommandService commandService,
        ImGuiHookManager hookManager,
        DtrBarTranslator dtrBarTranslator,
        DiagnosticWindow diagnosticWindow,
        IPluginLog log)
        : base("MogDub - 莫古同传###MogDubMainWindow")
    {
        this.configuration = configuration;
        this.repository = repository;
        this.onlineService = onlineService;
        this.recorder = recorder;
        this.contextTracker = contextTracker;
        this.commandService = commandService;
        this.hookManager = hookManager;
        this.dtrBarTranslator = dtrBarTranslator;
        this.diagnosticWindow = diagnosticWindow;
        this.log = log;

        this.onlineService.StatusNoticeReceived += this.OnOnlineStatusNotice;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 360),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        this.Size = new Vector2(480, 520);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PreDraw()
    {
        this.activeFrameStyle = this.configuration.ThemeStyle.Normalize();
        if (this.activeFrameStyle != UiThemeStyle.Lightless)
        {
            this.lightlessAtmosphere.Reset();
        }

        this.AllowBackgroundBlur = this.activeFrameStyle != UiThemeStyle.Lightless;
        this.activeThemeScope = UiThemeScope.Push(this.activeFrameStyle);
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        this.activeThemeScope.Pop();
    }

    public override void Draw()
    {
        if (this.activeFrameStyle == UiThemeStyle.Lightless)
        {
            LightlessAtmosphere.DrawBackdrop();
            this.lightlessAtmosphere.DrawWindowAtmosphere();
        }

        var loadedPlugins = this.contextTracker.GetDiscoveredPluginInfos();
        var loadedByName = new Dictionary<string, DiscoveredPluginInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < loadedPlugins.Count; i++)
        {
            loadedByName[loadedPlugins[i].InternalName] = loadedPlugins[i];
        }

        var infos = this.repository.GetAllPluginInfos();
        var infoByName = new Dictionary<string, PluginTranslationInfo>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < infos.Count; i++)
        {
            infoByName[infos[i].InternalName] = infos[i];
        }

        var managedAndLoadedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in infoByName.Keys)
        {
            managedAndLoadedNames.Add(name);
        }

        foreach (var managed in this.configuration.ManagedPlugins)
        {
            if (!string.IsNullOrWhiteSpace(managed))
            {
                managedAndLoadedNames.Add(managed);
            }
        }

        var sortedNames = managedAndLoadedNames
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var theme = UiTheme.Resolve(this.activeFrameStyle);
        var scale = ImGuiHelpers.GlobalScale;
        var contentStartX = ImGui.GetCursorScreenPos().X;
        var contentEndX = contentStartX + ImGui.GetContentRegionAvail().X;

        // 1. Top Control Bar (single line)
        this.DrawTopControlBar(theme);
        UiControls.DrawHorizontalDivider(contentStartX, contentEndX, theme.BarSeparatorColor, verticalPad: 3f);

        // 2. Add Plugin Bar (available in both User Mode and Author Mode)
        this.DrawAddPluginBar(loadedPlugins, managedAndLoadedNames, theme);
        UiControls.DrawHorizontalDivider(contentStartX, contentEndX, theme.BarSeparatorColor, verticalPad: 3f);

        // 3. Single-Column Accordion Card List
        var footerHeight = ImGui.GetFrameHeight() + (14f * scale);
        this.DrawPluginCardGrid(sortedNames, infoByName, loadedByName, footerHeight, theme);

        // 4. Bottom Status Bar (compact permanent metrics / transient override notice + right actions & theme switch)
        this.DrawBottomStatusBar(loadedPlugins.Count, infos, loadedByName, theme);

        // 5. Remove Confirmation Modal
        this.DrawRemoveConfirmModal(theme);

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            this.pressedHeaderPluginName = null;
            this.pressedNameLeftId = 0;
        }

        if (!ImGui.IsMouseDown(ImGuiMouseButton.Right))
        {
            this.pressedNameRightId = 0;
        }
    }

    private void DrawTopControlBar(UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var frameHeight = ImGui.GetFrameHeight();

        // Left: Global enable power status button
        var globalEnabled = this.configuration.GlobalEnabled;
        if (UiControls.DrawGlobalPowerButton("###GlobalEnabledToggle", globalEnabled, frameHeight, theme))
        {
            this.configuration.GlobalEnabled = !globalEnabled;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.PostNotice(
                this.configuration.GlobalEnabled ? "已开启全局汉化。" : "已关闭全局汉化。",
                this.configuration.GlobalEnabled ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
        }

        var leftEndLocalX = (ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X) + ImGui.GetScrollX();
        UiControls.SetItemTooltip(globalEnabled ? "点击关闭全局汉化总开关" : "点击开启全局汉化总开关");

        // Right: Restrained Segmented Mode Control (用户模式 / 译制模式)
        var totalSegmentWidth = UiControls.MeasureSegmentedModeSwitchWidth();
        var targetX = ImGui.GetWindowContentRegionMax().X - totalSegmentWidth;
        if (targetX > leftEndLocalX + (12f * scale))
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(targetX);
        }
        else
        {
            ImGui.SameLine(0f, 12f * scale);
        }

        if (UiControls.DrawSegmentedModeSwitch(this.configuration.IsAuthorMode, frameHeight, theme, out var nextAuthorMode))
        {
            this.configuration.IsAuthorMode = nextAuthorMode;
            this.configuration.Save();
        }
    }

    private void DrawAddPluginBar(
        IReadOnlyList<DiscoveredPluginInfo> loadedPlugins,
        HashSet<string> existingNames,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var candidates = new List<DiscoveredPluginInfo>();
        var onlineCandidateCount = 0;

        for (var i = 0; i < loadedPlugins.Count; i++)
        {
            var candidate = loadedPlugins[i];
            if (!existingNames.Contains(candidate.InternalName))
            {
                candidates.Add(candidate);
                if (this.onlineService.HasOnlineTranslation(candidate.InternalName))
                {
                    onlineCandidateCount++;
                }
            }
        }

        candidates.Sort((a, b) =>
        {
            var aOnline = this.onlineService.HasOnlineTranslation(a.InternalName);
            var bOnline = this.onlineService.HasOnlineTranslation(b.InternalName);
            if (aOnline != bOnline)
            {
                return aOnline ? -1 : 1;
            }

            var cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            return cmp != 0
                ? cmp
                : string.Compare(a.InternalName, b.InternalName, StringComparison.OrdinalIgnoreCase);
        });

        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(theme.TextSecondary, "添加插件");
        ImGui.SameLine(0f, 8f * scale);

        var preview = candidates.Count == 0
            ? "暂无可添加的已加载第三方插件"
            : onlineCandidateCount > 0
                ? $"选择已加载插件（{candidates.Count} 个可添加，{onlineCandidateCount} 个有在线翻译）..."
                : $"选择已加载插件（{candidates.Count} 个可添加）...";

        ImGui.SetNextItemWidth(Math.Max(220f * scale, ImGui.GetContentRegionAvail().X));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, theme.ControlSurfaceActive);
        ImGui.PushStyleColor(ImGuiCol.Border, theme.ControlBorder);
        ImGui.PushStyleColor(ImGuiCol.Button, theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ControlSurfaceActive);
        var comboOpen = ImGui.BeginCombo("###AddLoadedPluginCombo", preview);
        ImGui.PopStyleColor(7);
        ImGui.PopStyleVar(2);

        if (comboOpen)
        {
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere();
            }

            ImGui.InputTextWithHint("###PluginComboSearch", "搜索插件名或 InternalName...", ref this.pluginSearchFilter, 128);
            ImGui.Separator();

            var filter = this.pluginSearchFilter.Trim();
            var shownCount = 0;
            var drawList = ImGui.GetWindowDrawList();
            var textFont = ImGui.GetFont();
            var textFontSize = ImGui.GetFontSize();
            var textColorU32 = ImGui.ColorConvertFloat4ToU32(theme.TextPrimary);
            var badgeColorU32 = ImGui.ColorConvertFloat4ToU32(theme.AccentText);
            var rowHeight = ImGui.GetTextLineHeightWithSpacing();
            var padX = 4f * scale;
            const string onlineBadgeText = "有在线翻译";
            var badgeWidth = ImGui.CalcTextSize(onlineBadgeText).X;

            for (var i = 0; i < candidates.Count; i++)
            {
                var plugin = candidates[i];
                if (!string.IsNullOrEmpty(filter) &&
                    !plugin.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                    !plugin.InternalName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                shownCount++;
                var hasOnline = this.onlineService.HasOnlineTranslation(plugin.InternalName);
                var availWidth = MathF.Max(180f * scale, ImGui.GetContentRegionAvail().X);
                var leftLabel = string.Equals(plugin.DisplayName, plugin.InternalName, StringComparison.OrdinalIgnoreCase)
                    ? plugin.DisplayName
                    : $"{plugin.DisplayName} ({plugin.InternalName})";

                var clicked = ImGui.Selectable(
                    $"###AddCandidate_{plugin.InternalName}",
                    false,
                    ImGuiSelectableFlags.None,
                    new Vector2(availWidth, rowHeight));

                var rectMin = ImGui.GetItemRectMin();
                var rectMax = ImGui.GetItemRectMax();
                var textY = rectMin.Y + (((rectMax.Y - rectMin.Y) - textFontSize) * 0.5f);

                var leftMaxX = rectMax.X - padX;
                if (hasOnline)
                {
                    var badgeX = rectMax.X - padX - badgeWidth;
                    drawList.AddText(textFont, textFontSize, new Vector2(badgeX, textY), badgeColorU32, onlineBadgeText);
                    leftMaxX = badgeX - (10f * scale);
                }

                var clipMaxX = MathF.Max(rectMin.X + padX, leftMaxX);
                drawList.PushClipRect(new Vector2(rectMin.X, rectMin.Y), new Vector2(clipMaxX, rectMax.Y), true);
                drawList.AddText(textFont, textFontSize, new Vector2(rectMin.X + padX, textY), textColorU32, leftLabel);
                drawList.PopClipRect();

                if (clicked)
                {
                    if (this.configuration.ManagedPlugins.Add(plugin.InternalName))
                    {
                        this.configuration.Save();
                        this.expandedPluginName = plugin.InternalName;
                        this.PostNotice(
                            hasOnline
                                ? $"已添加插件：{plugin.DisplayName}，请在卡片上点击「下载词库」。"
                                : $"已添加插件：{plugin.DisplayName} ({plugin.InternalName})。",
                            StatusNoticeLevel.Success);
                    }

                    this.pluginSearchFilter = string.Empty;
                    ImGui.CloseCurrentPopup();
                }
            }

            if (shownCount == 0)
            {
                ImGui.TextColored(theme.TextSecondary, "无匹配的已加载插件");
            }

            ImGui.EndCombo();
        }
    }

    private void PostNotice(string? message, StatusNoticeLevel? level = null)
        => this.noticeManager.Post(message, level);

    private void OnOnlineStatusNotice(string message)
        => this.noticeManager.Post(message);

    public void Dispose()
    {
        this.onlineService.StatusNoticeReceived -= this.OnOnlineStatusNotice;
        this.lightlessAtmosphere.Reset();
    }
}
