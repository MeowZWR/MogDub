using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace MogDub.UI;

internal sealed class UiTheme
{
    private static readonly Vector4 BuiltInAccentBase = FromHex(0x3BB89A);
    private static readonly Vector4 BuiltInAccentBright = FromHex(0x4ED2B2);

    private static readonly Vector4 LightlessAccentBase = new(0.678f, 0.541f, 0.961f, 1.0f);
    private static readonly Vector4 LightlessAccentHot = new(0.765f, 0.655f, 1.0f, 1.0f);

    public UiThemeStyle Style { get; init; }

    public bool IsLightTheme { get; init; }

    // Window & surfaces
    public Vector4 WindowBg { get; init; }

    public Vector4 ChildBg { get; init; }

    public Vector4 PopupBg { get; init; }

    public Vector4 TooltipBg { get; init; }

    public Vector4 CardCollapsedBg { get; init; }

    public Vector4 CardExpandedBg { get; init; }

    public Vector4 CardHeaderHoverBg { get; init; }

    public Vector4 ControlSurfaceBg { get; init; }

    public Vector4 ControlSurfaceHover { get; init; }

    public Vector4 ControlSurfaceActive { get; init; }

    public Vector4 GhostBtnBg { get; init; }

    // Borders & dividers
    public Vector4 HairlineBorder { get; init; }

    public Vector4 CardExpandedBorder { get; init; }

    public Vector4 ControlBorder { get; init; }

    public Vector4 ControlBorderHover { get; init; }

    public Vector4 DividerColor { get; init; }

    public Vector4 BarSeparatorColor { get; init; }

    public Vector4 VerticalGroupDivider { get; init; }

    // Typography
    public Vector4 TextPrimary { get; init; }

    public Vector4 TextSecondary { get; init; }

    public Vector4 TextMuted { get; init; }

    public Vector4 TextDisabled { get; init; }

    public Vector4 MetricHighlightText { get; init; }

    // Primary accent (enabled, online/dual-source, progress, active)
    public Vector4 Accent { get; init; }

    public Vector4 AccentText { get; init; }

    public Vector4 AccentSoftBg { get; init; }

    public Vector4 AccentSoftHover { get; init; }

    public Vector4 AccentSoftActive { get; init; }

    public Vector4 AccentSoftBorder { get; init; }

    // Tags, standby & dormant states
    public Vector4 TagBg { get; init; }

    public Vector4 TagText { get; init; }

    public Vector4 TagBorder { get; init; }

    public Vector4 StandbyStrip { get; init; }

    public Vector4 StandbyBg { get; init; }

    public Vector4 StandbyText { get; init; }

    public Vector4 StandbyBorder { get; init; }

    public Vector4 DormantStrip { get; init; }

    public Vector4 DormantPowerIcon { get; init; }

    public Vector4 PausedStatusDot { get; init; }

    public Vector4 PauseBannerBg { get; init; }

    public Vector4 PauseBannerBorder { get; init; }

    public Vector4 PauseBannerIcon { get; init; }

    public Vector4 PauseBannerText { get; init; }

    public Vector4 OverflowLineColor { get; init; }

    public Vector4 AtmosphereDotColor { get; init; }

    public Vector4 AtmosphereSparkColor { get; init; }

    public Vector4 AtmosphereTrailGlowColor { get; init; }

    public Vector4 AtmosphereTrailCoreColor { get; init; }

    // Semantic status colors
    public Vector4 WarningColor { get; init; }

    public Vector4 WarningSoftBg { get; init; }

    public Vector4 WarningSoftHover { get; init; }

    public Vector4 WarningSoftActive { get; init; }

    public Vector4 WarningText { get; init; }

    public Vector4 VersionMismatchText { get; init; }

    public Vector4 VersionMismatchUnderline { get; init; }

    public Vector4 DangerColor { get; init; }

    public Vector4 DangerText { get; init; }

    public Vector4 DangerSolidBg { get; init; }

    public Vector4 DangerSolidHover { get; init; }

    public Vector4 DangerSolidActive { get; init; }

    public Vector4 DangerSolidText { get; init; }

    public Vector4 RecordColor { get; init; }

    public Vector4 RecordSoftBg { get; init; }

    public Vector4 RecordSoftHover { get; init; }

    public Vector4 RecordSoftActive { get; init; }

    public Vector4 RecordBorder { get; init; }

    public Vector4 RecordDotIdle { get; init; }

    public Vector4 RecordDotIdleHover { get; init; }

    // Progress bar
    public Vector4 ProgressTrack { get; init; }

    public Vector4 ProgressFill { get; init; }

    // Top segmented mode switch
    public Vector4 SegmentTrackBg { get; init; }

    public Vector4 SegmentTrackBorder { get; init; }

    public Vector4 SegmentActiveBg { get; init; }

    public Vector4 SegmentActiveHover { get; init; }

    public Vector4 SegmentActiveBorder { get; init; }

    public Vector4 SegmentActiveText { get; init; }

    public Vector4 SegmentInactiveHover { get; init; }

    public Vector4 SegmentInactiveActive { get; init; }

    public Vector4 SegmentInactiveText { get; init; }

    // Global power toggle
    public Vector4 GlobalPowerOnBg { get; init; }

    public Vector4 GlobalPowerOnHover { get; init; }

    public Vector4 GlobalPowerOnActive { get; init; }

    public Vector4 GlobalPowerOnBorder { get; init; }

    public Vector4 GlobalPowerOnIcon { get; init; }

    public Vector4 GlobalPowerOnText { get; init; }

    public Vector4 GlobalPowerOffBg { get; init; }

    public Vector4 GlobalPowerOffHover { get; init; }

    public Vector4 GlobalPowerOffActive { get; init; }

    public Vector4 GlobalPowerOffBorder { get; init; }

    public Vector4 GlobalPowerOffText { get; init; }

    // Borderless card power icon button
    public Vector4 CardPowerHoverBg { get; init; }

    public Vector4 CardPowerActiveBg { get; init; }

    public Vector4 CardPowerActiveIcon { get; init; }

    public Vector4 CardPowerStandbyIcon { get; init; }

    public Vector4 CardPowerDisabledIcon { get; init; }

    // Header action icon buttons
    public Vector4 UpdateIconBg { get; init; }

    public Vector4 UpdateIconHover { get; init; }

    public Vector4 UpdateIconActive { get; init; }

    public Vector4 UpdateIconColor { get; init; }

    public Vector4 AlertIconBg { get; init; }

    public Vector4 AlertIconHover { get; init; }

    public Vector4 AlertIconActive { get; init; }

    public Vector4 AlertIconColor { get; init; }

    // Generic icons & chevrons
    public Vector4 IconDefault { get; init; }

    public Vector4 IconHover { get; init; }

    public Vector4 ChevronDefault { get; init; }

    public Vector4 ChevronHover { get; init; }

    // Styled checkboxes
    public Vector4 CheckboxUncheckedBg { get; init; }

    public Vector4 CheckboxUncheckedHover { get; init; }

    public Vector4 CheckboxUncheckedActive { get; init; }

    public Vector4 CheckboxUncheckedBorder { get; init; }

    public Vector4 CheckboxCheckedBg { get; init; }

    public Vector4 CheckboxCheckedHover { get; init; }

    public Vector4 CheckboxCheckedActive { get; init; }

    public Vector4 CheckboxCheckedBorder { get; init; }

    public Vector4 CheckboxCheckmark { get; init; }

    public static UiTheme Resolve(UiThemeStyle style)
        => style.Normalize() switch
        {
            UiThemeStyle.BuiltIn => CreateBuiltIn(),
            UiThemeStyle.Lightless => CreateLightless(),
            _ => CreateDalamud(),
        };

    public Vector4 GetThemeHighlightColor(UiThemeStyle targetStyle)
        => targetStyle.Normalize() switch
        {
            UiThemeStyle.BuiltIn => this.Style == UiThemeStyle.BuiltIn ? BuiltInAccentBright : BuiltInAccentBase,
            UiThemeStyle.Lightless => LightlessAccentHot,
            _ => this.AccentText,
        };

    public static Vector4 WithAlpha(Vector4 color, float alpha)
        => new(color.X, color.Y, color.Z, alpha);

    public static Vector4 FromHex(uint rgb, float alpha = 1.0f)
        => new(
            ((rgb >> 16) & 0xFF) / 255f,
            ((rgb >> 8) & 0xFF) / 255f,
            (rgb & 0xFF) / 255f,
            alpha);

    private static UiTheme CreateDalamud()
    {
        var style = ImGui.GetStyle();
        var colors = style.Colors;
        var windowBg = colors[(int)ImGuiCol.WindowBg];
        var luminance = GetLuminance(windowBg);
        var isLight = luminance > 0.50f;

        var fallbackBackdrop = isLight
            ? new Vector4(0.92f, 0.92f, 0.94f, 1.0f)
            : new Vector4(0.10f, 0.10f, 0.12f, 1.0f);
        var baseSurface = CompositeOver(windowBg, fallbackBackdrop);

        var accent = ExtractDalamudAccent(style, isLight);

        // Subtle luminance steps over the user's WindowBg without heavy nested boxes
        var cardCollapsedBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.028f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.032f);
        var cardExpandedBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.056f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.062f);
        var cardHeaderHoverBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.042f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.046f);

        var cardSurface = CompositeOver(cardCollapsedBg, baseSurface);

        var textPrimary = colors[(int)ImGuiCol.Text];
        if (textPrimary.W < 0.15f)
        {
            textPrimary = isLight ? new Vector4(0.11f, 0.12f, 0.14f, 0.96f) : new Vector4(0.93f, 0.94f, 0.96f, 0.96f);
        }

        textPrimary = EnsureContrast(textPrimary, cardSurface, minContrast: 5.5f, preferDarker: isLight);

        var rawDisabled = colors[(int)ImGuiCol.TextDisabled];
        var rawTextSecondary = rawDisabled.W >= 0.25f
            ? rawDisabled with { W = Math.Clamp(rawDisabled.W * (isLight ? 1.15f : 1.08f), 0.58f, 0.84f) }
            : isLight
                ? new Vector4(0.18f, 0.20f, 0.24f, 0.68f)
                : new Vector4(textPrimary.X, textPrimary.Y, textPrimary.Z, 0.64f);
        var textSecondary = EnsureContrast(rawTextSecondary, cardSurface, minContrast: 4.2f, preferDarker: isLight);

        var rawTextMuted = new Vector4(textPrimary.X, textPrimary.Y, textPrimary.Z, 0.48f);
        var textMuted = EnsureContrast(rawTextMuted, cardSurface, minContrast: 3.0f, preferDarker: isLight);

        var textDisabled = rawDisabled.W >= 0.15f
            ? EnsureContrast(rawDisabled, cardSurface, minContrast: 2.8f, preferDarker: isLight)
            : textMuted;

        var accentText = EnsureContrast(
            isLight ? DarkenForLightBg(accent) : BrightenForDarkBg(accent),
            cardSurface,
            minContrast: 4.5f,
            preferDarker: isLight);

        var popupBg = colors[(int)ImGuiCol.PopupBg];
        var childBg = colors[(int)ImGuiCol.ChildBg];

        var controlBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.045f)
            : new Vector4(0.0f, 0.0f, 0.0f, 0.22f);
        var controlHover = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.095f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.095f);
        var controlActive = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.145f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.145f);

        var hairlineBorder = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.11f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.075f);
        var expandedBorder = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.16f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.11f);
        var controlBorder = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.13f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.085f);
        var controlBorderHover = WithAlpha(accent, isLight ? 0.42f : 0.40f);
        var divider = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.085f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.065f);

        var warningBase = isLight ? FromHex(0xB87314) : FromHex(0xE0A23B);
        var warningText = EnsureContrast(
            isLight ? FromHex(0x9C5E0A) : FromHex(0xE8B254),
            cardSurface,
            minContrast: 4.5f,
            preferDarker: isLight);

        var dangerBase = isLight ? FromHex(0xC23B36) : FromHex(0xDC5652);
        var dangerText = EnsureContrast(
            isLight ? FromHex(0xB22E2A) : FromHex(0xEA6B66),
            cardSurface,
            minContrast: 4.5f,
            preferDarker: isLight);

        var tagBg = WithAlpha(accent, 0.11f);
        var tagBorder = Vector4.Zero;
        var tagSurface = CompositeOver(tagBg, cardSurface);
        var rawTagText = MixColors(accent, textMuted, weightA: 0.45f, alpha: 0.88f);
        var tagText = EnsureContrast(rawTagText, tagSurface, minContrast: 3.8f, preferDarker: isLight);

        var standbyBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.065f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.060f);
        var standbyBorder = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.09f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.07f);
        var standbySurface = CompositeOver(standbyBg, cardSurface);
        var standbyText = EnsureContrast(textMuted, standbySurface, minContrast: 3.6f, preferDarker: isLight);

        var pauseBannerBg = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.045f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.045f);
        var pauseBannerBorder = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.13f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.10f);
        var pauseBannerSurface = CompositeOver(pauseBannerBg, baseSurface);
        var pauseBannerText = EnsureContrast(textSecondary, pauseBannerSurface, minContrast: 4.5f, preferDarker: isLight);
        var pauseBannerIcon = EnsureContrast(warningText, pauseBannerSurface, minContrast: 4.0f, preferDarker: isLight);

        var dormantMuted = isLight
            ? new Vector4(0.0f, 0.0f, 0.0f, 0.28f)
            : new Vector4(1.0f, 1.0f, 1.0f, 0.26f);

        var overflowLineColor = WithAlpha(accent, 0.45f);

        return new UiTheme
        {
            Style = UiThemeStyle.Dalamud,
            IsLightTheme = isLight,
            WindowBg = windowBg,
            ChildBg = childBg,
            PopupBg = popupBg,
            TooltipBg = popupBg,
            CardCollapsedBg = cardCollapsedBg,
            CardExpandedBg = cardExpandedBg,
            CardHeaderHoverBg = cardHeaderHoverBg,
            ControlSurfaceBg = controlBg,
            ControlSurfaceHover = controlHover,
            ControlSurfaceActive = controlActive,
            GhostBtnBg = Vector4.Zero,

            HairlineBorder = hairlineBorder,
            CardExpandedBorder = expandedBorder,
            ControlBorder = controlBorder,
            ControlBorderHover = controlBorderHover,
            DividerColor = divider,
            BarSeparatorColor = hairlineBorder,
            VerticalGroupDivider = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.13f) : new Vector4(1.0f, 1.0f, 1.0f, 0.10f),

            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            TextMuted = textMuted,
            TextDisabled = textDisabled,
            MetricHighlightText = textPrimary,

            Accent = accent,
            AccentText = accentText,
            AccentSoftBg = WithAlpha(accent, isLight ? 0.12f : 0.11f),
            AccentSoftHover = WithAlpha(accent, isLight ? 0.19f : 0.18f),
            AccentSoftActive = WithAlpha(accent, isLight ? 0.25f : 0.24f),
            AccentSoftBorder = WithAlpha(accent, isLight ? 0.34f : 0.30f),

            TagBg = tagBg,
            TagText = tagText,
            TagBorder = tagBorder,

            StandbyStrip = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.24f) : new Vector4(1.0f, 1.0f, 1.0f, 0.22f),
            StandbyBg = standbyBg,
            StandbyText = standbyText,
            StandbyBorder = standbyBorder,

            DormantStrip = dormantMuted,
            DormantPowerIcon = textMuted,
            PausedStatusDot = dormantMuted,

            PauseBannerBg = pauseBannerBg,
            PauseBannerBorder = pauseBannerBorder,
            PauseBannerIcon = pauseBannerIcon,
            PauseBannerText = pauseBannerText,

            OverflowLineColor = overflowLineColor,

            AtmosphereDotColor = Vector4.Zero,
            AtmosphereSparkColor = Vector4.Zero,
            AtmosphereTrailGlowColor = Vector4.Zero,
            AtmosphereTrailCoreColor = Vector4.Zero,

            WarningColor = warningBase,
            WarningSoftBg = WithAlpha(warningBase, isLight ? 0.13f : 0.14f),
            WarningSoftHover = WithAlpha(warningBase, isLight ? 0.22f : 0.22f),
            WarningSoftActive = WithAlpha(warningBase, isLight ? 0.28f : 0.28f),
            WarningText = warningText,
            VersionMismatchText = warningText,
            VersionMismatchUnderline = WithAlpha(warningText, 0.50f),

            DangerColor = dangerBase,
            DangerText = dangerText,
            DangerSolidBg = WithAlpha(dangerBase, 0.88f),
            DangerSolidHover = WithAlpha(dangerBase, 1.0f),
            DangerSolidActive = WithAlpha(DarkenForLightBg(dangerBase), 1.0f),
            DangerSolidText = new Vector4(1.0f, 1.0f, 1.0f, 0.96f),

            RecordColor = dangerBase,
            RecordSoftBg = WithAlpha(dangerBase, isLight ? 0.14f : 0.18f),
            RecordSoftHover = WithAlpha(dangerBase, isLight ? 0.22f : 0.26f),
            RecordSoftActive = WithAlpha(dangerBase, isLight ? 0.28f : 0.34f),
            RecordBorder = WithAlpha(dangerBase, 0.50f),
            RecordDotIdle = textMuted,
            RecordDotIdleHover = textSecondary,

            ProgressTrack = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.10f) : new Vector4(1.0f, 1.0f, 1.0f, 0.08f),
            ProgressFill = accent,

            SegmentTrackBg = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.055f) : new Vector4(0.0f, 0.0f, 0.0f, 0.24f),
            SegmentTrackBorder = hairlineBorder,
            SegmentActiveBg = WithAlpha(accent, isLight ? 0.15f : 0.16f),
            SegmentActiveHover = WithAlpha(accent, isLight ? 0.21f : 0.22f),
            SegmentActiveBorder = WithAlpha(accent, isLight ? 0.36f : 0.34f),
            SegmentActiveText = textPrimary,
            SegmentInactiveHover = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.05f) : new Vector4(1.0f, 1.0f, 1.0f, 0.06f),
            SegmentInactiveActive = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.09f) : new Vector4(1.0f, 1.0f, 1.0f, 0.10f),
            SegmentInactiveText = textSecondary,

            GlobalPowerOnBg = WithAlpha(accent, isLight ? 0.13f : 0.12f),
            GlobalPowerOnHover = WithAlpha(accent, isLight ? 0.20f : 0.19f),
            GlobalPowerOnActive = WithAlpha(accent, isLight ? 0.26f : 0.25f),
            GlobalPowerOnBorder = WithAlpha(accent, isLight ? 0.36f : 0.32f),
            GlobalPowerOnIcon = accentText,
            GlobalPowerOnText = textPrimary,

            GlobalPowerOffBg = controlBg,
            GlobalPowerOffHover = controlHover,
            GlobalPowerOffActive = controlActive,
            GlobalPowerOffBorder = controlBorder,
            GlobalPowerOffText = textSecondary,

            CardPowerHoverBg = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.075f) : new Vector4(1.0f, 1.0f, 1.0f, 0.085f),
            CardPowerActiveBg = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.125f) : new Vector4(1.0f, 1.0f, 1.0f, 0.14f),
            CardPowerActiveIcon = accentText,
            CardPowerStandbyIcon = textSecondary,
            CardPowerDisabledIcon = textMuted,

            UpdateIconBg = WithAlpha(accent, isLight ? 0.12f : 0.13f),
            UpdateIconHover = WithAlpha(accent, isLight ? 0.20f : 0.21f),
            UpdateIconActive = WithAlpha(accent, isLight ? 0.26f : 0.28f),
            UpdateIconColor = accentText,

            AlertIconBg = WithAlpha(warningBase, isLight ? 0.14f : 0.15f),
            AlertIconHover = WithAlpha(warningBase, isLight ? 0.22f : 0.24f),
            AlertIconActive = WithAlpha(warningBase, isLight ? 0.30f : 0.32f),
            AlertIconColor = warningText,

            IconDefault = isLight ? new Vector4(textPrimary.X, textPrimary.Y, textPrimary.Z, 0.68f) : new Vector4(textPrimary.X, textPrimary.Y, textPrimary.Z, 0.70f),
            IconHover = textPrimary,
            ChevronDefault = textMuted,
            ChevronHover = textPrimary,

            CheckboxUncheckedBg = controlBg,
            CheckboxUncheckedHover = controlHover,
            CheckboxUncheckedActive = controlActive,
            CheckboxUncheckedBorder = isLight ? new Vector4(0.0f, 0.0f, 0.0f, 0.24f) : new Vector4(1.0f, 1.0f, 1.0f, 0.20f),
            CheckboxCheckedBg = WithAlpha(accent, isLight ? 0.16f : 0.16f),
            CheckboxCheckedHover = WithAlpha(accent, isLight ? 0.24f : 0.24f),
            CheckboxCheckedActive = WithAlpha(accent, isLight ? 0.30f : 0.30f),
            CheckboxCheckedBorder = WithAlpha(accent, isLight ? 0.48f : 0.46f),
            CheckboxCheckmark = accentText,
        };
    }

    private static UiTheme CreateBuiltIn()
    {
        var windowBg = FromHex(0x0E1012, 0.96f);
        var cardCollapsed = FromHex(0x16181B, 1.0f);
        var cardExpanded = FromHex(0x1C1F23, 1.0f);
        var controlSurface = FromHex(0x131619, 1.0f);
        var controlHover = FromHex(0x22262B, 1.0f);
        var controlActive = FromHex(0x282D33, 1.0f);
        var popupBg = FromHex(0x14171B, 0.98f);

        var hairline = new Vector4(1.0f, 1.0f, 1.0f, 0.07f);
        var expandedBorder = new Vector4(1.0f, 1.0f, 1.0f, 0.105f);
        var controlBorder = new Vector4(1.0f, 1.0f, 1.0f, 0.08f);
        var divider = new Vector4(1.0f, 1.0f, 1.0f, 0.06f);

        var textPrimary = FromHex(0xE8EAED, 1.0f);
        var textSecondary = FromHex(0x7A818A, 1.0f);
        var textMuted = FromHex(0x5B626B, 1.0f);

        var accent = BuiltInAccentBase;
        var accentText = BuiltInAccentBright;

        var warningBase = FromHex(0xD99B38, 1.0f);
        var warningText = FromHex(0xE5AD52, 1.0f);
        var dangerBase = FromHex(0xD45550, 1.0f);
        var dangerText = FromHex(0xE66D68, 1.0f);

        return new UiTheme
        {
            Style = UiThemeStyle.BuiltIn,
            IsLightTheme = false,
            WindowBg = windowBg,
            ChildBg = Vector4.Zero,
            PopupBg = popupBg,
            TooltipBg = popupBg,
            CardCollapsedBg = cardCollapsed,
            CardExpandedBg = cardExpanded,
            CardHeaderHoverBg = new Vector4(1.0f, 1.0f, 1.0f, 0.032f),
            ControlSurfaceBg = controlSurface,
            ControlSurfaceHover = controlHover,
            ControlSurfaceActive = controlActive,
            GhostBtnBg = Vector4.Zero,

            HairlineBorder = hairline,
            CardExpandedBorder = expandedBorder,
            ControlBorder = controlBorder,
            ControlBorderHover = WithAlpha(accent, 0.36f),
            DividerColor = divider,
            BarSeparatorColor = hairline,
            VerticalGroupDivider = new Vector4(1.0f, 1.0f, 1.0f, 0.09f),

            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            TextMuted = textMuted,
            TextDisabled = textMuted,
            MetricHighlightText = textPrimary,

            Accent = accent,
            AccentText = accentText,
            AccentSoftBg = WithAlpha(accent, 0.11f),
            AccentSoftHover = WithAlpha(accent, 0.18f),
            AccentSoftActive = WithAlpha(accent, 0.24f),
            AccentSoftBorder = WithAlpha(accent, 0.30f),

            TagBg = WithAlpha(accent, 0.10f),
            TagText = MixColors(accent, textMuted, weightA: 0.45f, alpha: 0.88f),
            TagBorder = Vector4.Zero,

            StandbyStrip = FromHex(0x4E555E, 0.85f),
            StandbyBg = new Vector4(1.0f, 1.0f, 1.0f, 0.055f),
            StandbyText = FromHex(0x6E7580, 1.0f),
            StandbyBorder = new Vector4(1.0f, 1.0f, 1.0f, 0.065f),

            DormantStrip = FromHex(0x525A63, 0.78f),
            DormantPowerIcon = FromHex(0x6A727C, 1.0f),
            PausedStatusDot = FromHex(0x68707A, 0.90f),

            PauseBannerBg = new Vector4(1.0f, 1.0f, 1.0f, 0.035f),
            PauseBannerBorder = new Vector4(1.0f, 1.0f, 1.0f, 0.09f),
            PauseBannerIcon = warningText,
            PauseBannerText = FromHex(0xB4BAC2, 1.0f),

            OverflowLineColor = WithAlpha(accent, 0.45f),

            AtmosphereDotColor = Vector4.Zero,
            AtmosphereSparkColor = Vector4.Zero,
            AtmosphereTrailGlowColor = Vector4.Zero,
            AtmosphereTrailCoreColor = Vector4.Zero,

            WarningColor = warningBase,
            WarningSoftBg = WithAlpha(warningBase, 0.13f),
            WarningSoftHover = WithAlpha(warningBase, 0.22f),
            WarningSoftActive = WithAlpha(warningBase, 0.28f),
            WarningText = warningText,
            VersionMismatchText = warningText,
            VersionMismatchUnderline = WithAlpha(warningText, 0.48f),

            DangerColor = dangerBase,
            DangerText = dangerText,
            DangerSolidBg = WithAlpha(dangerBase, 0.86f),
            DangerSolidHover = WithAlpha(dangerBase, 1.0f),
            DangerSolidActive = FromHex(0xB4413C, 1.0f),
            DangerSolidText = textPrimary,

            RecordColor = dangerBase,
            RecordSoftBg = WithAlpha(dangerBase, 0.16f),
            RecordSoftHover = WithAlpha(dangerBase, 0.24f),
            RecordSoftActive = WithAlpha(dangerBase, 0.32f),
            RecordBorder = WithAlpha(dangerBase, 0.50f),
            RecordDotIdle = textMuted,
            RecordDotIdleHover = textSecondary,

            ProgressTrack = new Vector4(1.0f, 1.0f, 1.0f, 0.075f),
            ProgressFill = accent,

            SegmentTrackBg = FromHex(0x131518, 1.0f),
            SegmentTrackBorder = hairline,
            SegmentActiveBg = FromHex(0x21262B, 1.0f),
            SegmentActiveHover = FromHex(0x272D33, 1.0f),
            SegmentActiveBorder = WithAlpha(accent, 0.34f),
            SegmentActiveText = textPrimary,
            SegmentInactiveHover = new Vector4(1.0f, 1.0f, 1.0f, 0.05f),
            SegmentInactiveActive = new Vector4(1.0f, 1.0f, 1.0f, 0.09f),
            SegmentInactiveText = textSecondary,

            GlobalPowerOnBg = WithAlpha(accent, 0.11f),
            GlobalPowerOnHover = WithAlpha(accent, 0.18f),
            GlobalPowerOnActive = WithAlpha(accent, 0.24f),
            GlobalPowerOnBorder = WithAlpha(accent, 0.32f),
            GlobalPowerOnIcon = accentText,
            GlobalPowerOnText = textPrimary,

            GlobalPowerOffBg = controlSurface,
            GlobalPowerOffHover = controlHover,
            GlobalPowerOffActive = controlActive,
            GlobalPowerOffBorder = controlBorder,
            GlobalPowerOffText = textSecondary,

            CardPowerHoverBg = new Vector4(1.0f, 1.0f, 1.0f, 0.075f),
            CardPowerActiveBg = new Vector4(1.0f, 1.0f, 1.0f, 0.13f),
            CardPowerActiveIcon = accentText,
            CardPowerStandbyIcon = textSecondary,
            CardPowerDisabledIcon = textMuted,

            UpdateIconBg = WithAlpha(accent, 0.12f),
            UpdateIconHover = WithAlpha(accent, 0.20f),
            UpdateIconActive = WithAlpha(accent, 0.28f),
            UpdateIconColor = accentText,

            AlertIconBg = WithAlpha(warningBase, 0.14f),
            AlertIconHover = WithAlpha(warningBase, 0.23f),
            AlertIconActive = WithAlpha(warningBase, 0.31f),
            AlertIconColor = warningText,

            IconDefault = FromHex(0x9AA1AB, 1.0f),
            IconHover = textPrimary,
            ChevronDefault = textMuted,
            ChevronHover = textPrimary,

            CheckboxUncheckedBg = controlSurface,
            CheckboxUncheckedHover = controlHover,
            CheckboxUncheckedActive = controlActive,
            CheckboxUncheckedBorder = new Vector4(1.0f, 1.0f, 1.0f, 0.16f),
            CheckboxCheckedBg = WithAlpha(accent, 0.15f),
            CheckboxCheckedHover = WithAlpha(accent, 0.22f),
            CheckboxCheckedActive = WithAlpha(accent, 0.28f),
            CheckboxCheckedBorder = WithAlpha(accent, 0.48f),
            CheckboxCheckmark = accentText,
        };
    }

    private static UiTheme CreateLightless()
    {
        var voidBg = new Vector4(0.067f, 0.047f, 0.102f, 0.94f);
        var cardCollapsed = new Vector4(0.102f, 0.075f, 0.153f, 0.78f);
        var cardExpanded = new Vector4(0.137f, 0.100f, 0.204f, 0.88f);
        var controlSurface = new Vector4(0.095f, 0.068f, 0.145f, 0.90f);
        var controlHover = new Vector4(0.165f, 0.122f, 0.245f, 0.96f);
        var controlActive = new Vector4(0.215f, 0.158f, 0.320f, 0.98f);
        var popupBg = new Vector4(0.090f, 0.070f, 0.130f, 0.98f);

        var accent = LightlessAccentBase;
        var accentHot = LightlessAccentHot;
        var hairline = WithAlpha(accent, 0.18f);
        var expandedBorder = WithAlpha(accent, 0.34f);
        var controlBorder = WithAlpha(accent, 0.22f);
        var divider = WithAlpha(accent, 0.16f);

        var textPrimary = FromHex(0xF0ECFA, 1.0f);
        var textSecondary = FromHex(0x9E95B8, 1.0f);
        var textMuted = FromHex(0x766D90, 1.0f);

        var warningBase = FromHex(0xE8AE48, 1.0f);
        var warningText = FromHex(0xF2BE63, 1.0f);
        var dangerBase = FromHex(0xE05A66, 1.0f);
        var dangerText = FromHex(0xF07580, 1.0f);

        return new UiTheme
        {
            Style = UiThemeStyle.Lightless,
            IsLightTheme = false,
            WindowBg = voidBg,
            ChildBg = Vector4.Zero,
            PopupBg = popupBg,
            TooltipBg = popupBg,
            CardCollapsedBg = cardCollapsed,
            CardExpandedBg = cardExpanded,
            CardHeaderHoverBg = WithAlpha(accent, 0.08f),
            ControlSurfaceBg = controlSurface,
            ControlSurfaceHover = controlHover,
            ControlSurfaceActive = controlActive,
            GhostBtnBg = Vector4.Zero,

            HairlineBorder = hairline,
            CardExpandedBorder = expandedBorder,
            ControlBorder = controlBorder,
            ControlBorderHover = WithAlpha(accentHot, 0.54f),
            DividerColor = divider,
            BarSeparatorColor = WithAlpha(accent, 0.24f),
            VerticalGroupDivider = WithAlpha(accent, 0.24f),

            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            TextMuted = textMuted,
            TextDisabled = textMuted,
            MetricHighlightText = textPrimary,

            Accent = accent,
            AccentText = accentHot,
            AccentSoftBg = WithAlpha(accent, 0.13f),
            AccentSoftHover = WithAlpha(accent, 0.21f),
            AccentSoftActive = WithAlpha(accent, 0.28f),
            AccentSoftBorder = WithAlpha(accent, 0.38f),

            TagBg = WithAlpha(accent, 0.10f),
            TagText = MixColors(accent, textMuted, weightA: 0.45f, alpha: 0.88f),
            TagBorder = Vector4.Zero,

            StandbyStrip = new Vector4(0.55f, 0.50f, 0.68f, 0.65f),
            StandbyBg = new Vector4(0.76f, 0.72f, 0.88f, 0.075f),
            StandbyText = textMuted,
            StandbyBorder = new Vector4(0.76f, 0.72f, 0.88f, 0.11f),

            DormantStrip = new Vector4(0.55f, 0.50f, 0.68f, 0.60f),
            DormantPowerIcon = textMuted,
            PausedStatusDot = new Vector4(0.60f, 0.55f, 0.74f, 0.80f),

            PauseBannerBg = new Vector4(0.118f, 0.086f, 0.176f, 0.82f),
            PauseBannerBorder = WithAlpha(accent, 0.24f),
            PauseBannerIcon = warningText,
            PauseBannerText = FromHex(0xC6BEDC, 1.0f),

            OverflowLineColor = WithAlpha(accent, 0.45f),

            AtmosphereDotColor = new Vector4(0.72f, 0.62f, 0.95f, 0.13f),
            AtmosphereSparkColor = new Vector4(0.92f, 0.90f, 1.0f, 1.0f),
            AtmosphereTrailGlowColor = new Vector4(0.40f, 0.80f, 1.0f, 0.32f),
            AtmosphereTrailCoreColor = new Vector4(0.75f, 0.92f, 1.0f, 0.92f),

            WarningColor = warningBase,
            WarningSoftBg = WithAlpha(warningBase, 0.14f),
            WarningSoftHover = WithAlpha(warningBase, 0.24f),
            WarningSoftActive = WithAlpha(warningBase, 0.30f),
            WarningText = warningText,
            VersionMismatchText = warningText,
            VersionMismatchUnderline = WithAlpha(warningText, 0.50f),

            DangerColor = dangerBase,
            DangerText = dangerText,
            DangerSolidBg = WithAlpha(dangerBase, 0.88f),
            DangerSolidHover = WithAlpha(dangerBase, 1.0f),
            DangerSolidActive = FromHex(0xBF424E, 1.0f),
            DangerSolidText = textPrimary,

            RecordColor = dangerBase,
            RecordSoftBg = WithAlpha(dangerBase, 0.18f),
            RecordSoftHover = WithAlpha(dangerBase, 0.28f),
            RecordSoftActive = WithAlpha(dangerBase, 0.36f),
            RecordBorder = WithAlpha(dangerBase, 0.55f),
            RecordDotIdle = textMuted,
            RecordDotIdleHover = textSecondary,

            ProgressTrack = WithAlpha(accent, 0.14f),
            ProgressFill = accent,

            SegmentTrackBg = new Vector4(0.055f, 0.039f, 0.086f, 0.82f),
            SegmentTrackBorder = hairline,
            SegmentActiveBg = WithAlpha(accent, 0.18f),
            SegmentActiveHover = WithAlpha(accent, 0.25f),
            SegmentActiveBorder = WithAlpha(accentHot, 0.46f),
            SegmentActiveText = textPrimary,
            SegmentInactiveHover = WithAlpha(accent, 0.08f),
            SegmentInactiveActive = WithAlpha(accent, 0.14f),
            SegmentInactiveText = textSecondary,

            GlobalPowerOnBg = WithAlpha(accent, 0.14f),
            GlobalPowerOnHover = WithAlpha(accent, 0.22f),
            GlobalPowerOnActive = WithAlpha(accent, 0.29f),
            GlobalPowerOnBorder = WithAlpha(accentHot, 0.42f),
            GlobalPowerOnIcon = accentHot,
            GlobalPowerOnText = textPrimary,

            GlobalPowerOffBg = controlSurface,
            GlobalPowerOffHover = controlHover,
            GlobalPowerOffActive = controlActive,
            GlobalPowerOffBorder = controlBorder,
            GlobalPowerOffText = textSecondary,

            CardPowerHoverBg = WithAlpha(accent, 0.14f),
            CardPowerActiveBg = WithAlpha(accent, 0.22f),
            CardPowerActiveIcon = accentHot,
            CardPowerStandbyIcon = textSecondary,
            CardPowerDisabledIcon = textMuted,

            UpdateIconBg = WithAlpha(accent, 0.15f),
            UpdateIconHover = WithAlpha(accent, 0.24f),
            UpdateIconActive = WithAlpha(accent, 0.32f),
            UpdateIconColor = accentHot,

            AlertIconBg = WithAlpha(warningBase, 0.15f),
            AlertIconHover = WithAlpha(warningBase, 0.25f),
            AlertIconActive = WithAlpha(warningBase, 0.33f),
            AlertIconColor = warningText,

            IconDefault = FromHex(0xB4ABC9, 1.0f),
            IconHover = textPrimary,
            ChevronDefault = textMuted,
            ChevronHover = accentHot,

            CheckboxUncheckedBg = controlSurface,
            CheckboxUncheckedHover = controlHover,
            CheckboxUncheckedActive = controlActive,
            CheckboxUncheckedBorder = WithAlpha(accent, 0.30f),
            CheckboxCheckedBg = WithAlpha(accent, 0.18f),
            CheckboxCheckedHover = WithAlpha(accent, 0.26f),
            CheckboxCheckedActive = WithAlpha(accent, 0.34f),
            CheckboxCheckedBorder = WithAlpha(accentHot, 0.56f),
            CheckboxCheckmark = accentHot,
        };
    }

    private static Vector4 ExtractDalamudAccent(ImGuiStylePtr style, bool isLightTheme)
    {
        var styleColors = style.Colors;
        // Prefer actual interactive accent / button / checkmark colors from the active Dalamud theme.
        ReadOnlySpan<ImGuiCol> candidates =
        [
            ImGuiCol.CheckMark,
            ImGuiCol.SliderGrabActive,
            ImGuiCol.ButtonActive,
            ImGuiCol.ButtonHovered,
            ImGuiCol.HeaderActive,
            ImGuiCol.PlotHistogram,
        ];

        Vector4? fallbackReadable = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            var col = styleColors[(int)candidates[i]];
            if (col.W < 0.35f)
            {
                continue;
            }

            var opaque = col with { W = 1.0f };
            var max = MathF.Max(opaque.X, MathF.Max(opaque.Y, opaque.Z));
            var min = MathF.Min(opaque.X, MathF.Min(opaque.Y, opaque.Z));
            var sat = max > 0.001f ? (max - min) / max : 0f;
            var lum = GetLuminance(opaque);

            if (sat >= 0.20f && lum is >= 0.16f and <= 0.88f)
            {
                return opaque;
            }

            if (fallbackReadable is null && (isLightTheme ? lum <= 0.72f : lum >= 0.28f))
            {
                fallbackReadable = opaque;
            }
        }

        return fallbackReadable ?? (isLightTheme ? FromHex(0x2F6DB3) : FromHex(0x5288C8));
    }

    private static Vector4 MixColors(Vector4 a, Vector4 b, float weightA, float alpha)
    {
        var wa = Math.Clamp(weightA, 0f, 1f);
        var wb = 1f - wa;
        return new Vector4(
            Math.Clamp((a.X * wa) + (b.X * wb), 0f, 1f),
            Math.Clamp((a.Y * wa) + (b.Y * wb), 0f, 1f),
            Math.Clamp((a.Z * wa) + (b.Z * wb), 0f, 1f),
            Math.Clamp(alpha, 0f, 1f));
    }

    private static float GetLuminance(Vector4 color)
        => (0.299f * color.X) + (0.587f * color.Y) + (0.114f * color.Z);

    private static float LinearizeChannel(float c)
    {
        var clamped = Math.Clamp(c, 0f, 1f);
        return clamped <= 0.03928f
            ? clamped / 12.92f
            : MathF.Pow((clamped + 0.055f) / 1.055f, 2.4f);
    }

    private static float GetRelativeLuminance(Vector4 color)
        => (0.2126f * LinearizeChannel(color.X))
         + (0.7152f * LinearizeChannel(color.Y))
         + (0.0722f * LinearizeChannel(color.Z));

    private static Vector4 CompositeOver(Vector4 fg, Vector4 bg)
    {
        var a = Math.Clamp(fg.W, 0f, 1f);
        var invA = 1f - a;
        return new Vector4(
            (fg.X * a) + (bg.X * invA),
            (fg.Y * a) + (bg.Y * invA),
            (fg.Z * a) + (bg.Z * invA),
            1.0f);
    }

    private static float GetContrastRatio(Vector4 fg, Vector4 bg)
    {
        var blended = CompositeOver(fg, bg);
        var l1 = GetRelativeLuminance(blended);
        var l2 = GetRelativeLuminance(bg);
        var lighter = MathF.Max(l1, l2);
        var darker = MathF.Min(l1, l2);
        return (lighter + 0.05f) / (darker + 0.05f);
    }

    private static Vector4 EnsureContrast(Vector4 fg, Vector4 bg, float minContrast, bool preferDarker)
    {
        if (GetContrastRatio(fg, bg) >= minContrast)
        {
            return fg;
        }

        var primaryAdjusted = AdjustTowardTarget(fg, bg, minContrast, preferDarker);
        if (GetContrastRatio(primaryAdjusted, bg) >= minContrast)
        {
            return primaryAdjusted;
        }

        var oppositeAdjusted = AdjustTowardTarget(fg, bg, minContrast, !preferDarker);
        return GetContrastRatio(oppositeAdjusted, bg) > GetContrastRatio(primaryAdjusted, bg)
            ? oppositeAdjusted
            : primaryAdjusted;
    }

    private static Vector4 AdjustTowardTarget(Vector4 fg, Vector4 bg, float minContrast, bool darken)
    {
        var target = darken ? new Vector4(0.05f, 0.05f, 0.07f, 1.0f) : new Vector4(0.96f, 0.96f, 0.98f, 1.0f);
        var current = fg;
        for (var step = 0; step < 14; step++)
        {
            current = new Vector4(
                current.X + ((target.X - current.X) * 0.16f),
                current.Y + ((target.Y - current.Y) * 0.16f),
                current.Z + ((target.Z - current.Z) * 0.16f),
                MathF.Min(0.98f, current.W + ((0.98f - current.W) * 0.18f)));
            if (GetContrastRatio(current, bg) >= minContrast)
            {
                return current;
            }
        }

        return current;
    }

    private static Vector4 BrightenForDarkBg(Vector4 color)
        => new(
            MathF.Min(1.0f, color.X + ((1.0f - color.X) * 0.24f)),
            MathF.Min(1.0f, color.Y + ((1.0f - color.Y) * 0.24f)),
            MathF.Min(1.0f, color.Z + ((1.0f - color.Z) * 0.24f)),
            0.96f);

    private static Vector4 DarkenForLightBg(Vector4 color)
        => new(
            color.X * 0.76f,
            color.Y * 0.76f,
            color.Z * 0.76f,
            0.96f);
}
