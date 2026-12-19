using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace MogDub.UI;

internal struct UiThemeScope
{
    private int pushedColorCount;
    private int pushedVarCount;

    public static UiThemeScope Push(UiThemeStyle style)
    {
        var scope = default(UiThemeScope);
        var normalized = style.Normalize();
        if (normalized == UiThemeStyle.Dalamud)
        {
            return scope;
        }

        var scale = ImGuiHelpers.GlobalScale;
        if (normalized == UiThemeStyle.BuiltIn)
        {
            scope.PushBuiltIn(scale);
        }
        else if (normalized == UiThemeStyle.Lightless)
        {
            scope.PushLightless(scale);
        }

        return scope;
    }

    public void Pop()
    {
        if (this.pushedVarCount > 0)
        {
            ImGui.PopStyleVar(this.pushedVarCount);
            this.pushedVarCount = 0;
        }

        if (this.pushedColorCount > 0)
        {
            ImGui.PopStyleColor(this.pushedColorCount);
            this.pushedColorCount = 0;
        }
    }

    private void PushColor(ImGuiCol target, Vector4 color)
    {
        ImGui.PushStyleColor(target, color);
        this.pushedColorCount++;
    }

    private void PushVar(ImGuiStyleVar target, float value)
    {
        ImGui.PushStyleVar(target, value);
        this.pushedVarCount++;
    }

    private void PushBuiltIn(float scale)
    {
        var windowBg = UiTheme.FromHex(0x0E1012, 0.96f);
        var titleBg = UiTheme.FromHex(0x111316, 0.98f);
        var titleActive = UiTheme.FromHex(0x15181C, 0.98f);
        var popupBg = UiTheme.FromHex(0x14171B, 0.98f);
        var frameBg = UiTheme.FromHex(0x181B1F, 1.0f);
        var frameHover = UiTheme.FromHex(0x202429, 1.0f);
        var frameActive = UiTheme.FromHex(0x262B31, 1.0f);
        var border = new Vector4(1.0f, 1.0f, 1.0f, 0.08f);
        var accent = UiTheme.FromHex(0x3BB89A, 1.0f);
        var text = UiTheme.FromHex(0xE8EAED, 1.0f);
        var textDisabled = UiTheme.FromHex(0x7A818A, 1.0f);

        this.PushColor(ImGuiCol.Text, text);
        this.PushColor(ImGuiCol.TextDisabled, textDisabled);
        this.PushColor(ImGuiCol.WindowBg, windowBg);
        this.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
        this.PushColor(ImGuiCol.PopupBg, popupBg);
        this.PushColor(ImGuiCol.Border, border);
        this.PushColor(ImGuiCol.BorderShadow, Vector4.Zero);
        this.PushColor(ImGuiCol.FrameBg, frameBg);
        this.PushColor(ImGuiCol.FrameBgHovered, frameHover);
        this.PushColor(ImGuiCol.FrameBgActive, frameActive);
        this.PushColor(ImGuiCol.TitleBg, titleBg);
        this.PushColor(ImGuiCol.TitleBgActive, titleActive);
        this.PushColor(ImGuiCol.TitleBgCollapsed, titleBg);
        this.PushColor(ImGuiCol.ScrollbarBg, UiTheme.FromHex(0x0E1012, 0.50f));
        this.PushColor(ImGuiCol.ScrollbarGrab, new Vector4(1.0f, 1.0f, 1.0f, 0.14f));
        this.PushColor(ImGuiCol.ScrollbarGrabHovered, new Vector4(1.0f, 1.0f, 1.0f, 0.24f));
        this.PushColor(ImGuiCol.ScrollbarGrabActive, UiTheme.WithAlpha(accent, 0.65f));
        this.PushColor(ImGuiCol.CheckMark, accent);
        this.PushColor(ImGuiCol.SliderGrab, UiTheme.WithAlpha(accent, 0.85f));
        this.PushColor(ImGuiCol.SliderGrabActive, accent);
        this.PushColor(ImGuiCol.Button, frameBg);
        this.PushColor(ImGuiCol.ButtonHovered, frameHover);
        this.PushColor(ImGuiCol.ButtonActive, frameActive);
        this.PushColor(ImGuiCol.Header, UiTheme.WithAlpha(accent, 0.14f));
        this.PushColor(ImGuiCol.HeaderHovered, UiTheme.WithAlpha(accent, 0.22f));
        this.PushColor(ImGuiCol.HeaderActive, UiTheme.WithAlpha(accent, 0.30f));
        this.PushColor(ImGuiCol.Separator, border);
        this.PushColor(ImGuiCol.SeparatorHovered, UiTheme.WithAlpha(accent, 0.45f));
        this.PushColor(ImGuiCol.SeparatorActive, UiTheme.WithAlpha(accent, 0.70f));
        this.PushColor(ImGuiCol.ResizeGrip, new Vector4(1.0f, 1.0f, 1.0f, 0.08f));
        this.PushColor(ImGuiCol.ResizeGripHovered, UiTheme.WithAlpha(accent, 0.45f));
        this.PushColor(ImGuiCol.ResizeGripActive, UiTheme.WithAlpha(accent, 0.75f));
        this.PushColor(ImGuiCol.Tab, frameBg);
        this.PushColor(ImGuiCol.TabHovered, frameHover);
        this.PushColor(ImGuiCol.TabActive, UiTheme.WithAlpha(accent, 0.22f));
        this.PushColor(ImGuiCol.TableHeaderBg, UiTheme.FromHex(0x16181B, 1.0f));
        this.PushColor(ImGuiCol.TableBorderStrong, border);
        this.PushColor(ImGuiCol.TableBorderLight, new Vector4(1.0f, 1.0f, 1.0f, 0.05f));
        this.PushColor(ImGuiCol.TableRowBg, Vector4.Zero);
        this.PushColor(ImGuiCol.TableRowBgAlt, new Vector4(1.0f, 1.0f, 1.0f, 0.02f));
        this.PushColor(ImGuiCol.TextSelectedBg, UiTheme.WithAlpha(accent, 0.28f));

        this.PushVar(ImGuiStyleVar.WindowRounding, 7f * scale);
        this.PushVar(ImGuiStyleVar.ChildRounding, 6f * scale);
        this.PushVar(ImGuiStyleVar.PopupRounding, 6f * scale);
        this.PushVar(ImGuiStyleVar.FrameRounding, 4f * scale);
        this.PushVar(ImGuiStyleVar.ScrollbarRounding, 4f * scale);
        this.PushVar(ImGuiStyleVar.GrabRounding, 4f * scale);
        this.PushVar(ImGuiStyleVar.WindowBorderSize, 1f * scale);
        this.PushVar(ImGuiStyleVar.PopupBorderSize, 1f * scale);
    }

    private void PushLightless(float scale)
    {
        var accent = new Vector4(0.678f, 0.541f, 0.961f, 1.0f);
        var accentHot = new Vector4(0.765f, 0.655f, 1.0f, 1.0f);
        var voidBg = new Vector4(0.067f, 0.047f, 0.102f, 1.0f);
        var voidRaised = new Vector4(0.110f, 0.080f, 0.160f, 1.0f);
        var text = UiTheme.FromHex(0xF0ECFA, 1.0f);
        var textDisabled = UiTheme.FromHex(0x8D83A8, 1.0f);

        this.PushColor(ImGuiCol.Text, text);
        this.PushColor(ImGuiCol.TextDisabled, textDisabled);
        this.PushColor(ImGuiCol.WindowBg, UiTheme.WithAlpha(voidBg, 0.94f));
        this.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
        this.PushColor(ImGuiCol.PopupBg, new Vector4(0.090f, 0.070f, 0.130f, 0.98f));
        this.PushColor(ImGuiCol.Border, UiTheme.WithAlpha(accent, 0.42f));
        this.PushColor(ImGuiCol.BorderShadow, Vector4.Zero);
        this.PushColor(ImGuiCol.FrameBg, voidRaised);
        this.PushColor(ImGuiCol.FrameBgHovered, new Vector4(0.160f, 0.120f, 0.240f, 1.0f));
        this.PushColor(ImGuiCol.FrameBgActive, new Vector4(0.090f, 0.068f, 0.138f, 1.0f));
        this.PushColor(ImGuiCol.TitleBg, UiTheme.WithAlpha(voidBg, 0.96f));
        this.PushColor(ImGuiCol.TitleBgActive, new Vector4(0.110f, 0.080f, 0.170f, 0.98f));
        this.PushColor(ImGuiCol.TitleBgCollapsed, UiTheme.WithAlpha(voidBg, 0.94f));
        this.PushColor(ImGuiCol.ScrollbarBg, UiTheme.WithAlpha(voidBg, 0.45f));
        this.PushColor(ImGuiCol.ScrollbarGrab, UiTheme.WithAlpha(accent, 0.56f));
        this.PushColor(ImGuiCol.ScrollbarGrabHovered, UiTheme.WithAlpha(accentHot, 0.78f));
        this.PushColor(ImGuiCol.ScrollbarGrabActive, accentHot);
        this.PushColor(ImGuiCol.CheckMark, accentHot);
        this.PushColor(ImGuiCol.SliderGrab, accent);
        this.PushColor(ImGuiCol.SliderGrabActive, accentHot);
        this.PushColor(ImGuiCol.Button, new Vector4(0.145f, 0.115f, 0.205f, 1.0f));
        this.PushColor(ImGuiCol.ButtonHovered, UiTheme.WithAlpha(accent, 0.34f));
        this.PushColor(ImGuiCol.ButtonActive, UiTheme.WithAlpha(accent, 0.48f));
        this.PushColor(ImGuiCol.Header, new Vector4(0.145f, 0.105f, 0.225f, 1.0f));
        this.PushColor(ImGuiCol.HeaderHovered, new Vector4(0.220f, 0.160f, 0.340f, 1.0f));
        this.PushColor(ImGuiCol.HeaderActive, new Vector4(0.280f, 0.200f, 0.420f, 1.0f));
        this.PushColor(ImGuiCol.Separator, UiTheme.WithAlpha(accent, 0.28f));
        this.PushColor(ImGuiCol.SeparatorHovered, UiTheme.WithAlpha(accent, 0.55f));
        this.PushColor(ImGuiCol.SeparatorActive, accentHot);
        this.PushColor(ImGuiCol.ResizeGrip, UiTheme.WithAlpha(accent, 0.22f));
        this.PushColor(ImGuiCol.ResizeGripHovered, UiTheme.WithAlpha(accentHot, 0.55f));
        this.PushColor(ImGuiCol.ResizeGripActive, accentHot);
        this.PushColor(ImGuiCol.Tab, new Vector4(0.090f, 0.070f, 0.130f, 1.0f));
        this.PushColor(ImGuiCol.TabHovered, new Vector4(0.240f, 0.170f, 0.360f, 1.0f));
        this.PushColor(ImGuiCol.TabActive, new Vector4(0.340f, 0.250f, 0.500f, 1.0f));
        this.PushColor(ImGuiCol.TableHeaderBg, new Vector4(0.110f, 0.080f, 0.170f, 0.92f));
        this.PushColor(ImGuiCol.TableBorderStrong, UiTheme.WithAlpha(accent, 0.30f));
        this.PushColor(ImGuiCol.TableBorderLight, UiTheme.WithAlpha(accent, 0.14f));
        this.PushColor(ImGuiCol.TableRowBg, Vector4.Zero);
        this.PushColor(ImGuiCol.TableRowBgAlt, UiTheme.WithAlpha(accent, 0.045f));
        this.PushColor(ImGuiCol.TextSelectedBg, UiTheme.WithAlpha(accent, 0.32f));

        this.PushVar(ImGuiStyleVar.WindowRounding, 8f * scale);
        this.PushVar(ImGuiStyleVar.ChildRounding, 6f * scale);
        this.PushVar(ImGuiStyleVar.PopupRounding, 6f * scale);
        this.PushVar(ImGuiStyleVar.FrameRounding, 5f * scale);
        this.PushVar(ImGuiStyleVar.ScrollbarRounding, 4f * scale);
        this.PushVar(ImGuiStyleVar.GrabRounding, 4f * scale);
        this.PushVar(ImGuiStyleVar.WindowBorderSize, 1f * scale);
        this.PushVar(ImGuiStyleVar.PopupBorderSize, 1f * scale);
    }
}
