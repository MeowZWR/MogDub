using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed partial class MainWindow
{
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
            ImGuiWindowFlags.NoScrollbar))
        {
            if (sortedNames.Count == 0)
            {
                ImGui.Spacing();
                ImGui.TextColored(
                    theme.TextSecondary,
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
                        var cardGap = (isAdjacentToExpanded ? 9f : 6f) * scale;
                        ImGui.Dummy(new Vector2(0f, cardGap));
                    }
                }

                ImGui.PopStyleVar();
            }

            var scrollY = ImGui.GetScrollY();
            var scrollMaxY = ImGui.GetScrollMaxY();
            var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
            var blend = 1f - MathF.Exp(-14f * dt);

            ApproachAlpha(ref this.topOverflowAlpha, scrollY > 1f ? 1f : 0f, blend);
            ApproachAlpha(ref this.bottomOverflowAlpha, scrollY < scrollMaxY - 1f ? 1f : 0f, blend);

            if (this.topOverflowAlpha > 0f || this.bottomOverflowAlpha > 0f)
            {
                var childMin = ImGui.GetWindowPos();
                var childMax = childMin + ImGui.GetWindowSize();
                var childDrawList = ImGui.GetWindowDrawList();
                UiControls.DrawScrollOverflowCue(childDrawList, childMin, childMax, isTop: true, this.topOverflowAlpha, theme);
                UiControls.DrawScrollOverflowCue(childDrawList, childMin, childMax, isTop: false, this.bottomOverflowAlpha, theme);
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
        var padX = 11f * scale;
        var padY = 6.5f * scale;
        var stripWidth = 2.0f * scale;
        var stripInsetY = 5f * scale;
        var stripInsetX = 1.5f * scale;
        var rounding = 6f * scale;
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

        var isGlobalPaused = !this.configuration.GlobalEnabled;
        var isDormant = isGlobalPaused && runState == CardRunState.Active;
        var drawStrip = isRecordingThis || runState != CardRunState.Disabled;
        var stripColor = isRecordingThis
            ? theme.RecordColor
            : isDormant
                ? theme.DormantStrip
                : runState == CardRunState.Active
                    ? theme.Accent
                    : theme.StandbyStrip;
        var cardBgColor = isExpanded ? theme.CardExpandedBg : theme.CardCollapsedBg;
        var borderColor = isRecordingThis
            ? theme.RecordBorder
            : isExpanded
                ? theme.CardExpandedBorder
                : theme.HairlineBorder;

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

        // --- Header Row Left: Chevron + Display Name + Unified Pill Badges (no plugin icon) ---
        var chevronTargetFontSize = ImGui.GetFontSize() * 0.70f;
        var (_, chevronRightSize, _) = UiControls.MeasureScaledIcon(FontAwesomeIcon.ChevronRight, chevronTargetFontSize);
        var (_, chevronDownSize, _) = UiControls.MeasureScaledIcon(FontAwesomeIcon.ChevronDown, chevronTargetFontSize);
        var chevronSlotWidth = MathF.Max(10f * scale, MathF.Max(chevronRightSize.X, chevronDownSize.X));
        var chevronGap = 5f * scale;
        var chevronIcon = isExpanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        var (chevronStr, chevronSize, chevronFontSize) = UiControls.MeasureScaledIcon(chevronIcon, chevronTargetFontSize);
        var chevronSlotMin = new Vector2(contentOrigin.X, row1Y);
        ImGui.SetCursorScreenPos(chevronSlotMin);
        ImGui.Dummy(new Vector2(chevronSlotWidth, row1Height));

        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, DimmedCardAlpha);
        }

        var sourceText = info is null
            ? (onlineState.HasOnlinePack ? "未下载" : "未加载")
            : info.PriorityMode == TranslationPriorityMode.BundledOnly && info.BundledPath != null
                ? "仅用在线"
                : FormatSourceLabel(info.Source);
        var sourcePillWidth = UiControls.MeasurePillBadge(sourceText).X;
        var sourceTooltip = BuildSourceBadgeTooltip(info, onlineState);

        const string standbyPillText = "待机";
        var showStandbyPill = runState == CardRunState.Standby;
        var standbyPillWidth = showStandbyPill ? UiControls.MeasurePillBadge(standbyPillText).X : 0f;

        const string dtrPillText = "DTR";
        var showDtrPill = this.dtrBarTranslator.HasDtrEntry(canonicalName);
        var dtrEnabled = showDtrPill && this.configuration.IsDtrTranslationEnabled(canonicalName);
        var dtrPillWidth = showDtrPill ? UiControls.MeasurePillBadge(dtrPillText).X : 0f;

        const string contextMenuPillText = "右键";
        var showContextMenuPill = this.contextMenuTranslator.HasContextMenu(canonicalName);
        var contextMenuEnabled = showContextMenuPill && this.configuration.IsContextMenuTranslationEnabled(canonicalName);
        var contextMenuPillWidth = showContextMenuPill ? UiControls.MeasurePillBadge(contextMenuPillText).X : 0f;

        const string namePlatePillText = "名牌";
        var showNamePlatePill = this.namePlateTranslator.HasNamePlate(canonicalName);
        var namePlateEnabled = showNamePlatePill && this.configuration.IsNamePlateTranslationEnabled(canonicalName);
        var namePlatePillWidth = showNamePlatePill ? UiControls.MeasurePillBadge(namePlatePillText).X : 0f;
        var (_, _, versionTooltip, hasVersionMismatch) = GetVersionBadgeInfo(jsonVersion, loadedVersion, theme);

        var useMutedTags = runState != CardRunState.Active;
        var regularTagBg = useMutedTags ? theme.StandbyBg : theme.TagBg;
        var regularTagText = useMutedTags ? theme.StandbyText : theme.TagText;
        var regularTagBorder = useMutedTags ? theme.StandbyBorder : theme.TagBorder;

        string? liveBadgeTooltip = null;
        string? liveBadgeText = null;
        var liveBadgeBg = regularTagBg;
        var liveBadgeFg = regularTagText;
        var liveBadgeBorder = regularTagBorder;
        if (isScanningThis)
        {
            liveBadgeText = "扫描中";
            liveBadgeTooltip = "正在后台静态扫描该插件的程序集文本...";
            liveBadgeBg = theme.AccentSoftBg;
            liveBadgeFg = theme.AccentText;
            liveBadgeBorder = theme.AccentSoftBorder;
        }
        else if (isRecordingThis)
        {
            var isFilteredRecording = this.recorder.HasLiteralPoolFilter(canonicalName);
            if (isFilteredRecording)
            {
                liveBadgeText = newCapturedCount > 0 ? $"过滤录制 +{newCapturedCount}" : "过滤录制";
                liveBadgeTooltip = newCapturedCount > 0
                    ? $"正在过滤录制（仅捕获程序集内置字面量），已捕获 {newCapturedCount} 条新未译词条"
                    : "正在过滤录制（仅捕获程序集内置字面量，自动过滤外部数据）";
                liveBadgeBg = theme.RecordSoftBg;
                liveBadgeFg = theme.DangerText;
                liveBadgeBorder = theme.RecordBorder;
            }
            else
            {
                liveBadgeText = newCapturedCount > 0 ? $"全量录制 +{newCapturedCount}" : "全量录制";
                liveBadgeTooltip = newCapturedCount > 0
                    ? $"正在全量录制该插件界面上的所有文本，已捕获 {newCapturedCount} 条新未译词条"
                    : "正在全量录制该插件界面上的所有文本（包含外部数据）";
                liveBadgeBg = theme.WarningSoftBg;
                liveBadgeFg = theme.WarningText;
                liveBadgeBorder = theme.WarningColor;
            }
        }
        else if (this.configuration.IsAuthorMode && newCapturedCount > 0)
        {
            liveBadgeText = $"+{newCapturedCount}";
            liveBadgeTooltip = $"已捕获 {newCapturedCount} 条新未译词条，展开卡片可导出";
        }

        var liveBadgeWidth = liveBadgeText != null ? UiControls.MeasurePillBadge(liveBadgeText).X : 0f;
        var captureOverridesTags = isRecordingThis && liveBadgeText != null;

        var hasDifferentInternalName = !string.Equals(displayName, canonicalName, StringComparison.OrdinalIgnoreCase);
        var itemGap = 5f * scale;

        var nameStartX = contentOrigin.X + chevronSlotWidth + chevronGap;
        var trailingMetaWidth = captureOverridesTags
            ? liveBadgeWidth + itemGap
            : sourcePillWidth + itemGap
                + (showStandbyPill ? standbyPillWidth + itemGap : 0f)
                + (showDtrPill ? dtrPillWidth + itemGap : 0f)
                + (showContextMenuPill ? contextMenuPillWidth + itemGap : 0f)
                + (showNamePlatePill ? namePlatePillWidth + itemGap : 0f)
                + (liveBadgeText != null ? liveBadgeWidth + itemGap : 0f);
        var fullNameWidth = ImGui.CalcTextSize(displayName).X;
        var availableForNames = MathF.Max(52f * scale, (leftMaxScreenX - nameStartX) - trailingMetaWidth);

        var shownDisplayName = fullNameWidth <= availableForNames
            ? displayName
            : UiControls.TruncateTextWithEllipsis(displayName, availableForNames);

        var canOpenUi = loadedInfo is { CanOpenUi: true };
        var nameLinkId = ImGui.GetID("###PluginNameLink");
        ImGui.SameLine(0f, chevronGap);
        ImGui.SetCursorScreenPos(new Vector2(nameStartX, row1Y));
        ImGui.AlignTextToFramePadding();
        if (canOpenUi)
        {
            var wasHovered = this.hoveredIconIds.Contains(nameLinkId);
            ImGui.TextColored(wasHovered ? theme.AccentText : theme.TextPrimary, shownDisplayName);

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
                    ImGui.ColorConvertFloat4ToU32(theme.AccentText),
                    1f);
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
                this.PostNotice(notice);
            }
            else if (loadedInfo!.HasConfigUi &&
                     TryConsumeReleaseClick(nameLinkId, nameHovered, ImGuiMouseButton.Right, ref this.pressedNameRightId, ref anyHeaderControlHovered))
            {
                this.contextTracker.TryOpenPluginUi(canonicalName, preferConfigUi: true, out var notice);
                this.PostNotice(notice);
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
                UiControls.SetItemTooltip(openUiTooltip);
            }
        }
        else
        {
            this.hoveredIconIds.Remove(nameLinkId);
            ImGui.TextColored(theme.TextPrimary, shownDisplayName);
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

                UiControls.SetItemTooltip(fallbackTooltip);
            }
        }

        var pillMaxX = leftMaxScreenX + (2f * scale);

        if (captureOverridesTags)
        {
            TryDrawHeaderPill(
                liveBadgeText!,
                liveBadgeWidth,
                itemGap,
                row1Y,
                pillMaxX,
                liveBadgeBg,
                liveBadgeFg,
                liveBadgeBorder,
                liveBadgeTooltip);
        }
        else
        {
            TryDrawHeaderPill(sourceText, sourcePillWidth, itemGap, row1Y, pillMaxX, regularTagBg, regularTagText, regularTagBorder, sourceTooltip);

            if (showStandbyPill)
            {
                TryDrawHeaderPill(standbyPillText, standbyPillWidth, itemGap, row1Y, pillMaxX, theme.StandbyBg, theme.StandbyText, theme.StandbyBorder, StandbyTooltip);
            }

            if (showDtrPill)
            {
                var useTintedDtr = !useMutedTags && dtrEnabled;
                TryDrawHeaderPill(
                    dtrPillText,
                    dtrPillWidth,
                    itemGap,
                    row1Y,
                    pillMaxX,
                    useTintedDtr ? theme.TagBg : theme.StandbyBg,
                    useTintedDtr ? theme.TagText : theme.StandbyText,
                    useTintedDtr ? theme.TagBorder : theme.StandbyBorder,
                    dtrEnabled
                        ? "已检测到 DTR 信息栏条目 · DTR 汉化已开启（展开卡片可单独开关）"
                        : "已检测到 DTR 信息栏条目 · DTR 汉化已关闭（展开卡片可重新开启）");
            }

            if (showContextMenuPill)
            {
                var useTintedContextMenu = !useMutedTags && contextMenuEnabled;
                TryDrawHeaderPill(
                    contextMenuPillText,
                    contextMenuPillWidth,
                    itemGap,
                    row1Y,
                    pillMaxX,
                    useTintedContextMenu ? theme.TagBg : theme.StandbyBg,
                    useTintedContextMenu ? theme.TagText : theme.StandbyText,
                    useTintedContextMenu ? theme.TagBorder : theme.StandbyBorder,
                    contextMenuEnabled
                        ? "已检测到右键菜单注入 · 右键菜单汉化已开启（展开卡片可单独开关）"
                        : "已检测到右键菜单注入 · 右键菜单汉化已关闭（展开卡片可重新开启）");
            }

            if (showNamePlatePill)
            {
                var useTintedNamePlate = !useMutedTags && namePlateEnabled;
                TryDrawHeaderPill(
                    namePlatePillText,
                    namePlatePillWidth,
                    itemGap,
                    row1Y,
                    pillMaxX,
                    useTintedNamePlate ? theme.TagBg : theme.StandbyBg,
                    useTintedNamePlate ? theme.TagText : theme.StandbyText,
                    useTintedNamePlate ? theme.TagBorder : theme.StandbyBorder,
                    namePlateEnabled
                        ? "已检测到名牌注入 · 名牌汉化已开启（展开卡片可单独开关）"
                        : "已检测到名牌注入 · 名牌汉化已关闭（展开卡片可重新开启）");
            }

            if (liveBadgeText != null)
            {
                TryDrawHeaderPill(
                    liveBadgeText,
                    liveBadgeWidth,
                    itemGap,
                    row1Y,
                    pillMaxX,
                    liveBadgeBg,
                    liveBadgeFg,
                    liveBadgeBorder,
                    liveBadgeTooltip);
            }
        }

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }

        // --- Header Row Right: Optional Update/Download/Alert Icon + Percentage + Borderless Power Icon ---
        if (hasHeaderActionBtn)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(updateBtnX, row1Y));
            if (this.DrawHeaderActionIconButton(
                canonicalName,
                info,
                onlineState,
                showDownloadingIcon,
                showUpdateIcon,
                showDownloadIcon,
                showBundledAlertIcon,
                updateBtnWidth,
                row1Height,
                theme))
            {
                anyHeaderControlHovered = true;
            }
        }

        if (percentSlotWidth > 0f)
        {
            ImGui.SameLine();
            DrawHeaderPercentColumn(
                percentSlotLeftX,
                percentSlotRightX,
                percentSlotWidth,
                row1Y,
                row1Height,
                hasDownloadedEntries,
                translated,
                total,
                percent,
                onlineState,
                hasVersionMismatch,
                versionTooltip,
                dimmed,
                theme);
        }

        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(powerBtnX, row1Y));
        if (UiControls.DrawBorderlessPowerIconButton(
            "###TogglePluginEnable",
            isActive: runState == CardRunState.Active,
            isStandby: runState == CardRunState.Standby,
            powerBtnWidth,
            row1Height,
            theme,
            isDormant: isDormant))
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
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive())
        {
            anyHeaderControlHovered = true;
        }

        UiControls.SetItemTooltip(runState switch
        {
            CardRunState.Active => "点击停用",
            CardRunState.Standby => $"点击停用\n{StandbyTooltip}",
            _ => "点击启用",
        });

        // Header hover & click detection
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

        // Draw Chevron icon
        var chevronColor = headerExpandHovered ? theme.ChevronHover : theme.ChevronDefault;
        var chevronAlpha = ImGui.GetStyle().Alpha * (dimmed && !headerExpandHovered ? DimmedCardAlpha : 1.0f);
        var chevronPos = new Vector2(
            chevronSlotMin.X + ((chevronSlotWidth - chevronSize.X) * 0.5f),
            chevronSlotMin.Y + ((row1Height - chevronSize.Y) * 0.5f));
        drawList.AddText(
            UiBuilder.IconFont,
            chevronFontSize,
            chevronPos,
            ImGui.ColorConvertFloat4ToU32(chevronColor with { W = chevronColor.W * chevronAlpha }),
            chevronStr);

        // --- Expanded Body ---
        if (isExpanded)
        {
            ImGui.SetCursorScreenPos(new Vector2(contentOrigin.X, row1Y + row1Height));
            UiControls.DrawHorizontalDivider(contentOrigin.X, contentRightScreenX, theme.DividerColor, verticalPad: 4f);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (6f * scale));

            this.DrawExpandedVersionAndCountRow(
                canonicalName,
                info,
                onlineState,
                loadedVersion,
                dimmed,
                contentOrigin.X,
                contentRightScreenX,
                theme);

            // Slim 3px progress bar directly below version/count row
            if (hasDownloadedEntries)
            {
                if (dimmed)
                {
                    ImGui.PushStyleVar(ImGuiStyleVar.Alpha, DimmedCardAlpha);
                }

                ImGui.SetCursorPosY(ImGui.GetCursorPosY() - (2f * scale));
                UiControls.DrawThinProgressBar(contentWidth, fraction, theme.ProgressFill, theme.ProgressTrack);

                if (dimmed)
                {
                    ImGui.PopStyleVar();
                }
            }

            if (!string.IsNullOrEmpty(onlineState.LastError))
            {
                ImGui.TextColored(theme.DangerText, $"▲ {onlineState.LastError}");
                UiControls.SetItemTooltip($"{onlineState.LastError}\n本地已有词库未被修改或删除。");
            }

            if (info?.HasBundledUpdate == true)
            {
                this.DrawBundledUpdateBanner(canonicalName, contentRightScreenX, theme);
            }

            this.DrawCardSecondRow(
                canonicalName,
                info,
                onlineState,
                dimmed,
                contentOrigin.X,
                contentRightScreenX,
                theme);
        }

        // --- Row 3 (Author Mode Only): 1px Hairline Divider + Dark Hairline-Bordered Toolbar ---
        if (isExpanded && this.configuration.IsAuthorMode)
        {
            UiControls.DrawHorizontalDivider(contentOrigin.X, contentRightScreenX, theme.DividerColor, verticalPad: 2f);
            this.DrawAuthorCardActions(
                canonicalName,
                effectiveVersion,
                isPluginLoaded,
                isScanningThis,
                isRecordingThis,
                isImportBusy,
                contentRightScreenX,
                theme);
        }

        ImGui.PopStyleVar();
        ImGui.EndGroup();

        var contentBottomY = ImGui.GetItemRectMax().Y;
        var bottomPadY = isExpanded ? 9f * scale : padY;
        var cardMax = new Vector2(cardMin.X + cardWidth, contentBottomY + bottomPadY);
        var windowAlpha = ImGui.GetStyle().Alpha;

        drawList.ChannelsSetCurrent(0);
        drawList.AddRectFilled(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(cardBgColor with { W = cardBgColor.W * windowAlpha }),
            rounding);

        if (headerExpandHovered)
        {
            var hoverRectMax = isExpanded
                ? new Vector2(cardMax.X, MathF.Min(cardMax.Y, headerHoverMaxY))
                : cardMax;
            drawList.AddRectFilled(
                cardMin,
                hoverRectMax,
                ImGui.ColorConvertFloat4ToU32(theme.CardHeaderHoverBg with { W = theme.CardHeaderHoverBg.W * windowAlpha }),
                rounding,
                isExpanded ? ImDrawFlags.RoundCornersTop : ImDrawFlags.RoundCornersAll);
        }

        if (drawStrip)
        {
            var stripTopY = MathF.Min(cardMin.Y + stripInsetY, cardMax.Y - (4f * scale));
            var stripBottomY = MathF.Max(stripTopY + (6f * scale), cardMax.Y - stripInsetY);
            drawList.AddRectFilled(
                new Vector2(cardMin.X + stripInsetX, stripTopY),
                new Vector2(cardMin.X + stripInsetX + stripWidth, stripBottomY),
                ImGui.ColorConvertFloat4ToU32(stripColor with { W = stripColor.W * windowAlpha }),
                stripWidth * 0.5f);
        }

        drawList.AddRect(
            cardMin,
            cardMax,
            ImGui.ColorConvertFloat4ToU32(borderColor with { W = borderColor.W * windowAlpha }),
            rounding,
            ImDrawFlags.None,
            1.0f);
        drawList.ChannelsMerge();

        ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMax.Y));
        ImGui.Dummy(new Vector2(cardWidth, 0f));

        ImGui.PopID();
    }

    private void DrawCardSecondRow(
        string canonicalName,
        PluginTranslationInfo? localInfo,
        OnlinePluginState onlineState,
        bool dimmed,
        float contentStartX,
        float contentRightScreenX,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var remotePack = onlineState.RemotePack;
        var showDownloadBtn = onlineState.HasOnlinePack && !onlineState.IsOfficialDownloaded;
        var showAutoUpdate = onlineState.HasOnlinePack || onlineState.IsOfficialDownloaded;
        var showDtrCheckbox = this.dtrBarTranslator.HasDtrEntry(canonicalName);
        var showContextMenuCheckbox = this.contextMenuTranslator.HasContextMenu(canonicalName);
        var showNamePlateCheckbox = this.namePlateTranslator.HasNamePlate(canonicalName);
        var showSwitchToBundled = !this.configuration.IsAuthorMode &&
                                  localInfo?.BundledPath != null &&
                                  localInfo?.UserOverridePath != null &&
                                  !localInfo.HasBundledUpdate;
        var showPriorityDropdown = this.configuration.IsAuthorMode && localInfo?.BundledPath != null;
        var showUserRemoveBtn = !this.configuration.IsAuthorMode;
        var showDownloadStatus = onlineState.IsDownloading && onlineState.DownloadProgress is not null;

        if (!showDownloadBtn &&
            !showAutoUpdate &&
            !showDtrCheckbox &&
            !showContextMenuCheckbox &&
            !showNamePlateCheckbox &&
            !showSwitchToBundled &&
            !showPriorityDropdown &&
            !showUserRemoveBtn &&
            !showDownloadStatus)
        {
            return;
        }

        var rowY = ImGui.GetCursorScreenPos().Y;
        var textLineH = ImGui.GetTextLineHeight();
        var compactPadY = 2f * scale;
        var compactBtnH = textLineH + (compactPadY * 2f);
        var rowHeight = MathF.Max(compactBtnH, ImGui.GetFrameHeight() - (2f * scale));
        var btnOffsetY = (rowHeight - compactBtnH) * 0.5f;
        var textOffsetY = (rowHeight - textLineH) * 0.5f;
        var wrapRowGap = 4f * scale;
        var leftEndX = contentStartX;

        if (showDownloadBtn)
        {
            ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY + btnOffsetY));
            ImGui.BeginDisabled(onlineState.IsDownloading);
            var btnLabel = onlineState.IsDownloading
                ? FormatDownloadButtonLabel(onlineState.DownloadProgress, isUpdate: false)
                : "下载词库";
            if (UiControls.DrawCompactActionButton($"{btnLabel}###DownloadOnline_{canonicalName}", theme, accent: true))
            {
                this.StartOnlineDownload(canonicalName, isUpdate: false);
            }

            ImGui.EndDisabled();
            leftEndX = ImGui.GetItemRectMax().X;

            if (onlineState.IsDownloading && onlineState.DownloadProgress is { } downloadProgress)
            {
                UiControls.SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
            }
            else if (remotePack != null)
            {
                UiControls.SetItemTooltip(
                    $"下载在线词库到 OfficialTranslations 目录\n" +
                    $"目标版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
            }
        }

        if (showAutoUpdate)
        {
            var autoGap = 10f * scale;
            var autoWidth = UiControls.MeasureStyledCheckboxWidth("自动更新");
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
            if (UiControls.DrawStyledCheckbox($"自动更新###AutoUpdate_{canonicalName}", ref autoUpdate, theme, slotHeight: rowHeight))
            {
                this.configuration.SetAutoUpdateEnabled(canonicalName, autoUpdate);
                this.configuration.Save();
                this.PostNotice(
                    autoUpdate
                        ? $"已开启 {canonicalName} 的在线词库自动更新。"
                        : $"已关闭 {canonicalName} 的在线词库自动更新。",
                    autoUpdate ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
            }

            leftEndX = ImGui.GetItemRectMax().X;
            UiControls.SetItemTooltip("开启后，每次刷新在线索引发现新版时自动后台更新；失败时保留本地旧词库");
        }

        if (showDtrCheckbox)
        {
            var dtrEnabled = this.configuration.IsDtrTranslationEnabled(canonicalName);
            if (DrawGroupedToggleCheckbox(
                    "DTR",
                    $"DTR###DtrEnable_{canonicalName}",
                    ref dtrEnabled,
                    "控制是否汉化该插件注入到游戏原生服务器信息栏 DTR 的文本与悬浮提示；若此插件 DTR 出现异常可单独关闭",
                    contentStartX,
                    contentRightScreenX,
                    rowHeight,
                    wrapRowGap,
                    scale,
                    theme,
                    ref rowY,
                    ref leftEndX))
            {
                this.configuration.SetDtrTranslationEnabled(canonicalName, dtrEnabled);
                this.configuration.Save();
                this.PostNotice(
                    dtrEnabled
                        ? $"已开启 {canonicalName} 的 DTR 信息栏汉化。"
                        : $"已关闭 {canonicalName} 的 DTR 信息栏汉化。",
                    dtrEnabled ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
            }
        }

        if (showContextMenuCheckbox)
        {
            var cmEnabled = this.configuration.IsContextMenuTranslationEnabled(canonicalName);
            if (DrawGroupedToggleCheckbox(
                    "右键",
                    $"右键###ContextMenuEnable_{canonicalName}",
                    ref cmEnabled,
                    "控制是否汉化该插件注入到游戏原生右键菜单（及子菜单）的选项文本；若此插件右键菜单出现异常可单独关闭",
                    contentStartX,
                    contentRightScreenX,
                    rowHeight,
                    wrapRowGap,
                    scale,
                    theme,
                    ref rowY,
                    ref leftEndX))
            {
                this.configuration.SetContextMenuTranslationEnabled(canonicalName, cmEnabled);
                this.configuration.Save();
                this.contextMenuTranslator.Sync();
                this.PostNotice(
                    cmEnabled
                        ? $"已开启 {canonicalName} 的游戏右键菜单汉化。"
                        : $"已关闭 {canonicalName} 的游戏右键菜单汉化。",
                    cmEnabled ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
            }
        }

        if (showNamePlateCheckbox)
        {
            var npEnabled = this.configuration.IsNamePlateTranslationEnabled(canonicalName);
            if (DrawGroupedToggleCheckbox(
                    "名牌",
                    $"名牌###NamePlateEnable_{canonicalName}",
                    ref npEnabled,
                    "控制是否汉化该插件注入到游戏原生名牌的文本；若此插件名牌显示异常可单独关闭",
                    contentStartX,
                    contentRightScreenX,
                    rowHeight,
                    wrapRowGap,
                    scale,
                    theme,
                    ref rowY,
                    ref leftEndX))
            {
                this.configuration.SetNamePlateTranslationEnabled(canonicalName, npEnabled);
                this.configuration.Save();
                this.namePlateTranslator.Sync();
                this.namePlateTranslator.RequestRedraw();
                this.PostNotice(
                    npEnabled
                        ? $"已开启 {canonicalName} 的游戏名牌汉化。"
                        : $"已关闭 {canonicalName} 的游戏名牌汉化。",
                    npEnabled ? StatusNoticeLevel.Success : StatusNoticeLevel.Warning);
            }
        }

        if (showSwitchToBundled)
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
            if (UiControls.DrawCompactActionButton($"切回在线###SwitchToBundled_{canonicalName}", theme))
            {
                var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
                if (result.Success)
                {
                    this.contextTracker.SyncPlugins();
                }

                this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
            }

            leftEndX = ImGui.GetItemRectMax().X;
            UiControls.SetItemTooltip("切回在线词库（当前本地覆盖文件将自动备份至 Translations/_backup 目录）");
        }

        // Right-aligned live download status or priority dropdown / user remove button
        var minGap = 8f * scale;
        var rightCtrlWidth = showPriorityDropdown
            ? MeasurePriorityModeDropdownWidth(localInfo!.PriorityMode)
            : showUserRemoveBtn
                ? 24f * scale
                : 0f;

        if (onlineState.IsDownloading && onlineState.DownloadProgress is { } activeDownloadProgress)
        {
            var availRightWidth = MathF.Max(0f, contentRightScreenX - (rightCtrlWidth > 0f ? rightCtrlWidth + minGap : 0f) - leftEndX - minGap);
            if (availRightWidth >= 32f * scale)
            {
                var statusText = FormatDownloadStatusLine(activeDownloadProgress);
                var shownStatus = UiControls.TruncateTextWithEllipsis(statusText, availRightWidth);
                var shownWidth = ImGui.CalcTextSize(shownStatus).X;
                var statusRightX = contentRightScreenX - (rightCtrlWidth > 0f ? rightCtrlWidth + minGap : 0f);
                var targetX = MathF.Max(leftEndX + minGap, statusRightX - shownWidth);

                ImGui.SetCursorScreenPos(new Vector2(targetX, rowY + textOffsetY));
                ImGui.TextColored(theme.AccentText, shownStatus);
                UiControls.SetItemTooltip(BuildDownloadProgressTooltip(activeDownloadProgress, remotePack));
                leftEndX = ImGui.GetItemRectMax().X;
            }

            if (rightCtrlWidth > 0f)
            {
                if (leftEndX > contentStartX && leftEndX + minGap + rightCtrlWidth > contentRightScreenX)
                {
                    rowY += rowHeight + wrapRowGap;
                }

                var rightTargetX = MathF.Max(contentStartX, contentRightScreenX - rightCtrlWidth);
                this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, rightTargetX, rowY, rowHeight, theme);
            }

            ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
            ImGui.Dummy(new Vector2(contentRightScreenX - contentStartX, rowHeight));
        }
        else
        {
            var fitsSameLine = rightCtrlWidth <= 0f || (leftEndX + minGap + rightCtrlWidth <= contentRightScreenX);
            if (dimmed)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, DimmedCardAlpha);
            }

            if (fitsSameLine)
            {
                var targetX = MathF.Max(contentStartX, contentRightScreenX - rightCtrlWidth);
                if (rightCtrlWidth > 0f)
                {
                    this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, targetX, rowY, rowHeight, theme);
                }

                ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
                ImGui.Dummy(new Vector2(contentRightScreenX - contentStartX, rowHeight));
            }
            else
            {
                var nextY = rowY + rowHeight + wrapRowGap;
                var targetX = MathF.Max(contentStartX, contentRightScreenX - rightCtrlWidth);
                if (rightCtrlWidth > 0f)
                {
                    this.DrawExpandedRowRightControl(canonicalName, localInfo, showPriorityDropdown, showUserRemoveBtn, targetX, nextY, rowHeight, theme);
                }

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
        float contentRightScreenX,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var btnHeight = MathF.Max(22f * scale, ImGui.GetFrameHeight() - (2f * scale));

        ImGui.BeginDisabled(isScanningThis || !isPluginLoaded);
        if (UiControls.DrawToolbarIconTextButton($"###ActionStaticScan_{canonicalName}", FontAwesomeIcon.Microscope, "扫描", btnHeight, theme, this.hoveredIconIds))
        {
            this.StartStaticScanForPlugin(canonicalName, effectiveVersion);
        }

        ImGui.EndDisabled();
        UiControls.SetItemTooltip(!isPluginLoaded
            ? "目标插件当前未在 Dalamud 中加载，无法执行静态扫描/运行时捕获"
            : "静态扫描插件 DLL，一键提取界面文本与动态模板（不修改原文件）");

        ImGui.SameLine(0f, 6f * scale);
        if (isRecordingThis)
        {
            var isFullRecording = !this.recorder.HasLiteralPoolFilter(canonicalName);
            if (UiControls.DrawCaptureDotButton($"###ActionRecord_{canonicalName}", "停止", isRecording: true, btnHeight, theme, this.hoveredIconIds, isFullCaptureMode: isFullRecording))
            {
                this.StopCaptureForPlugin(canonicalName, effectiveVersion);
            }

            UiControls.SetItemTooltip(isFullRecording
                ? "停止全量捕获（当前正在录制界面上所有未译文本）"
                : "停止过滤捕获（当前仅录制程序集字面量池中的内置文本）");
        }
        else
        {
            var isCtrlHeld = isPluginLoaded && ImGui.GetIO().KeyCtrl;
            ImGui.BeginDisabled(!isPluginLoaded);
            if (UiControls.DrawCaptureDotButton(
                    $"###ActionRecord_{canonicalName}",
                    isCtrlHeld ? "全量" : "捕获",
                    isRecording: false,
                    btnHeight,
                    theme,
                    this.hoveredIconIds,
                    isFullCaptureMode: isCtrlHeld))
            {
                this.StartCaptureForPlugin(canonicalName, fullCapture: isCtrlHeld);
            }

            ImGui.EndDisabled();
            UiControls.SetItemTooltip(!isPluginLoaded
                ? "目标插件当前未在 Dalamud 中加载，无法执行静态扫描/运行时捕获"
                : isCtrlHeld
                    ? "全量捕获（已按住 Ctrl）：录制界面上所有未译文本，包含外置文本与外部数据"
                    : "过滤捕获：仅录制插件程序集字面量池中的内置文本（自动过滤 Mod 名/作者等外部数据）\n按住 Ctrl 点击：切换为全量捕获");
        }

        ImGui.SameLine(0f, 6f * scale);
        if (UiControls.DrawToolbarIconTextButton($"###ActionExportUntranslated_{canonicalName}", FontAwesomeIcon.ExternalLinkAlt, "导出", btnHeight, theme, this.hoveredIconIds))
        {
            this.ExportUntranslatedToDesktopAndSelect(canonicalName, effectiveVersion);
        }

        UiControls.SetItemTooltip("导出所有未翻译词条（含最新捕获）到桌面并打开目录");

        ImGui.SameLine(0f, 6f * scale);
        ImGui.BeginDisabled(isImportBusy);
        if (UiControls.DrawToolbarIconTextButton($"###ActionImportMerge_{canonicalName}", FontAwesomeIcon.FolderOpen, "导入", btnHeight, theme, this.hoveredIconIds))
        {
            this.StartImportJsonForPlugin(canonicalName);
        }

        ImGui.EndDisabled();
        UiControls.SetItemTooltip("从外部选择翻译好的 JSON 文件导入并合并到本地词典，完成后自动重载生效");

        // Right-aligned Ghost More Menu Button: [ ⋯ ]
        var moreBtnWidth = CardRightIconBtnBaseWidth * scale;
        ImGui.SameLine();
        var moreTargetScreenX = MathF.Max(ImGui.GetCursorScreenPos().X + (6f * scale), contentRightScreenX - moreBtnWidth);
        ImGui.SetCursorScreenPos(new Vector2(moreTargetScreenX, ImGui.GetCursorScreenPos().Y));

        var popupId = $"##plugin_more_{canonicalName}";
        if (UiControls.DrawThemedIconButton(
            $"###ActionMore_{canonicalName}",
            FontAwesomeIcon.EllipsisH,
            theme,
            this.hoveredIconIds,
            fixedWidth: moreBtnWidth,
            fixedHeight: btnHeight,
            ghost: true))
        {
            this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
            ImGui.OpenPopup(popupId);
        }

        UiControls.SetItemTooltip("更多（重载、清理、发版导出、清理备份、移除）");

        if (ImGui.BeginPopup(popupId))
        {
            if (UiControls.DrawPopupIconMenuItem($"###MenuReload_{canonicalName}", FontAwesomeIcon.SyncAlt, "重新读取本地 JSON", theme))
            {
                this.repository.ReloadPlugin(canonicalName);
                this.contextTracker.SyncPlugins();
                this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
                this.PostNotice($"已重新读取 {canonicalName} 的本地 JSON 词典。", StatusNoticeLevel.Success);
                ImGui.CloseCurrentPopup();
            }

            if (UiControls.DrawPopupIconMenuItem($"###MenuClean_{canonicalName}", FontAwesomeIcon.Broom, "清理无效/重复词条", theme))
            {
                var result = this.repository.CleanInvalidEntries(canonicalName);
                if (result.Success)
                {
                    this.contextTracker.SyncPlugins();
                    this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
                }

                this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
                ImGui.CloseCurrentPopup();
            }

            UiControls.SetItemTooltip("清理无效空词条、含中文污染键，以及已被动态规则覆盖的重复静态词条与冗余正则（自动备份至 _backup）");

            var isStaleAuditRunning = this.activeStaleAudits.ContainsKey(canonicalName);
            ImGui.BeginDisabled(!isPluginLoaded || isStaleAuditRunning);
            if (UiControls.DrawPopupIconMenuItem(
                $"###MenuStaleArchive_{canonicalName}",
                FontAwesomeIcon.History,
                isStaleAuditRunning ? "正在扫描过期词条..." : "扫描并归档过期词条...",
                theme))
            {
                this.StartStaleAuditForPlugin(canonicalName, effectiveVersion, ImGui.GetMousePos());
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndDisabled();
            UiControls.SetItemTooltip(!isPluginLoaded
                ? "目标插件当前未在 Dalamud 中加载，无法对比当前版本 DLL 进行过期词条扫描"
                : "对比当前 DLL（静态扫描 + 字符串池）与本版本捕获模式命中记录，预览并将已废弃词条归档至 Translations/_archive（再次出现可自动恢复译文）");

            var backupCount = this.cachedBackupCounts.GetValueOrDefault(canonicalName, 0);
            ImGui.BeginDisabled(backupCount <= 0);
            if (UiControls.DrawPopupIconMenuItem($"###MenuClearBackups_{canonicalName}", FontAwesomeIcon.Eraser, $"清理本地覆盖备份 ({backupCount})", theme))
            {
                var result = this.repository.ClearUserOverrideBackups(canonicalName);
                this.cachedBackupCounts[canonicalName] = this.repository.GetUserOverrideBackupCount(canonicalName);
                this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndDisabled();
            UiControls.SetItemTooltip(backupCount > 0
                ? $"删除 Translations/_backup 中属于 {canonicalName} 的全部 {backupCount} 个备份文件"
                : $"Translations/_backup 中暂无属于 {canonicalName} 的备份文件");

            if (UiControls.DrawPopupIconMenuItem($"###MenuRelease_{canonicalName}", FontAwesomeIcon.Archive, "导出发版 JSON", theme))
            {
                this.ExportReleaseAndOpenFolder(canonicalName, effectiveVersion);
                ImGui.CloseCurrentPopup();
            }

            if (this.configuration.IsAuthorMode && MaintainerGitPublisher.IsConfigured)
            {
                var isPublishing = Volatile.Read(ref this.isPublishingTranslation) != 0;
                ImGui.BeginDisabled(isPublishing);
                if (UiControls.DrawPopupIconMenuItem(
                    $"###MenuPublishRepo_{canonicalName}",
                    FontAwesomeIcon.CloudUploadAlt,
                    isPublishing ? "发布词库到仓库（发布中）" : "发布词库到仓库",
                    theme))
                {
                    this.StartPublishTranslationToRepo(canonicalName, effectiveVersion);
                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndDisabled();
                UiControls.SetItemTooltip(isPublishing
                    ? "已有词库发布任务正在后台执行，请等待当前发布完成后再试"
                    : "导出发版 JSON 并自动同步、提交并推送至本地词库仓库的 translations 分支（仅维护者配置环境变量后可见）");
            }

            ImGui.Separator();

            if (UiControls.DrawPopupIconMenuItem($"###MenuRemove_{canonicalName}", FontAwesomeIcon.TrashAlt, "从管理列表移除", theme, isDanger: true))
            {
                this.OpenRemoveConfirmModal(canonicalName);
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private void DrawBundledUpdateBanner(string canonicalName, float contentRightScreenX, UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(theme.WarningText, "▲ 在线词库已更新");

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

        if (UiControls.DrawCompactActionButton($"{adoptLabel}###AdoptBundled_{canonicalName}", theme, accent: true))
        {
            var result = this.repository.AdoptBundledAndArchiveUserOverride(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
        }

        UiControls.SetItemTooltip("采用新版在线词库，并将当前本地覆盖文件备份归档至 Translations/_backup 目录");

        ImGui.SameLine(0f, gap);
        if (UiControls.DrawCompactActionButton($"{cleanLabel}###CleanDelta_{canonicalName}", theme))
        {
            var result = this.repository.CleanUserOverrideAgainstBundled(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
        }

        UiControls.SetItemTooltip("先备份本地文件至 _backup，再剔除与新版在线词库重复/被规则覆盖的词条，仅保留个人差量修改");

        ImGui.SameLine(0f, gap);
        if (UiControls.DrawCompactActionButton($"{ignoreLabel}###AckBundled_{canonicalName}", theme))
        {
            var result = this.repository.AcknowledgeBundledUpdate(canonicalName);
            if (result.Success)
            {
                this.contextTracker.SyncPlugins();
            }

            this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Info : StatusNoticeLevel.Error);
        }

        UiControls.SetItemTooltip("忽略本次在线词库更新提示（下次在线词库更新时仍会提醒）");
    }

    private void DrawExpandedRowRightControl(
        string canonicalName,
        PluginTranslationInfo? localInfo,
        bool showPriorityDropdown,
        bool showUserRemoveBtn,
        float targetX,
        float rowY,
        float rowHeight,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetCursorScreenPos(new Vector2(targetX, rowY));
        if (showPriorityDropdown)
        {
            var dropdownWidth = MeasurePriorityModeDropdownWidth(localInfo!.PriorityMode);
            this.DrawPriorityModeDropdown(canonicalName, localInfo.PriorityMode, dropdownWidth, rowHeight, theme);
        }
        else if (showUserRemoveBtn)
        {
            var ctrlHeld = ImGui.GetIO().KeyCtrl;
            ImGui.BeginDisabled(!ctrlHeld);
            if (UiControls.DrawThemedIconButton(
                $"###UserRemove_{canonicalName}",
                FontAwesomeIcon.TrashAlt,
                theme,
                this.hoveredIconIds,
                fixedWidth: 24f * scale,
                fixedHeight: rowHeight,
                ghost: true,
                dangerOnHover: true))
            {
                this.OpenRemoveConfirmModal(canonicalName);
            }

            ImGui.EndDisabled();

            UiControls.SetItemTooltip(ctrlHeld
                ? "从管理列表移除该插件（可选择删除在线词库或归档本地覆盖至 _backup）"
                : "按住 Ctrl 键点击以移除该插件");
        }
    }

    private static float MeasurePriorityModeDropdownWidth(TranslationPriorityMode currentMode)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var modeLabel = FormatPriorityModeLabel(currentMode);
        var (_, iconSize, _) = UiControls.MeasureScaledIcon(FontAwesomeIcon.CaretDown, ImGui.GetFontSize() * 0.82f);

        var textWidth = ImGui.CalcTextSize(modeLabel).X;
        var padX = 7f * scale;
        var iconGap = 5f * scale;
        return padX + textWidth + iconGap + iconSize.X + padX;
    }

    private void DrawPriorityModeDropdown(
        string canonicalName,
        TranslationPriorityMode currentMode,
        float btnWidth,
        float btnHeight,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var modeLabel = FormatPriorityModeLabel(currentMode);

        var textSize = ImGui.CalcTextSize(modeLabel);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = UiControls.MeasureScaledIcon(FontAwesomeIcon.CaretDown, textFontSize * 0.82f);

        var padX = 7f * scale;
        var iconGap = 5f * scale;

        var btnId = $"###PriorityDropdown_{canonicalName}";
        var itemId = ImGui.GetID(btnId);
        var wasHovered = this.hoveredIconIds.Contains(itemId);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ControlSurfaceActive);
        ImGui.PushStyleColor(ImGuiCol.Border, wasHovered ? theme.ControlBorderHover : theme.ControlBorder);

        var clicked = ImGui.Button(btnId, new Vector2(btnWidth, btnHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            this.hoveredIconIds.Add(itemId);
        }
        else
        {
            this.hoveredIconIds.Remove(itemId);
        }

        var contentColor = (wasHovered || hoveredNow) ? theme.IconHover : theme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor with { W = contentColor.W * styleAlpha });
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

        UiControls.SetItemTooltip($"点击切换 {canonicalName} 的译文来源优先级（当前：{modeLabel}）");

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
                this.PostNotice($"已将 {canonicalName} 的来源策略切换为「{label}」。", StatusNoticeLevel.Success);
            }

            ImGui.CloseCurrentPopup();
        }

        UiControls.SetItemTooltip(tooltip);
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
            UiControls.DrawTintedIconButton(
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
                UiControls.SetItemTooltip(BuildDownloadProgressTooltip(downloadProgress, remotePack));
            }
            else
            {
                UiControls.SetItemTooltip("正在后台下载或更新在线词库...");
            }

            return hoveredOrActive;
        }

        if (showUpdateIcon)
        {
            if (UiControls.DrawTintedIconButton(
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
                UiControls.SetItemTooltip(
                    $"检测到在线词库有新版本，点击手动更新\n" +
                    $"当前已下：{localVer} → 在线新版：{remoteVer}（已译 {remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}）\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}\n" +
                    "若下载或校验失败，将自动保留本地旧词库。");
            }
            else
            {
                UiControls.SetItemTooltip("检测到在线词库有新版本，点击手动更新\n若下载或校验失败，将自动保留本地旧词库。");
            }

            return hoveredOrActive;
        }

        if (showDownloadIcon)
        {
            if (UiControls.DrawTintedIconButton(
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
                UiControls.SetItemTooltip(
                    $"下载在线词库到 OfficialTranslations 目录\n" +
                    $"目标版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条  |  大小：{FormatByteSize(remotePack.SizeBytes)}\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}");
            }
            else
            {
                UiControls.SetItemTooltip("点击下载在线词库到 OfficialTranslations 目录");
            }

            return hoveredOrActive;
        }

        if (showBundledAlertIcon)
        {
            if (UiControls.DrawTintedIconButton(
                $"###HeaderBundledAlert_{canonicalName}",
                FontAwesomeIcon.ExclamationTriangle,
                btnWidth,
                btnHeight,
                theme.AlertIconBg,
                theme.AlertIconHover,
                theme.AlertIconActive,
                theme.AlertIconColor,
                iconSizeScale: 0.80f))
            {
                this.expandedPluginName = canonicalName;
            }

            var hoveredOrActive = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || ImGui.IsItemActive();
            UiControls.SetItemTooltip("在线词库已更新，点击展开处理与本地覆盖的合并/采用");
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
        var drawList = ImGui.GetWindowDrawList();
        var percentText = hasDownloadedEntries ? $"{percent}%" : "--";
        var percentTextSize = ImGui.CalcTextSize(percentText);
        var percentTextX = slotRightX - percentTextSize.X;
        var percentTextY = rowY + ((rowHeight - percentTextSize.Y) * 0.5f);
        var percentBaseColor = hasVersionMismatch
            ? theme.VersionMismatchText
            : hasDownloadedEntries
                ? theme.TextSecondary
                : theme.TextMuted;
        var percentAlpha = ImGui.GetStyle().Alpha * (dimmed ? DimmedCardAlpha : 1.0f);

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
                1f);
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
        UiControls.SetItemTooltip(percentTooltip);
    }

    private void DrawExpandedVersionAndCountRow(
        string canonicalName,
        PluginTranslationInfo? info,
        OnlinePluginState onlineState,
        string loadedVersion,
        bool dimmed,
        float contentStartX,
        float contentRightScreenX,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var jsonVersion = info?.PluginVersion ?? string.Empty;
        var (_, _, versionTooltip, hasVersionMismatch) = GetVersionBadgeInfo(jsonVersion, loadedVersion, theme);
        var hasLoadedVer = !string.IsNullOrWhiteSpace(loadedVersion);
        var hasJsonVer = !string.IsNullOrWhiteSpace(jsonVersion);

        string versionText;
        if (hasLoadedVer && hasJsonVer)
        {
            versionText = hasVersionMismatch
                ? $"{FormatVersionDisplay(loadedVersion)} · 词条 {FormatVersionDisplay(jsonVersion)}"
                : FormatVersionDisplay(loadedVersion);
        }
        else if (hasJsonVer)
        {
            versionText = $"词条 {FormatVersionDisplay(jsonVersion)}";
        }
        else if (hasLoadedVer)
        {
            versionText = FormatVersionDisplay(loadedVersion);
        }
        else
        {
            versionText = "版本未知";
        }

        FontAwesomeIcon? statusIcon = null;
        string? statusLabel = null;
        var statusColor = theme.AccentText;
        var statusClickableUpdate = false;
        var statusTooltip = string.Empty;
        var remotePack = onlineState.RemotePack;

        if (onlineState.IsDownloading)
        {
            statusLabel = FormatDownloadButtonLabel(onlineState.DownloadProgress, isUpdate: onlineState.IsOfficialDownloaded);
            statusColor = theme.AccentText;
            if (onlineState.DownloadProgress is { } downloadProgress)
            {
                statusTooltip = BuildDownloadProgressTooltip(downloadProgress, remotePack);
            }
        }
        else if (onlineState.IsOfficialDownloaded && onlineState.HasRemoteUpdate)
        {
            statusIcon = FontAwesomeIcon.ArrowUp;
            statusLabel = "有更新";
            statusColor = theme.WarningText;
            statusClickableUpdate = true;
            if (remotePack != null)
            {
                var localVer = FormatRemoteVersion(info?.BundledPluginVersion);
                var remoteVer = FormatRemoteVersion(remotePack.PluginVersion);
                statusTooltip =
                    $"检测到在线词库有新版本，点击立即更新\n" +
                    $"当前已下：{localVer} → 在线新版：{remoteVer}（已译 {remotePack.TranslatedCount} 条）\n" +
                    $"更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}";
            }
            else
            {
                statusTooltip = "检测到在线词库有新版本，点击立即更新";
            }
        }
        else if (onlineState.IsOfficialDownloaded && onlineState.HasOnlinePack)
        {
            statusIcon = FontAwesomeIcon.Check;
            statusLabel = hasVersionMismatch ? "无更新" : "已最新";
            statusColor = theme.AccentText;
            if (remotePack != null)
            {
                statusTooltip = hasVersionMismatch
                    ? $"在线暂无更新版本词库\n当前在线版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条\n更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}"
                    : $"当前已下载词库与在线最新一致\n版本：{FormatRemoteVersion(remotePack.PluginVersion)}  |  已译：{remotePack.TranslatedCount} 条\n更新时间：{FormatUtcToLocalDisplay(remotePack.UpdatedAtUtc)}";
            }
        }

        var translated = info?.TranslatedEntries ?? 0;
        var total = info?.TotalEntries ?? 0;
        var hasDownloadedEntries = total > 0;
        var countHighlightPart = hasDownloadedEntries ? translated.ToString() : string.Empty;
        var countMutedPart = hasDownloadedEntries
            ? $" / {total}"
            : onlineState.HasOnlinePack && onlineState.RemotePack != null
                ? $"未下载 · 在线 {onlineState.RemotePack.TranslatedCount} 条"
                : "未下载";

        if (dimmed)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, DimmedCardAlpha);
        }

        var styleAlpha = ImGui.GetStyle().Alpha;
        var rowY = ImGui.GetCursorScreenPos().Y;
        var textLineH = ImGui.GetTextLineHeight();
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var drawList = ImGui.GetWindowDrawList();

        var versionSize = ImGui.CalcTextSize(versionText);
        var statusGap = 6f * scale;
        var iconTextGap = 3f * scale;
        string statusIconStr = string.Empty;
        Vector2 statusIconSize = Vector2.Zero;
        float statusIconFontSize = 0f;
        var statusLabelWidth = statusLabel != null ? ImGui.CalcTextSize(statusLabel).X : 0f;
        if (statusIcon is { } icon)
        {
            (statusIconStr, statusIconSize, statusIconFontSize) = UiControls.MeasureScaledIcon(icon, textFontSize * 0.78f);
        }

        var statusTotalWidth = statusLabel != null
            ? (statusIcon.HasValue ? statusIconSize.X + iconTextGap : 0f) + statusLabelWidth
            : 0f;
        var leftTotalWidth = versionSize.X + (statusTotalWidth > 0f ? statusGap + statusTotalWidth : 0f);

        var countHighlightWidth = hasDownloadedEntries ? ImGui.CalcTextSize(countHighlightPart).X : 0f;
        var countMutedWidth = ImGui.CalcTextSize(countMutedPart).X;
        var countTotalWidth = countHighlightWidth + countMutedWidth;
        var minGap = 8f * scale;

        var versionColor = (hasLoadedVer || hasJsonVer) ? theme.TextSecondary : theme.TextMuted;
        var versionU32 = ImGui.ColorConvertFloat4ToU32(versionColor with { W = versionColor.W * styleAlpha });
        var countBrightU32 = ImGui.ColorConvertFloat4ToU32(theme.MetricHighlightText with { W = theme.MetricHighlightText.W * styleAlpha });
        var countMutedU32 = ImGui.ColorConvertFloat4ToU32(theme.TextSecondary with { W = theme.TextSecondary.W * styleAlpha });

        drawList.AddText(textFont, textFontSize, new Vector2(contentStartX, rowY), versionU32, versionText);
        ImGui.SetCursorScreenPos(new Vector2(contentStartX, rowY));
        ImGui.Dummy(new Vector2(MathF.Max(1f, versionSize.X), textLineH));
        if (!string.IsNullOrEmpty(versionTooltip))
        {
            UiControls.SetItemTooltip(versionTooltip);
        }

        if (statusLabel != null)
        {
            var statusX = contentStartX + versionSize.X + statusGap;
            var statusU32 = ImGui.ColorConvertFloat4ToU32(statusColor with { W = statusColor.W * styleAlpha });
            var drawX = statusX;
            if (statusIcon.HasValue)
            {
                drawList.AddText(
                    UiBuilder.IconFont,
                    statusIconFontSize,
                    new Vector2(drawX, rowY + ((textLineH - statusIconSize.Y) * 0.5f)),
                    statusU32,
                    statusIconStr);
                drawX += statusIconSize.X + iconTextGap;
            }

            drawList.AddText(textFont, textFontSize, new Vector2(drawX, rowY), statusU32, statusLabel);

            ImGui.SetCursorScreenPos(new Vector2(statusX, rowY));
            if (statusClickableUpdate)
            {
                if (ImGui.InvisibleButton($"###InfoRowUpdate_{canonicalName}", new Vector2(MathF.Max(1f, statusTotalWidth), textLineH)))
                {
                    this.StartOnlineDownload(canonicalName, isUpdate: true);
                }

                if (ImGui.IsItemHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    var underlineY = MathF.Floor(rowY + textLineH) + 0.5f;
                    drawList.AddLine(
                        new Vector2(statusX, underlineY),
                        new Vector2(statusX + statusTotalWidth, underlineY),
                        statusU32,
                        1f);
                }
            }
            else
            {
                ImGui.Dummy(new Vector2(MathF.Max(1f, statusTotalWidth), textLineH));
            }

            if (!string.IsNullOrEmpty(statusTooltip))
            {
                UiControls.SetItemTooltip(statusTooltip);
            }
        }

        float countY;
        float countX;
        if (contentStartX + leftTotalWidth + minGap + countTotalWidth <= contentRightScreenX)
        {
            countY = rowY;
            countX = contentRightScreenX - countTotalWidth;
        }
        else
        {
            countY = rowY + textLineH + (2f * scale);
            countX = MathF.Max(contentStartX, contentRightScreenX - countTotalWidth);
        }

        if (hasDownloadedEntries)
        {
            drawList.AddText(textFont, textFontSize, new Vector2(countX, countY), countBrightU32, countHighlightPart);
            drawList.AddText(textFont, textFontSize, new Vector2(countX + countHighlightWidth, countY), countMutedU32, countMutedPart);
        }
        else
        {
            drawList.AddText(textFont, textFontSize, new Vector2(countX, countY), countMutedU32, countMutedPart);
        }

        ImGui.SetCursorScreenPos(new Vector2(contentStartX, countY + textLineH));
        ImGui.Dummy(new Vector2(1f, 0f));

        if (dimmed)
        {
            ImGui.PopStyleVar();
        }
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
                    theme.TextMuted,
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
                theme.TextMuted,
                "译文记录的目标插件版本（目标插件当前未加载）",
                false);
        }

        if (hasLoadedVer)
        {
            return (
                FormatVersionDisplay(loadedVersion),
                theme.TextMuted,
                "当前已加载插件版本（尚未导出译文文件）",
                false);
        }

        return (string.Empty, theme.TextMuted, string.Empty, false);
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

    private static void ApproachAlpha(ref float current, float target, float blend)
    {
        current += (target - current) * blend;
        if (current < 0.005f)
        {
            current = 0f;
        }
    }

    private static bool DrawGroupedToggleCheckbox(
        string visibleLabel,
        string imguiLabel,
        ref bool value,
        string tooltip,
        float contentStartX,
        float contentRightScreenX,
        float rowHeight,
        float wrapRowGap,
        float scale,
        UiTheme theme,
        ref float rowY,
        ref float leftEndX)
    {
        var sepHalfGap = 6.5f * scale;
        var width = UiControls.MeasureStyledCheckboxWidth(visibleLabel);
        var fitsSameLine = leftEndX == contentStartX || (leftEndX + (sepHalfGap * 2f) + width <= contentRightScreenX);
        if (!fitsSameLine)
        {
            rowY += rowHeight + wrapRowGap;
            leftEndX = contentStartX;
        }

        if (fitsSameLine && leftEndX > contentStartX)
        {
            var sepX = leftEndX + sepHalfGap;
            var sepHeight = ImGui.GetFontSize() * 0.80f;
            var sepTopY = rowY + ((rowHeight - sepHeight) * 0.5f);
            UiControls.DrawVerticalDividerLine(sepX, sepTopY, sepHeight, theme.VerticalGroupDivider);
        }

        var startX = (fitsSameLine && leftEndX > contentStartX) ? leftEndX + (sepHalfGap * 2f) : contentStartX;
        ImGui.SetCursorScreenPos(new Vector2(startX, rowY));
        var toggled = UiControls.DrawStyledCheckbox(imguiLabel, ref value, theme, slotHeight: rowHeight);
        leftEndX = ImGui.GetItemRectMax().X;
        UiControls.SetItemTooltip(tooltip);
        return toggled;
    }

    private static void TryDrawHeaderPill(
        string text,
        float pillWidth,
        float itemGap,
        float row1Y,
        float maxX,
        Vector4 bg,
        Vector4 fg,
        Vector4 border,
        string? tooltip)
    {
        if (ImGui.GetItemRectMax().X + itemGap + pillWidth > maxX)
        {
            return;
        }

        ImGui.SameLine(0f, itemGap);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, row1Y));
        UiControls.DrawPillBadge(text, bg, fg, border);
        if (!string.IsNullOrEmpty(tooltip))
        {
            UiControls.SetItemTooltip(tooltip);
        }
    }
}
