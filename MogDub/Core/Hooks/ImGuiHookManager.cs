using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed class HookEntryStatus
{
    private long interceptCallCount;
    private long translationHitCount;
    private long passthroughCount;

    public string GroupName { get; }

    public string ExportName { get; }

    public bool IsHealthy { get; internal set; }

    public bool IsEnabled { get; internal set; }

    public string ErrorMessage { get; internal set; } = string.Empty;

    public long InterceptCallCount => Volatile.Read(ref this.interceptCallCount);

    public long TranslationHitCount => Volatile.Read(ref this.translationHitCount);

    public long PassthroughCount => Volatile.Read(ref this.passthroughCount);

    public long HitCount => this.TranslationHitCount;

    public HookEntryStatus(string groupName, string exportName, bool isEnabled)
    {
        this.GroupName = groupName;
        this.ExportName = exportName;
        this.IsEnabled = isEnabled;
    }

    // ImGui detours execute on the single main render thread; avoid x86 LOCK XADD bus barriers per widget call.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementIntercept()
        => this.interceptCallCount++;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementTranslationHit()
        => this.translationHitCount++;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementPassthrough()
        => this.passthroughCount++;

    internal void Reset()
    {
        Volatile.Write(ref this.interceptCallCount, 0);
        Volatile.Write(ref this.translationHitCount, 0);
        Volatile.Write(ref this.passthroughCount, 0);
    }
}

public sealed unsafe partial class ImGuiHookManager : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string lpModuleName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgTextUnformattedDelegate(byte* text, byte* textEnd);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgButtonDelegate(byte* label, Vector2 size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgBeginDelegate(byte* name, byte* pOpen, ImGuiWindowFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgCalcTextSizeDelegate(
        Vector2* pOut,
        byte* text,
        byte* textEnd,
        byte hideTextAfterDoubleHash,
        float wrapWidth);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgCheckboxDelegate(byte* label, byte* v);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgCollapsingHeaderTreeNodeFlagsDelegate(byte* label, ImGuiTreeNodeFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgCollapsingHeaderBoolPtrDelegate(byte* label, byte* pVisible, ImGuiTreeNodeFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSelectableBoolDelegate(byte* label, byte selected, ImGuiSelectableFlags flags, Vector2 size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSelectableBoolPtrDelegate(byte* label, byte* pSelected, ImGuiSelectableFlags flags, Vector2 size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgBeginTabItemDelegate(byte* label, byte* pOpen, ImGuiTabItemFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgMenuItemBoolDelegate(byte* label, byte* shortcut, byte selected, byte enabled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgMenuItemBoolPtrDelegate(byte* label, byte* shortcut, byte* pSelected, byte enabled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgRadioButtonBoolDelegate(byte* label, byte active);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgRadioButtonIntPtrDelegate(byte* label, int* v, int vButton);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ImDrawListAddTextVec2Delegate(
        ImDrawList* self,
        Vector2 pos,
        uint col,
        byte* textBegin,
        byte* textEnd);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ImDrawListAddTextFontPtrDelegate(
        ImDrawList* self,
        ImFont* font,
        float fontSize,
        Vector2 pos,
        uint col,
        byte* textBegin,
        byte* textEnd,
        float wrapWidth,
        Vector4* cpuFineClipRect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSmallButtonDelegate(byte* label);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgBeginComboDelegate(byte* label, byte* previewValue, ImGuiComboFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgComboStrArrDelegate(byte* label, int* currentItem, byte** items, int itemsCount, int popupMaxHeightInItems);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgComboStrDelegate(byte* label, int* currentItem, byte* itemsSeparatedByZeros, int popupMaxHeightInItems);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgComboFnBoolPtrDelegate(
        byte* label,
        int* currentItem,
        nint itemsGetter,
        void* data,
        int itemsCount,
        int popupMaxHeightInItems);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgTreeNodeStrDelegate(byte* label);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgTreeNodeExStrDelegate(byte* label, ImGuiTreeNodeFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgTreeNodeBehaviorDelegate(uint id, ImGuiTreeNodeFlags flags, byte* label, byte* labelEnd);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgTableSetupColumnDelegate(byte* label, ImGuiTableColumnFlags flags, float initWidthOrWeight, uint userId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgTableHeaderDelegate(byte* label);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgInputTextWithHintDelegate(
        byte* label,
        byte* hint,
        byte* buf,
        nuint bufSize,
        ImGuiInputTextFlags flags,
        nint callback,
        void* userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint IgFindWindowByNameDelegate(byte* name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgSetWindowPosStrDelegate(byte* name, Vector2 pos, ImGuiCond cond);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgSetWindowSizeStrDelegate(byte* name, Vector2 size, ImGuiCond cond);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgSetWindowCollapsedStrDelegate(byte* name, byte collapsed, ImGuiCond cond);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgSetWindowFocusStrDelegate(byte* name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSliderScalarDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSliderScalarNDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgSliderAngleDelegate(
        byte* label,
        float* vRad,
        float vDegreesMin,
        float vDegreesMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgVSliderScalarDelegate(
        byte* label,
        Vector2 size,
        ImGuiDataType dataType,
        void* pData,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgDragScalarDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        float vSpeed,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgDragScalarNDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        float vSpeed,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgDragFloatRange2Delegate(
        byte* label,
        float* vCurrentMin,
        float* vCurrentMax,
        float vSpeed,
        float vMin,
        float vMax,
        byte* format,
        byte* formatMax,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgDragIntRange2Delegate(
        byte* label,
        int* vCurrentMin,
        int* vCurrentMax,
        float vSpeed,
        int vMin,
        int vMax,
        byte* format,
        byte* formatMax,
        ImGuiSliderFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgInputTextExDelegate(
        byte* label,
        byte* hint,
        byte* buf,
        int bufSize,
        Vector2 sizeArg,
        ImGuiInputTextFlags flags,
        nint callback,
        void* userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgInputScalarDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        void* pStep,
        void* pStepFast,
        byte* format,
        ImGuiInputTextFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgInputScalarNDelegate(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        void* pStep,
        void* pStepFast,
        byte* format,
        ImGuiInputTextFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgColorEdit3Delegate(byte* label, float* col, ImGuiColorEditFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgColorEdit4Delegate(byte* label, float* col, ImGuiColorEditFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgColorPicker3Delegate(byte* label, float* col, ImGuiColorEditFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgColorPicker4Delegate(byte* label, float* col, ImGuiColorEditFlags flags, float* refCol);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgBeginMenuDelegate(byte* label, byte enabled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IgBeginPopupModalDelegate(byte* name, byte* pOpen, ImGuiWindowFlags flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void IgProgressBarDelegate(float fraction, Vector2 sizeArg, byte* overlay);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte* ImFontCalcWordWrapPositionADelegate(ImFont* self, float scale, byte* text, byte* textEnd, float wrapWidth);

    private sealed class ManagedHookEntry : IDisposable
    {
        public readonly HookEntryStatus Status;
        public readonly IDisposable? HookObject;
        public readonly Action? EnableAction;
        public readonly Action? DisableAction;

        public ManagedHookEntry(
            HookEntryStatus status,
            IDisposable? hookObject,
            Action? enableAction,
            Action? disableAction)
        {
            this.Status = status;
            this.HookObject = hookObject;
            this.EnableAction = enableAction;
            this.DisableAction = disableAction;
        }

        public void Dispose()
        {
            try
            {
                this.DisableAction?.Invoke();
            }
            catch
            {
                // Ignore
            }

            try
            {
                this.HookObject?.Dispose();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private const int MaxNullTerminatedProbeBytes = 4096;

    [ThreadStatic]
    private static int highLevelHookDepth;

    [ThreadStatic]
    private static bool inWindowNameLookup;

    [ThreadStatic]
    private static ImGuiHookManager? activeComboHookManager;

    [ThreadStatic]
    private static PluginDrawContext activeComboDrawContext;

    public static void ResetThreadState()
    {
        highLevelHookDepth = 0;
        inWindowNameLookup = false;
        activeComboHookManager = null;
        activeComboDrawContext = default;
    }

    private readonly Configuration configuration;
    private readonly TextRecorder recorder;
    private readonly IGameInteropProvider interopProvider;
    private readonly IPluginLog log;
    private readonly ImGuiWindowGeometrySynchronizer windowGeometry;
    private readonly List<ManagedHookEntry> entries = new();
    private readonly HookEntryStatus[] hookStatuses;

    private Hook<IgTextUnformattedDelegate>? textUnformattedHook;
    private Hook<IgButtonDelegate>? buttonHook;
    private Hook<IgBeginDelegate>? beginHook;
    private Hook<IgCalcTextSizeDelegate>? calcTextSizeHook;
    private Hook<IgCheckboxDelegate>? checkboxHook;
    private Hook<IgCollapsingHeaderTreeNodeFlagsDelegate>? collapsingHeaderFlagsHook;
    private Hook<IgCollapsingHeaderBoolPtrDelegate>? collapsingHeaderBoolPtrHook;
    private Hook<IgSelectableBoolDelegate>? selectableBoolHook;
    private Hook<IgSelectableBoolPtrDelegate>? selectableBoolPtrHook;
    private Hook<IgBeginTabItemDelegate>? beginTabItemHook;
    private Hook<IgMenuItemBoolDelegate>? menuItemBoolHook;
    private Hook<IgMenuItemBoolPtrDelegate>? menuItemBoolPtrHook;
    private Hook<IgRadioButtonBoolDelegate>? radioButtonBoolHook;
    private Hook<IgRadioButtonIntPtrDelegate>? radioButtonIntPtrHook;
    private Hook<ImDrawListAddTextVec2Delegate>? drawListAddTextVec2Hook;
    private Hook<ImDrawListAddTextFontPtrDelegate>? drawListAddTextFontPtrHook;
    private Hook<IgSmallButtonDelegate>? smallButtonHook;
    private Hook<IgBeginComboDelegate>? beginComboHook;
    private Hook<IgComboStrArrDelegate>? comboStrArrHook;
    private Hook<IgComboStrDelegate>? comboStrHook;
    private Hook<IgComboFnBoolPtrDelegate>? comboFnBoolPtrHook;
    private Hook<IgTreeNodeStrDelegate>? treeNodeStrHook;
    private Hook<IgTreeNodeExStrDelegate>? treeNodeExStrHook;
    private Hook<IgTreeNodeBehaviorDelegate>? treeNodeBehaviorHook;
    private Hook<IgTableSetupColumnDelegate>? tableSetupColumnHook;
    private Hook<IgTableHeaderDelegate>? tableHeaderHook;
    private Hook<IgInputTextWithHintDelegate>? inputTextWithHintHook;
    private Hook<IgFindWindowByNameDelegate>? findWindowByNameHook;
    private Hook<IgSetWindowPosStrDelegate>? setWindowPosStrHook;
    private Hook<IgSetWindowSizeStrDelegate>? setWindowSizeStrHook;
    private Hook<IgSetWindowCollapsedStrDelegate>? setWindowCollapsedStrHook;
    private Hook<IgSetWindowFocusStrDelegate>? setWindowFocusStrHook;
    private Hook<IgSliderScalarDelegate>? sliderScalarHook;
    private Hook<IgSliderScalarNDelegate>? sliderScalarNHook;
    private Hook<IgSliderAngleDelegate>? sliderAngleHook;
    private Hook<IgVSliderScalarDelegate>? vSliderScalarHook;
    private Hook<IgDragScalarDelegate>? dragScalarHook;
    private Hook<IgDragScalarNDelegate>? dragScalarNHook;
    private Hook<IgDragFloatRange2Delegate>? dragFloatRange2Hook;
    private Hook<IgDragIntRange2Delegate>? dragIntRange2Hook;
    private Hook<IgInputTextExDelegate>? inputTextExHook;
    private Hook<IgInputScalarDelegate>? inputScalarHook;
    private Hook<IgInputScalarNDelegate>? inputScalarNHook;
    private Hook<IgColorEdit3Delegate>? colorEdit3Hook;
    private Hook<IgColorEdit4Delegate>? colorEdit4Hook;
    private Hook<IgColorPicker3Delegate>? colorPicker3Hook;
    private Hook<IgColorPicker4Delegate>? colorPicker4Hook;
    private Hook<IgBeginMenuDelegate>? beginMenuHook;
    private Hook<IgBeginPopupModalDelegate>? beginPopupModalHook;
    private Hook<IgProgressBarDelegate>? progressBarHook;
    private Hook<ImFontCalcWordWrapPositionADelegate>? calcWordWrapHook;

    private readonly HookEntryStatus textUnformattedStatus;
    private readonly HookEntryStatus buttonStatus;
    private readonly HookEntryStatus beginStatus;
    private readonly HookEntryStatus calcTextSizeStatus;
    private readonly HookEntryStatus checkboxStatus;
    private readonly HookEntryStatus collapsingHeaderFlagsStatus;
    private readonly HookEntryStatus collapsingHeaderBoolPtrStatus;
    private readonly HookEntryStatus selectableBoolStatus;
    private readonly HookEntryStatus selectableBoolPtrStatus;
    private readonly HookEntryStatus beginTabItemStatus;
    private readonly HookEntryStatus menuItemBoolStatus;
    private readonly HookEntryStatus menuItemBoolPtrStatus;
    private readonly HookEntryStatus radioButtonBoolStatus;
    private readonly HookEntryStatus radioButtonIntPtrStatus;
    private readonly HookEntryStatus drawListAddTextVec2Status;
    private readonly HookEntryStatus drawListAddTextFontPtrStatus;
    private readonly HookEntryStatus smallButtonStatus;
    private readonly HookEntryStatus beginComboStatus;
    private readonly HookEntryStatus comboStrArrStatus;
    private readonly HookEntryStatus comboStrStatus;
    private readonly HookEntryStatus comboFnBoolPtrStatus;
    private readonly HookEntryStatus treeNodeStrStatus;
    private readonly HookEntryStatus treeNodeExStrStatus;
    private readonly HookEntryStatus treeNodeBehaviorStatus;
    private readonly HookEntryStatus tableSetupColumnStatus;
    private readonly HookEntryStatus tableHeaderStatus;
    private readonly HookEntryStatus inputTextWithHintStatus;
    private readonly HookEntryStatus findWindowByNameStatus;
    private readonly HookEntryStatus setWindowPosStrStatus;
    private readonly HookEntryStatus setWindowSizeStrStatus;
    private readonly HookEntryStatus setWindowCollapsedStrStatus;
    private readonly HookEntryStatus setWindowFocusStrStatus;
    private readonly HookEntryStatus sliderScalarStatus;
    private readonly HookEntryStatus sliderScalarNStatus;
    private readonly HookEntryStatus sliderAngleStatus;
    private readonly HookEntryStatus vSliderScalarStatus;
    private readonly HookEntryStatus dragScalarStatus;
    private readonly HookEntryStatus dragScalarNStatus;
    private readonly HookEntryStatus dragFloatRange2Status;
    private readonly HookEntryStatus dragIntRange2Status;
    private readonly HookEntryStatus inputTextExStatus;
    private readonly HookEntryStatus inputScalarStatus;
    private readonly HookEntryStatus inputScalarNStatus;
    private readonly HookEntryStatus colorEdit3Status;
    private readonly HookEntryStatus colorEdit4Status;
    private readonly HookEntryStatus colorPicker3Status;
    private readonly HookEntryStatus colorPicker4Status;
    private readonly HookEntryStatus beginMenuStatus;
    private readonly HookEntryStatus beginPopupModalStatus;
    private readonly HookEntryStatus progressBarStatus;
    private readonly HookEntryStatus calcWordWrapStatus;

    private int disposed;

    public ImGuiHookManager(
        Configuration configuration,
        TextRecorder recorder,
        IGameInteropProvider interopProvider,
        IPluginLog log)
    {
        this.configuration = configuration;
        this.recorder = recorder;
        this.interopProvider = interopProvider;
        this.log = log;
        this.windowGeometry = new ImGuiWindowGeometrySynchronizer(name =>
            this.findWindowByNameHook is not null ? this.findWindowByNameHook.Original(name) : 0);

        var allStatuses = new List<HookEntryStatus>(48);
        HookEntryStatus AddStatus(string group, string export)
        {
            var s = this.CreateStatus(group, export);
            allStatuses.Add(s);
            return s;
        }

        this.textUnformattedStatus = AddStatus("TextUnformatted", "igTextUnformatted");
        this.buttonStatus = AddStatus("Button", "igButton");
        this.beginStatus = AddStatus("Begin", "igBegin");
        this.calcTextSizeStatus = AddStatus("CalcTextSize", "igCalcTextSize");
        this.checkboxStatus = AddStatus("Checkbox", "igCheckbox");
        this.collapsingHeaderFlagsStatus = AddStatus("CollapsingHeader", "igCollapsingHeader_TreeNodeFlags");
        this.collapsingHeaderBoolPtrStatus = AddStatus("CollapsingHeader", "igCollapsingHeader_BoolPtr");
        this.selectableBoolStatus = AddStatus("Selectable", "igSelectable_Bool");
        this.selectableBoolPtrStatus = AddStatus("Selectable", "igSelectable_BoolPtr");
        this.beginTabItemStatus = AddStatus("BeginTabItem", "igBeginTabItem");
        this.menuItemBoolStatus = AddStatus("MenuItem", "igMenuItem_Bool");
        this.menuItemBoolPtrStatus = AddStatus("MenuItem", "igMenuItem_BoolPtr");
        this.radioButtonBoolStatus = AddStatus("RadioButton", "igRadioButton_Bool");
        this.radioButtonIntPtrStatus = AddStatus("RadioButton", "igRadioButton_IntPtr");
        this.drawListAddTextVec2Status = AddStatus("DrawListAddText", "ImDrawList_AddText_Vec2");
        this.drawListAddTextFontPtrStatus = AddStatus("DrawListAddText", "ImDrawList_AddText_FontPtr");
        this.smallButtonStatus = AddStatus("SmallButton", "igSmallButton");
        this.beginComboStatus = AddStatus("BeginCombo", "igBeginCombo");
        this.comboStrArrStatus = AddStatus("Combo", "igCombo_Str_arr");
        this.comboStrStatus = AddStatus("Combo", "igCombo_Str");
        this.comboFnBoolPtrStatus = AddStatus("Combo", "igCombo_FnBoolPtr");
        this.treeNodeStrStatus = AddStatus("TreeNode", "igTreeNode_Str");
        this.treeNodeExStrStatus = AddStatus("TreeNode", "igTreeNodeEx_Str");
        this.treeNodeBehaviorStatus = AddStatus("TreeNode", "igTreeNodeBehavior");
        this.tableSetupColumnStatus = AddStatus("TableColumn", "igTableSetupColumn");
        this.tableHeaderStatus = AddStatus("TableHeader", "igTableHeader");
        this.inputTextWithHintStatus = AddStatus("InputTextWithHint", "igInputTextWithHint");
        this.findWindowByNameStatus = AddStatus("FindWindowByName", "igFindWindowByName");
        this.setWindowPosStrStatus = AddStatus("SetWindowPos", "igSetWindowPos_Str");
        this.setWindowSizeStrStatus = AddStatus("SetWindowSize", "igSetWindowSize_Str");
        this.setWindowCollapsedStrStatus = AddStatus("SetWindowCollapsed", "igSetWindowCollapsed_Str");
        this.setWindowFocusStrStatus = AddStatus("SetWindowFocus", "igSetWindowFocus_Str");
        this.sliderScalarStatus = AddStatus("Slider", "igSliderScalar");
        this.sliderScalarNStatus = AddStatus("Slider", "igSliderScalarN");
        this.sliderAngleStatus = AddStatus("Slider", "igSliderAngle");
        this.vSliderScalarStatus = AddStatus("Slider", "igVSliderScalar");
        this.dragScalarStatus = AddStatus("Drag", "igDragScalar");
        this.dragScalarNStatus = AddStatus("Drag", "igDragScalarN");
        this.dragFloatRange2Status = AddStatus("Drag", "igDragFloatRange2");
        this.dragIntRange2Status = AddStatus("Drag", "igDragIntRange2");
        this.inputTextExStatus = AddStatus("InputTextEx", "igInputTextEx");
        this.inputScalarStatus = AddStatus("InputScalar", "igInputScalar");
        this.inputScalarNStatus = AddStatus("InputScalar", "igInputScalarN");
        this.colorEdit3Status = AddStatus("ColorEdit", "igColorEdit3");
        this.colorEdit4Status = AddStatus("ColorEdit", "igColorEdit4");
        this.colorPicker3Status = AddStatus("ColorEdit", "igColorPicker3");
        this.colorPicker4Status = AddStatus("ColorEdit", "igColorPicker4");
        this.beginMenuStatus = AddStatus("MenuItem", "igBeginMenu");
        this.beginPopupModalStatus = AddStatus("Begin", "igBeginPopupModal");
        this.progressBarStatus = AddStatus("ProgressBar", "igProgressBar");
        this.calcWordWrapStatus = AddStatus("WordWrap", "ImFont_CalcWordWrapPositionA");

        var moduleHandle = GetModuleHandleW("cimgui.dll");
        if (moduleHandle == 0)
        {
            const string missingModuleMsg = "未找到已加载的 cimgui.dll 模块";
            this.log.Warning($"[MogDub] {missingModuleMsg}，所有 ImGui Hook 已熔断降级。");
            for (var i = 0; i < allStatuses.Count; i++)
            {
                this.RegisterFailed(allStatuses[i], missingModuleMsg);
            }

            this.hookStatuses = this.entries.Select(static e => e.Status).ToArray();
            return;
        }

        this.textUnformattedHook = this.InstallHook<IgTextUnformattedDelegate>(moduleHandle, this.textUnformattedStatus, this.DetourTextUnformatted);
        this.buttonHook = this.InstallHook<IgButtonDelegate>(moduleHandle, this.buttonStatus, this.DetourButton);
        this.beginHook = this.InstallHook<IgBeginDelegate>(moduleHandle, this.beginStatus, this.DetourBegin);
        this.calcTextSizeHook = this.InstallHook<IgCalcTextSizeDelegate>(moduleHandle, this.calcTextSizeStatus, this.DetourCalcTextSize);
        this.checkboxHook = this.InstallHook<IgCheckboxDelegate>(moduleHandle, this.checkboxStatus, this.DetourCheckbox);
        this.collapsingHeaderFlagsHook = this.InstallHook<IgCollapsingHeaderTreeNodeFlagsDelegate>(moduleHandle, this.collapsingHeaderFlagsStatus, this.DetourCollapsingHeaderFlags);
        this.collapsingHeaderBoolPtrHook = this.InstallHook<IgCollapsingHeaderBoolPtrDelegate>(moduleHandle, this.collapsingHeaderBoolPtrStatus, this.DetourCollapsingHeaderBoolPtr);
        this.selectableBoolHook = this.InstallHook<IgSelectableBoolDelegate>(moduleHandle, this.selectableBoolStatus, this.DetourSelectableBool);
        this.selectableBoolPtrHook = this.InstallHook<IgSelectableBoolPtrDelegate>(moduleHandle, this.selectableBoolPtrStatus, this.DetourSelectableBoolPtr);
        this.beginTabItemHook = this.InstallHook<IgBeginTabItemDelegate>(moduleHandle, this.beginTabItemStatus, this.DetourBeginTabItem);
        this.menuItemBoolHook = this.InstallHook<IgMenuItemBoolDelegate>(moduleHandle, this.menuItemBoolStatus, this.DetourMenuItemBool);
        this.menuItemBoolPtrHook = this.InstallHook<IgMenuItemBoolPtrDelegate>(moduleHandle, this.menuItemBoolPtrStatus, this.DetourMenuItemBoolPtr);
        this.radioButtonBoolHook = this.InstallHook<IgRadioButtonBoolDelegate>(moduleHandle, this.radioButtonBoolStatus, this.DetourRadioButtonBool);
        this.radioButtonIntPtrHook = this.InstallHook<IgRadioButtonIntPtrDelegate>(moduleHandle, this.radioButtonIntPtrStatus, this.DetourRadioButtonIntPtr);
        this.drawListAddTextVec2Hook = this.InstallHook<ImDrawListAddTextVec2Delegate>(moduleHandle, this.drawListAddTextVec2Status, this.DetourDrawListAddTextVec2);
        this.drawListAddTextFontPtrHook = this.InstallHook<ImDrawListAddTextFontPtrDelegate>(moduleHandle, this.drawListAddTextFontPtrStatus, this.DetourDrawListAddTextFontPtr);
        this.smallButtonHook = this.InstallHook<IgSmallButtonDelegate>(moduleHandle, this.smallButtonStatus, this.DetourSmallButton);
        this.beginComboHook = this.InstallHook<IgBeginComboDelegate>(moduleHandle, this.beginComboStatus, this.DetourBeginCombo);
        this.comboStrArrHook = this.InstallHook<IgComboStrArrDelegate>(moduleHandle, this.comboStrArrStatus, this.DetourComboStrArr);
        this.comboStrHook = this.InstallHook<IgComboStrDelegate>(moduleHandle, this.comboStrStatus, this.DetourComboStr);
        this.comboFnBoolPtrHook = this.InstallHook<IgComboFnBoolPtrDelegate>(moduleHandle, this.comboFnBoolPtrStatus, this.DetourComboFnBoolPtr);
        this.treeNodeStrHook = this.InstallHook<IgTreeNodeStrDelegate>(moduleHandle, this.treeNodeStrStatus, this.DetourTreeNodeStr);
        this.treeNodeExStrHook = this.InstallHook<IgTreeNodeExStrDelegate>(moduleHandle, this.treeNodeExStrStatus, this.DetourTreeNodeExStr);
        this.treeNodeBehaviorHook = this.InstallHook<IgTreeNodeBehaviorDelegate>(moduleHandle, this.treeNodeBehaviorStatus, this.DetourTreeNodeBehavior);
        this.tableSetupColumnHook = this.InstallHook<IgTableSetupColumnDelegate>(moduleHandle, this.tableSetupColumnStatus, this.DetourTableSetupColumn);
        this.tableHeaderHook = this.InstallHook<IgTableHeaderDelegate>(moduleHandle, this.tableHeaderStatus, this.DetourTableHeader);
        this.inputTextWithHintHook = this.InstallHook<IgInputTextWithHintDelegate>(moduleHandle, this.inputTextWithHintStatus, this.DetourInputTextWithHint);
        this.findWindowByNameHook = this.InstallHook<IgFindWindowByNameDelegate>(moduleHandle, this.findWindowByNameStatus, this.DetourFindWindowByName);
        this.setWindowPosStrHook = this.InstallHook<IgSetWindowPosStrDelegate>(moduleHandle, this.setWindowPosStrStatus, this.DetourSetWindowPosStr);
        this.setWindowSizeStrHook = this.InstallHook<IgSetWindowSizeStrDelegate>(moduleHandle, this.setWindowSizeStrStatus, this.DetourSetWindowSizeStr);
        this.setWindowCollapsedStrHook = this.InstallHook<IgSetWindowCollapsedStrDelegate>(moduleHandle, this.setWindowCollapsedStrStatus, this.DetourSetWindowCollapsedStr);
        this.setWindowFocusStrHook = this.InstallHook<IgSetWindowFocusStrDelegate>(moduleHandle, this.setWindowFocusStrStatus, this.DetourSetWindowFocusStr);
        this.sliderScalarHook = this.InstallHook<IgSliderScalarDelegate>(moduleHandle, this.sliderScalarStatus, this.DetourSliderScalar);
        this.sliderScalarNHook = this.InstallHook<IgSliderScalarNDelegate>(moduleHandle, this.sliderScalarNStatus, this.DetourSliderScalarN);
        this.sliderAngleHook = this.InstallHook<IgSliderAngleDelegate>(moduleHandle, this.sliderAngleStatus, this.DetourSliderAngle);
        this.vSliderScalarHook = this.InstallHook<IgVSliderScalarDelegate>(moduleHandle, this.vSliderScalarStatus, this.DetourVSliderScalar);
        this.dragScalarHook = this.InstallHook<IgDragScalarDelegate>(moduleHandle, this.dragScalarStatus, this.DetourDragScalar);
        this.dragScalarNHook = this.InstallHook<IgDragScalarNDelegate>(moduleHandle, this.dragScalarNStatus, this.DetourDragScalarN);
        this.dragFloatRange2Hook = this.InstallHook<IgDragFloatRange2Delegate>(moduleHandle, this.dragFloatRange2Status, this.DetourDragFloatRange2);
        this.dragIntRange2Hook = this.InstallHook<IgDragIntRange2Delegate>(moduleHandle, this.dragIntRange2Status, this.DetourDragIntRange2);
        this.inputTextExHook = this.InstallHook<IgInputTextExDelegate>(moduleHandle, this.inputTextExStatus, this.DetourInputTextEx);
        this.inputScalarHook = this.InstallHook<IgInputScalarDelegate>(moduleHandle, this.inputScalarStatus, this.DetourInputScalar);
        this.inputScalarNHook = this.InstallHook<IgInputScalarNDelegate>(moduleHandle, this.inputScalarNStatus, this.DetourInputScalarN);
        this.colorEdit3Hook = this.InstallHook<IgColorEdit3Delegate>(moduleHandle, this.colorEdit3Status, this.DetourColorEdit3);
        this.colorEdit4Hook = this.InstallHook<IgColorEdit4Delegate>(moduleHandle, this.colorEdit4Status, this.DetourColorEdit4);
        this.colorPicker3Hook = this.InstallHook<IgColorPicker3Delegate>(moduleHandle, this.colorPicker3Status, this.DetourColorPicker3);
        this.colorPicker4Hook = this.InstallHook<IgColorPicker4Delegate>(moduleHandle, this.colorPicker4Status, this.DetourColorPicker4);
        this.beginMenuHook = this.InstallHook<IgBeginMenuDelegate>(moduleHandle, this.beginMenuStatus, this.DetourBeginMenu);
        this.beginPopupModalHook = this.InstallHook<IgBeginPopupModalDelegate>(moduleHandle, this.beginPopupModalStatus, this.DetourBeginPopupModal);
        this.progressBarHook = this.InstallHook<IgProgressBarDelegate>(moduleHandle, this.progressBarStatus, this.DetourProgressBar);
        this.calcWordWrapHook = this.InstallHook<ImFontCalcWordWrapPositionADelegate>(moduleHandle, this.calcWordWrapStatus, this.DetourCalcWordWrapPositionA, followTailCallJump: true);

        this.EnableInstalledHooks();
        this.hookStatuses = this.entries.Select(static e => e.Status).ToArray();
    }

    public IReadOnlyList<HookEntryStatus> GetHookStatuses()
        => this.hookStatuses;

    public void ResetCounters()
    {
        for (var i = 0; i < this.entries.Count; i++)
        {
            this.entries[i].Status.Reset();
        }
    }

    public long TotalInterceptCallCount
    {
        get
        {
            long sum = 0;
            for (var i = 0; i < this.entries.Count; i++)
            {
                sum += this.entries[i].Status.InterceptCallCount;
            }

            return sum;
        }
    }

    public long TotalTranslationHitCount
    {
        get
        {
            long sum = 0;
            for (var i = 0; i < this.entries.Count; i++)
            {
                sum += this.entries[i].Status.TranslationHitCount;
            }

            return sum;
        }
    }

    public long TotalPassthroughCount
    {
        get
        {
            long sum = 0;
            for (var i = 0; i < this.entries.Count; i++)
            {
                sum += this.entries[i].Status.PassthroughCount;
            }

            return sum;
        }
    }

    public bool HasUnhealthyHooks
    {
        get
        {
            for (var i = 0; i < this.entries.Count; i++)
            {
                if (!this.entries[i].Status.IsHealthy)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public bool IsGroupEnabled(string groupName)
        => !this.configuration.DisabledHooks.Contains(groupName);

    public void SetGroupEnabled(string groupName, bool enabled)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        if (enabled)
        {
            this.configuration.DisabledHooks.Remove(groupName);
        }
        else
        {
            this.configuration.DisabledHooks.Add(groupName);
        }

        this.configuration.Save();

        for (var i = 0; i < this.entries.Count; i++)
        {
            var entry = this.entries[i];
            if (!string.Equals(entry.Status.GroupName, groupName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entry.Status.IsEnabled = enabled;
            if (!entry.Status.IsHealthy)
            {
                continue;
            }

            try
            {
                if (enabled)
                {
                    entry.EnableAction?.Invoke();
                }
                else
                {
                    entry.DisableAction?.Invoke();
                }
            }
            catch (Exception ex)
            {
                entry.Status.IsHealthy = false;
                entry.Status.ErrorMessage = ex.Message;
                this.log.Warning($"[MogDub] 切换 Hook {entry.Status.ExportName} 状态失败: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        for (var i = 0; i < this.entries.Count; i++)
        {
            this.entries[i].Dispose();
        }

        this.entries.Clear();
        this.windowGeometry.Clear();
    }

    private HookEntryStatus CreateStatus(string groupName, string exportName)
        => new(groupName, exportName, !this.configuration.DisabledHooks.Contains(groupName));

    private void RegisterFailed(HookEntryStatus status, string errorMessage)
    {
        status.IsHealthy = false;
        status.ErrorMessage = errorMessage;
        this.entries.Add(new ManagedHookEntry(status, null, null, null));
    }

    private Hook<TDelegate>? InstallHook<TDelegate>(
        nint moduleHandle,
        HookEntryStatus status,
        TDelegate detour,
        bool followTailCallJump = false) where TDelegate : Delegate
    {
        if (!NativeLibrary.TryGetExport(moduleHandle, status.ExportName, out var exportAddress) || exportAddress == 0)
        {
            var msg = $"导出符号缺失: {status.ExportName}";
            this.log.Warning($"[MogDub] {msg}");
            this.RegisterFailed(status, msg);
            return null;
        }

        var hookAddress = exportAddress;
        if (followTailCallJump && *(byte*)exportAddress == 0xE9)
        {
            var rel32 = *(int*)(exportAddress + 1);
            hookAddress = exportAddress + 5 + rel32;
        }

        try
        {
            var hook = this.interopProvider.HookFromAddress(hookAddress, detour);
            status.IsHealthy = true;
            status.ErrorMessage = string.Empty;

            this.entries.Add(new ManagedHookEntry(status, hook, hook.Enable, hook.Disable));
            return hook;
        }
        catch (Exception ex)
        {
            var msg = $"Hook 安装失败: {ex.Message}";
            this.log.Warning($"[MogDub] {status.ExportName} {msg}");
            this.RegisterFailed(status, msg);
            return null;
        }
    }

    private void EnableInstalledHooks()
    {
        for (var i = 0; i < this.entries.Count; i++)
        {
            var entry = this.entries[i];
            if (!entry.Status.IsHealthy || !entry.Status.IsEnabled || entry.EnableAction is null)
            {
                continue;
            }

            try
            {
                entry.EnableAction();
            }
            catch (Exception ex)
            {
                entry.Status.IsHealthy = false;
                entry.Status.ErrorMessage = $"Hook 启用失败: {ex.Message}";
                this.log.Warning($"[MogDub] {entry.Status.ExportName} {entry.Status.ErrorMessage}");
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryPrepareSingleLabelDetour(
        byte* label,
        string controlKind,
        HookEntryStatus status,
        bool checkReentrancy,
        bool idSafe,
        out byte* callLabel,
        out ImFont* fallbackFont)
    {
        status.IncrementIntercept();
        callLabel = label;
        fallbackFont = null;

        if ((checkReentrancy && highLevelHookDepth > 0) ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            status.IncrementPassthrough();
            return false;
        }

        try
        {
            var translated = idSafe
                ? this.TryTranslateIdSafeControl(ctx, label, controlKind, status, out var transPtr, out fallbackFont)
                : this.TryTranslateRawControl(ctx, label, controlKind, status, out transPtr, out fallbackFont);
            if (translated)
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryPrepareDualLabelDetour(
        byte* label,
        string labelKind,
        byte* secondary,
        string secondaryKind,
        HookEntryStatus status,
        bool checkReentrancy,
        out byte* callLabel,
        out byte* callSecondary,
        out ImFont* fallbackFont)
    {
        status.IncrementIntercept();
        callLabel = label;
        callSecondary = secondary;
        fallbackFont = null;

        if ((checkReentrancy && highLevelHookDepth > 0) ||
            (label == null && secondary == null) ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            status.IncrementPassthrough();
            return false;
        }

        try
        {
            if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
            {
                status.IncrementPassthrough();
            }

            if (label != null &&
                this.TryTranslateIdSafeControl(ctx, label, labelKind, status, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                if (labelFallback != null)
                {
                    fallbackFont = labelFallback;
                }
            }

            if (secondary != null &&
                this.TryTranslateRawControl(ctx, secondary, secondaryKind, status, out var transSecondary, out var secondaryFallback, countPassthrough: false))
            {
                callSecondary = transSecondary;
                if (secondaryFallback != null)
                {
                    fallbackFont = secondaryFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryPrepareFormatLabelDetour(
        byte* label,
        string labelKind,
        byte* format,
        byte* formatMax,
        HookEntryStatus status,
        bool checkReentrancy,
        out byte* callLabel,
        out byte* callFormat,
        out byte* callFormatMax,
        out ImFont* fallbackFont)
    {
        status.IncrementIntercept();
        callLabel = label;
        callFormat = format;
        callFormatMax = formatMax;
        fallbackFont = null;

        if ((checkReentrancy && highLevelHookDepth > 0) ||
            (label == null && format == null && formatMax == null) ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            status.IncrementPassthrough();
            return false;
        }

        try
        {
            if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
            {
                status.IncrementPassthrough();
            }

            if (label != null &&
                this.TryTranslateIdSafeControl(ctx, label, labelKind, status, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                if (labelFallback != null)
                {
                    fallbackFont = labelFallback;
                }
            }

            if (format != null &&
                this.TryTranslatePrintfFormatControl(ctx, format, "PrintfFormat", status, out var transFormat, out var formatFallback))
            {
                callFormat = transFormat;
                if (formatFallback != null)
                {
                    fallbackFont = formatFallback;
                }
            }

            if (formatMax != null &&
                this.TryTranslatePrintfFormatControl(ctx, formatMax, "PrintfFormat", status, out var transFormatMax, out var formatMaxFallback))
            {
                callFormatMax = transFormatMax;
                if (formatMaxFallback != null)
                {
                    fallbackFont = formatMaxFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTranslatePrintfFormatControl(
        in PluginDrawContext ctx,
        byte* formatPtr,
        string controlKind,
        HookEntryStatus status,
        out byte* translatedPtr,
        out ImFont* fallbackFont)
    {
        translatedPtr = null;
        fallbackFont = null;
        if (!TryCreateSpanFromNullTerminated(formatPtr, out var utf8Span) || utf8Span.IsEmpty)
        {
            return false;
        }

        if (this.ShouldRecordForPlugin(ctx.InternalName))
        {
            this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, controlKind, stripImGuiId: false, ctx.Snapshot);
        }

        if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
        {
            return false;
        }

        if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
            ctx.Snapshot.TryGetRawTranslation(utf8Span, out var ptr, out var transLen) &&
            ptr != null &&
            transLen > 0 &&
            ArePrintfSpecifiersCompatible(utf8Span, new ReadOnlySpan<byte>(ptr, transLen)))
        {
            status.IncrementTranslationHit();
            translatedPtr = ptr;
            fallbackFont = candidateFallback;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryPrepareComboDetour(
        byte* label,
        HookEntryStatus status,
        bool invalidArgs,
        out PluginDrawContext ctx,
        out byte* callLabel,
        out ImFont* fallbackFont)
    {
        status.IncrementIntercept();
        callLabel = label;
        fallbackFont = null;

        if (highLevelHookDepth > 0 ||
            invalidArgs ||
            !PluginContextTracker.TryGetCurrent(out ctx) ||
            ctx.IsBypassed)
        {
            ctx = default;
            status.IncrementPassthrough();
            return false;
        }

        try
        {
            if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
            {
                status.IncrementPassthrough();
            }

            if (label != null &&
                this.TryTranslateIdSafeControl(ctx, label, "ComboLabel", status, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                fallbackFont = labelFallback;
            }
        }
        catch
        {
            // Fallback to original
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTranslateComboItem(
        in PluginDrawContext ctx,
        byte* itemPtr,
        HookEntryStatus status,
        out byte* translatedPtr,
        out ImFont* fallbackFont)
    {
        translatedPtr = null;
        fallbackFont = null;
        if (!TryCreateSpanFromNullTerminated(itemPtr, out var utf8Span) || utf8Span.IsEmpty)
        {
            return false;
        }

        var hasDoubleHash = ImGuiIdHelper.FindDoubleHashUtf8(utf8Span) >= 0;
        return hasDoubleHash
            ? this.TryTranslateIdSafeControl(ctx, itemPtr, "Combo", status, out translatedPtr, out fallbackFont, countPassthrough: false)
            : this.TryTranslateRawControl(ctx, itemPtr, "Combo", status, out translatedPtr, out fallbackFont, countPassthrough: false);
    }

    internal static bool ArePrintfSpecifiersCompatible(ReadOnlySpan<byte> originalUtf8, ReadOnlySpan<byte> translatedUtf8)
    {
        Span<int> origTokens = stackalloc int[16];
        Span<int> transTokens = stackalloc int[16];
        if (!TryExtractPrintfSpecifiers(originalUtf8, origTokens, out var origCount) ||
            !TryExtractPrintfSpecifiers(translatedUtf8, transTokens, out var transCount) ||
            origCount != transCount)
        {
            return false;
        }

        for (var i = 0; i < origCount; i++)
        {
            if (origTokens[i] != transTokens[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryExtractPrintfSpecifiers(ReadOnlySpan<byte> utf8, Span<int> output, out int count)
    {
        count = 0;
        var i = 0;
        while (i < utf8.Length)
        {
            if (utf8[i] != (byte)'%')
            {
                i++;
                continue;
            }

            i++;
            if (i >= utf8.Length)
            {
                return false;
            }

            if (utf8[i] == (byte)'%')
            {
                i++;
                continue;
            }

            // Flags
            while (i < utf8.Length && utf8[i] is (byte)'-' or (byte)'+' or (byte)' ' or (byte)'#' or (byte)'0')
            {
                i++;
            }

            // Width
            if (i < utf8.Length && utf8[i] == (byte)'*')
            {
                if (count >= output.Length)
                {
                    return false;
                }

                output[count++] = 2; // dynamic int width
                i++;
            }
            else
            {
                while (i < utf8.Length && utf8[i] is >= (byte)'0' and <= (byte)'9')
                {
                    i++;
                }
            }

            // Precision
            if (i < utf8.Length && utf8[i] == (byte)'.')
            {
                i++;
                if (i < utf8.Length && utf8[i] == (byte)'*')
                {
                    if (count >= output.Length)
                    {
                        return false;
                    }

                    output[count++] = 2; // dynamic int precision
                    i++;
                }
                else
                {
                    while (i < utf8.Length && utf8[i] is >= (byte)'0' and <= (byte)'9')
                    {
                        i++;
                    }
                }
            }

            // Length modifier
            var lengthMod = 0;
            if (i < utf8.Length)
            {
                switch (utf8[i])
                {
                    case (byte)'h':
                        i++;
                        if (i < utf8.Length && utf8[i] == (byte)'h')
                        {
                            lengthMod = 1; // hh
                            i++;
                        }
                        else
                        {
                            lengthMod = 2; // h
                        }
                        break;
                    case (byte)'l':
                        i++;
                        if (i < utf8.Length && utf8[i] == (byte)'l')
                        {
                            lengthMod = 4; // ll
                            i++;
                        }
                        else
                        {
                            lengthMod = 3; // l
                        }
                        break;
                    case (byte)'j':
                        lengthMod = 5;
                        i++;
                        break;
                    case (byte)'z':
                        lengthMod = 6;
                        i++;
                        break;
                    case (byte)'t':
                        lengthMod = 7;
                        i++;
                        break;
                    case (byte)'L':
                        lengthMod = 8;
                        i++;
                        break;
                }
            }

            if (i >= utf8.Length)
            {
                return false;
            }

            var group = utf8[i] switch
            {
                (byte)'f' or (byte)'F' or (byte)'e' or (byte)'E' or (byte)'g' or (byte)'G' or (byte)'a' or (byte)'A' => 1,
                (byte)'d' or (byte)'i' => 2,
                (byte)'u' or (byte)'o' or (byte)'x' or (byte)'X' => 3,
                (byte)'c' => 4,
                (byte)'s' => 5,
                (byte)'p' => 6,
                _ => 0,
            };

            if (group == 0 || count >= output.Length)
            {
                return false;
            }

            output[count++] = (lengthMod << 4) | group;
            i++;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTranslateRawControl(
        in PluginDrawContext ctx,
        byte* textPtr,
        string controlKind,
        HookEntryStatus status,
        out byte* translatedPtr,
        out ImFont* fallbackFont,
        bool countPassthrough = true)
    {
        translatedPtr = null;
        fallbackFont = null;
        if (!TryCreateSpanFromNullTerminated(textPtr, out var utf8Span) || utf8Span.IsEmpty)
        {
            return false;
        }

        if (this.ShouldRecordForPlugin(ctx.InternalName))
        {
            this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, controlKind, stripImGuiId: false, ctx.Snapshot);
        }

        if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
        {
            if (countPassthrough)
            {
                status.IncrementPassthrough();
            }

            return false;
        }

        if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
            ctx.Snapshot.TryGetRawTranslation(utf8Span, out var ptr, out _) &&
            ptr != null)
        {
            status.IncrementTranslationHit();
            translatedPtr = ptr;
            fallbackFont = candidateFallback;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTranslateIdSafeControl(
        in PluginDrawContext ctx,
        byte* labelPtr,
        string controlKind,
        HookEntryStatus status,
        out byte* translatedPtr,
        out ImFont* fallbackFont,
        bool countPassthrough = true)
    {
        translatedPtr = null;
        fallbackFont = null;
        if (!TryCreateSpanFromNullTerminated(labelPtr, out var utf8Span) || utf8Span.IsEmpty)
        {
            return false;
        }

        if (this.ShouldRecordForPlugin(ctx.InternalName))
        {
            this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, controlKind, stripImGuiId: true, ctx.Snapshot);
        }

        if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
        {
            if (countPassthrough)
            {
                status.IncrementPassthrough();
            }

            return false;
        }

        if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
            ctx.Snapshot.TryGetIdSafeTranslation(utf8Span, out var ptr, out _) &&
            ptr != null)
        {
            status.IncrementTranslationHit();
            translatedPtr = ptr;
            fallbackFont = candidateFallback;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldRecordForPlugin(string internalName)
    {
        if (!this.configuration.RecordingEnabled)
        {
            return false;
        }

        var target = this.configuration.RecordingTargetPlugin;
        return string.IsNullOrEmpty(target) ||
               string.Equals(target, internalName, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCreateSpanFromRange(byte* text, byte* textEnd, out ReadOnlySpan<byte> span)
    {
        if (text == null)
        {
            span = default;
            return false;
        }

        if (textEnd != null)
        {
            var len = textEnd - text;
            if (len <= 0 || len > MaxNullTerminatedProbeBytes * 16)
            {
                span = default;
                return false;
            }

            span = new ReadOnlySpan<byte>(text, (int)len);
            return true;
        }

        return TryCreateSpanFromNullTerminated(text, out span);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryCreateSpanFromNullTerminated(byte* ptr, out ReadOnlySpan<byte> span)
    {
        if (ptr == null)
        {
            span = default;
            return false;
        }

        var len = 0;
        while (len < MaxNullTerminatedProbeBytes && ptr[len] != 0)
        {
            len++;
        }

        if (len == 0 || len >= MaxNullTerminatedProbeBytes)
        {
            span = default;
            return false;
        }

        span = new ReadOnlySpan<byte>(ptr, len);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            var b = span[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }
}
