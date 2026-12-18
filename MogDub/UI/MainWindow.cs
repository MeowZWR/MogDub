using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed class MainWindow : Window, IDisposable
{
    private enum CardRunState
    {
        Active,
        Standby,
        Disabled,
    }

    private const float CardRightIconBtnBaseWidth = 28f;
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
    private volatile string statusNotice = string.Empty;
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

    public override void Draw()
    {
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

        var theme = UiTheme.Current();
        var scale = ImGuiHelpers.GlobalScale;
        var contentStartX = ImGui.GetCursorScreenPos().X;
        var contentEndX = contentStartX + ImGui.GetContentRegionAvail().X;

        // 1. Top Control Bar (single line)
        this.DrawTopControlBar(theme);
        UiTheme.DrawHorizontalDivider(contentStartX, contentEndX, UiTheme.BarSeparatorColor, verticalPad: 3f);

        // 2. Add Plugin Bar (available in both User Mode and Author Mode)
        this.DrawAddPluginBar(loadedPlugins, managedAndLoadedNames);
        UiTheme.DrawHorizontalDivider(contentStartX, contentEndX, UiTheme.BarSeparatorColor, verticalPad: 3f);

        // 3. Responsive Card Grid
        var footerHeight = ImGui.GetFrameHeight() + (14f * scale);
        this.DrawPluginCardGrid(sortedNames, infoByName, loadedByName, footerHeight, theme);

        // 4. Bottom Status Bar (merged single line)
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
        if (DrawGlobalPowerButton("###GlobalEnabledToggle", globalEnabled, frameHeight))
        {
            this.configuration.GlobalEnabled = !globalEnabled;
            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.statusNotice = this.configuration.GlobalEnabled ? "已开启全局汉化。" : "已关闭全局汉化。";
        }

        var leftEndLocalX = (ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X) + ImGui.GetScrollX();
        SetItemTooltip(globalEnabled ? "点击关闭全局汉化总开关" : "点击开启全局汉化总开关");

        // Right: Segmented Mode Control (用户模式 / 译制模式)
        var trackPad = 2f * scale;
        var segmentBtnWidth = 78f * scale;
        var segmentBtnHeight = MathF.Max(16f * scale, frameHeight - (trackPad * 2f));
        var totalSegmentWidth = (segmentBtnWidth * 2f) + (trackPad * 2f);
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

        var containerMin = ImGui.GetCursorScreenPos();
        var containerMax = new Vector2(containerMin.X + totalSegmentWidth, containerMin.Y + frameHeight);
        ImGui.GetWindowDrawList().AddRectFilled(
            containerMin,
            containerMax,
            ImGui.ColorConvertFloat4ToU32(UiTheme.SegmentTrackBg),
            6f * scale);

        var isAuthorMode = this.configuration.IsAuthorMode;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6f * scale, 0f));

        // User Mode segment
        ImGui.SetCursorScreenPos(new Vector2(containerMin.X + trackPad, containerMin.Y + trackPad));
        ImGui.PushStyleColor(ImGuiCol.Button, !isAuthorMode ? theme.AccentButton : UiTheme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, !isAuthorMode ? theme.AccentHover : UiTheme.SegmentInactiveHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, !isAuthorMode ? theme.AccentActive : UiTheme.SegmentInactiveActive);
        ImGui.PushStyleColor(ImGuiCol.Text, !isAuthorMode ? UiTheme.TextPrimary : UiTheme.TextSecondary);
        if (ImGui.Button("用户模式###ModeUser", new Vector2(segmentBtnWidth, segmentBtnHeight)))
        {
            if (this.configuration.IsAuthorMode)
            {
                this.configuration.IsAuthorMode = false;
                this.configuration.Save();
            }
        }
        ImGui.PopStyleColor(4);
        SetItemTooltip("精简视图：查看各插件汉化进度与一键开关");

        // Author Mode segment (tightly adjacent, zero gap)
        ImGui.SameLine(0f, 0f);
        ImGui.SetCursorScreenPos(new Vector2(containerMin.X + trackPad + segmentBtnWidth, containerMin.Y + trackPad));
        ImGui.PushStyleColor(ImGuiCol.Button, isAuthorMode ? theme.AccentButton : UiTheme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, isAuthorMode ? theme.AccentHover : UiTheme.SegmentInactiveHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, isAuthorMode ? theme.AccentActive : UiTheme.SegmentInactiveActive);
        ImGui.PushStyleColor(ImGuiCol.Text, isAuthorMode ? UiTheme.TextPrimary : UiTheme.TextSecondary);
        if (ImGui.Button("译制模式###ModeAuthor", new Vector2(segmentBtnWidth, segmentBtnHeight)))
        {
            if (!this.configuration.IsAuthorMode)
            {
                this.configuration.IsAuthorMode = true;
                this.configuration.Save();
            }
        }
        ImGui.PopStyleColor(4);
        SetItemTooltip("工作台视图：录制文本、增量导出、清理词条与发版导出");

        ImGui.PopStyleVar(4);

        ImGui.SetCursorScreenPos(containerMin);
        ImGui.Dummy(new Vector2(totalSegmentWidth, frameHeight));
    }

    private void DrawAddPluginBar(
        IReadOnlyList<DiscoveredPluginInfo> loadedPlugins,
        HashSet<string> existingNames)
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
        ImGui.TextColored(UiTheme.TextSecondary, "添加插件");
        ImGui.SameLine(0f, 8f * scale);

        var preview = candidates.Count == 0
            ? "暂无可添加的已加载第三方插件"
            : onlineCandidateCount > 0
                ? $"选择已加载插件（{candidates.Count} 个可添加，{onlineCandidateCount} 个有在线翻译）..."
                : $"选择已加载插件（{candidates.Count} 个可添加）...";

        ImGui.SetNextItemWidth(Math.Max(220f * scale, ImGui.GetContentRegionAvail().X));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.FrameBg, UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, UiTheme.FlatBtnActive);
        ImGui.PushStyleColor(ImGuiCol.Border, UiTheme.CardBorder);
        ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.FlatBtnActive);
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
            var textColorU32 = ImGui.GetColorU32(ImGuiCol.Text);
            var badgeColorU32 = ImGui.ColorConvertFloat4ToU32(UiTheme.MorandiGreen);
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
                var textY = rectMin.Y + ((rectMax.Y - rectMin.Y) - textFontSize) * 0.5f;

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
                        this.statusNotice = hasOnline
                            ? $"已添加插件：{plugin.DisplayName}，请在卡片上点击「下载词库」。"
                            : $"已添加插件：{plugin.DisplayName} ({plugin.InternalName})。";
                    }

                    this.pluginSearchFilter = string.Empty;
                    ImGui.CloseCurrentPopup();
                }
            }

            if (shownCount == 0)
            {
                ImGui.TextColored(UiTheme.TextSecondary, "无匹配的已加载插件");
            }

            ImGui.EndCombo();
        }
    }

    private void DrawPluginCardGrid(
        IReadOnlyList<string> sortedNames,
        Dictionary<string, PluginTranslationInfo> infoByName,
        Dictionary<string, DiscoveredPluginInfo> loadedByName,
        float footerHeight,
        UiTheme theme)
    {
        if (ImGui.BeginChild(
            "###PluginCardGrid",
            new Vector2(0f, -footerHeight),
            false,
            ImGuiWindowFlags.None))
        {
            if (sortedNames.Count == 0)
            {
                ImGui.Spacing();
                ImGui.TextColored(
                    UiTheme.TextSecondary,
                    this.configuration.IsAuthorMode
                        ? "当前暂无管理中的插件，请在上方「添加插件」下拉列表中选择已加载的第三方插件开始下载或录制。"
                        : "当前暂无管理中的插件，请在上方「添加插件」下拉列表中选择已加载的第三方插件，并按需下载在线词库。");
            }
            else
            {
                var scale = ImGuiHelpers.GlobalScale;
                var cardWidth = ImGui.GetContentRegionAvail().X;
                var isImportBusy = Volatile.Read(ref this.importDialogActive) != 0;

                ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f));
                for (var i = 0; i < sortedNames.Count; i++)
                {
                    var name = sortedNames[i];
                    infoByName.TryGetValue(name, out var info);
                    var canonicalName = info?.InternalName ?? name;
                    loadedByName.TryGetValue(canonicalName, out var loadedInfo);

                    this.DrawPluginCard(
                        canonicalName,
                        info,
                        loadedInfo,
                        cardWidth,
                        isImportBusy,
                        theme);

                    if (i < sortedNames.Count - 1)
                    {
                        var nextName = sortedNames[i + 1];
                        infoByName.TryGetValue(nextName, out var nextInfo);
                        var nextCanonicalName = nextInfo?.InternalName ?? nextName;
                        var isAdjacentToExpanded =
                            string.Equals(this.expandedPluginName, canonicalName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(this.expandedPluginName, nextCanonicalName, StringComparison.OrdinalIgnoreCase);
                        var cardGap = (isAdjacentToExpanded ? 10f : 7f) * scale;
                        ImGui.Dummy(new Vector2(0f, cardGap));
                    }
                }

                ImGui.PopStyleVar();
            }
        }

        ImGui.EndChild();
    }

    private void DrawPluginCard(
        string canonicalName,
        PluginTranslationInfo? info,
        DiscoveredPluginInfo? loadedInfo,
        float cardWidth,
        bool isImportBusy,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 12f * scale;
        var padY = 7f * scale;
        var stripWidth = 3f * scale;
        var stripInsetY = 5f * scale;
        var stripInsetX = 2f * scale;
        var rounding = 7f * scale;
        var leftContentInset = padX + (2f * scale);
        var contentWidth = MathF.Max(120f * scale, cardWidth - leftContentInset - padX);

        var isExpanded = string.Equals(this.expandedPluginName, canonicalName, StringComparison.OrdinalIgnoreCase);
        var pluginEnabled = !this.configuration.DisabledPlugins.Contains(canonicalName);
        var isPluginLoaded = loadedInfo is { IsLoaded: true };
        var runState = !pluginEnabled
            ? CardRunState.Disabled
            : isPluginLoaded
                ? CardRunState.Active
                : CardRunState.Standby;
        var isRecordingThis = this.configuration.RecordingEnabled &&
                              string.Equals(this.configuration.RecordingTargetPlugin, canonicalName, StringComparison.OrdinalIgnoreCase);
        var isScanningThis = this.activeStaticScans.ContainsKey(canonicalName);
        var onlineState = this.onlineService.GetPluginOnlineState(canonicalName, info);

        var displayName = loadedInfo?.DisplayName ?? canonicalName;
        var loadedVersion = loadedInfo?.Version ?? string.Empty;
        var jsonVersion = info?.PluginVersion ?? string.Empty;
        var effectiveVersion = !string.IsNullOrWhiteSpace(loadedVersion)
            ? loadedVersion
            : !string.IsNullOrWhiteSpace(jsonVersion)
                ? jsonVersion
                : this.recorder.GetPluginVersion(canonicalName);

        var translated = info?.TranslatedEntries ?? 0;
        var total = info?.TotalEntries ?? 0;
        var newCapturedCount = this.recorder.GetNewUntranslatedCount(canonicalName, this.repository);
        var hasDownloadedEntries = total > 0;
        var fraction = hasDownloadedEntries ? Math.Clamp((float)translated / total, 0f, 1f) : 0f;
        var percent = hasDownloadedEntries ? (int)Math.Round(fraction * 100f) : 0;

        var drawStrip = isRecordingThis || runState != CardRunState.Disabled;
        var effectiveStripWidth = isRecordingThis || runState == CardRunState.Active ? stripWidth : 2f * scale;
        var stripColor = isRecordingThis
            ? UiTheme.RecordRed
            : runState == CardRunState.Active
                ? UiTheme.MorandiGreen
                : theme.StandbyStrip;
        var cardBgColor = theme.CardSurfaceBg;
        var borderColor = isRecordingThis
            ? UiTheme.RecordRed with { W = 0.55f }
            : theme.CardSurfaceBorder;
        var borderSize = (isRecordingThis ? 1.25f : 1.0f) * scale;

        ImGui.PushID(canonicalName);

        var cardMin = ImGui.GetCursorScreenPos();
        var contentOrigin = new Vector2(cardMin.X + leftContentInset, cardMin.Y + padY);
        var contentRightScreenX = cardMin.X + cardWidth - padX;
        var drawList = ImGui.GetWindowDrawList();

        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);

        ImGui.SetCursorScreenPos(contentOrigin);
        ImGui.BeginGroup();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f * scale, 6f * scale));

        var dimmed = runState != CardRunState.Active && !isRecordingThis;
        var row1Y = ImGui.GetCursorScreenPos().Y;
        var row1Height = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight() + (2f * scale));
        var anyHeaderControlHovered = false;

        // Pre-measure Row 1 right-side controls so left header never overlaps them
        var powerBtnWidth = CardRightIconBtnBaseWidth * scale;
        var percentSlotWidth = ImGui.CalcTextSize("100%").X;
        var updateBtnWidth = 24f * scale;
        var showDownloadingIcon = onlineState.IsDownloading;
        var showUpdateIcon = !showDownloadingIcon && onlineState.IsOfficialDownloaded && onlineState.HasRemoteUpdate;
        var showDownloadIcon = !showDownloadingIcon && !showUpdateIcon && onlineState.HasOnlinePack && !onlineState.IsOfficialDownloaded;
        var showBundledAlertIcon = !showDownloadingIcon && !showUpdateIcon && !showDownloadIcon && info?.HasBundledUpdate == true;
        var hasHeaderActionBtn = showDownloadingIcon || showUpdateIcon || showDownloadIcon || showBundledAlertIcon;



        var rightGap = 6f * scale;
        var powerBtnX = contentRightScreenX - powerBtnWidth;
        var percentSlotRightX = powerBtnX - rightGap;
        var percentSlotLeftX = percentSlotRightX - percentSlotWidth;
        var updateBtnX = percentSlotLeftX - rightGap - updateBtnWidth;
        var leftMaxScreenX = (hasHeaderActionBtn ? updateBtnX : percentSlotLeftX) - (8f * scale);

        // --- Header Row Left: Chevron + Display Name + Pill Badges (no version number in header) ---
        var chevronTargetFontSize = ImGui.GetFontSize() * 0.72f;
        var (_, chevronRightSize, _) = MeasureScaledIcon(FontAwesomeIcon.ChevronRight, chevronTargetFontSize);
        var (_, chevronDownSize, _) = MeasureScaledIcon(FontAwesomeIcon.ChevronDown, chevronTargetFontSize);
        var chevronSlotWidth = MathF.Max(10f * scale, MathF.Max(chevronRightSize.X, chevronDownSize.X));
        var chevronGap = 5f * scale;
        var chevronIcon = isExpanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var (chevronStr, chevronSize, chevronFontSize) = MeasureScaledIcon(chevronIcon, chevronTargetFontSize);
        var chevronSlotMin = new Vector2(contentOrigin.X, row1Y);
        ImGui.SetCursorScreenPos(chevronSlotMin);
        ImGui.Dummy(new Vector2(chevronSlotWidth, row1Height));
        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
        }

        var sourceText = info is null
            ? (onlineState.HasOnlinePack ? "未下载" : "未加载")
            : info.PriorityMode == TranslationPriorityMode.BundledOnly && info.BundledPath != null
                ? "仅用在线"
                : FormatSourceLabel(info.Source);
        var isMutedSourceBadge = info is null || info.Source == TranslationSource.None;
        var sourcePillWidth = UiTheme.MeasurePillBadge(sourceText).X;
        var sourceTooltip = BuildSourceBadgeTooltip(info, onlineState);

        const string standbyPillText = "待机";
        var showStandbyPill = runState == CardRunState.Standby;
        var standbyPillWidth = showStandbyPill ? UiTheme.MeasurePillBadge(standbyPillText).X : 0f;

        const string dtrPillText = "DTR";
        var showDtrPill = this.dtrBarTranslator.HasDtrEntry(canonicalName);
        var dtrEnabled = showDtrPill && this.configuration.IsDtrTranslationEnabled(canonicalName);
        var dtrPillWidth = showDtrPill ? UiTheme.MeasurePillBadge(dtrPillText).X : 0f;
        var (_, _, versionTooltip, hasVersionMismatch) = GetVersionBadgeInfo(jsonVersion, loadedVersion, theme);




        var hasDifferentInternalName = !string.Equals(displayName, canonicalName, StringComparison.OrdinalIgnoreCase);
        var itemGap = 6f * scale;

        var nameStartX = contentOrigin.X + chevronSlotWidth + chevronGap;
        var trailingMetaWidth = sourcePillWidth + itemGap
            + (showStandbyPill ? standbyPillWidth + itemGap : 0f)
            + (showDtrPill ? dtrPillWidth + itemGap : 0f);
        var fullNameWidth = ImGui.CalcTextSize(displayName).X;
        var availableForNames = MathF.Max(52f * scale, (leftMaxScreenX - nameStartX) - trailingMetaWidth);

        var shownDisplayName = fullNameWidth <= availableForNames
            ? displayName
            : TruncateTextWithEllipsis(displayName, availableForNames);

        var canOpenUi = loadedInfo is { CanOpenUi: true };
        var nameLinkId = ImGui.GetID("###PluginNameLink");
        ImGui.SameLine(0f, chevronGap);
        ImGui.SetCursorScreenPos(new Vector2(nameStartX, row1Y));
        ImGui.AlignTextToFramePadding();
        if (canOpenUi)
        {
            var wasHovered = this.hoveredIconIds.Contains(nameLinkId);
            if (wasHovered)
            {
                ImGui.TextColored(theme.Accent, shownDisplayName);
            }
            else
            {
                ImGui.TextUnformatted(shownDisplayName);
            }

            var nameHovered = ImGui.IsItemHovered();
            if (nameHovered)
            {
                anyHeaderControlHovered = true;
                this.hoveredIconIds.Add(nameLinkId);
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

                var textMin = ImGui.GetItemRectMin();
                var textMax = ImGui.GetItemRectMax();
                var underlineY = textMax.Y - (1f * scale);
                drawList.AddLine(

                    new Vector2(textMin.X, underlineY),
                    new Vector2(textMax.X, underlineY),
                    ImGui.ColorConvertFloat4ToU32(theme.Accent), 1f * scale);

            }
            else
            {
                this.hoveredIconIds.Remove(nameLinkId);
            }

            if (ImGui.IsItemActive())
            {
                anyHeaderControlHovered = true;
            }

            if (TryConsumeReleaseClick(nameLinkId, nameHovered, ImGuiMouseButton.Left, ref this.pressedNameLeftId, ref anyHeaderControlHovered))
            {
                this.contextTracker.TryOpenPluginUi(canonicalName, preferConfigUi: false, out var notice);
                this.statusNotice = notice;
            }
            else if (loadedInfo!.HasConfigUi &&
                     TryConsumeReleaseClick(nameLinkId, nameHovered, ImGuiMouseButton.Right, ref this.pressedNameRightId, ref anyHeaderControlHovered))
            {
                this.contextTracker.TryOpenPluginUi(canonicalName, preferConfigUi: true, out var notice);
                this.statusNotice = notice;
            }

            if (nameHovered)
            {
                var openUiTooltip = loadedInfo!.HasMainUi && loadedInfo.HasConfigUi
                    ? "点击打开插件主界面（右键打开设置界面）"
                    : loadedInfo.HasMainUi
                        ? "点击打开插件界面"
                        : "点击打开插件设置界面";
                if (!string.Equals(shownDisplayName, displayName, StringComparison.Ordinal) || hasDifferentInternalName)
                {
                    openUiTooltip = hasDifferentInternalName
                        ? $"{displayName} ({canonicalName})\n{openUiTooltip}"
                        : $"{displayName}\n{openUiTooltip}";
                }

                openUiTooltip = this.AppendTopLevelCommandsTooltip(openUiTooltip, canonicalName);
                SetItemTooltip(openUiTooltip);
            }
        }
        else
        {
            this.hoveredIconIds.Remove(nameLinkId);
            ImGui.TextUnformatted(shownDisplayName);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                var fallbackTooltip = loadedInfo is { IsLoaded: true }
                    ? "该插件未提供可打开的主界面或设置界面入口（点击展开/收起卡片）"
                    : "目标插件当前未加载，无法打开界面（点击展开/收起卡片）";
                if (!string.Equals(shownDisplayName, displayName, StringComparison.Ordinal) || hasDifferentInternalName)
                {
                    fallbackTooltip = hasDifferentInternalName
                        ? $"{displayName} ({canonicalName})\n{fallbackTooltip}"
                        : $"{displayName}\n{fallbackTooltip}";
                }

                if (loadedInfo is { IsLoaded: true })
                {
                    fallbackTooltip = this.AppendTopLevelCommandsTooltip(fallbackTooltip, canonicalName);
                }

                SetItemTooltip(fallbackTooltip);
            }
        }

        if (ImGui.GetItemRectMax().X + itemGap + sourcePillWidth <= leftMaxScreenX + (2f * scale))
        {
            ImGui.SameLine(0f, itemGap);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, row1Y));
            if (isMutedSourceBadge)
            {
                UiTheme.DrawPillBadge(sourceText, theme.MutedPillBg, theme.MutedPillText, alignToFrameHeight: true);
                SetItemTooltip(sourceTooltip);
            }
            else
            {
                UiTheme.DrawPillBadge(sourceText, theme.Accent, theme, alignToFrameHeight: true);
                SetItemTooltip(sourceTooltip);
            }
        }

        if (showStandbyPill && ImGui.GetItemRectMax().X + itemGap + standbyPillWidth <= leftMaxScreenX + (2f * scale))
        {
            ImGui.SameLine(0f, itemGap);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, row1Y));
            UiTheme.DrawPillBadge(standbyPillText, theme.StandbyBadgeBg, theme.StandbyBadgeText, alignToFrameHeight: true);
            SetItemTooltip(StandbyTooltip);
        }

        if (showDtrPill && ImGui.GetItemRectMax().X + itemGap + dtrPillWidth <= leftMaxScreenX + (2f * scale))
        {
            ImGui.SameLine(0f, itemGap);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, row1Y));
            if (dtrEnabled)
            {
                UiTheme.DrawPillBadge(dtrPillText, theme.DtrBadgeBg, theme.DtrBadgeText, alignToFrameHeight: true);
                SetItemTooltip("已检测到 DTR 信息栏条目 · DTR 汉化已开启（展开卡片可单独开关）");
            }
            else
            {
                UiTheme.DrawPillBadge(dtrPillText, theme.MutedPillBg, theme.MutedPillText, alignToFrameHeight: true);
                SetItemTooltip("已检测到 DTR 信息栏条目 · DTR 汉化已关闭（展开卡片可重新开启）");
            }
        }

        // Optional live status indicator on Row 1 if there is space; otherwise surfaced inline on Row 2
        string? liveBadgeTooltip = null;
        string? liveBadgeText = null;
        Vector4 liveBadgeColor = theme.Accent;
        if (isScanningThis)
        {
            liveBadgeText = "扫描中";
            liveBadgeTooltip = "正在后台静态扫描该插件的程序集文本...";
            liveBadgeColor = theme.Accent;
        }
        else if (isRecordingThis)
        {
            liveBadgeText = newCapturedCount > 0 ? $"录制 +{newCapturedCount}" : "录制中";
            liveBadgeTooltip = newCapturedCount > 0
                ? $"正在实时录制该插件的界面文本，已捕获 {newCapturedCount} 条新未译词条"
                : "正在实时录制该插件的界面文本";
            liveBadgeColor = UiTheme.RecordRed;
        }
        else if (this.configuration.IsAuthorMode && newCapturedCount > 0)
        {
            liveBadgeText = $"+{newCapturedCount}";
            liveBadgeTooltip = $"已捕获 {newCapturedCount} 条新未译词条，展开卡片可导出";
            liveBadgeColor = UiTheme.MorandiGreen;
        }

        if (liveBadgeText != null)
        {
            var livePillWidth = UiTheme.MeasurePillBadge(liveBadgeText).X;
            if (ImGui.GetItemRectMax().X + itemGap + livePillWidth <= leftMaxScreenX)
            {
                ImGui.SameLine(0f, itemGap);
                ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, row1Y));
                UiTheme.DrawPillBadge(liveBadgeText, liveBadgeColor, theme, alignToFrameHeight: true);
                if (!string.IsNullOrEmpty(liveBadgeTooltip)) { SetItemTooltip(liveBadgeTooltip); }
            }
        }

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }

        // --- Header Row Right: Optional Update/Download/Alert Icon + Fixed-Width Percentage + Power Button ---
        if (hasHeaderActionBtn)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(updateBtnX, row1Y));
            if (this.DrawHeaderActionIconButton(canonicalName, info, onlineState, showDownloadingIcon, showUpdateIcon, showDownloadIcon, showBundledAlertIcon, updateBtnWidth, row1Height, theme))
            {
                anyHeaderControlHovered = true;
            }
        }

        if (percentSlotWidth > 0f)
        {
            ImGui.SameLine();
            DrawHeaderPercentColumn(percentSlotLeftX, percentSlotRightX, percentSlotWidth, row1Y, row1Height, hasDownloadedEntries, translated, total, percent, onlineState, hasVersionMismatch, versionTooltip, dimmed, theme);
        }

        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(powerBtnX, row1Y));
        if (DrawCardPowerButton("###TogglePluginEnable", runState, powerBtnWidth, row1Height, theme))
        {
            if (pluginEnabled)
            {
                this.configuration.DisabledPlugins.Add(canonicalName);
            }
            else
            {
                this.configuration.DisabledPlugins.Remove(canonicalName);
            }

            this.configuration.Save();
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive())
        {
            anyHeaderControlHovered = true;
        }

        SetItemTooltip(runState switch
        {
            CardRunState.Active => "点击停用",
            CardRunState.Standby => $"点击停用\n{StandbyTooltip}",
            _ => "点击启用",
        });

        // Header hover & click detection (after all independent header controls are evaluated)
        var dividerPad = 4f * scale;
        var headerHoverMaxY = isExpanded
            ? MathF.Floor(row1Y + row1Height + dividerPad) + 0.5f
            : row1Y + row1Height + padY;
        var mousePos = ImGui.GetMousePos();
        var mouseInHeader = mousePos.X >= cardMin.X && mousePos.X <= cardMin.X + cardWidth &&
                            mousePos.Y >= cardMin.Y && mousePos.Y <= headerHoverMaxY;
        var headerExpandHovered = ImGui.IsWindowHovered() &&
                                  mouseInHeader &&
                                  !anyHeaderControlHovered &&
                                  !ImGui.IsAnyItemActive() &&
                                  this.pressedNameLeftId == 0 &&
                                  this.pressedNameRightId == 0 &&
                                  (this.pressedHeaderPluginName is null ||
                                   string.Equals(this.pressedHeaderPluginName, canonicalName, StringComparison.OrdinalIgnoreCase));

        if (headerExpandHovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                this.pressedHeaderPluginName = canonicalName;
            }
        }

        if (string.Equals(this.pressedHeaderPluginName, canonicalName, StringComparison.OrdinalIgnoreCase) &&
            ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            this.pressedHeaderPluginName = null;
            if (headerExpandHovered)
            {
                this.expandedPluginName = isExpanded ? null : canonicalName;
            }
        }

        // Draw Chevron icon with immediate hover highlight
        var chevronColor = headerExpandHovered ? theme.ChevronHover : theme.ChevronDefault;
        var chevronAlpha = ImGui.GetStyle().Alpha * (dimmed && !headerExpandHovered ? 0.58f : 1.0f);
        var chevronPos = new Vector2(
            chevronSlotMin.X + ((chevronSlotWidth - chevronSize.X) * 0.5f),
            chevronSlotMin.Y + ((row1Height - chevronSize.Y) * 0.5f));
        drawList.AddText(
            UiBuilder.IconFont,
            chevronFontSize,
            chevronPos,
            ImGui.ColorConvertFloat4ToU32(chevronColor with { W = chevronColor.W * chevronAlpha }),
            chevronStr);

        // --- Expanded Body (drawn ONLY when isExpanded == true) ---
        if (isExpanded)
        {
            ImGui.SetCursorScreenPos(new Vector2(contentOrigin.X, row1Y + row1Height));
            UiTheme.DrawHorizontalDivider(contentOrigin.X, contentRightScreenX, theme.CardDividerColor, verticalPad: 4f);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (6f * scale));

            DrawExpandedVersionAndCountRow(
            canonicalName,
            info,
            onlineState,
            loadedVersion,
            dimmed,
            contentOrigin.X,
            contentRightScreenX,
            theme);

        // --- Thin Progress Bar (4.5px) directly below Row 2, ONLY when local entries exist ---
        if (hasDownloadedEntries)
        {
            if (dimmed)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
            }

            // Tighten spacing between Row 2 and the thin progress bar
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (2f * scale));
            UiTheme.DrawThinProgressBar(contentWidth, fraction, theme.Accent, theme.ProgressTrackColor);

            if (dimmed)
            {
                ImGui.PopStyleVar();
            }
        }

        // --- Conditional Error Line & Online Update Notification Banner ---
        if (!string.IsNullOrEmpty(onlineState.LastError))
        {
            ImGui.TextColored(UiTheme.DangerText, $"▲ {onlineState.LastError}");
            SetItemTooltip($"{onlineState.LastError}\n本地已有词库未被修改或删除。");
        }

        if (info?.HasBundledUpdate == true)
        {
            this.DrawBundledUpdateBanner(canonicalName, contentRightScreenX, theme);
        }

        // --- Config & General Action Row ---
        this.DrawCardSecondRow(
            canonicalName,
            info,
            onlineState,
            string.Empty,
            false,
            contentOrigin.X,
            contentRightScreenX,
            theme);
        }

        // --- Row 3 (Author Mode Only): 1px Faint Divider + Flat Borderless Toolbar ---
        if (isExpanded && this.configuration.IsAuthorMode)
        {
            UiTheme.DrawHorizontalDivider(contentOrigin.X, contentRightScreenX, theme.CardDividerColor, verticalPad: 2f);
            this.DrawAuthorCardActions(canonicalName, effectiveVersion, isPluginLoaded, isScanningThis, isRecordingThis, isImportBusy, contentRightScreenX);
        }

        ImGui.PopStyleVar();
        ImGui.EndGroup();

        var contentBottomY = ImGui.GetItemRectMax().Y;
        var bottomPadY = isExpanded ? 9f * scale : padY;
        var cardMax = new Vector2(cardMin.X + cardWidth, contentBottomY + bottomPadY);

        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(cardBgColor),
            rounding);

        if (headerExpandHovered)
        {
            var hoverRectMax = isExpanded
                ? new Vector2(cardMax.X, MathF.Min(cardMax.Y, headerHoverMaxY))
                : cardMax;
            drawList.AddRectFilled(
                cardMin,
                hoverRectMax,
                ImGui.ColorConvertFloat4ToU32(theme.CardHeaderHoverBg),
                rounding,
                isExpanded ? ImDrawFlags.RoundCornersTop : ImDrawFlags.RoundCornersAll);
        }

        if (drawStrip)
        {
            var stripTopY = MathF.Min(cardMin.Y + stripInsetY, cardMax.Y - (4f * scale));
            var stripBottomY = MathF.Max(stripTopY + (6f * scale), cardMax.Y - stripInsetY);
            drawList.AddRectFilled(
                new Vector2(cardMin.X + stripInsetX, stripTopY),
                new Vector2(cardMin.X + stripInsetX + effectiveStripWidth, stripBottomY),
                ImGui.ColorConvertFloat4ToU32(stripColor),
                effectiveStripWidth * 0.5f);
        }

        drawList.AddRect(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(borderColor),
            rounding,
            ImDrawFlags.None,
            borderSize);
        drawList.ChannelsMerge();

        // Advance cursor cleanly to exact bottom of the card without extra trailing spacing
        ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMax.Y));
        ImGui.Dummy(new Vector2(cardWidth, 0f));

        ImGui.PopID();
    }

    private static (string Text, Vector4 Color, string Tooltip, bool HasMismatch) GetVersionBadgeInfo(
        string jsonVersion,
        string loadedVersion,
        UiTheme theme)
    {
        var hasJsonVer = !string.IsNullOrWhiteSpace(jsonVersion);
        var hasLoadedVer = !string.IsNullOrWhiteSpace(loadedVersion);

        if (hasJsonVer && hasLoadedVer)
        {
            if (AreVersionsEquivalent(jsonVersion, loadedVersion))
            {
                return (
                    FormatVersionDisplay(jsonVersion),
                    theme.TextDisabled,
                    "译文版本与当前已加载插件版本一致",
                    false);
            }

            var formattedJsonVer = FormatVersionDisplay(jsonVersion);
            var formattedLoadedVer = FormatVersionDisplay(loadedVersion);
            return (
                formattedJsonVer,
                theme.VersionMismatchText,
                $"当前插件版本：{formattedLoadedVer}\n词库适配版本：{formattedJsonVer}\n已有译文仍可正常生效，仅新增内容可能显示原文。",
                true);
        }

        if (hasJsonVer)
        {
            return (
                FormatVersionDisplay(jsonVersion),
                theme.TextDisabled,
                "译文记录的目标插件版本（目标插件当前未加载）",
                false);
        }

        if (hasLoadedVer)
        {
            return (
                FormatVersionDisplay(loadedVersion),
                theme.TextDisabled,
                "当前已加载插件版本（尚未导出译文文件）",
                false);
        }

        return (string.Empty, theme.TextDisabled, string.Empty, false);
    }

    private void DrawCardSecondRow(
        string canonicalName,
        PluginTranslationInfo? localInfo,
        OnlinePluginState onlineState,
        string progressText,
        bool dimmed,
        float contentStartX,
        float contentRightScreenX,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var remotePack = onlineState.RemotePack;
        var rowY = ImGui.GetCursorScreenPos().Y;
        var textLineH = ImGui.GetTextLineHeight();
        var compactPadY = 2f * scale;
        var compactBtnH = textLineH + (compactPadY * 2f);
        var rowHeight = MathF.Max(compactBtnH, ImGui.GetFrameHeight() - (2f * scale));
        var btnOffsetY = (rowHeight - compactBtnH) * 0.5f;
        var textOffsetY = (rowHeight - textLineH) * 0.5f;
        var wrapRowGap = 4f * scale;
        _ = progressText;

        var showOnlineControls = true;




        var leftEndX = contentStartX;

        if (showOnlineControls)
        {
            if (onlineState.HasOnlinePack && !onlineState.IsOfficialDownloaded)
            {
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + btnOffsetY));
                ImGui.BeginDisabled(onlineState.IsDownloading);
                var btnLabel = onlineState.IsDownloading
                    ? FormatDownloadButtonLabel(onlineState.DownloadProgress, isUpdate: false)
                    : "下载词库";
                if (DrawCompactActionButton($"{btnLabel}###DownloadOnline_{canonicalName}", theme, accent: true))
                {
                    this.StartOnlineDownload(canonicalName, isUpdate: false);
                }

                ImGui.EndDisabled();
                leftEndX = ImGui.GetItemRectMax().X;

                if (onlineState.IsDownloading && onlineState.DownloadProgress is { } downloadProgress)
                {
                    SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
                }
                else if (remotePack != null)
                {
                    SetItemTooltip(
                        $"下载在线词库到 OfficialTranslations 目录\n" +
                        $"目标版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}\n" +
                        $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
                }
            }
            else if (onlineState.IsOfficialDownloaded && onlineState.HasRemoteUpdate)
            {
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + btnOffsetY));
                ImGui.BeginDisabled(onlineState.IsDownloading);
                var btnLabel = onlineState.IsDownloading
                    ? FormatDownloadButtonLabel(onlineState.DownloadProgress, isUpdate: true)
                    : "有更新 · 点击更新";
                if (DrawCompactActionButton($"{btnLabel}###UpdateOnline_{canonicalName}", theme, accent: true))
                {
                    this.StartOnlineDownload(canonicalName, isUpdate: true);
                }

                ImGui.EndDisabled();
                leftEndX = ImGui.GetItemRectMax().X;

                if (onlineState.IsDownloading && onlineState.DownloadProgress is { } downloadProgress)
                {
                    SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
                }
                else if (remotePack != null)
                {
                    var localVer = FormatRemoteVersion(localInfo?.BundledPluginVersion);
                    var remoteVer = FormatRemoteVersion(remotePack.PluginVersion);
                    SetItemTooltip(
                        $"检测到在线词库有新版本，点击手动更新\n" +
                        $"当前已下：{localVer} → 在线新版：{remoteVer}（已译 {remotePack.TranslatedCount} 条）\n" +
                        $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}\n" +
                        "若下载或校验失败，将自动保留本地旧词库。");
                }
            }
            else if (onlineState.IsOfficialDownloaded && onlineState.HasOnlinePack)
            {
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + textOffsetY));
                if (onlineState.IsDownloading)
                {
                    ImGui.TextColored(
                        theme.Accent,
                        FormatDownloadButtonLabel(onlineState.DownloadProgress, isUpdate: true));
                    leftEndX = ImGui.GetItemRectMax().X;
                    if (onlineState.DownloadProgress is { } downloadProgress)
                    {
                        SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
                    }
                }
                else
                {
                    var textFontSize = ImGui.GetFontSize();
                    var (checkStr, checkSize, checkFontSize) = MeasureScaledIcon(FontAwesomeIcon.Check, textFontSize * 0.86f);
                    var labelSize = ImGui.CalcTextSize("已最新");
                    var iconGap = 4f * scale;
                    var totalW = checkSize.X + iconGap + labelSize.X;
                    var totalH = MathF.Max(checkSize.Y, labelSize.Y);
                    var groupPos = new Vector2(contentStartX, rowY + ((rowHeight - totalH) * 0.5f));
                    var drawList = ImGui.GetWindowDrawList();
                    var greenU32 = ImGui.ColorConvertFloat4ToU32(UiTheme.MorandiGreen);

    
                    drawList.AddText(
                        UiBuilder.IconFont,
                        checkFontSize,
                        new Vector2(groupPos.X, groupPos.Y + ((totalH - checkSize.Y) * 0.5f)),
                        greenU32,
                        checkStr);
    
    
                    drawList.AddText(
                        ImGui.GetFont(),
                        textFontSize,
                        new Vector2(groupPos.X + checkSize.X + iconGap, groupPos.Y + ((totalH - labelSize.Y) * 0.5f)),
                        greenU32,
                        "已最新");

                    ImGui.SetCursorScreenPos(groupPos);
                    ImGui.Dummy(new Vector2(totalW, totalH));
                    leftEndX = groupPos.X + totalW;

                    if (remotePack != null)
                    {
                        SetItemTooltip(
                            $"当前已下载词库与在线最新一致\n" +
                            $"版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条\n" +
                            $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
                    }
                }
            }
            else if (onlineState.IsOfficialDownloaded)
            {
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + textOffsetY));
                ImGui.TextColored(theme.SecondaryText, "已缓存词库");
                leftEndX = ImGui.GetItemRectMax().X;
                SetItemTooltip("已存在本地缓存的在线词库文件（当前在线索引中未包含该插件或尚未加载索引）");
            }
            else
            {
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + textOffsetY));
                ImGui.TextColored(theme.SecondaryText, "暂无在线词库");
                leftEndX = ImGui.GetItemRectMax().X;
            }

            if (onlineState.HasOnlinePack || onlineState.IsOfficialDownloaded)
            {
                var autoGap = 10f * scale;
                var autoWidth = UiTheme.MeasureStyledCheckboxWidth("自动更新");
                if (leftEndX > contentStartX && leftEndX + autoGap + autoWidth > contentRightScreenX)
                {
                    rowY += rowHeight + wrapRowGap;
                    leftEndX = contentStartX;
                }
                else if (leftEndX > contentStartX)
                {
                    leftEndX += autoGap;
                }
                ImGui.SetCursorScreenPos(new Vector2(leftEndX, rowY));
                var autoUpdate = this.configuration.IsAutoUpdateEnabled(canonicalName);
                if (UiTheme.DrawStyledCheckbox($"自动更新###AutoUpdate_{canonicalName}", ref autoUpdate, theme, slotHeight: rowHeight))
                {
                    this.configuration.SetAutoUpdateEnabled(canonicalName, autoUpdate);
                    this.configuration.Save();
                    this.statusNotice = autoUpdate
                        ? $"已开启 {canonicalName} 的在线词库自动更新。"
                        : $"已关闭 {canonicalName} 的在线词库自动更新。";
                }

                leftEndX = ImGui.GetItemRectMax().X;
                SetItemTooltip("开启后，每次刷新在线索引发现新版时自动后台更新；失败时保留本地旧词库");
            }

            if (this.dtrBarTranslator.HasDtrEntry(canonicalName))
            {
                var sepHalfGap = 6.5f * scale;
                var dtrWidth = UiTheme.MeasureStyledCheckboxWidth("DTR 汉化");
                var dtrFitsSameLine = leftEndX == contentStartX || (leftEndX + (sepHalfGap * 2f) + dtrWidth <= contentRightScreenX);
                if (!dtrFitsSameLine)
                {
                    rowY += rowHeight + wrapRowGap;
                    leftEndX = contentStartX;
                }
                var sepX = leftEndX + sepHalfGap;
                var sepHeight = ImGui.GetFontSize() * 0.85f;
                var sepTopY = rowY + ((rowHeight - sepHeight) * 0.5f);
                var sepColor = ImGui.ColorConvertFloat4ToU32(new Vector4(
                    theme.SecondaryText.X,
                    theme.SecondaryText.Y,
                    theme.SecondaryText.Z,
                    0.35f));
                if (dtrFitsSameLine && leftEndX > contentStartX) ImGui.GetWindowDrawList().AddLine(
                    new Vector2(sepX, sepTopY),
                    new Vector2(sepX, sepTopY + sepHeight),
                    sepColor,
                    MathF.Max(1f, 1f * scale));

                var dtrStartX = (dtrFitsSameLine && leftEndX > contentStartX) ? leftEndX + (sepHalfGap * 2f) : contentStartX;

                ImGui.SetCursorScreenPos(new Vector2(dtrStartX, rowY));
                var dtrEnabled = this.configuration.IsDtrTranslationEnabled(canonicalName);
                if (UiTheme.DrawStyledCheckbox($"DTR 汉化###DtrEnable_{canonicalName}", ref dtrEnabled, theme, slotHeight: rowHeight))
                {
                    this.configuration.SetDtrTranslationEnabled(canonicalName, dtrEnabled);
                    this.configuration.Save();
                    this.statusNotice = dtrEnabled
                        ? $"已开启 {canonicalName} 的 DTR 信息栏汉化。"
                        : $"已关闭 {canonicalName} 的 DTR 信息栏汉化。";
                }

                leftEndX = ImGui.GetItemRectMax().X;
                SetItemTooltip("控制是否汉化该插件注入到游戏原生服务器信息栏 DTR 的文本与悬浮提示；若此插件 DTR 出现异常可单独关闭");
            }

            if (!this.configuration.IsAuthorMode &&
                localInfo?.BundledPath != null &&
                localInfo?.UserOverridePath != null &&
                !localInfo.HasBundledUpdate)
            {
                var switchGap = 8f * scale;
                var switchBtnWidth = ImGui.CalcTextSize("切回在线").X + (16f * scale);
                if (leftEndX > contentStartX && leftEndX + switchGap + switchBtnWidth > contentRightScreenX)
                {
                    rowY += rowHeight + wrapRowGap;
                    leftEndX = contentStartX;
                }
                else if (leftEndX > contentStartX)
                {
                    leftEndX += switchGap;
                }
                ImGui.SetCursorScreenPos(new Vector2(leftEndX, rowY + btnOffsetY));
                if (DrawCompactActionButton($"切回在线###SwitchToBundled_{canonicalName}", theme))
                {
                    var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
                    if (result.Success)
                    {
                        this.contextTracker.SyncPlugins();
                    }

                    this.statusNotice = result.Message;
                }

                leftEndX = ImGui.GetItemRectMax().X;
                SetItemTooltip("切回在线词库（当前本地覆盖文件将自动备份至 Translations/_backup 目录）");
            }
        }

        // Right-aligned live download status or progress / online count text on Row 2
        var minGap = 8f * scale;
        var showPriorityDropdown = this.configuration.IsAuthorMode && localInfo?.BundledPath != null;
        var showUserRemoveBtn = !this.configuration.IsAuthorMode;
        var rightCtrlWidth = showPriorityDropdown
            ? MeasurePriorityModeDropdownWidth(localInfo!.PriorityMode)
            : showUserRemoveBtn
                ? 24f * scale
                : 0f;
        if (onlineState.IsDownloading && onlineState.DownloadProgress is { } activeDownloadProgress)
        {
            var availRightWidth = showOnlineControls
                ? MathF.Max(0f, contentRightScreenX - (rightCtrlWidth > 0f ? rightCtrlWidth + minGap : 0f) - leftEndX - minGap)
                : MathF.Max(0f, contentRightScreenX - contentStartX);

            if (availRightWidth >= 32f * scale)
            {
                var statusText = FormatDownloadStatusLine(activeDownloadProgress);
                var shownStatus = TruncateTextWithEllipsis(statusText, availRightWidth);
                var shownWidth = ImGui.CalcTextSize(shownStatus).X;
                var statusRightX = contentRightScreenX - (rightCtrlWidth > 0f ? rightCtrlWidth + minGap : 0f);
                var targetX = MathF.Max(leftEndX + minGap, statusRightX - shownWidth);

                ImGui.SetCursorScreenPos(new Vector2(targetX, rowY + textOffsetY));
                ImGui.TextColored(theme.Accent, shownStatus);
                SetItemTooltip(BuildDownloadProgressTooltip(activeDownloadProgress, remotePack));
                leftEndX = ImGui.GetItemRectMax().X;
            }

            if (rightCtrlWidth > 0f)
            {
                if (leftEndX > contentStartX && leftEndX + minGap + rightCtrlWidth > contentRightScreenX)
                {
                    rowY += rowHeight + wrapRowGap;
                }

                var rightTargetX = MathF.Max(contentStartX, contentRightScreenX - rightCtrlWidth);
                this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, rightTargetX, rowY, rowHeight);
            }

            // Keep uniform single-line row height so downloading never causes vertical card jitter
            ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
            ImGui.Dummy(new Vector2(contentRightScreenX - contentStartX, rowHeight));
        }
        else
        {
            var progressWidth = rightCtrlWidth;
            var fitsSameLine = rightCtrlWidth <= 0f || (leftEndX + minGap + rightCtrlWidth <= contentRightScreenX);

            if (dimmed)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
            }

            if (fitsSameLine)
            {
                var targetX = MathF.Max(contentStartX, contentRightScreenX - progressWidth);


                if (rightCtrlWidth > 0f) { this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, targetX, rowY, rowHeight); }
                // Guarantee uniform row height even when left side was plain text
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
                ImGui.Dummy(new Vector2(contentRightScreenX - contentStartX, rowHeight));
            }
            else
            {
                // Narrow fallback: place right-aligned cleanly on the next line without overlap
                var nextY = rowY + rowHeight + wrapRowGap;
                var targetX = MathF.Max(contentStartX, contentRightScreenX - progressWidth);
                if (rightCtrlWidth > 0f) { this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, targetX, nextY, rowHeight); }
                ImGui.SetCursorScreenPos(new Vector2(contentStartX, nextY));
                ImGui.Dummy(new Vector2(1f, rowHeight));

            }

            if (dimmed)
            {
                ImGui.PopStyleVar();
            }
        }
    }

    private void DrawAuthorCardActions(
        string canonicalName,
        string effectiveVersion,
        bool isPluginLoaded,
        bool isScanningThis,
        bool isRecordingThis,
        bool isImportBusy,
        float contentRightScreenX)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var btnHeight = MathF.Max(22f * scale, ImGui.GetFrameHeight() - (2f * scale));

        // 0. Primary Button 0: 一键静态扫描
        ImGui.BeginDisabled(isScanningThis || !isPluginLoaded);
        if (this.DrawThemedIconTextButton($"###ActionStaticScan_{canonicalName}", FontAwesomeIcon.Microscope, "扫描", btnHeight))
        {
            this.StartStaticScanForPlugin(canonicalName, effectiveVersion);
        }
        ImGui.EndDisabled();
        SetItemTooltip(!isPluginLoaded
            ? "目标插件当前未在 Dalamud 中加载，无法执行静态扫描/运行时捕获"
            : "静态扫描插件 DLL，一键提取界面文本与动态模板（不修改原文件）");

        // 1. Primary Button 1: 捕获 / 停止（柔和自定义圆点）
        ImGui.SameLine(0f, 6f * scale);
        if (isRecordingThis)
        {
            if (this.DrawCaptureDotButton($"###ActionRecord_{canonicalName}", "停止", isRecording: true, btnHeight))
            {
                this.configuration.RecordingEnabled = false;
                this.configuration.RecordingTargetPlugin = null;
                this.configuration.Save();
                this.statusNotice = $"已停止捕获 {canonicalName}。";
            }

            SetItemTooltip("停止运行时动态录制");
        }
        else
        {
            ImGui.BeginDisabled(!isPluginLoaded);
            if (this.DrawCaptureDotButton($"###ActionRecord_{canonicalName}", "捕获", isRecording: false, btnHeight))
            {
                this.configuration.RecordingEnabled = true;
                this.configuration.RecordingTargetPlugin = canonicalName;
                this.configuration.Save();
                this.statusNotice = $"已开始捕获 {canonicalName}。";
            }
            ImGui.EndDisabled();

            SetItemTooltip(!isPluginLoaded
                ? "目标插件当前未在 Dalamud 中加载，无法执行静态扫描/运行时捕获"
                : "运行时动态录制（用于补充静态扫描未覆盖的外置文本，需要手动打开对应插件界面）");
        }

        // 2. Primary Button 2: 导出（简写，Tooltip 保留完整说明）
        ImGui.SameLine(0f, 6f * scale);
        if (this.DrawThemedIconTextButton($"###ActionExportUntranslated_{canonicalName}", FontAwesomeIcon.ExternalLinkAlt, "导出", btnHeight))
        {
            this.ExportUntranslatedToDesktopAndSelect(canonicalName, effectiveVersion);
        }

        SetItemTooltip("导出所有未翻译词条（含最新捕获）到桌面并打开目录");

        // 3. Primary Button 3: 导入（简写，Tooltip 保留完整说明）
        ImGui.SameLine(0f, 6f * scale);
        ImGui.BeginDisabled(isImportBusy);
        if (this.DrawThemedIconTextButton($"###ActionImportMerge_{canonicalName}", FontAwesomeIcon.FolderOpen, "导入", btnHeight))
        {
            this.StartImportJsonForPlugin(canonicalName);
        }
        ImGui.EndDisabled();
        SetItemTooltip("从外部选择翻译好的 JSON 文件导入并合并到本地词典，完成后自动重载生效");

        // 4. Right-aligned Ghost More Menu Button: [ ⋯ ]
        var moreBtnWidth = CardRightIconBtnBaseWidth * scale;
        ImGui.SameLine();
        var moreTargetScreenX = MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), contentRightScreenX - moreBtnWidth);
        ImGui.SetCursorScreenPos(new Vector2(moreTargetScreenX, ImGui.GetCursorScreenPos().Y));

        var popupId = $"##plugin_more_{canonicalName}";
        if (this.DrawThemedIconButton(
            $"###ActionMore_{canonicalName}",
            FontAwesomeIcon.EllipsisH,
            fixedWidth: moreBtnWidth,
            fixedHeight: btnHeight,
            ghost: true))
        {
            this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
            ImGui.OpenPopup(popupId);
        }

        SetItemTooltip("更多（重载、清理、发版导出、清理备份、移除）");

        if (ImGui.BeginPopup(popupId))
        {
            if (DrawPopupIconMenuItem($"###MenuReload_{canonicalName}", FontAwesomeIcon.SyncAlt, "重新读取本地 JSON"))
            {
                this.repository.ReloadPlugin(canonicalName);
                this.contextTracker.SyncPlugins();
                this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
                this.statusNotice = $"已重新读取 {canonicalName} 的本地 JSON 词典。";
                ImGui.CloseCurrentPopup();
            }

            if (DrawPopupIconMenuItem($"###MenuClean_{canonicalName}", FontAwesomeIcon.Broom, "清理无效/重复词条"))
            {
                var result = this.repository.CleanInvalidEntries(canonicalName);
                if (result.Success)
                {
                    this.contextTracker.SyncPlugins();
                    this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
                }

                this.statusNotice = result.Message;
                ImGui.CloseCurrentPopup();
            }

            SetItemTooltip("清理无效空词条、含中文污染键，以及已被动态规则覆盖的重复静态词条与冗余正则（自动备份至 _backup）");

            var backupCount = this.cachedBackupCounts.GetValueOrDefault(canonicalName, 0);
            ImGui.BeginDisabled(backupCount <= 0);
            if (DrawPopupIconMenuItem($"###MenuClearBackups_{canonicalName}", FontAwesomeIcon.Eraser, $"清理本地覆盖备份 ({backupCount})"))
            {
                var result = this.repository.ClearUserOverrideBackups(canonicalName);
                this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
                this.statusNotice = result.Message;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            SetItemTooltip(backupCount > 0
                ? $"删除 Translations/_backup 中属于 {canonicalName} 的全部 {backupCount} 个备份文件"
                : $"Translations/_backup 中暂无属于 {canonicalName} 的备份文件");

            if (DrawPopupIconMenuItem($"###MenuRelease_{canonicalName}", FontAwesomeIcon.Archive, "导出发版 JSON"))
            {
                this.ExportReleaseAndOpenFolder(canonicalName, effectiveVersion);
                ImGui.CloseCurrentPopup();
            }

            if (this.configuration.IsAuthorMode && MaintainerGitPublisher.IsConfigured)
            {
                var isPublishing = Volatile.Read(ref this.isPublishingTranslation) != 0;
                ImGui.BeginDisabled(isPublishing);
                if (DrawPopupIconMenuItem(
                    $"###MenuPublishRepo_{canonicalName}",
                    FontAwesomeIcon.CloudUploadAlt,
                    isPublishing ? "发布词库到仓库（发布中）" : "发布词库到仓库"))
                {
                    this.StartPublishTranslationToRepo(canonicalName, effectiveVersion);
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndDisabled();
                SetItemTooltip(isPublishing
                    ? "已有词库发布任务正在后台执行，请等待当前发布完成后再试"
                    : "导出发版 JSON 并自动同步、提交并推送至本地词库仓库的 translations 分支（仅维护者配置环境变量后可见）");
            }

            ImGui.Separator();

            if (DrawPopupIconMenuItem($"###MenuRemove_{canonicalName}", FontAwesomeIcon.TrashAlt, "从管理列表移除", isDanger: true))
            {
                this.OpenRemoveConfirmModal(canonicalName);
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private void StartOnlineDownload(string canonicalName, bool isUpdate)
    {
        var started = this.onlineService.StartDownloadOrUpdate(
            canonicalName,
            result =>
            {
                this.statusNotice = result.Message;
            });

        if (started)
        {
            this.statusNotice = isUpdate
                ? $"正在后台更新 {canonicalName} 在线词库..."
                : $"正在后台下载 {canonicalName} 在线词库...";
        }
    }

    private void OpenRemoveConfirmModal(string canonicalName)
    {
        this.pendingRemovePlugin = canonicalName;
        this.focusRemoveConfirmWindow = true;
        this.positionRemoveConfirmWindow = true;
        this.removeConfirmAnchorPos = ImGui.GetMousePos();
        this.removeAlsoDeleteOfficialFile = this.repository.GetOfficialFilePath(canonicalName) != null;
        this.removeAlsoArchiveUserOverride = this.repository.GetUserOverrideFilePath(canonicalName) != null;
    }

    private void OnOnlineStatusNotice(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            this.statusNotice = message;
        }
    }

    private void DrawBottomStatusBar(
        int loadedPluginCount,
        IReadOnlyList<PluginTranslationInfo> infos,
        Dictionary<string, DiscoveredPluginInfo> loadedByName,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var barStartX = ImGui.GetCursorScreenPos().X;
        var barWidth = ImGui.GetContentRegionAvail().X;
        UiTheme.DrawHorizontalDivider(barStartX, barStartX + barWidth, UiTheme.BarSeparatorColor, verticalPad: 2f);

        var isHealthy = this.contextTracker.IsHealthy && !this.hookManager.HasUnhealthyHooks;
        var healthText = isHealthy ? "引擎正常" : "▲ Hook 异常";
        var healthColor = isHealthy ? UiTheme.MorandiGreen : UiTheme.AmberWarning;

        var activeCount = 0;
        var standbyCount = 0;
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (info.TranslatedEntries <= 0 || this.configuration.DisabledPlugins.Contains(info.InternalName))
            {
                continue;
            }

            if (loadedByName.ContainsKey(info.InternalName))
            {
                if (this.configuration.GlobalEnabled)
                {
                    activeCount++;
                }
            }
            else
            {
                standbyCount++;
            }
        }

        var residentMetrics = this.repository.GetResidentMetrics();
        var healthHeader = isHealthy
            ? "所有核心 Hook 运行正常"
            : "检测到 Hook 或上下文追踪异常";
        var pluginLine = this.configuration.GlobalEnabled
            ? $"插件: {loadedPluginCount} 已发现 | {activeCount} 生效中 ({standbyCount} 待机)"
            : $"插件: {loadedPluginCount} 已发现 | 0 生效中 ({standbyCount} 待机，全局已停用)";
        var residentLine =
            $"词库: {residentMetrics.ResidentEntryCount:N0} 条常驻 | 快照占用: ~{FormatByteSize(residentMetrics.EstimatedMemoryBytes)}";
        var healthTooltip = $"{healthHeader}\n{pluginLine}\n{residentLine}";

        var indexSnap = this.onlineService.GetIndexSnapshot();
        var (indexLabel, indexColor) = FormatOnlineIndexBadge(indexSnap, theme);
        var indexTooltip = BuildOnlineIndexTooltip(indexSnap);

        // Single-line bottom bar: compact status/notice (left) + smaller borderless ghost icon buttons (right)
        var rowStart = ImGui.GetCursorScreenPos();
        var rowRightScreenX = rowStart.X + ImGui.GetContentRegionAvail().X;
        var frameHeight = ImGui.GetFrameHeight();
        var iconBtnHeight = MathF.Max(18f * scale, frameHeight * 0.82f);
        var iconBtnWidth = iconBtnHeight + (2f * scale);
        var iconBtnOffsetY = (frameHeight - iconBtnHeight) * 0.5f;
        var iconGap = 3f * scale;
        var rightButtonsTotalWidth = (iconBtnWidth * 3f) + (iconGap * 2f);
        var actionsStartX = rowRightScreenX - rightButtonsTotalWidth;
        var availLeftWidth = MathF.Max(40f * scale, actionsStartX - rowStart.X - (8f * scale));

        var hasNotice = !string.IsNullOrWhiteSpace(this.statusNotice);
        var barDotRadius = 3.5f * scale;
        var barDotDiameter = barDotRadius * 2f;
        var dotLabelGap = 5f * scale;
        var healthWidth = isHealthy
            ? barDotDiameter + dotLabelGap + ImGui.CalcTextSize(healthText).X
            : ImGui.CalcTextSize(healthText).X;
        var indexWidth = ImGui.CalcTextSize(indexLabel).X;
        var pipeSepWidth = ImGui.CalcTextSize("|").X;
        var inlineGap = 6f * scale;
        var baseStatusWidth = healthWidth + (inlineGap * 2f) + barDotDiameter + indexWidth;

        if (!hasNotice)
        {
            if (isHealthy)
            {
                DrawStatusDotWithLabel(healthText, barDotRadius, dotLabelGap, frameHeight, healthColor);
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(healthColor, healthText);
            }

            SetItemTooltip(healthTooltip);

            if (baseStatusWidth <= availLeftWidth)
            {
                ImGui.SameLine(0f, inlineGap);
                DrawInlineDot(barDotRadius, frameHeight, UiTheme.TextSecondary);

                ImGui.SameLine(0f, inlineGap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(indexColor, indexLabel);
                SetItemTooltip(indexTooltip);
            }
        }
        else
        {
            var rawNotice = this.statusNotice;
            var remainingAfterBase = availLeftWidth - baseStatusWidth - (inlineGap * 2f) - pipeSepWidth;
            if (remainingAfterBase >= 96f * scale)
            {
                if (isHealthy)
                {
                    DrawStatusDotWithLabel(healthText, barDotRadius, dotLabelGap, frameHeight, healthColor);
                }
                else
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(healthColor, healthText);
                }

                SetItemTooltip(healthTooltip);

                ImGui.SameLine(0f, inlineGap);
                DrawInlineDot(barDotRadius, frameHeight, UiTheme.TextSecondary);

                ImGui.SameLine(0f, inlineGap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(indexColor, indexLabel);
                SetItemTooltip(indexTooltip);

                ImGui.SameLine(0f, inlineGap);
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(UiTheme.TextMuted, "|");

                ImGui.SameLine(0f, inlineGap);
                ImGui.AlignTextToFramePadding();
                var displayNotice = TruncateTextWithEllipsis(rawNotice, remainingAfterBase);
                ImGui.TextColored(UiTheme.TextSecondary, displayNotice);
                SetItemTooltip(rawNotice);
            }
            else
            {
                float indicatorWidth;
                if (isHealthy)
                {
                    DrawInlineDot(barDotRadius, frameHeight, healthColor);
                    indicatorWidth = barDotDiameter;
                }
                else
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(healthColor, "▲");
                    indicatorWidth = ImGui.CalcTextSize("▲").X;
                }

                SetItemTooltip($"{healthTooltip}\n{indexTooltip}");

                var noticeBudget = MathF.Max(32f * scale, availLeftWidth - indicatorWidth - inlineGap);
                ImGui.SameLine(0f, inlineGap);
                ImGui.AlignTextToFramePadding();
                var displayNotice = TruncateTextWithEllipsis(rawNotice, noticeBudget);
                ImGui.TextColored(UiTheme.TextSecondary, displayNotice);
                SetItemTooltip(rawNotice);
            }
        }

        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), actionsStartX), rowStart.Y + iconBtnOffsetY));

        ImGui.BeginDisabled(indexSnap.IsRefreshing);
        if (this.DrawThemedIconButton("###RefreshOnlineIndex", FontAwesomeIcon.CloudDownloadAlt, fixedWidth: iconBtnWidth, fixedHeight: iconBtnHeight, ghost: true, iconSizeScale: 0.78f))
        {
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
        }

        ImGui.EndDisabled();
        SetItemTooltip("手动刷新在线词库索引（并自动更新已开启自动更新的词库）");

        ImGui.SameLine(0f, iconGap);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, rowStart.Y + iconBtnOffsetY));
        if (this.DrawThemedIconButton("###ReloadAllTranslations", FontAwesomeIcon.Sync, fixedWidth: iconBtnWidth, fixedHeight: iconBtnHeight, ghost: true, iconSizeScale: 0.78f))
        {
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.repository.ReloadAll();
            this.statusNotice = "已重载全部翻译词典。";
        }

        SetItemTooltip("重载全部翻译词典");

        ImGui.SameLine(0f, iconGap);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, rowStart.Y + iconBtnOffsetY));
        if (this.DrawThemedIconButton("###OpenDiagnosticWindow", FontAwesomeIcon.Stethoscope, fixedWidth: iconBtnWidth, fixedHeight: iconBtnHeight, ghost: true, iconSizeScale: 0.78f))
        {
            this.diagnosticWindow.Toggle();
        }

        SetItemTooltip("打开 / 关闭 Hook 与诊断独立窗口 (/mogdub diag)");
    }

    private void DrawRemoveConfirmModal(UiTheme theme)
    {
        if (string.IsNullOrWhiteSpace(this.pendingRemovePlugin))
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        if (this.positionRemoveConfirmWindow)
        {
            var viewport = ImGui.GetMainViewport();
            var margin = 16f * scale;
            var pos = new Vector2(
                Math.Clamp(this.removeConfirmAnchorPos.X + (12f * scale), viewport.WorkPos.X + margin, viewport.WorkPos.X + viewport.WorkSize.X - margin),
                Math.Clamp(this.removeConfirmAnchorPos.Y + (12f * scale), viewport.WorkPos.Y + margin, viewport.WorkPos.Y + viewport.WorkSize.Y - margin));
            ImGui.SetNextWindowPos(pos, ImGuiCond.Always, new Vector2(0.5f, 0.2f));
            this.positionRemoveConfirmWindow = false;
        }
        if (this.focusRemoveConfirmWindow)
        {
            ImGui.SetNextWindowFocus();
            this.focusRemoveConfirmWindow = false;
        }

        var open = true;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f * scale);
        var windowVisible = ImGui.Begin(
            "确认移除插件###ConfirmRemovePluginWindow",
            ref open,
            ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoDocking |
            ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleVar();

        if (windowVisible)
        {
            var target = this.pendingRemovePlugin;
            var hasOfficialFile = this.repository.GetOfficialFilePath(target) != null;
            var hasUserOverride = this.repository.GetUserOverrideFilePath(target) != null;

            ImGui.TextUnformatted($"确定将 \"{target}\" 从管理列表中移除吗？");
            if (hasOfficialFile)
            {
                ImGui.Spacing();
                UiTheme.DrawStyledCheckbox("同时删除已下载的在线词库文件###RemoveAlsoDeleteOfficial", ref this.removeAlsoDeleteOfficialFile, theme);
            }

            if (hasUserOverride)
            {
                ImGui.Spacing();
                UiTheme.DrawStyledCheckbox("同时将本地覆盖词库归档至 _backup###RemoveAlsoArchiveUserOverride", ref this.removeAlsoArchiveUserOverride, theme);
            }

            var willDeleteOfficial = hasOfficialFile && this.removeAlsoDeleteOfficialFile;
            var willKeepOfficial = hasOfficialFile && !this.removeAlsoDeleteOfficialFile;
            var willArchiveUserOverride = hasUserOverride && this.removeAlsoArchiveUserOverride;
            var willKeepUserOverride = hasUserOverride && !this.removeAlsoArchiveUserOverride;

            var removeHintText = willArchiveUserOverride
                ? willKeepOfficial
                    ? "本地覆盖文件将备份至 Translations/_backup，不会永久丢失；但未删除在线词库，卡片仍会显示。"
                    : "本地覆盖文件将备份至 Translations/_backup，不会永久丢失；移除后卡片将不再显示。"
                : willKeepUserOverride && willKeepOfficial
                    ? "本地覆盖文件（Translations）与在线词库文件均会被保留，卡片仍会继续显示。"
                    : willKeepUserOverride
                        ? "未勾选归档时，Translations 目录中的本地覆盖文件会被保留，卡片仍会继续显示。"
                        : willKeepOfficial
                            ? "未勾选删除在线词库时，OfficialTranslations 目录中的文件会被保留，卡片仍会继续显示。"
                            : willDeleteOfficial
                                ? "移除后将删除已下载的在线词库文件，卡片将不再显示。"
                                : "移除后该插件将从管理列表中移除，卡片将不再显示。";

            ImGui.Spacing();
            ImGui.TextColored(UiTheme.TextSecondary, removeHintText);
            ImGui.Spacing();

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
            ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.DangerBtnBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.DangerBtnHover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.DangerBtnActive);
            ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.TextPrimary);
            var confirmClicked = ImGui.Button("确认移除###ConfirmRemoveBtn", new Vector2(110f * scale, 0f));
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar(2);

            if (confirmClicked)
            {
                this.configuration.ManagedPlugins.Remove(target);
                if (string.Equals(this.expandedPluginName, target, StringComparison.OrdinalIgnoreCase))
                {
                    this.expandedPluginName = null;
                }
                this.configuration.SetAutoUpdateEnabled(target, false);
                if (this.configuration.RecordingEnabled &&
                    string.Equals(this.configuration.RecordingTargetPlugin, target, StringComparison.OrdinalIgnoreCase))
                {
                    this.configuration.RecordingEnabled = false;
                    this.configuration.RecordingTargetPlugin = null;
                }

                this.onlineService.ClearPluginError(target);

                var needsSync = false;
                var completedActions = new List<string>(2);
                var failedActions = new List<string>(2);

                if (willDeleteOfficial)
                {
                    if (this.repository.DeleteOfficialTranslation(target, out var deleteError))
                    {
                        needsSync = true;
                        completedActions.Add("已删除在线词库");
                    }
                    else
                    {
                        failedActions.Add(string.IsNullOrWhiteSpace(deleteError)
                            ? "删除在线词库失败"
                            : $"删除在线词库失败：{deleteError}");
                    }
                }

                if (willArchiveUserOverride)
                {
                    var archiveResult = this.repository.ArchiveUserOverride(target);
                    if (archiveResult.Success)
                    {
                        needsSync = true;
                        var backupFileName = !string.IsNullOrWhiteSpace(archiveResult.BackupPath)
                            ? Path.GetFileName(archiveResult.BackupPath)
                            : null;
                        completedActions.Add(backupFileName != null
                            ? $"本地覆盖已归档至 _backup/{backupFileName}"
                            : "本地覆盖已归档至 _backup");
                    }
                    else
                    {
                        failedActions.Add(archiveResult.Message);
                    }
                }

                if (needsSync)
                {
                    this.contextTracker.SyncPlugins();
                    this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
                }

                if (completedActions.Count > 0 && failedActions.Count == 0)
                {
                    this.statusNotice = $"已移除 {target}（{string.Join("，", completedActions)}）。";
                }
                else if (completedActions.Count > 0 && failedActions.Count > 0)
                {
                    this.statusNotice = $"已移出 {target}（{string.Join("，", completedActions)}），但部分操作失败：{string.Join("；", failedActions)}";
                }
                else if (failedActions.Count > 0)
                {
                    this.statusNotice = $"已移出 {target}，但{string.Join("；", failedActions)}";
                }
                else if (hasOfficialFile || hasUserOverride)
                {
                    this.statusNotice = $"已将 {target} 移出管理列表（磁盘文件已保留）。";
                }
                else
                {
                    this.statusNotice = $"已将 {target} 移出管理列表。";
                }

                this.configuration.Save();
                this.pendingRemovePlugin = null;
                open = false;
            }

            ImGui.SameLine();
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
            ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.FlatBtnBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.FlatBtnHover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.FlatBtnActive);
            var cancelClicked = ImGui.Button("取消###CancelRemoveBtn", new Vector2(90f * scale, 0f));
            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar(2);

            if (cancelClicked || (ImGui.IsWindowFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape)))
            {
                this.pendingRemovePlugin = null;
                open = false;
            }
        }

        ImGui.End();

        if (!open)
        {
            this.pendingRemovePlugin = null;
        }
    }

    private void ExportUntranslatedToDesktopAndSelect(string internalName, string pluginVersion)
    {
        try
        {
            var captured = this.recorder.GetCapturedEntries(internalName);
            var capturedPatterns = this.recorder.GetCapturedPatterns(internalName);
            var outputPath = this.repository.ExportUntranslatedToDesktop(
                internalName,
                pluginVersion,
                captured,
                out var exportedCount,
                capturedPatterns);

            if (exportedCount == 0 || string.IsNullOrWhiteSpace(outputPath))
            {
                this.statusNotice = $"{internalName} 当前没有未翻译词条，未生成文件。";
                return;
            }

            this.statusNotice = $"已导出 {exportedCount} 条未翻译词条到桌面：{Path.GetFileName(outputPath)}";
            SelectFileInExplorerOrOpenDesktop(outputPath);
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 导出 {internalName} 未翻译词条失败: {ex.Message}");
            this.statusNotice = $"导出未翻译词条失败：{ex.Message}";
        }
    }

    private void ExportReleaseAndOpenFolder(string internalName, string pluginVersion)
    {
        try
        {
            var result = this.repository.ExportForRelease(internalName, pluginVersion, includeUntranslated: false);
            this.statusNotice = result.Message;
            if (result.Success)
            {
                OpenFolderInExplorer(this.repository.ReleaseExportDirectory);
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 发版导出 {internalName} 失败: {ex.Message}");
            this.statusNotice = $"发版导出失败：{ex.Message}";
        }
    }

    private void StartPublishTranslationToRepo(string internalName, string pluginVersion)
    {
        if (Interlocked.CompareExchange(ref this.isPublishingTranslation, 1, 0) != 0)
        {
            return;
        }

        this.statusNotice = $"正在发布 {internalName} 词库到仓库 translations 分支...";

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await MaintainerGitPublisher
                    .PublishPluginTranslationAsync(this.repository, internalName, pluginVersion)
                    .ConfigureAwait(false);

                this.statusNotice = result.Message;
                if (result.Success)
                {
                    this.log.Information($"[MogDub] {result.Message}");
                }
                else
                {
                    this.log.Warning($"[MogDub] 发布词库 {internalName} 失败: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 发布词库 {internalName} 异常: {ex.Message}");
                this.statusNotice = $"发布词库异常：{ex.Message}";
            }
            finally
            {
                Volatile.Write(ref this.isPublishingTranslation, 0);
            }
        });
    }

    private void StartStaticScanForPlugin(string internalName, string effectiveVersion)
    {
        if (!this.activeStaticScans.TryAdd(internalName, 0))
        {
            return;
        }

        this.statusNotice = $"正在静态扫描 {internalName} 的插件程序集...";

        _ = Task.Run(() =>
        {
            try
            {
                if (!this.contextTracker.TryGetPluginAssemblyPath(internalName, out var dllPath) ||
                    string.IsNullOrWhiteSpace(dllPath))
                {
                    this.statusNotice = $"静态扫描失败：未能定位 {internalName} 的已加载 DLL（请确认目标插件已启用加载）。";
                    return;
                }

                var scanResult = StaticIlScanner.ScanPlugin(internalName, dllPath, msg => this.log.Warning(msg));
                if (!scanResult.Success)
                {
                    this.statusNotice = scanResult.Message;
                    return;
                }

                var mergedEntries = scanResult.Entries;
                var commandHelpMessages = this.commandService.GetCommandHelpMessagesForScan(internalName);
                if (commandHelpMessages.Count > 0)
                {
                    var combined = new Dictionary<string, string>(scanResult.Entries, StringComparer.Ordinal);
                    for (var i = 0; i < commandHelpMessages.Count; i++)
                    {
                        var helpMessage = commandHelpMessages[i];
                        if (!string.IsNullOrWhiteSpace(helpMessage) && !combined.ContainsKey(helpMessage))
                        {
                            combined[helpMessage] = "CommandHelp";
                        }
                    }

                    mergedEntries = combined;
                }

                var mergeResult = this.repository.MergeStaticScanToUserOverride(
                    internalName,
                    effectiveVersion,
                    mergedEntries,
                    scanResult.Patterns);

                if (mergeResult.Success)
                {
                    this.contextTracker.SyncPlugins();
                    this.log.Information(
                        $"[MogDub] 静态扫描 {internalName} 完成: Assemblies={scanResult.ScannedAssemblyCount}, " +
                        $"Methods={scanResult.ScannedMethodCount}, FoundEntries={mergedEntries.Count}, " +
                        $"FoundPatterns={scanResult.Patterns.Count}, AddedEntries={mergeResult.AddedEntries}, " +
                        $"AddedPatterns={mergeResult.AddedPatterns}");
                }

                this.statusNotice = mergeResult.Message;
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 静态扫描 {internalName} 异常: {ex.Message}");
                this.statusNotice = $"静态扫描异常：{ex.Message}";
            }
            finally
            {
                this.activeStaticScans.TryRemove(internalName, out _);
            }
        });
    }

    private void StartImportJsonForPlugin(string internalName)
    {
        if (Interlocked.CompareExchange(ref this.importDialogActive, 1, 0) != 0)
        {
            return;
        }

        this.statusNotice = $"正在为 {internalName} 打开文件选择框...";

        _ = Task.Run(async () =>
        {
            try
            {
                var initialDir = TranslationRepository.GetDefaultExportDirectory();
                var selectedPath = await NativeFileDialog
                    .PickJsonFileAsync($"选择 {internalName} 的翻译 JSON 文件", initialDir)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(selectedPath))
                {
                    this.statusNotice = $"已取消 {internalName} 的 JSON 导入。";
                    return;
                }

                var result = this.repository.ImportAndMergeJson(internalName, selectedPath);
                if (result.Success)
                {
                    if (result.ImportedTranslatedKeys is { Count: > 0 })
                    {
                        this.recorder.RemoveEntries(internalName, result.ImportedTranslatedKeys);
                    }

                    this.contextTracker.SyncPlugins();
                }

                this.statusNotice = result.Message;
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 导入 {internalName} JSON 失败: {ex.Message}");
                this.statusNotice = $"导入异常：{ex.Message}";
            }
            finally
            {
                Volatile.Write(ref this.importDialogActive, 0);
            }
        });
    }

    private static (string IconStr, Vector2 IconSize, float IconFontSize) MeasureScaledIcon(
        FontAwesomeIcon icon,
        float targetFontSize)
    {
        var iconStr = icon.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var nativeSize = ImGui.CalcTextSize(iconStr);
        var nativeFontSize = ImGui.GetFontSize();
        ImGui.PopFont();

        var fontSize = nativeFontSize > 0f ? MathF.Min(nativeFontSize, targetFontSize) : targetFontSize;
        var ratio = nativeFontSize > 0f ? fontSize / nativeFontSize : 1f;
        return (iconStr, nativeSize * ratio, fontSize);
    }

    private static unsafe Vector2 GetCenteredIconDrawPos(
        string iconStr,
        Vector2 fallbackIconSize,
        float iconFontSize,
        Vector2 boxMin,
        Vector2 boxMax)
    {
        var boxCenter = (boxMin + boxMax) * 0.5f;
        var font = UiBuilder.IconFont;
        if (!string.IsNullOrEmpty(iconStr) && !font.IsNull && font.FontSize > 0f)
        {
            var glyph = font.FindGlyphNoFallback(iconStr[0]);
            if (glyph != null && glyph->X1 > glyph->X0 && glyph->Y1 > glyph->Y0)
            {
                var glyphScale = iconFontSize / font.FontSize;
                var visualCenterOffset = new Vector2(
                    (glyph->X0 + glyph->X1) * 0.5f * glyphScale,
                    (glyph->Y0 + glyph->Y1) * 0.5f * glyphScale);
                return new Vector2(
                    MathF.Round(boxCenter.X - visualCenterOffset.X),
                    MathF.Round(boxCenter.Y - visualCenterOffset.Y));
            }
        }

        return new Vector2(
            MathF.Round(boxCenter.X - (fallbackIconSize.X * 0.5f)),
            MathF.Round(boxCenter.Y - (fallbackIconSize.Y * 0.5f)));
    }

    private static bool DrawGlobalPowerButton(string id, bool enabled, float height)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var label = enabled ? "全局启用" : "全局停用";
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var textSize = ImGui.CalcTextSize(label);
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(FontAwesomeIcon.PowerOff, textFontSize * 0.86f);

        var padX = 10f * scale;
        var iconGap = 6f * scale;
        var buttonWidth = padX + iconSize.X + iconGap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Button, enabled ? UiTheme.GlobalPowerOnBg : UiTheme.GlobalPowerOffBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, enabled ? UiTheme.GlobalPowerOnHover : UiTheme.GlobalPowerOffHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, enabled ? UiTheme.GlobalPowerOnActive : UiTheme.GlobalPowerOffActive);
        ImGui.PushStyleColor(ImGuiCol.Border, enabled ? UiTheme.GlobalPowerOnBorder : UiTheme.GlobalPowerOffBorder);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, height));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;
        var iconColor = enabled ? UiTheme.MorandiGreen : UiTheme.GlobalPowerOffText;
        var textColor = enabled ? UiTheme.TextPrimary : UiTheme.GlobalPowerOffText;

        var iconPos = new Vector2(
            rectMin.X + padX,
            rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(
            iconPos.X + iconSize.X + iconGap,
            rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, ImGui.ColorConvertFloat4ToU32(iconColor), iconStr);
        drawList.AddText(textFont, textFontSize, textPos, ImGui.ColorConvertFloat4ToU32(textColor), label);

        return clicked;
    }

    private static bool DrawCardPowerButton(string id, CardRunState runState, float width, float height, UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(FontAwesomeIcon.PowerOff, textFontSize * 0.86f);

        Vector4 bg;
        Vector4 hover;
        Vector4 active;
        Vector4 border;
        Vector4 iconColor;
        switch (runState)
        {
            case CardRunState.Active:
                bg = UiTheme.CardPowerOnBg;
                hover = UiTheme.CardPowerOnHover;
                active = UiTheme.CardPowerOnActive;
                border = UiTheme.CardPowerOnBorder;
                iconColor = UiTheme.MorandiGreen;
                break;
            case CardRunState.Standby:
                bg = theme.StandbyPowerBg;
                hover = theme.StandbyPowerHover;
                active = theme.StandbyPowerActive;
                border = theme.StandbyPowerBorder;
                iconColor = theme.StandbyPowerIcon;
                break;
            default:
                bg = theme.DisabledPowerBg;
                hover = theme.DisabledPowerHover;
                active = theme.DisabledPowerActive;
                border = theme.DisabledPowerBorder;
                iconColor = theme.DisabledPowerIcon;
                break;
        }

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f * scale);
        ImGui.PushStyleColor(ImGuiCol.Button, bg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);
        ImGui.PushStyleColor(ImGuiCol.Border, border);

        var clicked = ImGui.Button(id, new Vector2(width, height));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        var iconPos = GetCenteredIconDrawPos(iconStr, iconSize, iconFontSize, rectMin, rectMax);
        ImGui.GetWindowDrawList().AddText(
            UiBuilder.IconFont,
            iconFontSize,
            iconPos,
            ImGui.ColorConvertFloat4ToU32(iconColor),
            iconStr);

        return clicked;
    }

    private static void DrawInlineDot(float radius, float slotHeight, Vector4 color)
    {
        var cursor = ImGui.GetCursorScreenPos();
        var diameter = radius * 2f;
        var center = new Vector2(cursor.X + radius, cursor.Y + (slotHeight * 0.5f));
        ImGui.GetWindowDrawList().AddCircleFilled(
            center,
            radius,
            ImGui.ColorConvertFloat4ToU32(color));
        ImGui.Dummy(new Vector2(diameter, slotHeight));
    }

    private static void DrawStatusDotWithLabel(
        string label,
        float dotRadius,
        float dotGap,
        float slotHeight,
        Vector4 color)
    {
        var cursor = ImGui.GetCursorScreenPos();
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var textSize = ImGui.CalcTextSize(label);
        var dotDiameter = dotRadius * 2f;
        var totalWidth = dotDiameter + dotGap + textSize.X;
        var colU32 = ImGui.ColorConvertFloat4ToU32(color);
        var drawList = ImGui.GetWindowDrawList();

        var dotCenter = new Vector2(cursor.X + dotRadius, cursor.Y + (slotHeight * 0.5f));
        drawList.AddCircleFilled(dotCenter, dotRadius, colU32);

        var textPos = new Vector2(
            cursor.X + dotDiameter + dotGap,
            cursor.Y + ((slotHeight - textSize.Y) * 0.5f));
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        ImGui.Dummy(new Vector2(totalWidth, slotHeight));
    }

    private bool DrawThemedIconButton(
        string id,
        FontAwesomeIcon icon,
        float fixedWidth = 0f,
        float fixedHeight = 0f,
        bool ghost = false,
        bool dangerOnHover = false,
        float iconSizeScale = 0.88f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = this.hoveredIconIds.Contains(itemId);
        var textFontSize = ImGui.GetFontSize();

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, ghost ? UiTheme.GhostBtnBg : UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.FlatBtnActive);
        ImGui.PushStyleColor(
            ImGuiCol.Text,
            wasHovered
                ? (dangerOnHover ? UiTheme.DangerText : UiTheme.IconHover)
                : UiTheme.IconDefault);

        bool clicked;
        if (fixedWidth > 0f)
        {
            var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
            clicked = ImGui.Button(id, new Vector2(fixedWidth, buttonHeight));

            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();
            var hoveredNow = ImGui.IsItemHovered();
            var styleAlpha = ImGui.GetStyle().Alpha;
            var glyphColor = hoveredNow
                ? (dangerOnHover ? UiTheme.DangerText : UiTheme.IconHover)
                : UiTheme.IconDefault;

            var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(icon, textFontSize * iconSizeScale);
            var iconPos = GetCenteredIconDrawPos(iconStr, iconSize, iconFontSize, rectMin, rectMax);
            ImGui.GetWindowDrawList().AddText(
                UiBuilder.IconFont,
                iconFontSize,
                iconPos,
                ImGui.ColorConvertFloat4ToU32(glyphColor with { W = glyphColor.W * styleAlpha }),
                iconStr);
        }
        else
        {
            clicked = ImGuiComponents.IconButton(id, icon);
        }

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (ImGui.IsItemHovered())
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        return clicked;
    }

    private bool DrawThemedIconTextButton(string id, FontAwesomeIcon icon, string label, float fixedHeight = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(icon, textFontSize * 0.86f);

        var padX = 7f * scale;
        var iconGap = 5f * scale;
        var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
        var buttonWidth = padX + iconSize.X + iconGap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.FlatBtnActive);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, buttonHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var contentColor = (wasHovered || hoveredNow) ? UiTheme.IconHover : UiTheme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor with { W = contentColor.W * styleAlpha });
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(rectMin.X + padX, rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(iconPos.X + iconSize.X + iconGap, rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    private bool DrawCaptureDotButton(string id, string label, bool isRecording, float fixedHeight = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var dotRadius = MathF.Max(4.2f * scale, textFontSize * 0.28f);
        var dotDiameter = dotRadius * 2f;

        var padX = 8f * scale;
        var gap = 5f * scale;
        var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
        var buttonWidth = padX + dotDiameter + gap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, isRecording ? UiTheme.RecordBtnBg : UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, isRecording ? UiTheme.RecordBtnHover : UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, isRecording ? UiTheme.RecordBtnActive : UiTheme.FlatBtnActive);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, buttonHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;
        var dotCenter = new Vector2(rectMin.X + padX + dotRadius, rectMin.Y + (rectHeight * 0.5f));

        Vector4 dotColor;
        if (isRecording)
        {
            var pulse = 0.62f + (0.38f * 0.5f * (1f + MathF.Sin((float)(ImGui.GetTime() * 4.5))));
            dotColor = UiTheme.RecordRed with { W = pulse * styleAlpha };
        }
        else
        {
            var baseDot = (wasHovered || hoveredNow) ? UiTheme.RecordDotIdleHover : UiTheme.RecordDotIdle;
            dotColor = baseDot with { W = baseDot.W * styleAlpha };
        }

        drawList.AddCircleFilled(dotCenter, dotRadius, ImGui.ColorConvertFloat4ToU32(dotColor));

        var textColor = isRecording
            ? UiTheme.TextPrimary
            : (wasHovered || hoveredNow)
                ? UiTheme.IconHover
                : UiTheme.IconDefault;
        var textPos = new Vector2(rectMin.X + padX + dotDiameter + gap, rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));
        drawList.AddText(
            textFont,
            textFontSize,
            textPos,
            ImGui.ColorConvertFloat4ToU32(textColor with { W = textColor.W * styleAlpha }),
            label);

        return clicked;
    }

    private static bool DrawPopupIconMenuItem(string id, FontAwesomeIcon icon, string label, bool isDanger = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(icon, textFontSize * 0.86f);

        var padX = 6f * scale;
        var iconSlotWidth = 18f * scale;
        var iconGap = 6f * scale;
        var rowHeight = MathF.Max(ImGui.GetTextLineHeightWithSpacing(), iconSize.Y + (4f * scale));
        var minWidth = MathF.Max(168f * scale, padX + iconSlotWidth + iconGap + textSize.X + padX);

        var clicked = ImGui.Selectable(id, false, ImGuiSelectableFlags.None, new Vector2(minWidth, rowHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        var color = isDanger
            ? UiTheme.DangerText
            : hovered
                ? UiTheme.IconHover
                : UiTheme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(color with { W = color.W * styleAlpha });
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(
            rectMin.X + padX + (iconSlotWidth - iconSize.X) * 0.5f,
            rectMin.Y + (rectHeight - iconSize.Y) * 0.5f);
        var textPos = new Vector2(
            rectMin.X + padX + iconSlotWidth + iconGap,
            rectMin.Y + (rectHeight - textSize.Y) * 0.5f);

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    private static void SelectFileInExplorerOrOpenDesktop(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true,
                });
                return;
            }
        }
        catch
        {
            // Fall back to opening the desktop directory
        }

        OpenFolderInExplorer(Path.GetDirectoryName(filePath) ?? TranslationRepository.GetDefaultExportDirectory());
    }

    private string AppendTopLevelCommandsTooltip(string tooltip, string internalName)
    {
        var commands = this.commandService.GetPluginCommands(internalName);
        if (commands.Count == 0)
        {
            return tooltip;
        }

        var uniqueCommands = new List<string>(commands.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i].Command;
            if (!string.IsNullOrWhiteSpace(cmd) && seen.Add(cmd))
            {
                uniqueCommands.Add(cmd);
            }
        }

        if (uniqueCommands.Count == 0)
        {
            return tooltip;
        }

        return $"{tooltip}\n指令: {string.Join(", ", uniqueCommands)}";
    }

    private static void SetItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(380f * ImGuiHelpers.GlobalScale);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    private static void OpenFolderInExplorer(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = directoryPath,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Ignore shell open failure
        }
    }

    private void DrawBundledUpdateBanner(string canonicalName, float contentRightScreenX, UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(UiTheme.AmberWarning, "▲ 在线词库已更新");

        const string adoptLabel = "采用新版";
        const string cleanLabel = "清洗留差量";
        const string ignoreLabel = "忽略";

        var padX = 16f * scale;
        var gap = 4f * scale;
        var buttonsTotalWidth =
            (ImGui.CalcTextSize(adoptLabel).X + padX) +
            (ImGui.CalcTextSize(cleanLabel).X + padX) +
            (ImGui.CalcTextSize(ignoreLabel).X + padX) +
            (gap * 2f);

        if (ImGui.GetItemRectMax().X + (8f * scale) + buttonsTotalWidth <= contentRightScreenX)
        {
            ImGui.SameLine(0f, 8f * scale);
        }

        if (DrawCompactActionButton($"{adoptLabel}###AdoptBundled_{canonicalName}", theme, accent: true))
        {
            var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("采用新版在线词库，并将当前本地覆盖文件备份归档至 Translations/_backup 目录");

        ImGui.SameLine(0f, gap);
        if (DrawCompactActionButton($"{cleanLabel}###CleanDelta_{canonicalName}", theme))
        {
            var result = this.repository.CleanUserOverrideAgainstBundled(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("先备份本地文件至 _backup，再剔除与新版在线词库重复/被规则覆盖的词条，仅保留个人差量修改");

        ImGui.SameLine(0f, gap);
        if (DrawCompactActionButton($"{ignoreLabel}###AckBundled_{canonicalName}", theme))
        {
            var result = this.repository.AcknowledgeBundledUpdate(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.statusNotice = result.Message;
        }

        SetItemTooltip("忽略本次在线词库更新提示（下次在线词库更新时仍会提醒）");
    }

    private static float MeasurePriorityModeDropdownWidth(TranslationPriorityMode currentMode)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var modeLabel = FormatPriorityModeLabel(currentMode);
        var (_, iconSize, _) = MeasureScaledIcon(FontAwesomeIcon.CaretDown, ImGui.GetFontSize() * 0.82f);

        var textWidth = ImGui.CalcTextSize(modeLabel).X;
        var padX = 7f * scale;
        var iconGap = 5f * scale;
        return padX + textWidth + iconGap + iconSize.X + padX;
    }

    private void DrawPriorityModeDropdown(
        string canonicalName,
        TranslationPriorityMode currentMode,
        float btnWidth,
        float btnHeight)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var modeLabel = FormatPriorityModeLabel(currentMode);

        var textSize = ImGui.CalcTextSize(modeLabel);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(FontAwesomeIcon.CaretDown, textFontSize * 0.82f);

        var padX = 7f * scale;
        var iconGap = 5f * scale;

        var btnId = $"###PriorityDropdown_{canonicalName}";
        var itemId = ImGui.GetID(btnId);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, UiTheme.FlatBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, UiTheme.FlatBtnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, UiTheme.FlatBtnActive);

        var clicked = ImGui.Button(btnId, new Vector2(btnWidth, btnHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var contentColor = (wasHovered || hoveredNow) ? UiTheme.IconHover : UiTheme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor);
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var textPos = new Vector2(rectMin.X + padX, rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));
        var iconPos = new Vector2(textPos.X + textSize.X + iconGap, rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));

        drawList.AddText(textFont, textFontSize, textPos, colU32, modeLabel);
        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);

        var popupId = $"##priority_menu_{canonicalName}";
        if (clicked)
        {
            ImGui.OpenPopup(popupId);
        }

        SetItemTooltip($"点击切换 {canonicalName} 的译文来源优先级（当前：{modeLabel}）");

        if (ImGui.BeginPopup(popupId))
        {
            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.BundledFirst,
                currentMode,
                "在线优先",
                "默认策略：在线词库非空译文优先，本地仅补充缺失或未译词条");

            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.LocalFirst,
                currentMode,
                "本地优先",
                "译制调试策略：本地非空译文优先覆盖在线词库，在线词库补充本地缺失词条");

            this.DrawPriorityMenuOption(
                canonicalName,
                TranslationPriorityMode.BundledOnly,
                currentMode,
                "仅用在线",
                "仅加载在线词库，暂时忽略本地覆盖文件（不会删除磁盘文件）");

            ImGui.EndPopup();
        }
    }

    private static bool TryConsumeReleaseClick(
        uint itemId,
        bool hovered,
        ImGuiMouseButton button,
        ref uint pressedId,
        ref bool anyControlActive)
    {
        if (hovered && ImGui.IsMouseClicked(button))
        {
            pressedId = itemId;
        }

        if (pressedId != itemId)
        {
            return false;
        }

        anyControlActive = true;
        if (!ImGui.IsMouseReleased(button))
        {
            return false;
        }

        pressedId = 0;
        return hovered;
    }

    private void DrawPriorityMenuOption(
        string canonicalName,
        TranslationPriorityMode targetMode,
        TranslationPriorityMode currentMode,
        string label,
        string tooltip)
    {
        var isSelected = currentMode == targetMode;
        if (ImGui.Selectable($"{label}###PriorityOpt_{targetMode}_{canonicalName}", isSelected))
        {
            if (!isSelected)
            {
                this.configuration.SetPriorityMode(canonicalName, targetMode);
                this.configuration.Save();
                this.repository.ReloadPlugin(canonicalName);
                this.contextTracker.SyncPlugins();
                this.statusNotice = $"已将 {canonicalName} 的来源策略切换为「{label}」。";
            }

            ImGui.CloseCurrentPopup();
        }

        SetItemTooltip(tooltip);
    }

    private static string FormatPriorityModeLabel(TranslationPriorityMode mode)
        => mode switch
        {
            TranslationPriorityMode.LocalFirst => "本地优先",
            TranslationPriorityMode.BundledOnly => "仅用在线",
            _ => "在线优先",
        };

    private static bool DrawCompactActionButton(string id, UiTheme theme, bool accent = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * scale, 2f * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, accent ? theme.AccentButton : theme.FlatBtnBgColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, accent ? theme.AccentHover : theme.FlatBtnHoverColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, accent ? theme.AccentActive : theme.FlatBtnActiveColor);
        ImGui.PushStyleColor(ImGuiCol.Text, UiTheme.TextPrimary);

        ImGui.PushStyleColor(ImGuiCol.Text, accent ? UiTheme.TextPrimary : theme.PrimaryText);
        var clicked = ImGui.Button(id);
        ImGui.PopStyleColor();

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(3);
        return clicked;
    }

    private static string FormatSourceLabel(TranslationSource source)
        => source switch
        {
            TranslationSource.Bundled => "在线",
            TranslationSource.UserOverride => "本地",
            TranslationSource.Merged => "双源",
            _ => "未加载",
        };

    private static (string Label, Vector4 Color) FormatOnlineIndexBadge(OnlineIndexSnapshot snap, UiTheme theme)
    {
        if (snap.IsRefreshing)
        {
            return ("索引刷新中...", theme.Accent);
        }

        return snap.Status switch
        {
            OnlineIndexStatus.Ready => ($"在线词库 ({snap.PackCount})", UiTheme.TextSecondary),
            OnlineIndexStatus.OfflineCache => ($"缓存 ({snap.PackCount})", UiTheme.AmberWarning),
            OnlineIndexStatus.Error => ("▲ 索引失败", UiTheme.DangerText),
            _ => ("未加载", UiTheme.TextSecondary),
        };
    }

    private static string BuildOnlineIndexTooltip(OnlineIndexSnapshot snap)
    {
        var statusText = snap.IsRefreshing
            ? "正在拉取最新索引..."
            : snap.Status switch
            {
                OnlineIndexStatus.Ready => $"在线索引就绪（来源：{snap.LastSourceLabel}）",
                OnlineIndexStatus.OfflineCache => $"使用本地缓存索引（来源：{snap.LastSourceLabel}）",
                OnlineIndexStatus.Error => "在线索引拉取失败",
                _ => "尚未加载在线索引",
            };

        var refreshedText = snap.LastRefreshedUtc.HasValue
            ? snap.LastRefreshedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "尚未刷新";

        var baseInfo = $"{statusText}\n可用在线词库：{snap.PackCount} 个  |  上次刷新：{refreshedText}";
        return string.IsNullOrWhiteSpace(snap.LastError)
            ? baseInfo
            : $"{baseInfo}\n最近错误：{snap.LastError}";
    }

    private static string FormatRemoteVersion(string? version)
    {
        return string.IsNullOrWhiteSpace(version) ? "未记录" : FormatVersionDisplay(version);
    }

    private static string FormatDownloadButtonLabel(OnlineDownloadProgress? progress, bool isUpdate)
    {
        var baseVerb = isUpdate ? "更新中" : "下载中";
        if (progress is null)
        {
            return $"{baseVerb}...";
        }

        return progress.Phase switch
        {
            OnlineDownloadPhase.Downloading when progress.Fraction is { } frac =>
                $"{baseVerb} {(int)Math.Round(frac * 100d)}%",
            OnlineDownloadPhase.Verifying => "校验中...",
            OnlineDownloadPhase.Applying => "应用中...",
            _ => $"{baseVerb}...",
        };
    }

    private static string FormatDownloadStatusLine(OnlineDownloadProgress progress)
    {
        var phaseElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.PhaseStartedUtc).TotalSeconds);
        var sourceStep = progress.SourceCount > 1
            ? $" ({progress.SourceIndex}/{progress.SourceCount})"
            : string.Empty;

        return progress.Phase switch
        {
            OnlineDownloadPhase.Connecting when !string.IsNullOrWhiteSpace(progress.PreviousSourceError) =>
                $"切 {progress.SourceLabel}{sourceStep} · {phaseElapsedSec}s",
            OnlineDownloadPhase.Connecting when progress.SourceIndex > 0 =>
                $"连接{progress.SourceLabel}{sourceStep} · {phaseElapsedSec}s",
            OnlineDownloadPhase.Connecting =>
                $"准备下载 · {phaseElapsedSec}s",
            OnlineDownloadPhase.Downloading when progress.TotalBytes > 0 =>
                $"{progress.SourceLabel} · {FormatByteSize(progress.BytesReceived)} / {FormatByteSize(progress.TotalBytes)}",
            OnlineDownloadPhase.Downloading =>
                $"{progress.SourceLabel} · {FormatByteSize(progress.BytesReceived)} ({phaseElapsedSec}s)",
            OnlineDownloadPhase.Verifying =>
                "校验完整性...",
            OnlineDownloadPhase.Applying =>
                "正在应用词库...",
            _ => "正在处理词库...",
        };
    }

    private static string BuildDownloadProgressTooltip(
        OnlineDownloadProgress progress,
        OnlineTranslationPackInfo? remotePack)
    {
        var phaseName = progress.Phase switch
        {
            OnlineDownloadPhase.Connecting => "连接服务器",
            OnlineDownloadPhase.Downloading => "传输数据",
            OnlineDownloadPhase.Verifying => "校验完整性与 JSON 格式",
            OnlineDownloadPhase.Applying => "写入并重载词库",
            _ => "处理中",
        };

        var totalElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.StartedUtc).TotalSeconds);
        var phaseElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.PhaseStartedUtc).TotalSeconds);
        var sourceLine = progress.SourceCount > 1
            ? $"{progress.SourceLabel}（第 {progress.SourceIndex}/{progress.SourceCount} 线路）"
            : progress.SourceLabel;

        var lines = new List<string>
        {
            $"当前阶段：{phaseName}（当前阶段 {phaseElapsedSec}s / 总耗时 {totalElapsedSec}s）",
            $"当前线路：{sourceLine}",
        };

        if (progress.TotalBytes > 0)
        {
            var pct = (int)Math.Round((progress.Fraction ?? 0d) * 100d);
            lines.Add($"传输进度：{FormatByteSize(progress.BytesReceived)} / {FormatByteSize(progress.TotalBytes)} ({pct}%)");
        }
        else if (progress.BytesReceived > 0)
        {
            lines.Add($"已接收：{FormatByteSize(progress.BytesReceived)}");
        }
        else if (remotePack is { SizeBytes: > 0 })
        {
            lines.Add($"预计大小：{FormatByteSize(remotePack.SizeBytes)}");
        }

        if (!string.IsNullOrWhiteSpace(progress.PreviousSourceError))
        {
            lines.Add($"回退原因：{progress.PreviousSourceError}");
        }

        if (progress.Phase == OnlineDownloadPhase.Connecting && progress.SourceCount > 1 && progress.SourceIndex < progress.SourceCount)
        {
            lines.Add("若当前线路超时（15s），将自动切换下一备用线路。");
        }

        return string.Join('\n', lines);
    }

    private static string FormatByteSize(long sizeBytes)
    {
        if (sizeBytes < 1024)
        {
            return $"{sizeBytes} B";
        }

        if (sizeBytes < 1024 * 1024)
        {
            return $"{sizeBytes / 1024.0:F1} KiB";
        }

        return $"{sizeBytes / (1024.0 * 1024.0):F2} MiB";
    }

    private static string FormatUtcToLocalDisplay(string? isoUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc))
        {
            return "未知";
        }

        return DateTimeOffset.TryParse(isoUtc, out var dto)
            ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : isoUtc;
    }

    private static string TruncateTextWithEllipsis(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0f)
        {
            return string.Empty;
        }

        if (ImGui.CalcTextSize(text).X <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "...";
        var ellipsisWidth = ImGui.CalcTextSize(ellipsis).X;
        if (ellipsisWidth >= maxWidth)
        {
            return ellipsis;
        }

        var budget = maxWidth - ellipsisWidth;
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid)).X <= budget)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low <= 0 ? ellipsis : string.Concat(text.AsSpan(0, low), ellipsis);
    }

    private static string FormatVersionDisplay(string version)
    {
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : $"v{trimmed}";
    }

    private static bool AreVersionsEquivalent(string versionA, string versionB)
    {
        var a = versionA.Trim().TrimStart('v', 'V');
        var b = versionB.Trim().TrimStart('v', 'V');

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Version.TryParse(a, out var parsedA) && Version.TryParse(b, out var parsedB))
        {
            return parsedA.Major == parsedB.Major &&
                   parsedA.Minor == parsedB.Minor &&
                   Math.Max(0, parsedA.Build) == Math.Max(0, parsedB.Build) &&
                   Math.Max(0, parsedA.Revision) == Math.Max(0, parsedB.Revision);
        }

        return false;
    }

    private bool DrawHeaderActionIconButton(
        string canonicalName,
        PluginTranslationInfo? info,
        OnlinePluginState onlineState,
        bool showDownloadingIcon,
        bool showUpdateIcon,
        bool showDownloadIcon,
        bool showBundledAlertIcon,
        float btnWidth,
        float btnHeight,
        UiTheme theme)
    {
        var remotePack = onlineState.RemotePack;
        if (showDownloadingIcon)
        {
            ImGui.BeginDisabled(true);
            DrawTintedIconButton(
                $"###HeaderDownloading_{canonicalName}",
                FontAwesomeIcon.SyncAlt,
                btnWidth,
                btnHeight,
                theme.UpdateIconBg,
                theme.UpdateIconHover,
                theme.UpdateIconActive,
                theme.UpdateIconColor);
            ImGui.EndDisabled();

            var hoveredOrActive = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive();
            if (onlineState.DownloadProgress is { } downloadProgress)
            {
                SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
            }
            else
            {
                SetItemTooltip("正在后台下载或更新在线词库...");
            }

            return hoveredOrActive;
        }

        if (showUpdateIcon)
        {
            if (DrawTintedIconButton(
                $"###HeaderUpdate_{canonicalName}",
                FontAwesomeIcon.ArrowCircleUp,
                btnWidth,
                btnHeight,
                theme.UpdateIconBg,
                theme.UpdateIconHover,
                theme.UpdateIconActive,
                theme.UpdateIconColor))
            {
                this.StartOnlineDownload(canonicalName, isUpdate: true);
            }

            var hoveredOrActive = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive();
            if (remotePack != null)
            {
                var localVer = FormatRemoteVersion(info?.BundledPluginVersion);
                var remoteVer = FormatRemoteVersion(remotePack.PluginVersion);
                SetItemTooltip(
                    $"检测到在线词库有新版本，点击手动更新\n" +
                    $"当前已下：{localVer} → 在线新版：{remoteVer}（已译 {remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}）\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}\n" +
                    "若下载或校验失败，将自动保留本地旧词库。");
            }
            else
            {
                SetItemTooltip("检测到在线词库有新版本，点击手动更新\n若下载或校验失败，将自动保留本地旧词库。");
            }

            return hoveredOrActive;
        }

        if (showDownloadIcon)
        {
            if (DrawTintedIconButton(
                $"###HeaderDownload_{canonicalName}",
                FontAwesomeIcon.CloudDownloadAlt,
                btnWidth,
                btnHeight,
                theme.UpdateIconBg,
                theme.UpdateIconHover,
                theme.UpdateIconActive,
                theme.UpdateIconColor))
            {
                this.StartOnlineDownload(canonicalName, isUpdate: false);
            }

            var hoveredOrActive = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive();
            if (remotePack != null)
            {
                SetItemTooltip(
                    $"下载在线词库到 OfficialTranslations 目录\n" +
                    $"目标版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
            }
            else
            {
                SetItemTooltip("点击下载在线词库到 OfficialTranslations 目录");
            }

            return hoveredOrActive;
        }

        if (showBundledAlertIcon)
        {
            if (DrawTintedIconButton(
                $"###HeaderBundledAlert_{canonicalName}",
                FontAwesomeIcon.ExclamationTriangle,
                btnWidth,
                btnHeight,
                theme.AmberIconBg,
                theme.AmberIconHover,
                theme.AmberIconActive,
                theme.AmberIconColor,
                iconSizeScale: 0.80f))
            {
                this.expandedPluginName = canonicalName;
            }

            var hoveredOrActive = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive();
            SetItemTooltip("在线词库已更新，点击展开处理与本地覆盖的合并/采用");
            return hoveredOrActive;
        }

        return false;
    }

    private static void DrawHeaderPercentColumn(
        float slotLeftX,
        float slotRightX,
        float slotWidth,
        float rowY,
        float rowHeight,
        bool hasDownloadedEntries,
        int translated,
        int total,
        int percent,
        OnlinePluginState onlineState,
        bool hasVersionMismatch,
        string versionTooltip,
        bool dimmed,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var percentText = hasDownloadedEntries ? $"{percent}%" : "--";
        var percentTextSize = ImGui.CalcTextSize(percentText);
        var percentTextX = slotRightX - percentTextSize.X;
        var percentTextY = rowY + ((rowHeight - percentTextSize.Y) * 0.5f);
        var percentBaseColor = hasVersionMismatch ? theme.VersionMismatchText : theme.SecondaryText;
        var percentAlpha = ImGui.GetStyle().Alpha * (dimmed ? 0.58f : 1.0f);

        drawList.AddText(
            ImGui.GetFont(),
            ImGui.GetFontSize(),
            new Vector2(percentTextX, percentTextY),
            ImGui.ColorConvertFloat4ToU32(percentBaseColor with { W = percentBaseColor.W * percentAlpha }),
            percentText);

        if (hasVersionMismatch)
        {
            var underlineY = MathF.Floor(percentTextY + percentTextSize.Y) + 0.5f;
            drawList.AddLine(
                new Vector2(percentTextX, underlineY),
                new Vector2(percentTextX + percentTextSize.X, underlineY),
                ImGui.ColorConvertFloat4ToU32(theme.VersionMismatchUnderline with { W = theme.VersionMismatchUnderline.W * percentAlpha }),
                1f * scale);
        }

        var progressSummary = hasDownloadedEntries
            ? $"翻译进度：{translated} / {total} ({percent}%)"
            : onlineState.HasOnlinePack && onlineState.RemotePack != null
                ? $"未下载 · 在线可用 {onlineState.RemotePack.TranslatedCount} 条"
                : "未下载词库";
        var percentTooltip = string.IsNullOrEmpty(versionTooltip)
            ? progressSummary
            : $"{progressSummary}\n{versionTooltip}";

        ImGui.SetCursorScreenPos(new Vector2(slotLeftX, rowY));
        ImGui.Dummy(new Vector2(slotWidth, rowHeight));
        SetItemTooltip(percentTooltip);
    }

    private static void DrawExpandedVersionAndCountRow(
        string canonicalName,
        PluginTranslationInfo? info,
        OnlinePluginState onlineState,
        string loadedVersion,
        bool dimmed,
        float contentStartX,
        float contentRightScreenX,
        UiTheme theme)
    {
        _ = canonicalName;
        var scale = ImGuiHelpers.GlobalScale;
        var jsonVersion = info?.PluginVersion ?? string.Empty;
        var (_, _, versionTooltip, hasVersionMismatch) = GetVersionBadgeInfo(jsonVersion, loadedVersion, theme);
        var hasLoadedVer = !string.IsNullOrWhiteSpace(loadedVersion);
        var hasJsonVer = !string.IsNullOrWhiteSpace(jsonVersion);

        string leftPrefix;
        string? leftHighlight = null;
        if (hasLoadedVer && hasJsonVer && hasVersionMismatch)
        {
            leftPrefix = $"插件 {FormatVersionDisplay(loadedVersion)} · 词库 ";
            leftHighlight = FormatVersionDisplay(jsonVersion);
        }
        else if (hasLoadedVer && hasJsonVer)
        {
            leftPrefix = $"版本 {FormatVersionDisplay(jsonVersion)}";
        }
        else if (hasJsonVer)
        {
            leftPrefix = $"词库 {FormatVersionDisplay(jsonVersion)}";
        }
        else if (hasLoadedVer)
        {
            leftPrefix = $"插件 {FormatVersionDisplay(loadedVersion)}";
        }
        else
        {
            leftPrefix = "版本未知";
        }

        var translated = info?.TranslatedEntries ?? 0;
        var total = info?.TotalEntries ?? 0;
        var hasDownloadedEntries = total > 0;
        var countText = hasDownloadedEntries
            ? $"{translated} / {total}"
            : onlineState.HasOnlinePack && onlineState.RemotePack != null
                ? $"未下载 · 在线 {onlineState.RemotePack.TranslatedCount} 条"
                : "未下载";

        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.58f);
        }

        var styleAlpha = ImGui.GetStyle().Alpha;
        var rowY = ImGui.GetCursorScreenPos().Y;
        var textLineH = ImGui.GetTextLineHeight();
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var drawList = ImGui.GetWindowDrawList();

        var prefixSize = ImGui.CalcTextSize(leftPrefix);
        var highlightSize = leftHighlight != null ? ImGui.CalcTextSize(leftHighlight) : Vector2.Zero;
        var leftTotalWidth = prefixSize.X + highlightSize.X;
        var countSize = ImGui.CalcTextSize(countText);
        var minGap = 8f * scale;

        var secondaryColor = hasLoadedVer || hasJsonVer ? theme.SecondaryText : theme.TextDisabled;
        var secondaryU32 = ImGui.ColorConvertFloat4ToU32(secondaryColor with { W = secondaryColor.W * styleAlpha });
        var countU32 = ImGui.ColorConvertFloat4ToU32(theme.SecondaryText with { W = theme.SecondaryText.W * styleAlpha });

        drawList.AddText(textFont, textFontSize, new Vector2(contentStartX, rowY), secondaryU32, leftPrefix);
        if (leftHighlight != null)
        {
            var mismatchU32 = ImGui.ColorConvertFloat4ToU32(theme.VersionMismatchText with { W = theme.VersionMismatchText.W * styleAlpha });
            drawList.AddText(textFont, textFontSize, new Vector2(contentStartX + prefixSize.X, rowY), mismatchU32, leftHighlight);
        }

        ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
        ImGui.Dummy(new Vector2(MathF.Max(1f, leftTotalWidth), textLineH));
        if (!string.IsNullOrEmpty(versionTooltip))
        {
            SetItemTooltip(versionTooltip);
        }

        if (contentStartX + leftTotalWidth + minGap + countSize.X <= contentRightScreenX)
        {
            var countX = contentRightScreenX - countSize.X;
            drawList.AddText(textFont, textFontSize, new Vector2(countX, rowY), countU32, countText);
            ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + textLineH));
            ImGui.Dummy(new Vector2(1f, 0f));
        }
        else
        {
            var nextY = rowY + textLineH + (2f * scale);
            var countX = MathF.Max(contentStartX, contentRightScreenX - countSize.X);
            drawList.AddText(textFont, textFontSize, new Vector2(countX, nextY), countU32, countText);
            ImGui.SetCursorScreenPos(new Vector2(contentStartX, nextY + textLineH));
            ImGui.Dummy(new Vector2(1f, 0f));
        }

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }
    }

    private void DrawExpandedRowRightControl(
        string canonicalName,
        PluginTranslationInfo? localInfo,
        bool showPriorityDropdown,
        bool showUserRemoveBtn,
        float targetX,
        float rowY,
        float rowHeight)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetCursorScreenPos(new Vector2(targetX, rowY));
        if (showPriorityDropdown)
        {
            var dropdownWidth = MeasurePriorityModeDropdownWidth(localInfo!.PriorityMode);
            this.DrawPriorityModeDropdown(canonicalName, localInfo.PriorityMode, dropdownWidth, rowHeight);
        }
        else if (showUserRemoveBtn)
        {
            var ctrlHeld = ImGui.GetIO().KeyCtrl;
            ImGui.BeginDisabled(!ctrlHeld);
            if (this.DrawThemedIconButton(
                $"###UserRemove_{canonicalName}",
                FontAwesomeIcon.TrashAlt,
                fixedWidth: 24f * scale,
                fixedHeight: rowHeight,
                ghost: true,
                dangerOnHover: true))
            {
                this.OpenRemoveConfirmModal(canonicalName);
            }

            ImGui.EndDisabled();

            SetItemTooltip(ctrlHeld
                ? "从管理列表移除该插件（可选择删除在线词库或归档本地覆盖至 _backup）"
                : "按住 Ctrl 键点击以移除该插件");
        }
    }

    private static bool DrawTintedIconButton(
        string id,
        FontAwesomeIcon icon,
        float width,
        float height,
        Vector4 bg,
        Vector4 hover,
        Vector4 active,
        Vector4 iconColor,
        float iconSizeScale = 0.84f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(icon, textFontSize * iconSizeScale);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, bg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);

        var clicked = ImGui.Button(id, new Vector2(width, height));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);

        var iconPos = GetCenteredIconDrawPos(iconStr, iconSize, iconFontSize, rectMin, rectMax);
        ImGui.GetWindowDrawList().AddText(
            UiBuilder.IconFont,
            iconFontSize,
            iconPos,
            ImGui.ColorConvertFloat4ToU32(iconColor with { W = iconColor.W * styleAlpha }),
            iconStr);

        return clicked;
    }

    private static string BuildSourceBadgeTooltip(PluginTranslationInfo? info, OnlinePluginState onlineState)
    {
        if (info is null)
        {
            return onlineState.HasOnlinePack
                ? "尚未下载在线词库，点击右侧下载图标或展开卡片下载"
                : "尚未加载词库文件";
        }

        if (info.PriorityMode == TranslationPriorityMode.BundledOnly && info.BundledPath != null)
        {
            return "词库来源：仅用在线（仅加载在线词库，当前忽略本地覆盖文件）";
        }

        return info.Source switch
        {
            TranslationSource.Bundled => "词库来源：在线词库（OfficialTranslations）",
            TranslationSource.UserOverride => "词库来源：本地覆盖词库（Translations）",
            TranslationSource.Merged => info.PriorityMode == TranslationPriorityMode.LocalFirst
                ? "词库来源：双源合并（本地优先，在线词库补充缺失词条）"
                : "词库来源：双源合并（在线优先，本地覆盖补充缺失词条）",
            _ => "尚未加载词库文件",
        };
    }

    public void Dispose()
    {
        this.onlineService.StatusNoticeReceived -= this.OnOnlineStatusNotice;
    }
}
