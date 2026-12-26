using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MogDub.Models;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MogDub.Core;

public static partial class StaticIlScanner
{
    private static List<UiParamTarget>? ResolveUiTargets(
        MethodReference callee,
        string calleeKey,
        bool isNewObj,
        ScanContext context)
    {
        // Check discovered custom wrapper sinks first (works for both methods and constructors/records)
        if (context.WrapperSinks.TryGetValue(calleeKey, out var wrapperTargets))
        {
            return wrapperTargets;
        }

        var declaringType = callee.DeclaringType;
        if (declaringType is null)
        {
            return null;
        }

        var typeFullName = declaringType.FullName;
        var typeName = declaringType.Name;
        var methodName = callee.Name;

        // 1. Dalamud.Interface.Windowing.Window constructor (base("Title") or newobj)
        if (methodName.Equals(".ctor", StringComparison.Ordinal) &&
            typeFullName.Equals("Dalamud.Interface.Windowing.Window", StringComparison.Ordinal))
        {
            var firstStr = FindStringParamIndex(callee, 0);
            if (firstStr >= 0)
            {
                return [new UiParamTarget(firstStr, "WindowTitle")];
            }

            return null;
        }

        if (isNewObj)
        {
            return null;
        }

        // 1b. Dalamud native DTR Bar (IDtrBarEntry / DtrBarEntry / IDtrBar)
        if (typeFullName.Equals(IDtrBarEntryFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(DtrBarEntryFullName, StringComparison.Ordinal) ||
            typeName.Equals("IDtrBarEntry", StringComparison.Ordinal) ||
            typeName.Equals("DtrBarEntry", StringComparison.Ordinal))
        {
            if (methodName.Equals("set_Tooltip", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "DtrTooltip");
            }

            if (methodName.Equals("set_Text", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "DtrText");
            }

            return null;
        }

        if (typeFullName.Equals(IDtrBarFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(DtrBarFullName, StringComparison.Ordinal) ||
            typeName.Equals("IDtrBar", StringComparison.Ordinal))
        {
            // Only scan the 2nd parameter (SeString? text, index 1); NEVER scan index 0 (string title key)
            if (methodName.Equals("Get", StringComparison.Ordinal) &&
                callee.Parameters.Count >= 2 &&
                IsSeStringType(callee.Parameters[1].ParameterType))
            {
                return [new UiParamTarget(1, "DtrText")];
            }

            return null;
        }

        // 1c. Dalamud native ContextMenu (IMenuItem / MenuItem / IMenuItemClickedArgs)
        if (typeFullName.Equals(IMenuItemFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(MenuItemFullName, StringComparison.Ordinal) ||
            typeName.Equals("IMenuItem", StringComparison.Ordinal) ||
            typeName.Equals("MenuItem", StringComparison.Ordinal))
        {
            if (methodName.Equals("set_Name", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "ContextMenu");
            }

            return null;
        }

        if (typeFullName.Equals(IMenuItemClickedArgsFullName, StringComparison.Ordinal) ||
            typeFullName.Equals(MenuItemClickedArgsFullName, StringComparison.Ordinal) ||
            typeName.Equals("IMenuItemClickedArgs", StringComparison.Ordinal) ||
            typeName.Equals("MenuItemClickedArgs", StringComparison.Ordinal))
        {
            if (methodName.Equals("OpenSubmenu", StringComparison.Ordinal) &&
                callee.Parameters.Count >= 1 &&
                IsSeStringType(callee.Parameters[0].ParameterType))
            {
                return [new UiParamTarget(0, "ContextMenu")];
            }

            return null;
        }

        // 2. ImGuiComponents
        if (typeFullName.Equals("Dalamud.Interface.Components.ImGuiComponents", StringComparison.Ordinal) ||
            typeName.Equals("ImGuiComponents", StringComparison.Ordinal))
        {
            if (methodName.Equals("HelpMarker", StringComparison.Ordinal))
            {
                var p = FindStringParamIndex(callee, 0);
                return p >= 0 ? [new UiParamTarget(p, "Tooltip")] : null;
            }

            if (methodName.Equals("IconButtonWithText", StringComparison.Ordinal))
            {
                var p = FindStringParamIndex(callee, 0);
                return p >= 0 ? [new UiParamTarget(p, "Button")] : null;
            }

            return null;
        }

        // 3. ImRaii (Dalamud.Interface.Utility.Raii.ImRaii / OtterGui.Raii.ImRaii)
        if (typeName.Equals("ImRaii", StringComparison.Ordinal) ||
            typeFullName.EndsWith(".ImRaii", StringComparison.Ordinal))
        {
            return methodName switch
            {
                "Window" or "PopupModal" => SingleStringTarget(callee, "WindowTitle"),
                "TabItem" => SingleStringTarget(callee, "TabItem"),
                "TreeNode" => SingleStringTarget(callee, "CollapsingHeader"),
                "Menu" => SingleStringTarget(callee, "MenuItem"),
                "Combo" => FirstTwoStringTargets(callee, "Combo"),
                _ => null,
            };
        }

        // 4. ImDrawListPtr.AddText
        if (typeFullName.Equals("Dalamud.Bindings.ImGui.ImDrawListPtr", StringComparison.Ordinal) ||
            typeFullName.Equals("ImGuiNET.ImDrawListPtr", StringComparison.Ordinal) ||
            typeName.Equals("ImDrawListPtr", StringComparison.Ordinal))
        {
            if (methodName.Equals("AddText", StringComparison.Ordinal))
            {
                return SingleStringTarget(callee, "Text");
            }

            return null;
        }

        // 5. ECommons ImGuiEx helper library calls
        if (typeFullName.Equals("ECommons.ImGuiMethods.ImGuiEx", StringComparison.Ordinal) ||
            typeName.Equals("ImGuiEx", StringComparison.Ordinal))
        {
            return methodName switch
            {
                "Text" or "TextWrapped" or "TextCentered" or "TextV" or "TextCopy" or "TextUnderlined" => SingleStringTarget(callee, "Text"),
                "Tooltip" or "HelpMarker" => SingleStringTarget(callee, "Tooltip"),
                "CollapsingHeader" or "Header" => SingleStringTarget(callee, "CollapsingHeader"),
                "IconButtonWithText" => SingleStringTarget(callee, "Button"),
                "Checkbox" => SingleStringTarget(callee, "Checkbox"),
                "BeginCombo" => FirstTwoStringTargets(callee, "Combo"),
                _ => null,
            };
        }

        // 6. ImGui (Dalamud.Bindings.ImGui.ImGui / ImGuiNET.ImGui)
        if (typeFullName.Equals("Dalamud.Bindings.ImGui.ImGui", StringComparison.Ordinal) ||
            typeFullName.Equals("ImGuiNET.ImGui", StringComparison.Ordinal) ||
            (typeName.Equals("ImGui", StringComparison.Ordinal) && typeFullName.Contains("ImGui", StringComparison.Ordinal)))
        {
            switch (methodName)
            {
                case "Text":
                case "TextUnformatted":
                case "TextWrapped":
                case "TextColored":
                case "TextDisabled":
                case "BulletText":
                case "ProgressBar":
                case "TableSetupColumn":
                case "TableHeader":
                    return SingleStringTarget(callee, "Text");

                case "LabelText":
                case "InputTextWithHint":
                    return FirstTwoStringTargets(callee, "Text");

                case "Button":
                case "SmallButton":
                    return SingleStringTarget(callee, "Button");

                case "Checkbox":
                case "CheckboxFlags":
                    return SingleStringTarget(callee, "Checkbox");

                case "RadioButton":
                    return SingleStringTarget(callee, "RadioButton");

                case "CollapsingHeader":
                    return SingleStringTarget(callee, "CollapsingHeader");

                case "TreeNode":
                case "TreeNodeEx":
                {
                    var p0 = FindStringParamIndex(callee, 0);
                    if (p0 < 0)
                    {
                        return null;
                    }

                    // TreeNode(strId, fmt) uses the 2nd text param as visible text
                    var p1 = FindStringParamIndex(callee, p0 + 1);
                    return [new UiParamTarget(p1 >= 0 ? p1 : p0, "CollapsingHeader")];
                }

                case "Selectable":
                    return SingleStringTarget(callee, "Selectable");

                case "BeginTabItem":
                case "TabItemButton":
                    return SingleStringTarget(callee, "TabItem");

                case "BeginMenu":
                case "MenuItem":
                    return SingleStringTarget(callee, "MenuItem");

                case "SetTooltip":
                case "SetItemTooltip":
                    return SingleStringTarget(callee, "Tooltip");

                case "Begin":
                case "BeginPopupModal":
                    return SingleStringTarget(callee, "WindowTitle");

                case "BeginCombo":
                    return FirstTwoStringTargets(callee, "Combo");

                case "Combo":
                case "ListBox":
                {
                    var list = new List<UiParamTarget>();
                    var firstStr = FindStringParamIndex(callee, 0);
                    if (firstStr >= 0)
                    {
                        list.Add(new UiParamTarget(firstStr, "Combo"));
                    }

                    for (var i = 0; i < callee.Parameters.Count; i++)
                    {
                        var pType = callee.Parameters[i].ParameterType;
                        if (pType is ArrayType at && IsUiTextType(at.ElementType))
                        {
                            list.Add(new UiParamTarget(i, "Combo", IsStringArray: true));
                        }
                        else if (i > firstStr && IsUiTextType(pType))
                        {
                            list.Add(new UiParamTarget(i, "Combo", IsNullSeparatedItems: true));
                        }
                    }

                    return list.Count > 0 ? list : null;
                }

                case "InputText":
                case "InputTextMultiline":
                case "InputInt":
                case "ColorEdit3":
                case "ColorEdit4":
                case "ColorPicker3":
                case "ColorPicker4":
                    return SingleStringTarget(callee, "Text");

                case "InputFloat":
                case "InputFloat2":
                case "InputFloat3":
                case "InputFloat4":
                case "InputDouble":
                case "InputScalar":
                case "InputScalarN":
                case "DragInt":
                case "DragInt2":
                case "DragInt3":
                case "DragInt4":
                case "DragFloat":
                case "DragFloat2":
                case "DragFloat3":
                case "DragFloat4":
                case "DragFloatRange2":
                case "DragIntRange2":
                case "DragScalar":
                case "DragScalarN":
                case "SliderInt":
                case "SliderInt2":
                case "SliderInt3":
                case "SliderInt4":
                case "SliderFloat":
                case "SliderFloat2":
                case "SliderFloat3":
                case "SliderFloat4":
                case "SliderAngle":
                case "SliderScalar":
                case "SliderScalarN":
                case "VSliderInt":
                case "VSliderFloat":
                case "VSliderScalar":
                    return LabelAndFormatTargets(callee, labelKind: "Text", formatKind: "PrintfFormat");

                default:
                    return null;
            }
        }

        return null;
    }

    private static List<UiParamTarget>? SingleStringTarget(MethodReference callee, string kind)
    {
        var idx = FindStringParamIndex(callee, 0);
        return idx >= 0 ? [new UiParamTarget(idx, kind)] : null;
    }

    private static List<UiParamTarget>? FirstTwoStringTargets(MethodReference callee, string kind)
    {
        var list = new List<UiParamTarget>(2);
        var p0 = FindStringParamIndex(callee, 0);
        if (p0 >= 0)
        {
            list.Add(new UiParamTarget(p0, kind));
            var p1 = FindStringParamIndex(callee, p0 + 1);
            if (p1 >= 0)
            {
                list.Add(new UiParamTarget(p1, kind));
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static List<UiParamTarget>? LabelAndFormatTargets(MethodReference callee, string labelKind, string formatKind)
    {
        List<UiParamTarget>? list = null;
        for (var i = 0; i < callee.Parameters.Count; i++)
        {
            if (IsUiTextType(callee.Parameters[i].ParameterType))
            {
                list ??= new List<UiParamTarget>(2);
                list.Add(new UiParamTarget(i, list.Count == 0 ? labelKind : formatKind));
            }
        }

        return list;
    }

    private static int FindStringParamIndex(MethodReference callee, int startIndex)
    {
        for (var i = startIndex; i < callee.Parameters.Count; i++)
        {
            if (IsUiTextType(callee.Parameters[i].ParameterType))
            {
                return i;
            }
        }

        return -1;
    }
}
