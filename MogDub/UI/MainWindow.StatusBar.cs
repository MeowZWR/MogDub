using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed partial class MainWindow
{
    private void DrawBottomStatusBar(
        int loadedPluginCount,
        IReadOnlyList<PluginTranslationInfo> infos,
        Dictionary<string, DiscoveredPluginInfo> loadedByName,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var barStartX = ImGui.GetCursorScreenPos().X;
        var barWidth = ImGui.GetContentRegionAvail().X;
        UiControls.DrawHorizontalDivider(barStartX, barStartX + barWidth, theme.BarSeparatorColor, verticalPad: 2f);

        var isHealthy = this.contextTracker.IsHealthy && !this.hookManager.HasUnhealthyHooks;
        var isGlobalPaused = !this.configuration.GlobalEnabled;
        var healthText = !isHealthy
            ? "▲ Hook 异常"
            : isGlobalPaused
                ? "汉化已暂停"
                : "引擎正常";
        var healthDotColor = !isHealthy
            ? theme.WarningColor
            : isGlobalPaused
                ? theme.PausedStatusDot
                : theme.Accent;
        var healthTextColor = !isHealthy ? theme.WarningText : theme.TextSecondary;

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
        var healthHeader = !isHealthy
            ? "检测到 Hook 或上下文追踪异常"
            : isGlobalPaused
                ? "汉化引擎已暂停（Hook 保持就绪）"
                : "所有核心 Hook 运行正常";
        var pluginLine = this.configuration.GlobalEnabled
            ? $"插件: {loadedPluginCount} 已发现 | {activeCount} 生效中 ({standbyCount} 待机)"
            : $"插件: {loadedPluginCount} 已发现 | 0 生效中 ({standbyCount} 待机，汉化已暂停)";
        var residentLine =
            $"词库: {residentMetrics.ResidentEntryCount:N0} 条常驻 | 快照占用: ~{FormatByteSize(residentMetrics.EstimatedMemoryBytes)}";

        var indexSnap = this.onlineService.GetIndexSnapshot();
        var (indexLabel, indexColor) = FormatOnlineIndexBadge(indexSnap, theme);
        var indexTooltip = BuildOnlineIndexTooltip(indexSnap);

        // Layout metrics for single-line bottom bar
        var rowStart = ImGui.GetCursorScreenPos();
        var rowRightScreenX = rowStart.X + ImGui.GetContentRegionAvail().X;
        var frameHeight = ImGui.GetFrameHeight();
        var iconBtnHeight = MathF.Max(18f * scale, frameHeight * 0.82f);
        var iconBtnWidth = iconBtnHeight + (2f * scale);
        var iconBtnOffsetY = (frameHeight - iconBtnHeight) * 0.5f;
        var iconGap = 3f * scale;
        var groupDividerPad = 5f * scale;
        var groupDividerSlot = (groupDividerPad * 2f) + 1f;

        // Right cluster: [Refresh] [Reload] [Settings]  |  [Theme]
        var rightActionsWidth = (iconBtnWidth * 3f) + (iconGap * 2f) + groupDividerSlot + iconBtnWidth;
        var actionsStartX = rowRightScreenX - rightActionsWidth;
        var availLeftWidth = MathF.Max(48f * scale, actionsStartX - rowStart.X - (8f * scale));

        var nowTickMs = Environment.TickCount64;
        var hasActiveNotice = this.noticeManager.TryGetActive(nowTickMs, out var activeNotice, out var isPinnedError);

        // --- Left Info Region: Transient Notice Override OR Compact Permanent Metrics ---
        var leftRegionMin = rowStart;
        var leftRegionMax = new Vector2(rowStart.X + availLeftWidth, rowStart.Y + frameHeight);
        var drawList = ImGui.GetWindowDrawList();
        var alpha = ImGui.GetStyle().Alpha;

        var renderedRightX = leftRegionMin.X;

        var dotRadius = 3.2f * scale;
        var dotDiameter = dotRadius * 2f;
        var dotGap = 5f * scale;
        var inlineGap = 6f * scale;
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var textY = leftRegionMin.Y + ((frameHeight - ImGui.GetTextLineHeight()) * 0.5f);
        var centerY = leftRegionMin.Y + (frameHeight * 0.5f);

        drawList.PushClipRect(leftRegionMin, leftRegionMax, true);
        if (hasActiveNotice)
        {
            var noticeColor = ResolveNoticeColor(activeNotice.Level, theme);
            var cursorX = leftRegionMin.X;

            if (activeNotice.Level is StatusNoticeLevel.Error or StatusNoticeLevel.Warning)
            {
                const string prefix = "▲";
                var prefixSize = ImGui.CalcTextSize(prefix);
                drawList.AddText(
                    textFont,
                    textFontSize,
                    new Vector2(cursorX, textY),
                    ImGui.ColorConvertFloat4ToU32(noticeColor with { W = noticeColor.W * alpha }),
                    prefix);
                cursorX += prefixSize.X + dotGap;
            }
            else
            {
                drawList.AddCircleFilled(
                    new Vector2(cursorX + dotRadius, centerY),
                    dotRadius,
                    ImGui.ColorConvertFloat4ToU32(noticeColor with { W = noticeColor.W * alpha }));
                cursorX += dotDiameter + dotGap;
            }

            var messageBudget = MathF.Max(20f * scale, leftRegionMax.X - cursorX);
            var displayNotice = UiControls.TruncateTextWithEllipsis(activeNotice.Message, messageBudget);
            var messageTextColor = activeNotice.Level is StatusNoticeLevel.Error or StatusNoticeLevel.Warning
                ? noticeColor
                : theme.TextPrimary;
            drawList.AddText(
                textFont,
                textFontSize,
                new Vector2(cursorX, textY),
                ImGui.ColorConvertFloat4ToU32(messageTextColor with { W = messageTextColor.W * alpha }),
                displayNotice);
            renderedRightX = cursorX + ImGui.CalcTextSize(displayNotice).X;
        }
        else
        {
            var cursorX = leftRegionMin.X;
            if (isHealthy)
            {
                drawList.AddCircleFilled(
                    new Vector2(cursorX + dotRadius, centerY),
                    dotRadius,
                    ImGui.ColorConvertFloat4ToU32(healthDotColor with { W = healthDotColor.W * alpha }));
                cursorX += dotDiameter + dotGap;
            }

            var healthSize = ImGui.CalcTextSize(healthText);
            drawList.AddText(
                textFont,
                textFontSize,
                new Vector2(cursorX, textY),
                ImGui.ColorConvertFloat4ToU32(healthTextColor with { W = healthTextColor.W * alpha }),
                healthText);
            cursorX += healthSize.X;

            var sepDotRadius = 1.6f * scale;
            var indexSize = ImGui.CalcTextSize(indexLabel);
            var requiredForIndex = (inlineGap * 2f) + (sepDotRadius * 2f) + indexSize.X;
            if (cursorX + requiredForIndex <= leftRegionMax.X)
            {
                cursorX += inlineGap;
                drawList.AddCircleFilled(
                    new Vector2(cursorX + sepDotRadius, centerY),
                    sepDotRadius,
                    ImGui.ColorConvertFloat4ToU32(theme.TextMuted with { W = theme.TextMuted.W * alpha }));
                cursorX += (sepDotRadius * 2f) + inlineGap;

                drawList.AddText(
                    textFont,
                    textFontSize,
                    new Vector2(cursorX, textY),
                    ImGui.ColorConvertFloat4ToU32(indexColor with { W = indexColor.W * alpha }),
                    indexLabel);
                cursorX += indexSize.X;
            }

            renderedRightX = cursorX;
        }

        drawList.PopClipRect();

        var hitWidth = Math.Clamp(renderedRightX - leftRegionMin.X, 1f, availLeftWidth);
        ImGui.SetCursorScreenPos(leftRegionMin);
        var leftClicked = ImGui.InvisibleButton("###BottomStatusInfoHit", new Vector2(hitWidth, frameHeight));
        var leftHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        var isCtrlHeld = ImGui.GetIO().KeyCtrl;
        if (leftHovered && ((hasActiveNotice && isPinnedError) || isCtrlHeld))
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        if (leftClicked)
        {
            if (hasActiveNotice && isPinnedError)
            {
                this.noticeManager.DismissActive();
            }
            else if (isCtrlHeld)
            {
                this.diagnosticWindow.Toggle();
            }
        }

        if (leftHovered)
        {
            this.DrawBottomStatusTooltip(
                healthHeader,
                pluginLine,
                residentLine,
                indexTooltip,
                isHealthy,
                isPinnedError,
                theme);
        }

        // --- Right Action Icons + 1px Vertical Grouping Divider + Theme Cycle Button ---
        ImGui.SameLine();
        var cursorActionX = MathF.Max(leftRegionMax.X + (8f * scale), actionsStartX);
        ImGui.SetCursorScreenPos(new Vector2(cursorActionX, rowStart.Y + iconBtnOffsetY));

        ImGui.BeginDisabled(indexSnap.IsRefreshing);
        if (UiControls.DrawThemedIconButton(
            "###RefreshOnlineIndex",
            FontAwesomeIcon.CloudDownloadAlt,
            theme,
            this.hoveredIconIds,
            fixedWidth: iconBtnWidth,
            fixedHeight: iconBtnHeight,
            ghost: true,
            iconSizeScale: 0.78f))
        {
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
        }

        ImGui.EndDisabled();
        UiControls.SetItemTooltip("手动刷新在线词库索引（并自动更新已开启自动更新的词库）");

        ImGui.SameLine(0f, iconGap);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, rowStart.Y + iconBtnOffsetY));
        if (UiControls.DrawThemedIconButton(
            "###ReloadAllTranslations",
            FontAwesomeIcon.Sync,
            theme,
            this.hoveredIconIds,
            fixedWidth: iconBtnWidth,
            fixedHeight: iconBtnHeight,
            ghost: true,
            iconSizeScale: 0.78f))
        {
            this.contextTracker.SyncPlugins();
            this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
            this.repository.ReloadAll();
            this.contextMenuTranslator.Sync();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
            this.PostNotice("已重载全部翻译词典。", StatusNoticeLevel.Success);
        }

        UiControls.SetItemTooltip("重载全部翻译词典");

        ImGui.SameLine(0f, iconGap);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, rowStart.Y + iconBtnOffsetY));
        const string quickSettingsPopupId = "##bottom_quick_settings";
        if (UiControls.DrawThemedIconButton(
            "###OpenQuickSettingsPopup",
            FontAwesomeIcon.Cog,
            theme,
            this.hoveredIconIds,
            fixedWidth: iconBtnWidth,
            fixedHeight: iconBtnHeight,
            ghost: true,
            iconSizeScale: 0.78f))
        {
            ImGui.OpenPopup(quickSettingsPopupId);
        }

        UiControls.SetItemTooltip("偏好设置");

        // 1px vertical visual grouping divider before theme button
        var prevBtnRight = ImGui.GetItemRectMax().X;

        if (ImGui.BeginPopup(quickSettingsPopupId))
        {
            var enableCjkWordWrap = this.configuration.EnableCjkWordWrap;
            if (UiControls.DrawStyledCheckbox("优化中文自动换行###ToggleCjkWordWrap", ref enableCjkWordWrap, theme))
            {
                this.configuration.EnableCjkWordWrap = enableCjkWordWrap;
                this.configuration.Save();
                this.PostNotice(
                    enableCjkWordWrap ? "已开启中文自动换行优化。" : "已关闭中文自动换行优化。",
                    StatusNoticeLevel.Info);
            }

            UiControls.SetItemTooltip("修正 ImGui 原生仅按空格换行导致的中文提前断行与英文命令被截断问题（全局字体生效）");
            ImGui.EndPopup();
        }
        var dividerX = prevBtnRight + groupDividerPad;
        var dividerH = MathF.Max(10f * scale, iconBtnHeight * 0.62f);
        var dividerTopY = rowStart.Y + ((frameHeight - dividerH) * 0.5f);
        UiControls.DrawVerticalDividerLine(dividerX, dividerTopY, dividerH, theme.VerticalGroupDivider);

        // Theme Cycle Button (Dalamud -> BuiltIn -> Lightless -> Dalamud)
        var currentStyle = this.configuration.ThemeStyle.Normalize();
        var themeBtnX = prevBtnRight + groupDividerSlot;
        ImGui.SameLine();
        ImGui.SetCursorScreenPos(new Vector2(themeBtnX, rowStart.Y + iconBtnOffsetY));
        if (UiControls.DrawThemedIconButton(
            "###CycleThemeStyle",
            currentStyle.GetIcon(),
            theme,
            this.hoveredIconIds,
            fixedWidth: iconBtnWidth,
            fixedHeight: iconBtnHeight,
            ghost: true,
            iconSizeScale: 0.78f))
        {
            var nextStyle = currentStyle.GetNext();
            this.configuration.ThemeStyle = nextStyle;
            this.configuration.Save();
            this.PostNotice($"主题已切换：{nextStyle.GetDisplayName()}", StatusNoticeLevel.Success);
            currentStyle = nextStyle;
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            DrawThemeSwitchTooltip(currentStyle, theme);
        }
    }

    private void DrawBottomStatusTooltip(
        string healthHeader,
        string pluginLine,
        string residentLine,
        string indexTooltip,
        bool isHealthy,
        bool isPinnedError,
        UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var history = this.noticeManager.GetHistorySnapshot();

        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(420f * scale);

        ImGui.TextColored(isHealthy ? theme.AccentText : theme.WarningText, healthHeader);
        ImGui.TextColored(theme.TextSecondary, pluginLine);
        ImGui.TextColored(theme.TextSecondary, residentLine);
        ImGui.Spacing();
        ImGui.TextColored(theme.TextSecondary, indexTooltip);

        ImGui.Spacing();
        if (isPinnedError)
        {
            ImGui.TextColored(theme.DangerText, "点击此处可消除当前驻留的错误提示。");
        }
        else
        {
            ImGui.TextColored(theme.TextMuted, "按住 Ctrl + 点击可打开 / 关闭 Hook 与诊断独立窗口 (/mogdub diag)");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextColored(theme.TextPrimary, "最近状态日志");

        if (history.Count == 0)
        {
            ImGui.TextColored(theme.TextMuted, "暂无动态消息记录");
        }
        else
        {
            var displayCount = Math.Min(history.Count, 5);
            for (var i = 0; i < displayCount; i++)
            {
                var item = history[i];
                ImGui.TextColored(theme.TextMuted, $"[{item.FormattedTime}]");
                ImGui.SameLine(0f, 6f * scale);
                var msgColor = item.Level switch
                {
                    StatusNoticeLevel.Error => theme.DangerText,
                    StatusNoticeLevel.Warning => theme.WarningText,
                    StatusNoticeLevel.Success => theme.AccentText,
                    _ => theme.TextPrimary,
                };
                ImGui.TextColored(msgColor, item.Message);
            }
        }

        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private static void DrawThemeSwitchTooltip(UiThemeStyle currentStyle, UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var styles = UiThemeStyleExtensions.OrderedStyles;

        ImGui.BeginTooltip();
        for (var i = 0; i < styles.Length; i++)
        {
            if (i > 0)
            {
                ImGui.SameLine(0f, 5f * scale);
                ImGui.TextColored(theme.TextMuted, "·");
                ImGui.SameLine(0f, 5f * scale);
            }

            var styleOption = styles[i];
            var isSelected = styleOption == currentStyle;
            var color = isSelected
                ? theme.GetThemeHighlightColor(styleOption)
                : theme.TextMuted;
            ImGui.TextColored(color, styleOption.GetDisplayName());
        }

        ImGui.TextColored(theme.TextSecondary, "点击循环切换界面主题");
        ImGui.EndTooltip();
    }

    private static Vector4 ResolveNoticeColor(StatusNoticeLevel level, UiTheme theme)
        => level switch
        {
            StatusNoticeLevel.Error => theme.DangerText,
            StatusNoticeLevel.Warning => theme.WarningText,
            StatusNoticeLevel.Success => theme.Accent,
            _ => theme.AccentText,
        };

    private static (string Label, Vector4 Color) FormatOnlineIndexBadge(OnlineIndexSnapshot snap, UiTheme theme)
    {
        if (snap.IsRefreshing)
        {
            return ("索引刷新中...", theme.AccentText);
        }

        return snap.Status switch
        {
            OnlineIndexStatus.Ready => ($"在线词库 ({snap.PackCount})", theme.TextSecondary),
            OnlineIndexStatus.OfflineCache => ($"缓存 ({snap.PackCount})", theme.WarningText),
            OnlineIndexStatus.Error => ("▲ 索引失败", theme.DangerText),
            _ => ("未加载", theme.TextMuted),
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
}
