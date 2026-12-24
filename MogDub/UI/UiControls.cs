using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;

namespace MogDub.UI;

internal static class UiControls
{
    public static (string IconStr, Vector2 IconSize, float IconFontSize) MeasureScaledIcon(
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

    public static unsafe Vector2 GetCenteredIconDrawPos(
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

    public static Vector2 MeasurePillBadge(string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 5.5f * scale;
        var padY = 1f * scale;
        var textSize = ImGui.CalcTextSize(text);
        return new Vector2(textSize.X + (padX * 2f), textSize.Y + (padY * 2f));
    }

    public static void DrawPillBadge(
        string text,
        Vector4 bgColor,
        Vector4 fgColor,
        Vector4? borderColor = null,
        bool alignToFrameHeight = true)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 5.5f * scale;
        var padY = 1f * scale;
        var textSize = ImGui.CalcTextSize(text);
        var pillWidth = textSize.X + (padX * 2f);
        var pillHeight = textSize.Y + (padY * 2f);
        var slotHeight = alignToFrameHeight ? MathF.Max(ImGui.GetFrameHeight(), pillHeight) : pillHeight;
        var offsetY = (slotHeight - pillHeight) * 0.5f;

        var cursor = ImGui.GetCursorScreenPos();
        var rectMin = new Vector2(cursor.X, cursor.Y + offsetY);
        var rectMax = new Vector2(rectMin.X + pillWidth, rectMin.Y + pillHeight);
        var rounding = 3.5f * scale;

        var alpha = ImGui.GetStyle().Alpha;
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(
            rectMin,
            rectMax,
            ImGui.ColorConvertFloat4ToU32(bgColor with { W = bgColor.W * alpha }),
            rounding);

        if (borderColor is { } border && border.W > 0.001f)
        {
            drawList.AddRect(
                rectMin,
                rectMax,
                ImGui.ColorConvertFloat4ToU32(border with { W = border.W * alpha }),
                rounding,
                ImDrawFlags.None,
                MathF.Max(1f, 1f * scale));
        }

        var textPos = new Vector2(
            rectMin.X + padX,
            rectMin.Y + ((pillHeight - textSize.Y) * 0.5f));
        drawList.AddText(
            ImGui.GetFont(),
            ImGui.GetFontSize(),
            textPos,
            ImGui.ColorConvertFloat4ToU32(fgColor with { W = fgColor.W * alpha }),
            text);

        ImGui.Dummy(new Vector2(pillWidth, slotHeight));
    }

    public static void DrawThinProgressBar(float width, float fraction, Vector4 fillColor, Vector4 trackColor)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var barWidth = MathF.Max(16f * scale, width);
        var barHeight = 3.0f * scale;
        var rounding = barHeight * 0.5f;
        var clamped = Math.Clamp(fraction, 0f, 1f);
        var alpha = ImGui.GetStyle().Alpha;

        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + barWidth, min.Y + barHeight);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(
            min,
            max,
            ImGui.ColorConvertFloat4ToU32(trackColor with { W = trackColor.W * alpha }),
            rounding);

        var fillWidth = barWidth * clamped;
        if (fillWidth > 0.5f * scale)
        {
            var fillMaxX = MathF.Min(max.X, min.X + MathF.Max(fillWidth, barHeight));
            var fillRounding = MathF.Min(rounding, (fillMaxX - min.X) * 0.5f);
            drawList.AddRectFilled(
                min,
                new Vector2(fillMaxX, max.Y),
                ImGui.ColorConvertFloat4ToU32(fillColor with { W = fillColor.W * alpha }),
                fillRounding);
        }

        ImGui.Dummy(new Vector2(barWidth, barHeight));
    }

    public static float MeasureStyledCheckboxWidth(string displayText)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var boxSize = MathF.Round(ImGui.GetTextLineHeight() * 0.90f);
        var hasText = !string.IsNullOrEmpty(displayText);
        var textSize = hasText ? ImGui.CalcTextSize(displayText) : Vector2.Zero;
        var labelGap = hasText ? 6f * scale : 0f;
        return boxSize + labelGap + textSize.X;
    }

    public static bool DrawStyledCheckbox(string label, ref bool value, UiTheme theme, float slotHeight = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var hashIndex = label.IndexOf("##", StringComparison.Ordinal);
        var displayText = hashIndex >= 0 ? label[..hashIndex] : label;

        var textLineHeight = ImGui.GetTextLineHeight();
        var boxSize = MathF.Round(textLineHeight * 0.90f);
        var hasText = !string.IsNullOrEmpty(displayText);
        var textSize = hasText ? ImGui.CalcTextSize(displayText) : Vector2.Zero;
        var labelGap = hasText ? 6f * scale : 0f;

        var contentHeight = MathF.Max(boxSize, textSize.Y);
        var totalHeight = slotHeight > 0f ? MathF.Max(slotHeight, contentHeight) : contentHeight;
        var totalWidth = boxSize + labelGap + textSize.X;

        var clicked = ImGui.InvisibleButton(label, new Vector2(totalWidth, totalHeight));
        if (clicked)
        {
            value = !value;
        }

        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var itemMin = ImGui.GetItemRectMin();
        var drawList = ImGui.GetWindowDrawList();
        var alpha = ImGui.GetStyle().Alpha;

        var boxMin = new Vector2(itemMin.X, itemMin.Y + ((totalHeight - boxSize) * 0.5f));
        var boxMax = new Vector2(boxMin.X + boxSize, boxMin.Y + boxSize);
        var rounding = 3f * scale;

        Vector4 fillColor;
        Vector4 borderColor;
        if (value)
        {
            fillColor = active ? theme.CheckboxCheckedActive : hovered ? theme.CheckboxCheckedHover : theme.CheckboxCheckedBg;
            borderColor = theme.CheckboxCheckedBorder;
        }
        else
        {
            fillColor = active ? theme.CheckboxUncheckedActive : hovered ? theme.CheckboxUncheckedHover : theme.CheckboxUncheckedBg;
            borderColor = hovered ? theme.ControlBorderHover : theme.CheckboxUncheckedBorder;
        }

        drawList.AddRectFilled(
            boxMin,
            boxMax,
            ImGui.ColorConvertFloat4ToU32(fillColor with { W = fillColor.W * alpha }),
            rounding);
        drawList.AddRect(
            boxMin,
            boxMax,
            ImGui.ColorConvertFloat4ToU32(borderColor with { W = borderColor.W * alpha }),
            rounding,
            ImDrawFlags.None,
            MathF.Max(1f, 1f * scale));

        if (value)
        {
            var checkU32 = ImGui.ColorConvertFloat4ToU32(theme.CheckboxCheckmark with { W = theme.CheckboxCheckmark.W * alpha });
            var p1 = new Vector2(boxMin.X + (boxSize * 0.22f), boxMin.Y + (boxSize * 0.52f));
            var p2 = new Vector2(boxMin.X + (boxSize * 0.42f), boxMin.Y + (boxSize * 0.72f));
            var p3 = new Vector2(boxMin.X + (boxSize * 0.78f), boxMin.Y + (boxSize * 0.30f));

            drawList.PathClear();
            drawList.PathLineTo(p1);
            drawList.PathLineTo(p2);
            drawList.PathLineTo(p3);
            drawList.PathStroke(checkU32, ImDrawFlags.None, MathF.Max(1.5f, 1.6f * scale));
        }

        if (hasText)
        {
            var textPos = new Vector2(
                boxMax.X + labelGap,
                itemMin.Y + ((totalHeight - textSize.Y) * 0.5f));
            drawList.AddText(
                ImGui.GetFont(),
                ImGui.GetFontSize(),
                textPos,
                ImGui.ColorConvertFloat4ToU32(theme.TextPrimary with { W = theme.TextPrimary.W * alpha }),
                displayText);
        }

        return clicked;
    }

    public static void DrawHorizontalDivider(float startX, float endX, Vector4 color, float verticalPad = 3f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var pad = verticalPad * scale;
        var cursor = ImGui.GetCursorScreenPos();
        var lineY = MathF.Floor(cursor.Y + pad) + 0.5f;
        var alpha = ImGui.GetStyle().Alpha;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(startX, lineY),
            new Vector2(endX, lineY),
            ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha }),
            1.0f);
        ImGui.Dummy(new Vector2(MathF.Max(1f, endX - startX), (pad * 2f) + 1.0f));
    }

    public static void DrawVerticalDividerLine(float x, float topY, float height, Vector4 color)
    {
        var alignedX = MathF.Floor(x) + 0.5f;
        var alpha = ImGui.GetStyle().Alpha;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(alignedX, topY),
            new Vector2(alignedX, topY + height),
            ImGui.ColorConvertFloat4ToU32(color with { W = color.W * alpha }),
            1.0f);
    }

    public static bool DrawGlobalPowerButton(string id, bool enabled, float height, UiTheme theme)
    {
        var scale = ImGuiHelpers.GlobalScale;
        const string label = "启用汉化";
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var textSize = ImGui.CalcTextSize(label);
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(FontAwesomeIcon.PowerOff, textFontSize * 0.84f);

        var padX = 10f * scale;
        var iconGap = 6f * scale;
        var buttonWidth = padX + iconSize.X + iconGap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 5f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, enabled ? theme.GlobalPowerOnBg : theme.GlobalPowerOffBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, enabled ? theme.GlobalPowerOnHover : theme.GlobalPowerOffHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, enabled ? theme.GlobalPowerOnActive : theme.GlobalPowerOffActive);
        ImGui.PushStyleColor(ImGuiCol.Border, enabled ? theme.GlobalPowerOnBorder : theme.GlobalPowerOffBorder);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, height));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var alpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;
        var iconColor = enabled ? theme.GlobalPowerOnIcon : theme.GlobalPowerOffText;
        var textColor = enabled ? theme.GlobalPowerOnText : theme.GlobalPowerOffText;

        var iconPos = new Vector2(
            rectMin.X + padX,
            rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(
            iconPos.X + iconSize.X + iconGap,
            rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));

        drawList.AddText(
            UiBuilder.IconFont,
            iconFontSize,
            iconPos,
            ImGui.ColorConvertFloat4ToU32(iconColor with { W = iconColor.W * alpha }),
            iconStr);
        drawList.AddText(
            textFont,
            textFontSize,
            textPos,
            ImGui.ColorConvertFloat4ToU32(textColor with { W = textColor.W * alpha }),
            label);

        return clicked;
    }

    public static bool DrawSegmentedModeSwitch(
        bool isAuthorMode,
        float frameHeight,
        UiTheme theme,
        out bool nextAuthorMode)
    {
        nextAuthorMode = isAuthorMode;
        var scale = ImGuiHelpers.GlobalScale;
        var trackPad = 2f * scale;
        var segmentBtnWidth = 76f * scale;
        var segmentBtnHeight = MathF.Max(16f * scale, frameHeight - (trackPad * 2f));
        var totalSegmentWidth = (segmentBtnWidth * 2f) + (trackPad * 2f);

        var containerMin = ImGui.GetCursorScreenPos();
        var containerMax = new Vector2(containerMin.X + totalSegmentWidth, containerMin.Y + frameHeight);
        var drawList = ImGui.GetWindowDrawList();
        var alpha = ImGui.GetStyle().Alpha;
        var trackRounding = 5f * scale;
        var thumbRounding = 4f * scale;

        drawList.AddRectFilled(
            containerMin,
            containerMax,
            ImGui.ColorConvertFloat4ToU32(theme.SegmentTrackBg with { W = theme.SegmentTrackBg.W * alpha }),
            trackRounding);
        drawList.AddRect(
            containerMin,
            containerMax,
            ImGui.ColorConvertFloat4ToU32(theme.SegmentTrackBorder with { W = theme.SegmentTrackBorder.W * alpha }),
            trackRounding,
            ImDrawFlags.None,
            1f);

        var changed = false;

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, thumbRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6f * scale, 0f));

        // User Mode segment
        var userSelected = !isAuthorMode;
        ImGui.SetCursorScreenPos(new Vector2(containerMin.X + trackPad, containerMin.Y + trackPad));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, userSelected ? 1f : 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, userSelected ? theme.SegmentActiveBg : theme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, userSelected ? theme.SegmentActiveHover : theme.SegmentInactiveHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, userSelected ? theme.SegmentActiveHover : theme.SegmentInactiveActive);
        ImGui.PushStyleColor(ImGuiCol.Border, userSelected ? theme.SegmentActiveBorder : theme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.Text, userSelected ? theme.SegmentActiveText : theme.SegmentInactiveText);
        if (ImGui.Button("用户模式###ModeUser", new Vector2(segmentBtnWidth, segmentBtnHeight)) && isAuthorMode)
        {
            nextAuthorMode = false;
            changed = true;
        }

        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar();
        SetItemTooltip("精简视图：查看各插件汉化进度与一键开关");

        // Author Mode segment
        ImGui.SameLine(0f, 0f);
        var authorSelected = isAuthorMode;
        ImGui.SetCursorScreenPos(new Vector2(containerMin.X + trackPad + segmentBtnWidth, containerMin.Y + trackPad));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, authorSelected ? 1f : 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, authorSelected ? theme.SegmentActiveBg : theme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, authorSelected ? theme.SegmentActiveHover : theme.SegmentInactiveHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, authorSelected ? theme.SegmentActiveHover : theme.SegmentInactiveActive);
        ImGui.PushStyleColor(ImGuiCol.Border, authorSelected ? theme.SegmentActiveBorder : theme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.Text, authorSelected ? theme.SegmentActiveText : theme.SegmentInactiveText);
        if (ImGui.Button("译制模式###ModeAuthor", new Vector2(segmentBtnWidth, segmentBtnHeight)) && !isAuthorMode)
        {
            nextAuthorMode = true;
            changed = true;
        }

        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar();
        SetItemTooltip("工作台视图：录制文本、增量导出、清理词条与发版导出");

        ImGui.PopStyleVar(3);

        ImGui.SetCursorScreenPos(containerMin);
        ImGui.Dummy(new Vector2(totalSegmentWidth, frameHeight));
        return changed;
    }

    public static float MeasureSegmentedModeSwitchWidth()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var trackPad = 2f * scale;
        var segmentBtnWidth = 76f * scale;
        return (segmentBtnWidth * 2f) + (trackPad * 2f);
    }

    public static bool DrawBorderlessPowerIconButton(
        string id,
        bool isActive,
        bool isStandby,
        float width,
        float height,
        UiTheme theme,
        bool isDormant = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(FontAwesomeIcon.PowerOff, textFontSize * 0.88f);

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleColor(ImGuiCol.Button, theme.GhostBtnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.CardPowerHoverBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.CardPowerActiveBg);

        var clicked = ImGui.Button(id, new Vector2(width, height));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(3);
        ImGui.PopStyleVar(2);

        var iconColor = isDormant
            ? (hovered ? theme.TextSecondary : theme.DormantPowerIcon)
            : isActive
                ? theme.CardPowerActiveIcon
                : isStandby
                    ? (hovered ? theme.TextPrimary : theme.CardPowerStandbyIcon)
                    : (hovered ? theme.TextSecondary : theme.CardPowerDisabledIcon);

        var iconPos = GetCenteredIconDrawPos(iconStr, iconSize, iconFontSize, rectMin, rectMax);
        ImGui.GetWindowDrawList().AddText(
            UiBuilder.IconFont,
            iconFontSize,
            iconPos,
            ImGui.ColorConvertFloat4ToU32(iconColor with { W = iconColor.W * styleAlpha }),
            iconStr);

        return clicked;
    }

    public static bool DrawCompactActionButton(string id, UiTheme theme, bool accent = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8f * scale, 2f * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, accent ? theme.AccentSoftBg : theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, accent ? theme.AccentSoftHover : theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, accent ? theme.AccentSoftActive : theme.ControlSurfaceActive);
        ImGui.PushStyleColor(ImGuiCol.Border, accent ? theme.AccentSoftBorder : theme.ControlBorder);
        ImGui.PushStyleColor(ImGuiCol.Text, accent ? theme.AccentText : theme.TextPrimary);

        var clicked = ImGui.Button(id);

        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar(3);
        return clicked;
    }

    public static bool DrawTintedIconButton(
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

    public static bool DrawThemedIconButton(
        string id,
        FontAwesomeIcon icon,
        UiTheme theme,
        HashSet<uint> hoveredIconIds,
        float fixedWidth = 0f,
        float fixedHeight = 0f,
        bool ghost = false,
        bool dangerOnHover = false,
        float iconSizeScale = 0.88f,
        Vector4? customIconColor = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = hoveredIconIds.Contains(itemId);
        var textFontSize = ImGui.GetFontSize();

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, ghost ? 0f : 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, ghost ? theme.GhostBtnBg : theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ControlSurfaceActive);
        ImGui.PushStyleColor(ImGuiCol.Border, ghost ? theme.GhostBtnBg : (wasHovered ? theme.ControlBorderHover : theme.ControlBorder));
        ImGui.PushStyleColor(
            ImGuiCol.Text,
            customIconColor ?? (wasHovered ? (dangerOnHover ? theme.DangerText : theme.IconHover) : theme.IconDefault));

        bool clicked;
        if (fixedWidth > 0f)
        {
            var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
            clicked = ImGui.Button(id, new Vector2(fixedWidth, buttonHeight));

            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();
            var hoveredNow = ImGui.IsItemHovered();
            var styleAlpha = ImGui.GetStyle().Alpha;
            var glyphColor = customIconColor is { } tinted
                ? (hoveredNow ? theme.IconHover : tinted)
                : hoveredNow
                    ? (dangerOnHover ? theme.DangerText : theme.IconHover)
                    : theme.IconDefault;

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

        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar(2);

        if (ImGui.IsItemHovered())
        {
            hoveredIconIds.Add(itemId);
        }
        else
        {
            hoveredIconIds.Remove(itemId);
        }

        return clicked;
    }

    public static bool DrawToolbarIconTextButton(
        string id,
        FontAwesomeIcon icon,
        string label,
        float fixedHeight,
        UiTheme theme,
        HashSet<uint> hoveredIconIds)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = hoveredIconIds.Contains(itemId);

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var (iconStr, iconSize, iconFontSize) = MeasureScaledIcon(icon, textFontSize * 0.84f);

        var padX = 7f * scale;
        var iconGap = 5f * scale;
        var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
        var buttonWidth = padX + iconSize.X + iconGap + textSize.X + padX;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, theme.ControlSurfaceBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ControlSurfaceHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ControlSurfaceActive);
        ImGui.PushStyleColor(ImGuiCol.Border, wasHovered ? theme.ControlBorderHover : theme.ControlBorder);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, buttonHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            hoveredIconIds.Add(itemId);
        }
        else
        {
            hoveredIconIds.Remove(itemId);
        }

        var contentColor = (wasHovered || hoveredNow) ? theme.IconHover : theme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(contentColor with { W = contentColor.W * styleAlpha });
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(rectMin.X + padX, rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(iconPos.X + iconSize.X + iconGap, rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    public static bool DrawCaptureDotButton(
        string id,
        string label,
        bool isRecording,
        float fixedHeight,
        UiTheme theme,
        HashSet<uint> hoveredIconIds,
        bool isFullCaptureMode = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var itemId = ImGui.GetID(id);
        var wasHovered = hoveredIconIds.Contains(itemId);

        var textSize = ImGui.CalcTextSize(label);
        var textFont = ImGui.GetFont();
        var textFontSize = ImGui.GetFontSize();
        var dotRadius = MathF.Max(4.0f * scale, textFontSize * 0.26f);
        var dotDiameter = dotRadius * 2f;

        var padX = 8f * scale;
        var gap = 5f * scale;
        var buttonHeight = fixedHeight > 0f ? fixedHeight : ImGui.GetFrameHeight();
        var buttonWidth = padX + dotDiameter + gap + textSize.X + padX;

        var useWarningAccent = isFullCaptureMode;
        var btnBg = useWarningAccent
            ? theme.WarningSoftBg
            : (isRecording ? theme.RecordSoftBg : theme.ControlSurfaceBg);
        var btnHover = useWarningAccent
            ? theme.WarningSoftHover
            : (isRecording ? theme.RecordSoftHover : theme.ControlSurfaceHover);
        var btnActive = useWarningAccent
            ? theme.WarningSoftActive
            : (isRecording ? theme.RecordSoftActive : theme.ControlSurfaceActive);
        var btnBorder = useWarningAccent
            ? theme.WarningColor
            : (isRecording ? theme.RecordBorder : (wasHovered ? theme.ControlBorderHover : theme.ControlBorder));

        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, btnBg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, btnHover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, btnActive);
        ImGui.PushStyleColor(ImGuiCol.Border, btnBorder);

        var clicked = ImGui.Button(id, new Vector2(buttonWidth, buttonHeight));
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hoveredNow = ImGui.IsItemHovered();
        var styleAlpha = ImGui.GetStyle().Alpha;

        ImGui.PopStyleColor(4);
        ImGui.PopStyleVar(2);

        if (hoveredNow)
        {
            hoveredIconIds.Add(itemId);
        }
        else
        {
            hoveredIconIds.Remove(itemId);
        }

        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;
        var dotCenter = new Vector2(rectMin.X + padX + dotRadius, rectMin.Y + (rectHeight * 0.5f));

        Vector4 dotColor;
        if (isRecording)
        {
            var pulse = 0.62f + (0.38f * 0.5f * (1f + MathF.Sin((float)(ImGui.GetTime() * 4.5))));
            var baseRecordColor = useWarningAccent ? theme.WarningColor : theme.RecordColor;
            dotColor = baseRecordColor with { W = pulse * styleAlpha };
        }
        else if (useWarningAccent)
        {
            dotColor = theme.WarningColor with { W = theme.WarningColor.W * styleAlpha };
        }
        else
        {
            var baseDot = (wasHovered || hoveredNow) ? theme.RecordDotIdleHover : theme.RecordDotIdle;
            dotColor = baseDot with { W = baseDot.W * styleAlpha };
        }

        drawList.AddCircleFilled(dotCenter, dotRadius, ImGui.ColorConvertFloat4ToU32(dotColor));

        var textColor = useWarningAccent
            ? theme.WarningText
            : isRecording
                ? theme.TextPrimary
                : (wasHovered || hoveredNow)
                    ? theme.IconHover
                    : theme.IconDefault;
        var textPos = new Vector2(rectMin.X + padX + dotDiameter + gap, rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));
        drawList.AddText(
            textFont,
            textFontSize,
            textPos,
            ImGui.ColorConvertFloat4ToU32(textColor with { W = textColor.W * styleAlpha }),
            label);

        return clicked;
    }

    public static bool DrawPopupIconMenuItem(
        string id,
        FontAwesomeIcon icon,
        string label,
        UiTheme theme,
        bool isDanger = false)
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
            ? theme.DangerText
            : hovered
                ? theme.IconHover
                : theme.IconDefault;
        var colU32 = ImGui.ColorConvertFloat4ToU32(color with { W = color.W * styleAlpha });
        var drawList = ImGui.GetWindowDrawList();
        var rectHeight = rectMax.Y - rectMin.Y;

        var iconPos = new Vector2(
            rectMin.X + padX + ((iconSlotWidth - iconSize.X) * 0.5f),
            rectMin.Y + ((rectHeight - iconSize.Y) * 0.5f));
        var textPos = new Vector2(
            rectMin.X + padX + iconSlotWidth + iconGap,
            rectMin.Y + ((rectHeight - textSize.Y) * 0.5f));

        drawList.AddText(UiBuilder.IconFont, iconFontSize, iconPos, colU32, iconStr);
        drawList.AddText(textFont, textFontSize, textPos, colU32, label);

        return clicked;
    }

    public static void DrawScrollOverflowCue(
        ImDrawListPtr drawList,
        Vector2 childMin,
        Vector2 childMax,
        bool isTop,
        float cueAlpha,
        UiTheme theme)
    {
        if (cueAlpha <= 0.005f)
        {
            return;
        }

        var width = childMax.X - childMin.X;
        var height = childMax.Y - childMin.Y;
        if (width <= 16f || height <= 16f)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var effectiveAlpha = Math.Clamp(cueAlpha, 0f, 1f) * ImGui.GetStyle().Alpha;
        if (effectiveAlpha <= 0.005f)
        {
            return;
        }

        var lineHalfSpan = width * 0.225f;
        var centerX = (childMin.X + childMax.X) * 0.5f;
        var lineLeft = centerX - lineHalfSpan;
        var lineRight = centerX + lineHalfSpan;
        var lineThickness = MathF.Max(1.5f, 1.5f * scale);
        var lineTop = isTop ? childMin.Y : childMax.Y - lineThickness;
        var lineBottom = isTop ? childMin.Y + lineThickness : childMax.Y;

        var lineCenterColor = theme.OverflowLineColor with { W = theme.OverflowLineColor.W * effectiveAlpha };
        var centerU32 = ImGui.ColorConvertFloat4ToU32(lineCenterColor);
        var edgeU32 = ImGui.ColorConvertFloat4ToU32(lineCenterColor with { W = 0f });

        drawList.AddRectFilledMultiColor(
            new Vector2(lineLeft, lineTop),
            new Vector2(centerX, lineBottom),
            edgeU32,
            centerU32,
            centerU32,
            edgeU32);
        drawList.AddRectFilledMultiColor(
            new Vector2(centerX, lineTop),
            new Vector2(lineRight, lineBottom),
            centerU32,
            edgeU32,
            edgeU32,
            centerU32);
    }

    public static void SetItemTooltip(string text)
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

    public static string TruncateTextWithEllipsis(string text, float maxWidth)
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
}
