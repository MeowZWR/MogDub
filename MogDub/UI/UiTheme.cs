using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace MogDub.UI;

internal readonly struct UiTheme
{
    public static readonly Vector4 MorandiGreen = new(76f / 255f, 175f / 255f, 125f / 255f, 1.0f);
    public static readonly Vector4 AmberWarning = new(0.92f, 0.68f, 0.28f, 1.0f);
    public static readonly Vector4 RecordRed = new(0.88f, 0.34f, 0.32f, 1.0f);
    public static readonly Vector4 DangerText = new(0.92f, 0.42f, 0.40f, 1.0f);

    public static readonly Vector4 TextPrimary = new(1.0f, 1.0f, 1.0f, 0.96f);
    public static readonly Vector4 TextSecondary = new(1.0f, 1.0f, 1.0f, 0.55f);
    public static readonly Vector4 TextMuted = new(1.0f, 1.0f, 1.0f, 0.42f);

    public static readonly Vector4 CardBg = new(1.0f, 1.0f, 1.0f, 0.035f);
    public static readonly Vector4 CardBorder = new(1.0f, 1.0f, 1.0f, 0.08f);
    public static readonly Vector4 DividerColor = new(1.0f, 1.0f, 1.0f, 0.06f);
    public static readonly Vector4 BarSeparatorColor = new(1.0f, 1.0f, 1.0f, 0.08f);
    public static readonly Vector4 DisabledStrip = new(1.0f, 1.0f, 1.0f, 0.16f);

    public static readonly Vector4 FlatBtnBg = new(1.0f, 1.0f, 1.0f, 0.06f);
    public static readonly Vector4 FlatBtnHover = new(1.0f, 1.0f, 1.0f, 0.13f);
    public static readonly Vector4 FlatBtnActive = new(1.0f, 1.0f, 1.0f, 0.18f);
    public static readonly Vector4 GhostBtnBg = Vector4.Zero;

    public static readonly Vector4 IconDefault = new(1.0f, 1.0f, 1.0f, 0.72f);
    public static readonly Vector4 IconHover = new(1.0f, 1.0f, 1.0f, 0.98f);

    public static readonly Vector4 RecordBtnBg = new(0.88f, 0.34f, 0.32f, 0.20f);
    public static readonly Vector4 RecordBtnHover = new(0.88f, 0.34f, 0.32f, 0.30f);
    public static readonly Vector4 RecordBtnActive = new(0.88f, 0.34f, 0.32f, 0.40f);
    public static readonly Vector4 RecordDotIdle = new(1.0f, 1.0f, 1.0f, 0.45f);
    public static readonly Vector4 RecordDotIdleHover = new(1.0f, 1.0f, 1.0f, 0.70f);

    public static readonly Vector4 DangerBtnBg = new(0.86f, 0.30f, 0.28f, 0.85f);
    public static readonly Vector4 DangerBtnHover = new(0.92f, 0.36f, 0.34f, 1.0f);
    public static readonly Vector4 DangerBtnActive = new(0.76f, 0.24f, 0.22f, 1.0f);

    public static readonly Vector4 CheckboxBg = new(1.0f, 1.0f, 1.0f, 0.06f);
    public static readonly Vector4 CheckboxHover = new(1.0f, 1.0f, 1.0f, 0.12f);
    public static readonly Vector4 CheckboxActive = new(1.0f, 1.0f, 1.0f, 0.18f);
    public static readonly Vector4 CheckboxBorder = new(1.0f, 1.0f, 1.0f, 0.28f);

    public static readonly Vector4 GlobalPowerOnBg = MorandiGreen with { W = 0.16f };
    public static readonly Vector4 GlobalPowerOnHover = MorandiGreen with { W = 0.24f };
    public static readonly Vector4 GlobalPowerOnActive = MorandiGreen with { W = 0.30f };
    public static readonly Vector4 GlobalPowerOnBorder = MorandiGreen with { W = 0.40f };
    public static readonly Vector4 GlobalPowerOffBg = new(1.0f, 1.0f, 1.0f, 0.05f);
    public static readonly Vector4 GlobalPowerOffHover = new(1.0f, 1.0f, 1.0f, 0.10f);
    public static readonly Vector4 GlobalPowerOffActive = new(1.0f, 1.0f, 1.0f, 0.14f);
    public static readonly Vector4 GlobalPowerOffBorder = new(1.0f, 1.0f, 1.0f, 0.14f);
    public static readonly Vector4 GlobalPowerOffText = new(1.0f, 1.0f, 1.0f, 0.45f);

    public static readonly Vector4 CardPowerOnBg = MorandiGreen with { W = 0.14f };
    public static readonly Vector4 CardPowerOnHover = MorandiGreen with { W = 0.24f };
    public static readonly Vector4 CardPowerOnActive = MorandiGreen with { W = 0.30f };
    public static readonly Vector4 CardPowerOnBorder = MorandiGreen with { W = 0.32f };
    public static readonly Vector4 CardPowerOffBg = new(1.0f, 1.0f, 1.0f, 0.04f);
    public static readonly Vector4 CardPowerOffHover = new(1.0f, 1.0f, 1.0f, 0.10f);
    public static readonly Vector4 CardPowerOffActive = new(1.0f, 1.0f, 1.0f, 0.14f);
    public static readonly Vector4 CardPowerOffBorder = new(1.0f, 1.0f, 1.0f, 0.10f);
    public static readonly Vector4 CardPowerOffIcon = new(1.0f, 1.0f, 1.0f, 0.35f);

    public static readonly Vector4 MutedBadgeBg = new(1.0f, 1.0f, 1.0f, 0.10f);
    public static readonly Vector4 MutedBadgeText = new(1.0f, 1.0f, 1.0f, 0.70f);

    public static readonly Vector4 ProgressTrack = new(1.0f, 1.0f, 1.0f, 0.08f);
    public static readonly Vector4 SegmentTrackBg = new(0.0f, 0.0f, 0.0f, 0.25f);
    public static readonly Vector4 SegmentInactiveHover = new(1.0f, 1.0f, 1.0f, 0.08f);
    public static readonly Vector4 SegmentInactiveActive = new(1.0f, 1.0f, 1.0f, 0.14f);

    private UiTheme(Vector4 accent, bool isLightTheme, Vector4 textPrimary, Vector4 textDisabled)
    {
        this.Accent = accent;
        this.AccentButton = accent with { W = 0.85f };
        this.AccentHover = accent with { W = 1.0f };
        this.AccentActive = accent with { W = 0.72f };
        this.AccentBgSoft = accent with { W = 0.16f };
        this.IsLightTheme = isLightTheme;
        this.PrimaryText = textPrimary;
        this.TextDisabled = textDisabled;

        if (isLightTheme)
        {
            this.CardSurfaceBg = new Vector4(0.0f, 0.0f, 0.0f, 0.03f);
            this.CardSurfaceBorder = new Vector4(0.0f, 0.0f, 0.0f, 0.12f);
            this.CardHeaderHoverBg = new Vector4(0.0f, 0.0f, 0.0f, 0.045f);
            this.CardExpandedBg = new Vector4(0.0f, 0.0f, 0.0f, 0.055f);
            this.CardExpandedBorder = accent with { W = 0.42f };
            this.CardDividerColor = new Vector4(0.0f, 0.0f, 0.0f, 0.09f);

            this.SecondaryText = textDisabled.W > 0.1f
                ? textDisabled with { W = MathF.Max(textDisabled.W, 0.62f) }
                : new Vector4(0.0f, 0.0f, 0.0f, 0.62f);
            this.ChevronDefault = new Vector4(0.0f, 0.0f, 0.0f, 0.42f);
            this.ChevronHover = new Vector4(0.0f, 0.0f, 0.0f, 0.86f);
            this.MutedPillBg = new Vector4(0.0f, 0.0f, 0.0f, 0.08f);
            this.MutedPillText = new Vector4(0.0f, 0.0f, 0.0f, 0.64f);
            this.ProgressTrackColor = new Vector4(0.0f, 0.0f, 0.0f, 0.10f);

            this.FlatBtnBgColor = new Vector4(0.0f, 0.0f, 0.0f, 0.06f);
            this.FlatBtnHoverColor = new Vector4(0.0f, 0.0f, 0.0f, 0.12f);
            this.FlatBtnActiveColor = new Vector4(0.0f, 0.0f, 0.0f, 0.18f);

            this.CheckboxUncheckedBg = new Vector4(0.0f, 0.0f, 0.0f, 0.05f);
            this.CheckboxUncheckedHover = new Vector4(0.0f, 0.0f, 0.0f, 0.11f);
            this.CheckboxUncheckedActive = new Vector4(0.0f, 0.0f, 0.0f, 0.16f);
            this.CheckboxUncheckedBorder = new Vector4(0.0f, 0.0f, 0.0f, 0.28f);

            this.DtrBadgeBg = new Vector4(0.08f, 0.48f, 0.60f, 0.15f);
            this.DtrBadgeText = new Vector4(0.06f, 0.40f, 0.52f, 0.94f);

            this.UpdateIconBg = accent with { W = 0.15f };
            this.UpdateIconHover = accent with { W = 0.25f };
            this.UpdateIconActive = accent with { W = 0.34f };
            this.UpdateIconColor = new Vector4(accent.X * 0.76f, accent.Y * 0.76f, accent.Z * 0.76f, 0.96f);

            this.AmberIconBg = new Vector4(0.84f, 0.54f, 0.10f, 0.16f);
            this.AmberIconHover = new Vector4(0.84f, 0.54f, 0.10f, 0.26f);
            this.AmberIconActive = new Vector4(0.84f, 0.54f, 0.10f, 0.34f);
            this.AmberIconColor = new Vector4(0.72f, 0.44f, 0.04f, 0.96f);

            this.StandbyBadgeBg = new Vector4(0.16f, 0.48f, 0.32f, 0.16f);
            this.StandbyBadgeText = new Vector4(0.14f, 0.44f, 0.28f, 0.92f);
            this.StandbyPowerBg = new Vector4(0.16f, 0.46f, 0.30f, 0.10f);
            this.StandbyPowerHover = new Vector4(0.16f, 0.46f, 0.30f, 0.18f);
            this.StandbyPowerActive = new Vector4(0.16f, 0.46f, 0.30f, 0.24f);
            this.StandbyPowerBorder = new Vector4(0.18f, 0.46f, 0.32f, 0.28f);
            this.StandbyPowerIcon = new Vector4(0.18f, 0.48f, 0.32f, 0.78f);
            this.StandbyStrip = new Vector4(0.18f, 0.48f, 0.32f, 0.45f);

            this.DisabledPowerBg = new Vector4(0.0f, 0.0f, 0.0f, 0.05f);
            this.DisabledPowerHover = new Vector4(0.0f, 0.0f, 0.0f, 0.10f);
            this.DisabledPowerActive = new Vector4(0.0f, 0.0f, 0.0f, 0.15f);
            this.DisabledPowerBorder = new Vector4(0.0f, 0.0f, 0.0f, 0.14f);
            this.DisabledPowerIcon = textDisabled.W > 0.1f ? textDisabled : new Vector4(0.0f, 0.0f, 0.0f, 0.38f);

            this.VersionMismatchText = new Vector4(0.72f, 0.44f, 0.04f, 0.95f);
            this.VersionMismatchUnderline = new Vector4(0.72f, 0.44f, 0.04f, 0.52f);
        }
        else
        {
            this.CardSurfaceBg = CardBg;
            this.CardSurfaceBorder = CardBorder;
            this.CardHeaderHoverBg = new Vector4(1.0f, 1.0f, 1.0f, 0.045f);
            this.CardExpandedBg = new Vector4(1.0f, 1.0f, 1.0f, 0.06f);
            this.CardExpandedBorder = accent with { W = 0.36f };
            this.CardDividerColor = DividerColor;

            this.SecondaryText = TextSecondary;
            this.ChevronDefault = TextMuted;
            this.ChevronHover = IconHover;
            this.MutedPillBg = MutedBadgeBg;
            this.MutedPillText = MutedBadgeText;
            this.ProgressTrackColor = ProgressTrack;

            this.FlatBtnBgColor = FlatBtnBg;
            this.FlatBtnHoverColor = FlatBtnHover;
            this.FlatBtnActiveColor = FlatBtnActive;

            this.CheckboxUncheckedBg = CheckboxBg;
            this.CheckboxUncheckedHover = CheckboxHover;
            this.CheckboxUncheckedActive = CheckboxActive;
            this.CheckboxUncheckedBorder = CheckboxBorder;

            this.DtrBadgeBg = new Vector4(0.22f, 0.66f, 0.78f, 0.20f);
            this.DtrBadgeText = new Vector4(0.54f, 0.86f, 0.94f, 0.95f);

            this.UpdateIconBg = accent with { W = 0.16f };
            this.UpdateIconHover = accent with { W = 0.26f };
            this.UpdateIconActive = accent with { W = 0.34f };
            this.UpdateIconColor = BrightenForBadge(accent);

            this.AmberIconBg = AmberWarning with { W = 0.16f };
            this.AmberIconHover = AmberWarning with { W = 0.26f };
            this.AmberIconActive = AmberWarning with { W = 0.34f };
            this.AmberIconColor = AmberWarning;

            this.StandbyBadgeBg = new Vector4(0.24f, 0.52f, 0.36f, 0.24f);
            this.StandbyBadgeText = new Vector4(0.46f, 0.74f, 0.56f, 0.92f);
            this.StandbyPowerBg = new Vector4(0.22f, 0.48f, 0.34f, 0.14f);
            this.StandbyPowerHover = new Vector4(0.26f, 0.54f, 0.38f, 0.22f);
            this.StandbyPowerActive = new Vector4(0.28f, 0.58f, 0.40f, 0.28f);
            this.StandbyPowerBorder = new Vector4(0.30f, 0.56f, 0.42f, 0.28f);
            this.StandbyPowerIcon = new Vector4(0.42f, 0.68f, 0.52f, 0.80f);
            this.StandbyStrip = new Vector4(0.28f, 0.54f, 0.38f, 0.48f);

            this.DisabledPowerBg = CardPowerOffBg;
            this.DisabledPowerHover = CardPowerOffHover;
            this.DisabledPowerActive = CardPowerOffActive;
            this.DisabledPowerBorder = CardPowerOffBorder;
            this.DisabledPowerIcon = textDisabled.W > 0.1f ? textDisabled : CardPowerOffIcon;

            this.VersionMismatchText = new Vector4(0.94f, 0.72f, 0.34f, 0.95f);
            this.VersionMismatchUnderline = new Vector4(0.94f, 0.72f, 0.34f, 0.48f);
        }
    }

    public Vector4 Accent { get; }

    public Vector4 AccentButton { get; }

    public Vector4 AccentHover { get; }

    public Vector4 AccentActive { get; }

    public Vector4 AccentBgSoft { get; }

    public bool IsLightTheme { get; }

    public Vector4 PrimaryText { get; }

    public Vector4 SecondaryText { get; }

    public Vector4 TextDisabled { get; }

    public Vector4 CardSurfaceBg { get; }

    public Vector4 CardSurfaceBorder { get; }

    public Vector4 CardHeaderHoverBg { get; }

    public Vector4 CardExpandedBg { get; }

    public Vector4 CardExpandedBorder { get; }

    public Vector4 CardDividerColor { get; }

    public Vector4 ChevronDefault { get; }

    public Vector4 ChevronHover { get; }

    public Vector4 MutedPillBg { get; }

    public Vector4 MutedPillText { get; }

    public Vector4 ProgressTrackColor { get; }

    public Vector4 FlatBtnBgColor { get; }

    public Vector4 FlatBtnHoverColor { get; }

    public Vector4 FlatBtnActiveColor { get; }

    public Vector4 CheckboxUncheckedBg { get; }

    public Vector4 CheckboxUncheckedHover { get; }

    public Vector4 CheckboxUncheckedActive { get; }

    public Vector4 CheckboxUncheckedBorder { get; }

    public Vector4 DtrBadgeBg { get; }

    public Vector4 DtrBadgeText { get; }

    public Vector4 UpdateIconBg { get; }

    public Vector4 UpdateIconHover { get; }

    public Vector4 UpdateIconActive { get; }

    public Vector4 UpdateIconColor { get; }

    public Vector4 AmberIconBg { get; }

    public Vector4 AmberIconHover { get; }

    public Vector4 AmberIconActive { get; }

    public Vector4 AmberIconColor { get; }

    public Vector4 StandbyBadgeBg { get; }

    public Vector4 StandbyBadgeText { get; }

    public Vector4 StandbyPowerBg { get; }

    public Vector4 StandbyPowerHover { get; }

    public Vector4 StandbyPowerActive { get; }

    public Vector4 StandbyPowerBorder { get; }

    public Vector4 StandbyPowerIcon { get; }

    public Vector4 StandbyStrip { get; }

    public Vector4 DisabledPowerBg { get; }

    public Vector4 DisabledPowerHover { get; }

    public Vector4 DisabledPowerActive { get; }

    public Vector4 DisabledPowerBorder { get; }

    public Vector4 DisabledPowerIcon { get; }

    public Vector4 VersionMismatchText { get; }

    public Vector4 VersionMismatchUnderline { get; }

    public static UiTheme Current()
    {
        var colors = ImGui.GetStyle().Colors;
        var accent = colors[(int)ImGuiCol.PlotHistogram];
        if (accent.W < 0.25f)
        {
            accent = colors[(int)ImGuiCol.ButtonActive];
        }

        if (accent.W < 0.25f)
        {
            accent = new Vector4(0.35f, 0.58f, 0.86f, 1.0f);
        }

        var windowBg = colors[(int)ImGuiCol.WindowBg];
        var luminance = (0.299f * windowBg.X) + (0.587f * windowBg.Y) + (0.114f * windowBg.Z);
        var isLightTheme = luminance > 0.5f;
        var textPrimary = colors[(int)ImGuiCol.Text];
        if (textPrimary.W < 0.1f)
        {
            textPrimary = isLightTheme ? new Vector4(0.10f, 0.10f, 0.10f, 0.96f) : TextPrimary;
        }

        var textDisabled = colors[(int)ImGuiCol.TextDisabled];
        if (textDisabled.W < 0.1f)
        {
            textDisabled = isLightTheme ? new Vector4(0.0f, 0.0f, 0.0f, 0.45f) : TextSecondary;
        }

        return new UiTheme(accent with { W = 1.0f }, isLightTheme, textPrimary, textDisabled);
    }

    public static Vector4 BrightenForBadge(Vector4 color)
    {
        return new Vector4(
            MathF.Min(1.0f, color.X + ((1.0f - color.X) * 0.28f)),
            MathF.Min(1.0f, color.Y + ((1.0f - color.Y) * 0.28f)),
            MathF.Min(1.0f, color.Z + ((1.0f - color.Z) * 0.28f)),
            0.96f);
    }

    public static Vector2 MeasurePillBadge(string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 5f * scale;
        var padY = 1f * scale;
        var textSize = ImGui.CalcTextSize(text);
        return new Vector2(textSize.X + (padX * 2f), textSize.Y + (padY * 2f));
    }

    public static void DrawPillBadge(string text, Vector4 color, bool alignToFrameHeight = true)
    {
        DrawPillBadge(text, color with { W = 0.16f }, BrightenForBadge(color), alignToFrameHeight);
    }

    public Vector4 GetBadgeForeground(Vector4 color)
    {
        return this.IsLightTheme
            ? new Vector4(color.X * 0.76f, color.Y * 0.76f, color.Z * 0.76f, 0.96f)
            : BrightenForBadge(color);
    }

    public static void DrawPillBadge(string text, Vector4 color, UiTheme theme, bool alignToFrameHeight = true)
    {
        DrawPillBadge(text, color with { W = theme.IsLightTheme ? 0.15f : 0.16f }, theme.GetBadgeForeground(color), alignToFrameHeight);
    }

    public static void DrawPillBadge(string text, Vector4 bgColor, Vector4 fgColor, bool alignToFrameHeight = true)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 5f * scale;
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
        var bgU32 = ImGui.ColorConvertFloat4ToU32(bgColor with { W = bgColor.W * alpha });
        var fgU32 = ImGui.ColorConvertFloat4ToU32(fgColor with { W = fgColor.W * alpha });

        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(rectMin, rectMax, bgU32, rounding);

        var textPos = new Vector2(
            rectMin.X + padX,
            rectMin.Y + ((pillHeight - textSize.Y) * 0.5f));
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), textPos, fgU32, text);

        ImGui.Dummy(new Vector2(pillWidth, slotHeight));
    }

    public static void DrawThinProgressBar(float width, float fraction, Vector4 fillColor, Vector4? trackColor = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var barWidth = MathF.Max(16f * scale, width);
        var barHeight = 4.5f * scale;
        var rounding = 2.5f * scale;
        var clamped = Math.Clamp(fraction, 0f, 1f);
        var alpha = ImGui.GetStyle().Alpha;
        var resolvedTrack = trackColor ?? ProgressTrack;

        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + barWidth, min.Y + barHeight);
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(resolvedTrack with { W = resolvedTrack.W * alpha }), rounding);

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
            fillColor = theme.Accent with { W = active ? 0.32f : hovered ? 0.26f : 0.18f };
            borderColor = theme.Accent with { W = hovered ? 0.65f : 0.50f };
        }
        else
        {
            fillColor = active ? theme.CheckboxUncheckedActive : hovered ? theme.CheckboxUncheckedHover : theme.CheckboxUncheckedBg;
            borderColor = theme.CheckboxUncheckedBorder;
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
            1.0f * scale);

        if (value)
        {
            var checkColor = theme.GetBadgeForeground(theme.Accent);
            var checkU32 = ImGui.ColorConvertFloat4ToU32(checkColor with { W = checkColor.W * alpha });
            var p1 = new Vector2(boxMin.X + (boxSize * 0.22f), boxMin.Y + (boxSize * 0.52f));
            var p2 = new Vector2(boxMin.X + (boxSize * 0.42f), boxMin.Y + (boxSize * 0.72f));
            var p3 = new Vector2(boxMin.X + (boxSize * 0.78f), boxMin.Y + (boxSize * 0.30f));

            drawList.PathClear();
            drawList.PathLineTo(p1);
            drawList.PathLineTo(p2);
            drawList.PathLineTo(p3);
            drawList.PathStroke(checkU32, ImDrawFlags.None, MathF.Max(1.5f, 1.65f * scale));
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
                ImGui.GetColorU32(ImGuiCol.Text),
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
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(startX, lineY),
            new Vector2(endX, lineY),
            ImGui.ColorConvertFloat4ToU32(color),
            1.0f * scale);
        ImGui.Dummy(new Vector2(MathF.Max(1f, endX - startX), (pad * 2f) + (1.0f * scale)));
    }
}
