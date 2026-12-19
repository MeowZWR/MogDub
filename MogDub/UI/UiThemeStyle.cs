using System;
using Dalamud.Interface;

namespace MogDub.UI;

public enum UiThemeStyle
{
    Dalamud = 0,
    BuiltIn = 1,
    Lightless = 2,
}

internal static class UiThemeStyleExtensions
{
    public static readonly UiThemeStyle[] OrderedStyles =
    [
        UiThemeStyle.Dalamud,
        UiThemeStyle.BuiltIn,
        UiThemeStyle.Lightless,
    ];

    public static UiThemeStyle Normalize(this UiThemeStyle style)
        => Enum.IsDefined(style) ? style : UiThemeStyle.Dalamud;

    public static UiThemeStyle GetNext(this UiThemeStyle style)
        => style.Normalize() switch
        {
            UiThemeStyle.Dalamud => UiThemeStyle.BuiltIn,
            UiThemeStyle.BuiltIn => UiThemeStyle.Lightless,
            _ => UiThemeStyle.Dalamud,
        };

    public static string GetDisplayName(this UiThemeStyle style)
        => style.Normalize() switch
        {
            UiThemeStyle.Dalamud => "Dalamud主题",
            UiThemeStyle.BuiltIn => "内置主题",
            UiThemeStyle.Lightless => "Lightless",
            _ => "Dalamud主题",
        };

    public static FontAwesomeIcon GetIcon(this UiThemeStyle style)
        => style.Normalize() switch
        {
            UiThemeStyle.Dalamud => FontAwesomeIcon.Palette,
            UiThemeStyle.BuiltIn => FontAwesomeIcon.Moon,
            UiThemeStyle.Lightless => FontAwesomeIcon.WandMagicSparkles,
            _ => FontAwesomeIcon.Palette,
        };
}
