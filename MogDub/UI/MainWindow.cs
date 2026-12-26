using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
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

    private const float LockedWindowBaseWidth = 420f;
    private const float MinWindowBaseHeight = 360f;
    private const float CardRightIconBtnBaseWidth = 26f;
    private const float DimmedCardAlpha = 0.58f;
    private const string StandbyTooltip = "目标插件当前未运行，处于待机状态，未加载词库内存。";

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
    private readonly DiagnosticWindow diagnosticWindow;
    private readonly IPluginLog log;
    private readonly HashSet<uint> hoveredIconIds = new();
    private readonly ConcurrentDictionary<string, byte> activeStaticScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> activeStaleAudits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> cachedBackupCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly LightlessAtmosphere lightlessAtmosphere = new();
    private readonly StatusNoticeManager noticeManager = new();

    private UiThemeScope activeThemeScope;
    private UiThemeStyle activeFrameStyle = UiThemeStyle.Dalamud;
    private float topOverflowAlpha;
    private float bottomOverflowAlpha;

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
    private StaleAuditReport? pendingStaleAuditReport;
    private bool focusStalePruneWindow;
    private bool positionStalePruneWindow;
    private Vector2 stalePruneAnchorPos;
    private bool stalePruneUserOverride = true;
    private bool stalePruneOfficial;
    private bool stalePruneIncludePatterns = true;

    public MainWindow(
        Configuration configuration,
        TranslationRepository repository,
        OnlineTranslationService onlineService,
        TextRecorder recorder,
        PluginContextTracker contextTracker,
        PluginCommandService commandService,
        ImGuiHookManager hookManager,
        DtrBarTranslator dtrBarTranslator,
        ContextMenuTranslator contextMenuTranslator,
        NamePlateTranslator namePlateTranslator,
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
        this.contextMenuTranslator = contextMenuTranslator;
        this.namePlateTranslator = namePlateTranslator;
        this.diagnosticWindow = diagnosticWindow;
        this.log = log;

        this.onlineService.StatusNoticeReceived += this.OnOnlineStatusNotice;

        this.SizeConstraints = null;
        this.Size = new Vector2(LockedWindowBaseWidth, 520f);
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

        var scale = ImGuiHelpers.GlobalScale;
        var lockedWidth = LockedWindowBaseWidth * scale;
        ImGui.SetNextWindowSizeConstraints(
            new Vector2(lockedWidth, MinWindowBaseHeight * scale),
            new Vector2(lockedWidth, float.MaxValue));

        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        this.activeThemeScope.Pop();
    }

    public override void Draw()
    {
        var theme = UiTheme.Resolve(this.activeFrameStyle);
        if (this.activeFrameStyle == UiThemeStyle.Lightless)
        {
            LightlessAtmosphere.DrawBackdrop();
            this.lightlessAtmosphere.DrawWindowAtmosphere(theme);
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

        var scale = ImGuiHelpers.GlobalScale;
        var contentStartX = ImGui.GetCursorScreenPos().X;
        var contentEndX = contentStartX + ImGui.GetContentRegionAvail().X;

        this.DrawTopControlBar(theme);
        UiControls.DrawHorizontalDivider(contentStartX, contentEndX, theme.BarSeparatorColor, verticalPad: 3f);

        this.DrawAddPluginBar(loadedPlugins, managedAndLoadedNames, theme);
        UiControls.DrawHorizontalDivider(contentStartX, contentEndX, theme.BarSeparatorColor, verticalPad: 3f);

        if (!this.configuration.GlobalEnabled)
        {
            this.DrawPausedTranslationBanner(theme);
        }

        var footerHeight = ImGui.GetFrameHeight() + (14f * scale);
        this.DrawPluginCardGrid(sortedNames, infoByName, loadedByName, footerHeight, theme);

        this.DrawBottomStatusBar(loadedPlugins.Count, infos, loadedByName, theme);
        this.DrawRemoveConfirmModal(theme);
        this.DrawStalePruneModal(theme);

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

        var globalEnabled = this.configuration.GlobalEnabled;
        if (UiControls.DrawGlobalPowerButton("###GlobalEnabledToggle", globalEnabled, frameHeight, theme))
        {
            var nextEnabled = !globalEnabled;
            this.SetGlobalTranslationEnabled(
                nextEnabled,
                nextEnabled ? "已启用汉化引擎。" : "已暂停汉化引擎。");
        }

        var leftEndLocalX = (ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X) + ImGui.GetScrollX();
        UiControls.SetItemTooltip(globalEnabled ? "点击暂停汉化引擎" : "点击启用汉化引擎");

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

    private void DrawPausedTranslationBanner(UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = ImGui.GetContentRegionAvail().X;
        var textLineH = ImGui.GetTextLineHeight();
        var compactBtnH = textLineH + (4f * scale);
        var bannerHeight = MathF.Max(ImGui.GetFrameHeight() + (2f * scale), compactBtnH + (6f * scale));
        var rounding = 5f * scale;
        var padX = 10f * scale;
        var btnPadRight = 6f * scale;

        var bannerMin = ImGui.GetCursorScreenPos();
        var bannerMax = new Vector2(bannerMin.X + width, bannerMin.Y + bannerHeight);
        var drawList = ImGui.GetWindowDrawList();
        var alpha = ImGui.GetStyle().Alpha;

        drawList.AddRectFilled(
            bannerMin,
            bannerMax,
            ImGui.ColorConvertFloat4ToU32(theme.PauseBannerBg with { W = theme.PauseBannerBg.W * alpha }),
            rounding);
        drawList.AddRect(
            bannerMin,
            bannerMax,
            ImGui.ColorConvertFloat4ToU32(theme.PauseBannerBorder with { W = theme.PauseBannerBorder.W * alpha }),
            rounding,
            ImDrawFlags.None,
            1.0f);

        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = UiControls.MeasureScaledIcon(FontAwesomeIcon.PauseCircle, textFontSize * 0.88f);
        const string label = "汉化已暂停";
        var labelSize = ImGui.CalcTextSize(label);
        var iconGap = 6f * scale;

        var iconPos = new Vector2(
            bannerMin.X + padX,
            bannerMin.Y + ((bannerHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(
            iconPos.X + iconSize.X + iconGap,
            bannerMin.Y + ((bannerHeight - labelSize.Y) * 0.5f));

        drawList.AddText(
            UiBuilder.IconFont,
            iconFontSize,
            iconPos,
            ImGui.ColorConvertFloat4ToU32(theme.PauseBannerIcon with { W = theme.PauseBannerIcon.W * alpha }),
            iconStr);
        drawList.AddText(
            textFont,
            textFontSize,
            textPos,
            ImGui.ColorConvertFloat4ToU32(theme.PauseBannerText with { W = theme.PauseBannerText.W * alpha }),
            label);

        const string resumeLabel = "恢复";
        var resumeBtnWidth = ImGui.CalcTextSize(resumeLabel).X + (16f * scale);
        var btnX = bannerMax.X - btnPadRight - resumeBtnWidth;
        var btnY = bannerMin.Y + ((bannerHeight - compactBtnH) * 0.5f);
        ImGui.SetCursorScreenPos(new Vector2(btnX, btnY));
        if (UiControls.DrawCompactActionButton($"{resumeLabel}###ResumeGlobalTranslation", theme, accent: true))
        {
            this.SetGlobalTranslationEnabled(true, "已恢复汉化引擎。");
        }

        UiControls.SetItemTooltip("恢复汉化引擎");

        ImGui.SetCursorScreenPos(new Vector2(bannerMin.X, bannerMax.Y));
        ImGui.Dummy(new Vector2(width, 6f * scale));
    }

    private void SetGlobalTranslationEnabled(bool enabled, string noticeMessage)
    {
        this.configuration.GlobalEnabled = enabled;
        this.configuration.Save();
        this.contextTracker.SyncPlugins();
        this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
        this.contextMenuTranslator.Sync();
        this.namePlateTranslator.Sync();
        this.namePlateTranslator.RequestRedraw();
        this.PostNotice(noticeMessage, enabled ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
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
