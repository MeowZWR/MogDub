using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementIntercept()
    {
        Interlocked.Increment(ref this.interceptCallCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementTranslationHit()
    {
        Interlocked.Increment(ref this.translationHitCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementPassthrough()
    {
        Interlocked.Increment(ref this.passthroughCount);
    }

    internal void Reset()
    {
        Interlocked.Exchange(ref this.interceptCallCount, 0);
        Interlocked.Exchange(ref this.translationHitCount, 0);
        Interlocked.Exchange(ref this.passthroughCount, 0);
    }
}

public sealed unsafe class ImGuiHookManager : IDisposable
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
    private const int MaxTrackedWindowNames = 512;

    [ThreadStatic]
    private static int highLevelHookDepth;

    [ThreadStatic]
    private static bool inWindowNameLookup;

    public static void ResetThreadState()
    {
        highLevelHookDepth = 0;
        inWindowNameLookup = false;
    }

    private sealed class WindowGeometrySyncState
    {
        public byte[]? LastTranslatedUtf8;
        public bool LastRenderedTranslated;
        public Vector2 LastMirroredPos = new(float.NaN, float.NaN);
        public Vector2 LastMirroredSize = new(float.NaN, float.NaN);
        public byte LastMirroredCollapsed = byte.MaxValue;
        public uint LastMirroredDockId = uint.MaxValue;
    }

    private readonly ConcurrentDictionary<string, byte[]> translatedWindowNames = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WindowGeometrySyncState> windowGeometryStates = new(StringComparer.Ordinal);

    private readonly Configuration configuration;
    private readonly TextRecorder recorder;
    private readonly IGameInteropProvider interopProvider;
    private readonly IPluginLog log;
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

        this.textUnformattedStatus = this.CreateStatus("TextUnformatted", "igTextUnformatted");
        this.buttonStatus = this.CreateStatus("Button", "igButton");
        this.beginStatus = this.CreateStatus("Begin", "igBegin");
        this.calcTextSizeStatus = this.CreateStatus("CalcTextSize", "igCalcTextSize");
        this.checkboxStatus = this.CreateStatus("Checkbox", "igCheckbox");
        this.collapsingHeaderFlagsStatus = this.CreateStatus("CollapsingHeader", "igCollapsingHeader_TreeNodeFlags");
        this.collapsingHeaderBoolPtrStatus = this.CreateStatus("CollapsingHeader", "igCollapsingHeader_BoolPtr");
        this.selectableBoolStatus = this.CreateStatus("Selectable", "igSelectable_Bool");
        this.selectableBoolPtrStatus = this.CreateStatus("Selectable", "igSelectable_BoolPtr");
        this.beginTabItemStatus = this.CreateStatus("BeginTabItem", "igBeginTabItem");
        this.menuItemBoolStatus = this.CreateStatus("MenuItem", "igMenuItem_Bool");
        this.menuItemBoolPtrStatus = this.CreateStatus("MenuItem", "igMenuItem_BoolPtr");
        this.radioButtonBoolStatus = this.CreateStatus("RadioButton", "igRadioButton_Bool");
        this.radioButtonIntPtrStatus = this.CreateStatus("RadioButton", "igRadioButton_IntPtr");
        this.drawListAddTextVec2Status = this.CreateStatus("DrawListAddText", "ImDrawList_AddText_Vec2");
        this.drawListAddTextFontPtrStatus = this.CreateStatus("DrawListAddText", "ImDrawList_AddText_FontPtr");
        this.smallButtonStatus = this.CreateStatus("SmallButton", "igSmallButton");
        this.beginComboStatus = this.CreateStatus("BeginCombo", "igBeginCombo");
        this.treeNodeStrStatus = this.CreateStatus("TreeNode", "igTreeNode_Str");
        this.treeNodeExStrStatus = this.CreateStatus("TreeNode", "igTreeNodeEx_Str");
        this.treeNodeBehaviorStatus = this.CreateStatus("TreeNode", "igTreeNodeBehavior");
        this.tableSetupColumnStatus = this.CreateStatus("TableColumn", "igTableSetupColumn");
        this.tableHeaderStatus = this.CreateStatus("TableHeader", "igTableHeader");
        this.inputTextWithHintStatus = this.CreateStatus("InputTextWithHint", "igInputTextWithHint");
        this.findWindowByNameStatus = this.CreateStatus("FindWindowByName", "igFindWindowByName");
        this.setWindowPosStrStatus = this.CreateStatus("SetWindowPos", "igSetWindowPos_Str");
        this.setWindowSizeStrStatus = this.CreateStatus("SetWindowSize", "igSetWindowSize_Str");
        this.setWindowCollapsedStrStatus = this.CreateStatus("SetWindowCollapsed", "igSetWindowCollapsed_Str");
        this.setWindowFocusStrStatus = this.CreateStatus("SetWindowFocus", "igSetWindowFocus_Str");
        this.sliderScalarStatus = this.CreateStatus("Slider", "igSliderScalar");
        this.sliderScalarNStatus = this.CreateStatus("Slider", "igSliderScalarN");
        this.sliderAngleStatus = this.CreateStatus("Slider", "igSliderAngle");
        this.vSliderScalarStatus = this.CreateStatus("Slider", "igVSliderScalar");
        this.dragScalarStatus = this.CreateStatus("Drag", "igDragScalar");
        this.dragScalarNStatus = this.CreateStatus("Drag", "igDragScalarN");
        this.dragFloatRange2Status = this.CreateStatus("Drag", "igDragFloatRange2");
        this.dragIntRange2Status = this.CreateStatus("Drag", "igDragIntRange2");
        this.inputTextExStatus = this.CreateStatus("InputTextEx", "igInputTextEx");
        this.inputScalarStatus = this.CreateStatus("InputScalar", "igInputScalar");
        this.inputScalarNStatus = this.CreateStatus("InputScalar", "igInputScalarN");
        this.colorEdit3Status = this.CreateStatus("ColorEdit", "igColorEdit3");
        this.colorEdit4Status = this.CreateStatus("ColorEdit", "igColorEdit4");
        this.colorPicker3Status = this.CreateStatus("ColorEdit", "igColorPicker3");
        this.colorPicker4Status = this.CreateStatus("ColorEdit", "igColorPicker4");
        this.beginMenuStatus = this.CreateStatus("MenuItem", "igBeginMenu");
        this.beginPopupModalStatus = this.CreateStatus("Begin", "igBeginPopupModal");
        this.progressBarStatus = this.CreateStatus("ProgressBar", "igProgressBar");
        this.calcWordWrapStatus = this.CreateStatus("WordWrap", "ImFont_CalcWordWrapPositionA");

        var moduleHandle = GetModuleHandleW("cimgui.dll");
        if (moduleHandle == 0)
        {
            const string missingModuleMsg = "未找到已加载的 cimgui.dll 模块";
            this.log.Warning($"[MogDub] {missingModuleMsg}，所有 ImGui Hook 已熔断降级。");
            this.RegisterFailed(this.textUnformattedStatus, missingModuleMsg);
            this.RegisterFailed(this.buttonStatus, missingModuleMsg);
            this.RegisterFailed(this.beginStatus, missingModuleMsg);
            this.RegisterFailed(this.calcTextSizeStatus, missingModuleMsg);
            this.RegisterFailed(this.checkboxStatus, missingModuleMsg);
            this.RegisterFailed(this.collapsingHeaderFlagsStatus, missingModuleMsg);
            this.RegisterFailed(this.collapsingHeaderBoolPtrStatus, missingModuleMsg);
            this.RegisterFailed(this.selectableBoolStatus, missingModuleMsg);
            this.RegisterFailed(this.selectableBoolPtrStatus, missingModuleMsg);
            this.RegisterFailed(this.beginTabItemStatus, missingModuleMsg);
            this.RegisterFailed(this.menuItemBoolStatus, missingModuleMsg);
            this.RegisterFailed(this.menuItemBoolPtrStatus, missingModuleMsg);
            this.RegisterFailed(this.radioButtonBoolStatus, missingModuleMsg);
            this.RegisterFailed(this.radioButtonIntPtrStatus, missingModuleMsg);
            this.RegisterFailed(this.drawListAddTextVec2Status, missingModuleMsg);
            this.RegisterFailed(this.drawListAddTextFontPtrStatus, missingModuleMsg);
            this.RegisterFailed(this.smallButtonStatus, missingModuleMsg);
            this.RegisterFailed(this.beginComboStatus, missingModuleMsg);
            this.RegisterFailed(this.treeNodeStrStatus, missingModuleMsg);
            this.RegisterFailed(this.treeNodeExStrStatus, missingModuleMsg);
            this.RegisterFailed(this.treeNodeBehaviorStatus, missingModuleMsg);
            this.RegisterFailed(this.tableSetupColumnStatus, missingModuleMsg);
            this.RegisterFailed(this.tableHeaderStatus, missingModuleMsg);
            this.RegisterFailed(this.inputTextWithHintStatus, missingModuleMsg);
            this.RegisterFailed(this.findWindowByNameStatus, missingModuleMsg);
            this.RegisterFailed(this.setWindowPosStrStatus, missingModuleMsg);
            this.RegisterFailed(this.setWindowSizeStrStatus, missingModuleMsg);
            this.RegisterFailed(this.setWindowCollapsedStrStatus, missingModuleMsg);
            this.RegisterFailed(this.setWindowFocusStrStatus, missingModuleMsg);
            this.RegisterFailed(this.sliderScalarStatus, missingModuleMsg);
            this.RegisterFailed(this.sliderScalarNStatus, missingModuleMsg);
            this.RegisterFailed(this.sliderAngleStatus, missingModuleMsg);
            this.RegisterFailed(this.vSliderScalarStatus, missingModuleMsg);
            this.RegisterFailed(this.dragScalarStatus, missingModuleMsg);
            this.RegisterFailed(this.dragScalarNStatus, missingModuleMsg);
            this.RegisterFailed(this.dragFloatRange2Status, missingModuleMsg);
            this.RegisterFailed(this.dragIntRange2Status, missingModuleMsg);
            this.RegisterFailed(this.inputTextExStatus, missingModuleMsg);
            this.RegisterFailed(this.inputScalarStatus, missingModuleMsg);
            this.RegisterFailed(this.inputScalarNStatus, missingModuleMsg);
            this.RegisterFailed(this.colorEdit3Status, missingModuleMsg);
            this.RegisterFailed(this.colorEdit4Status, missingModuleMsg);
            this.RegisterFailed(this.colorPicker3Status, missingModuleMsg);
            this.RegisterFailed(this.colorPicker4Status, missingModuleMsg);
            this.RegisterFailed(this.beginMenuStatus, missingModuleMsg);
            this.RegisterFailed(this.beginPopupModalStatus, missingModuleMsg);
            this.RegisterFailed(this.progressBarStatus, missingModuleMsg);
            this.RegisterFailed(this.calcWordWrapStatus, missingModuleMsg);
            this.hookStatuses = this.entries.Select(static e => e.Status).ToArray();
            return;
        }

        this.textUnformattedHook = this.InstallHook<IgTextUnformattedDelegate>(
            moduleHandle,
            this.textUnformattedStatus,
            this.DetourTextUnformatted);

        this.buttonHook = this.InstallHook<IgButtonDelegate>(
            moduleHandle,
            this.buttonStatus,
            this.DetourButton);

        this.beginHook = this.InstallHook<IgBeginDelegate>(
            moduleHandle,
            this.beginStatus,
            this.DetourBegin);

        this.calcTextSizeHook = this.InstallHook<IgCalcTextSizeDelegate>(
            moduleHandle,
            this.calcTextSizeStatus,
            this.DetourCalcTextSize);

        this.checkboxHook = this.InstallHook<IgCheckboxDelegate>(
            moduleHandle,
            this.checkboxStatus,
            this.DetourCheckbox);

        this.collapsingHeaderFlagsHook = this.InstallHook<IgCollapsingHeaderTreeNodeFlagsDelegate>(
            moduleHandle,
            this.collapsingHeaderFlagsStatus,
            this.DetourCollapsingHeaderFlags);

        this.collapsingHeaderBoolPtrHook = this.InstallHook<IgCollapsingHeaderBoolPtrDelegate>(
            moduleHandle,
            this.collapsingHeaderBoolPtrStatus,
            this.DetourCollapsingHeaderBoolPtr);

        this.selectableBoolHook = this.InstallHook<IgSelectableBoolDelegate>(
            moduleHandle,
            this.selectableBoolStatus,
            this.DetourSelectableBool);

        this.selectableBoolPtrHook = this.InstallHook<IgSelectableBoolPtrDelegate>(
            moduleHandle,
            this.selectableBoolPtrStatus,
            this.DetourSelectableBoolPtr);

        this.beginTabItemHook = this.InstallHook<IgBeginTabItemDelegate>(
            moduleHandle,
            this.beginTabItemStatus,
            this.DetourBeginTabItem);

        this.menuItemBoolHook = this.InstallHook<IgMenuItemBoolDelegate>(
            moduleHandle,
            this.menuItemBoolStatus,
            this.DetourMenuItemBool);

        this.menuItemBoolPtrHook = this.InstallHook<IgMenuItemBoolPtrDelegate>(
            moduleHandle,
            this.menuItemBoolPtrStatus,
            this.DetourMenuItemBoolPtr);

        this.radioButtonBoolHook = this.InstallHook<IgRadioButtonBoolDelegate>(
            moduleHandle,
            this.radioButtonBoolStatus,
            this.DetourRadioButtonBool);

        this.radioButtonIntPtrHook = this.InstallHook<IgRadioButtonIntPtrDelegate>(
            moduleHandle,
            this.radioButtonIntPtrStatus,
            this.DetourRadioButtonIntPtr);

        this.drawListAddTextVec2Hook = this.InstallHook<ImDrawListAddTextVec2Delegate>(
            moduleHandle,
            this.drawListAddTextVec2Status,
            this.DetourDrawListAddTextVec2);

        this.drawListAddTextFontPtrHook = this.InstallHook<ImDrawListAddTextFontPtrDelegate>(
            moduleHandle,
            this.drawListAddTextFontPtrStatus,
            this.DetourDrawListAddTextFontPtr);

        this.smallButtonHook = this.InstallHook<IgSmallButtonDelegate>(
            moduleHandle,
            this.smallButtonStatus,
            this.DetourSmallButton);

        this.beginComboHook = this.InstallHook<IgBeginComboDelegate>(
            moduleHandle,
            this.beginComboStatus,
            this.DetourBeginCombo);

        this.treeNodeStrHook = this.InstallHook<IgTreeNodeStrDelegate>(
            moduleHandle,
            this.treeNodeStrStatus,
            this.DetourTreeNodeStr);

        this.treeNodeExStrHook = this.InstallHook<IgTreeNodeExStrDelegate>(
            moduleHandle,
            this.treeNodeExStrStatus,
            this.DetourTreeNodeExStr);

        this.treeNodeBehaviorHook = this.InstallHook<IgTreeNodeBehaviorDelegate>(
            moduleHandle,
            this.treeNodeBehaviorStatus,
            this.DetourTreeNodeBehavior);

        this.tableSetupColumnHook = this.InstallHook<IgTableSetupColumnDelegate>(
            moduleHandle,
            this.tableSetupColumnStatus,
            this.DetourTableSetupColumn);

        this.tableHeaderHook = this.InstallHook<IgTableHeaderDelegate>(
            moduleHandle,
            this.tableHeaderStatus,
            this.DetourTableHeader);

        this.inputTextWithHintHook = this.InstallHook<IgInputTextWithHintDelegate>(
            moduleHandle,
            this.inputTextWithHintStatus,
            this.DetourInputTextWithHint);

        this.findWindowByNameHook = this.InstallHook<IgFindWindowByNameDelegate>(
            moduleHandle,
            this.findWindowByNameStatus,
            this.DetourFindWindowByName);

        this.setWindowPosStrHook = this.InstallHook<IgSetWindowPosStrDelegate>(
            moduleHandle,
            this.setWindowPosStrStatus,
            this.DetourSetWindowPosStr);

        this.setWindowSizeStrHook = this.InstallHook<IgSetWindowSizeStrDelegate>(
            moduleHandle,
            this.setWindowSizeStrStatus,
            this.DetourSetWindowSizeStr);

        this.setWindowCollapsedStrHook = this.InstallHook<IgSetWindowCollapsedStrDelegate>(
            moduleHandle,
            this.setWindowCollapsedStrStatus,
            this.DetourSetWindowCollapsedStr);

        this.setWindowFocusStrHook = this.InstallHook<IgSetWindowFocusStrDelegate>(
            moduleHandle,
            this.setWindowFocusStrStatus,
            this.DetourSetWindowFocusStr);

        this.sliderScalarHook = this.InstallHook<IgSliderScalarDelegate>(
            moduleHandle,
            this.sliderScalarStatus,
            this.DetourSliderScalar);

        this.sliderScalarNHook = this.InstallHook<IgSliderScalarNDelegate>(
            moduleHandle,
            this.sliderScalarNStatus,
            this.DetourSliderScalarN);

        this.sliderAngleHook = this.InstallHook<IgSliderAngleDelegate>(
            moduleHandle,
            this.sliderAngleStatus,
            this.DetourSliderAngle);

        this.vSliderScalarHook = this.InstallHook<IgVSliderScalarDelegate>(
            moduleHandle,
            this.vSliderScalarStatus,
            this.DetourVSliderScalar);

        this.dragScalarHook = this.InstallHook<IgDragScalarDelegate>(
            moduleHandle,
            this.dragScalarStatus,
            this.DetourDragScalar);

        this.dragScalarNHook = this.InstallHook<IgDragScalarNDelegate>(
            moduleHandle,
            this.dragScalarNStatus,
            this.DetourDragScalarN);

        this.dragFloatRange2Hook = this.InstallHook<IgDragFloatRange2Delegate>(
            moduleHandle,
            this.dragFloatRange2Status,
            this.DetourDragFloatRange2);

        this.dragIntRange2Hook = this.InstallHook<IgDragIntRange2Delegate>(
            moduleHandle,
            this.dragIntRange2Status,
            this.DetourDragIntRange2);

        this.inputTextExHook = this.InstallHook<IgInputTextExDelegate>(
            moduleHandle,
            this.inputTextExStatus,
            this.DetourInputTextEx);

        this.inputScalarHook = this.InstallHook<IgInputScalarDelegate>(
            moduleHandle,
            this.inputScalarStatus,
            this.DetourInputScalar);

        this.inputScalarNHook = this.InstallHook<IgInputScalarNDelegate>(
            moduleHandle,
            this.inputScalarNStatus,
            this.DetourInputScalarN);

        this.colorEdit3Hook = this.InstallHook<IgColorEdit3Delegate>(
            moduleHandle,
            this.colorEdit3Status,
            this.DetourColorEdit3);

        this.colorEdit4Hook = this.InstallHook<IgColorEdit4Delegate>(
            moduleHandle,
            this.colorEdit4Status,
            this.DetourColorEdit4);

        this.colorPicker3Hook = this.InstallHook<IgColorPicker3Delegate>(
            moduleHandle,
            this.colorPicker3Status,
            this.DetourColorPicker3);

        this.colorPicker4Hook = this.InstallHook<IgColorPicker4Delegate>(
            moduleHandle,
            this.colorPicker4Status,
            this.DetourColorPicker4);

        this.beginMenuHook = this.InstallHook<IgBeginMenuDelegate>(
            moduleHandle,
            this.beginMenuStatus,
            this.DetourBeginMenu);

        this.beginPopupModalHook = this.InstallHook<IgBeginPopupModalDelegate>(
            moduleHandle,
            this.beginPopupModalStatus,
            this.DetourBeginPopupModal);

        this.progressBarHook = this.InstallHook<IgProgressBarDelegate>(
            moduleHandle,
            this.progressBarStatus,
            this.DetourProgressBar);

        this.calcWordWrapHook = this.InstallHook<ImFontCalcWordWrapPositionADelegate>(
            moduleHandle,
            this.calcWordWrapStatus,
            this.DetourCalcWordWrapPositionA,
            followTailCallJump: true);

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

    private void DetourTextUnformatted(byte* text, byte* textEnd)
    {
        var original = this.textUnformattedHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(text, textEnd);
            return;
        }

        this.textUnformattedStatus.IncrementIntercept();

        if (text == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.textUnformattedStatus.IncrementPassthrough();
            original(text, textEnd);
            return;
        }

        byte* callText = text;
        byte* callTextEnd = textEnd;
        ImFont* fallbackFont = null;

        try
        {
            if (TryCreateSpanFromRange(text, textEnd, out var utf8Span) && !utf8Span.IsEmpty)
            {
                if (this.ShouldRecordForPlugin(ctx.InternalName))
                {
                    this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "Text", stripImGuiId: false, ctx.Snapshot);
                }

                if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                {
                    this.textUnformattedStatus.IncrementPassthrough();
                }
                else if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
                         ctx.Snapshot.TryGetRawTranslation(utf8Span, out var transPtr, out var transLen) &&
                         transPtr != null)
                {
                    this.textUnformattedStatus.IncrementTranslationHit();
                    callText = transPtr;
                    callTextEnd = transPtr + transLen;
                    fallbackFont = candidateFallback;
                }
            }
        }
        catch
        {
            // Never propagate managed exceptions into native cimgui stack frames
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            original(callText, callTextEnd);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourButton(byte* label, Vector2 size)
    {
        var original = this.buttonHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, size);
        }

        this.buttonStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.buttonStatus.IncrementPassthrough();
            return original(label, size);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Button", this.buttonStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, size);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBegin(byte* name, byte* pOpen, ImGuiWindowFlags flags)
    {
        var original = this.beginHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(name, pOpen, flags);
        }

        this.beginStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            name == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            if (name != null && !this.translatedWindowNames.IsEmpty)
            {
                this.RemoveTranslatedWindowName(name);
            }

            if (highLevelHookDepth == 0 && name != null && !this.windowGeometryStates.IsEmpty)
            {
                this.SyncWindowGeometryBackToOriginal(name, flags);
            }

            this.beginStatus.IncrementPassthrough();
            return original(name, pOpen, flags);
        }

        var callName = name;
        WindowGeometrySyncState? geometrySyncState = null;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, name, "WindowTitle", this.beginStatus, out var transPtr, out fallbackFont))
            {
                callName = transPtr;
                this.RecordTranslatedWindowName(name, transPtr);
                geometrySyncState = this.PrepareTranslatedWindowGeometry(name, transPtr, flags);
            }
            else if (this.SyncWindowGeometryBackToOriginal(name, flags) || !this.translatedWindowNames.IsEmpty)
            {
                this.RemoveTranslatedWindowName(name);
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            var result = original(callName, pOpen, flags);
            if (geometrySyncState != null && callName != name)
            {
                this.MirrorTranslatedWindowToOriginalSettings(name, callName, flags, geometrySyncState);
            }

            return result;
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourCalcTextSize(
        Vector2* pOut,
        byte* text,
        byte* textEnd,
        byte hideTextAfterDoubleHash,
        float wrapWidth)
    {
        var original = this.calcTextSizeHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(pOut, text, textEnd, hideTextAfterDoubleHash, wrapWidth);
            return;
        }

        this.calcTextSizeStatus.IncrementIntercept();

        if (text == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.calcTextSizeStatus.IncrementPassthrough();
            original(pOut, text, textEnd, hideTextAfterDoubleHash, wrapWidth);
            return;
        }

        try
        {
            if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
            {
                this.calcTextSizeStatus.IncrementPassthrough();
            }
            else if (TryCreateSpanFromRange(text, textEnd, out var utf8Span) &&
                     !utf8Span.IsEmpty &&
                     GlyphGuard.CanTranslateWithFallback(utf8Span, out var fallbackFont))
            {
                byte* transPtr;
                int transLen;
                var matched = hideTextAfterDoubleHash != 0
                    ? ctx.Snapshot.TryGetIdSafeTranslation(utf8Span, out transPtr, out transLen)
                    : ctx.Snapshot.TryGetRawTranslation(utf8Span, out transPtr, out transLen);

                if (matched && transPtr != null)
                {
                    this.calcTextSizeStatus.IncrementTranslationHit();
                    using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
                    original(pOut, transPtr, transPtr + transLen, hideTextAfterDoubleHash, wrapWidth);
                    return;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        original(pOut, text, textEnd, hideTextAfterDoubleHash, wrapWidth);
    }

    private byte DetourCheckbox(byte* label, byte* v)
    {
        var original = this.checkboxHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, v);
        }

        this.checkboxStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.checkboxStatus.IncrementPassthrough();
            return original(label, v);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Checkbox", this.checkboxStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, v);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourCollapsingHeaderFlags(byte* label, ImGuiTreeNodeFlags flags)
    {
        var original = this.collapsingHeaderFlagsHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, flags);
        }

        this.collapsingHeaderFlagsStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.collapsingHeaderFlagsStatus.IncrementPassthrough();
            return original(label, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "CollapsingHeader", this.collapsingHeaderFlagsStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourCollapsingHeaderBoolPtr(byte* label, byte* pVisible, ImGuiTreeNodeFlags flags)
    {
        var original = this.collapsingHeaderBoolPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, pVisible, flags);
        }

        this.collapsingHeaderBoolPtrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.collapsingHeaderBoolPtrStatus.IncrementPassthrough();
            return original(label, pVisible, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "CollapsingHeader", this.collapsingHeaderBoolPtrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, pVisible, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourSelectableBool(byte* label, byte selected, ImGuiSelectableFlags flags, Vector2 size)
    {
        var original = this.selectableBoolHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, selected, flags, size);
        }

        this.selectableBoolStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.selectableBoolStatus.IncrementPassthrough();
            return original(label, selected, flags, size);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Selectable", this.selectableBoolStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, selected, flags, size);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourSelectableBoolPtr(byte* label, byte* pSelected, ImGuiSelectableFlags flags, Vector2 size)
    {
        var original = this.selectableBoolPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, pSelected, flags, size);
        }

        this.selectableBoolPtrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.selectableBoolPtrStatus.IncrementPassthrough();
            return original(label, pSelected, flags, size);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Selectable", this.selectableBoolPtrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, pSelected, flags, size);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBeginTabItem(byte* label, byte* pOpen, ImGuiTabItemFlags flags)
    {
        var original = this.beginTabItemHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, pOpen, flags);
        }

        this.beginTabItemStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.beginTabItemStatus.IncrementPassthrough();
            return original(label, pOpen, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "TabItem", this.beginTabItemStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, pOpen, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourMenuItemBool(byte* label, byte* shortcut, byte selected, byte enabled)
    {
        var original = this.menuItemBoolHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, shortcut, selected, enabled);
        }

        this.menuItemBoolStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.menuItemBoolStatus.IncrementPassthrough();
            return original(label, shortcut, selected, enabled);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "MenuItem", this.menuItemBoolStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, shortcut, selected, enabled);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourMenuItemBoolPtr(byte* label, byte* shortcut, byte* pSelected, byte enabled)
    {
        var original = this.menuItemBoolPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, shortcut, pSelected, enabled);
        }

        this.menuItemBoolPtrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.menuItemBoolPtrStatus.IncrementPassthrough();
            return original(label, shortcut, pSelected, enabled);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "MenuItem", this.menuItemBoolPtrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, shortcut, pSelected, enabled);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourRadioButtonBool(byte* label, byte active)
    {
        var original = this.radioButtonBoolHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, active);
        }

        this.radioButtonBoolStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.radioButtonBoolStatus.IncrementPassthrough();
            return original(label, active);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "RadioButton", this.radioButtonBoolStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, active);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourRadioButtonIntPtr(byte* label, int* v, int vButton)
    {
        var original = this.radioButtonIntPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, v, vButton);
        }

        this.radioButtonIntPtrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.radioButtonIntPtrStatus.IncrementPassthrough();
            return original(label, v, vButton);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "RadioButton", this.radioButtonIntPtrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, v, vButton);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourDrawListAddTextVec2(
        ImDrawList* self,
        Vector2 pos,
        uint col,
        byte* textBegin,
        byte* textEnd)
    {
        var original = this.drawListAddTextVec2Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(self, pos, col, textBegin, textEnd);
            return;
        }

        this.drawListAddTextVec2Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            textBegin == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.drawListAddTextVec2Status.IncrementPassthrough();
            original(self, pos, col, textBegin, textEnd);
            return;
        }

        var callBegin = textBegin;
        var callEnd = textEnd;
        ImFont* fallbackFont = null;
        try
        {
            if (TryCreateSpanFromRange(textBegin, textEnd, out var utf8Span) && !utf8Span.IsEmpty)
            {
                if (this.ShouldRecordForPlugin(ctx.InternalName))
                {
                    this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "DrawListText", stripImGuiId: false, ctx.Snapshot);
                }

                if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                {
                    this.drawListAddTextVec2Status.IncrementPassthrough();
                }
                else if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
                         ctx.Snapshot.TryGetRawTranslation(utf8Span, out var transPtr, out var transLen) &&
                         transPtr != null)
                {
                    this.drawListAddTextVec2Status.IncrementTranslationHit();
                    callBegin = transPtr;
                    callEnd = transPtr + transLen;
                    fallbackFont = candidateFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        // Guard internal delegation from AddText(Vec2) -> AddText(FontPtr)
        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            original(self, pos, col, callBegin, callEnd);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourDrawListAddTextFontPtr(
        ImDrawList* self,
        ImFont* font,
        float fontSize,
        Vector2 pos,
        uint col,
        byte* textBegin,
        byte* textEnd,
        float wrapWidth,
        Vector4* cpuFineClipRect)
    {
        var original = this.drawListAddTextFontPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(self, font, fontSize, pos, col, textBegin, textEnd, wrapWidth, cpuFineClipRect);
            return;
        }

        this.drawListAddTextFontPtrStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            textBegin == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.drawListAddTextFontPtrStatus.IncrementPassthrough();
            original(self, font, fontSize, pos, col, textBegin, textEnd, wrapWidth, cpuFineClipRect);
            return;
        }

        var callFont = font;
        var callBegin = textBegin;
        var callEnd = textEnd;
        try
        {
            if (TryCreateSpanFromRange(textBegin, textEnd, out var utf8Span) && !utf8Span.IsEmpty)
            {
                if (this.ShouldRecordForPlugin(ctx.InternalName))
                {
                    this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "DrawListText", stripImGuiId: false, ctx.Snapshot);
                }

                if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                {
                    this.drawListAddTextFontPtrStatus.IncrementPassthrough();
                }
                else if (GlyphGuard.CanTranslateWithFallback(utf8Span, font, out var fallbackFont) &&
                         ctx.Snapshot.TryGetRawTranslation(utf8Span, out var transPtr, out var transLen) &&
                         transPtr != null)
                {
                    this.drawListAddTextFontPtrStatus.IncrementTranslationHit();
                    callBegin = transPtr;
                    callEnd = transPtr + transLen;
                    if (fallbackFont != null)
                    {
                        callFont = fallbackFont;
                    }
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        original(self, callFont, fontSize, pos, col, callBegin, callEnd, wrapWidth, cpuFineClipRect);
    }

    private byte DetourSmallButton(byte* label)
    {
        var original = this.smallButtonHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label);
        }

        this.smallButtonStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.smallButtonStatus.IncrementPassthrough();
            return original(label);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Button", this.smallButtonStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBeginCombo(byte* label, byte* previewValue, ImGuiComboFlags flags)
    {
        var original = this.beginComboHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, previewValue, flags);
        }

        this.beginComboStatus.IncrementIntercept();

        if ((label == null && previewValue == null) ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.beginComboStatus.IncrementPassthrough();
            return original(label, previewValue, flags);
        }

        var callLabel = label;
        var callPreview = previewValue;
        ImFont* fallbackFont = null;
        try
        {
            var isPassthrough = !this.configuration.GlobalEnabled || ctx.Snapshot == null;
            if (isPassthrough)
            {
                this.beginComboStatus.IncrementPassthrough();
            }

            if (label != null && this.TryTranslateIdSafeControl(ctx, label, "ComboLabel", this.beginComboStatus, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                if (labelFallback != null)
                {
                    fallbackFont = labelFallback;
                }
            }

            if (previewValue != null && this.TryTranslateRawControl(ctx, previewValue, "ComboPreview", this.beginComboStatus, out var transPreview, out var previewFallback, countPassthrough: false))
            {
                callPreview = transPreview;
                if (previewFallback != null)
                {
                    fallbackFont = previewFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, callPreview, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourTreeNodeStr(byte* label)
    {
        var original = this.treeNodeStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label);
        }

        this.treeNodeStrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.treeNodeStrStatus.IncrementPassthrough();
            return original(label);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "TreeNode", this.treeNodeStrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourTreeNodeExStr(byte* label, ImGuiTreeNodeFlags flags)
    {
        var original = this.treeNodeExStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, flags);
        }

        this.treeNodeExStrStatus.IncrementIntercept();

        if (label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.treeNodeExStrStatus.IncrementPassthrough();
            return original(label, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "TreeNode", this.treeNodeExStrStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourTreeNodeBehavior(uint id, ImGuiTreeNodeFlags flags, byte* label, byte* labelEnd)
    {
        var original = this.treeNodeBehaviorHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(id, flags, label, labelEnd);
        }

        this.treeNodeBehaviorStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.treeNodeBehaviorStatus.IncrementPassthrough();
            return original(id, flags, label, labelEnd);
        }

        var callLabel = label;
        var callLabelEnd = labelEnd;
        ImFont* fallbackFont = null;
        try
        {
            if (TryCreateSpanFromRange(label, labelEnd, out var utf8Span) && !utf8Span.IsEmpty)
            {
                if (this.ShouldRecordForPlugin(ctx.InternalName))
                {
                    this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "TreeNode", stripImGuiId: true, ctx.Snapshot);
                }

                if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                {
                    this.treeNodeBehaviorStatus.IncrementPassthrough();
                }
                else if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback))
                {
                    if (labelEnd == null && ImGuiIdHelper.FindDoubleHashUtf8(utf8Span) >= 0)
                    {
                        if (ctx.Snapshot.TryGetIdSafeTranslation(utf8Span, out var transPtr, out _) && transPtr != null)
                        {
                            this.treeNodeBehaviorStatus.IncrementTranslationHit();
                            callLabel = transPtr;
                            callLabelEnd = null;
                            fallbackFont = candidateFallback;
                        }
                    }
                    else if (ctx.Snapshot.TryGetRawTranslation(utf8Span, out var transPtr, out var transLen) && transPtr != null)
                    {
                        this.treeNodeBehaviorStatus.IncrementTranslationHit();
                        callLabel = transPtr;
                        callLabelEnd = transPtr + transLen;
                        fallbackFont = candidateFallback;
                    }
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(id, flags, callLabel, callLabelEnd);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourTableSetupColumn(byte* label, ImGuiTableColumnFlags flags, float initWidthOrWeight, uint userId)
    {
        var original = this.tableSetupColumnHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(label, flags, initWidthOrWeight, userId);
            return;
        }

        this.tableSetupColumnStatus.IncrementIntercept();

        if (label == null ||
            label[0] == 0 ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.tableSetupColumnStatus.IncrementPassthrough();
            original(label, flags, initWidthOrWeight, userId);
            return;
        }

        var callLabel = label;
        try
        {
            if (TryCreateSpanFromNullTerminated(label, out var utf8Span) && !utf8Span.IsEmpty)
            {
                var doubleHashIdx = ImGuiIdHelper.FindDoubleHashUtf8(utf8Span);
                var visibleSpan = doubleHashIdx >= 0 ? utf8Span[..doubleHashIdx] : utf8Span;
                var hasNoVisibleText = visibleSpan.IsEmpty ||
                                       ((flags & ImGuiTableColumnFlags.NoHeaderLabel) != 0 && IsAsciiWhitespaceOnly(visibleSpan));

                if (hasNoVisibleText)
                {
                    this.tableSetupColumnStatus.IncrementPassthrough();
                }
                else
                {
                    if (this.ShouldRecordForPlugin(ctx.InternalName))
                    {
                        this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "TableColumn", stripImGuiId: doubleHashIdx >= 0, ctx.Snapshot);
                    }

                    if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                    {
                        this.tableSetupColumnStatus.IncrementPassthrough();
                    }
                    else if (GlyphGuard.CanTranslateWithFallback(utf8Span, out _))
                    {
                        byte* transPtr;
                        var matched = doubleHashIdx < 0
                            ? ctx.Snapshot.TryGetRawTranslation(utf8Span, out transPtr, out _)
                            : ctx.Snapshot.TryGetIdSafeTranslation(utf8Span, out transPtr, out _);

                        if (matched && transPtr != null)
                        {
                            this.tableSetupColumnStatus.IncrementTranslationHit();
                            callLabel = transPtr;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            original(callLabel, flags, initWidthOrWeight, userId);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourTableHeader(byte* label)
    {
        var original = this.tableHeaderHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(label);
            return;
        }

        this.tableHeaderStatus.IncrementIntercept();

        if (label == null ||
            label[0] == 0 ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.tableHeaderStatus.IncrementPassthrough();
            original(label);
            return;
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (TryCreateSpanFromNullTerminated(label, out var utf8Span) && !utf8Span.IsEmpty)
            {
                if (ImGuiIdHelper.ContainsCjkUtf8(utf8Span))
                {
                    this.tableHeaderStatus.IncrementPassthrough();
                    if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var existingCjkFallback))
                    {
                        fallbackFont = existingCjkFallback;
                    }
                }
                else
                {
                    if (this.ShouldRecordForPlugin(ctx.InternalName))
                    {
                        this.recorder.RecordUtf8(ctx.InternalName, ctx.PluginVersion, utf8Span, "TableHeader", stripImGuiId: true, ctx.Snapshot);
                    }

                    if (!this.configuration.GlobalEnabled || ctx.Snapshot == null)
                    {
                        this.tableHeaderStatus.IncrementPassthrough();
                    }
                    else if (GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
                             ctx.Snapshot.TryGetIdSafeTranslation(utf8Span, out var transPtr, out _) &&
                             transPtr != null)
                    {
                        this.tableHeaderStatus.IncrementTranslationHit();
                        callLabel = transPtr;
                        fallbackFont = candidateFallback;
                    }
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            original(callLabel);
        }
        finally
        {
            highLevelHookDepth--;
        }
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

    private byte DetourInputTextWithHint(
        byte* label,
        byte* hint,
        byte* buf,
        nuint bufSize,
        ImGuiInputTextFlags flags,
        nint callback,
        void* userData)
    {
        var original = this.inputTextWithHintHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, hint, buf, bufSize, flags, callback, userData);
        }

        this.inputTextWithHintStatus.IncrementIntercept();

        if ((label == null && hint == null) ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.inputTextWithHintStatus.IncrementPassthrough();
            return original(label, hint, buf, bufSize, flags, callback, userData);
        }

        var callLabel = label;
        var callHint = hint;
        ImFont* fallbackFont = null;
        try
        {
            var isPassthrough = !this.configuration.GlobalEnabled || ctx.Snapshot == null;
            if (isPassthrough)
            {
                this.inputTextWithHintStatus.IncrementPassthrough();
            }

            if (label != null && this.TryTranslateIdSafeControl(ctx, label, "InputLabel", this.inputTextWithHintStatus, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                if (labelFallback != null)
                {
                    fallbackFont = labelFallback;
                }
            }

            if (hint != null && this.TryTranslateRawControl(ctx, hint, "InputHint", this.inputTextWithHintStatus, out var transHint, out var hintFallback, countPassthrough: false))
            {
                callHint = transHint;
                if (hintFallback != null)
                {
                    fallbackFont = hintFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, callHint, buf, bufSize, flags, callback, userData);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourSliderScalar(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.sliderScalarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, pMin, pMax, format, flags);
        }

        this.sliderScalarStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.sliderScalarStatus.IncrementPassthrough();
            return original(label, dataType, pData, pMin, pMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Slider", this.sliderScalarStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, pMin, pMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourSliderScalarN(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.sliderScalarNHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, components, pMin, pMax, format, flags);
        }

        this.sliderScalarNStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.sliderScalarNStatus.IncrementPassthrough();
            return original(label, dataType, pData, components, pMin, pMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Slider", this.sliderScalarNStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, pMin, pMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourSliderAngle(
        byte* label,
        float* vRad,
        float vDegreesMin,
        float vDegreesMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.sliderAngleHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, vRad, vDegreesMin, vDegreesMax, format, flags);
        }

        this.sliderAngleStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.sliderAngleStatus.IncrementPassthrough();
            return original(label, vRad, vDegreesMin, vDegreesMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Slider", this.sliderAngleStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vRad, vDegreesMin, vDegreesMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourVSliderScalar(
        byte* label,
        Vector2 size,
        ImGuiDataType dataType,
        void* pData,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.vSliderScalarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, size, dataType, pData, pMin, pMax, format, flags);
        }

        this.vSliderScalarStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.vSliderScalarStatus.IncrementPassthrough();
            return original(label, size, dataType, pData, pMin, pMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Slider", this.vSliderScalarStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, size, dataType, pData, pMin, pMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourDragScalar(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        float vSpeed,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.dragScalarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, vSpeed, pMin, pMax, format, flags);
        }

        this.dragScalarStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.dragScalarStatus.IncrementPassthrough();
            return original(label, dataType, pData, vSpeed, pMin, pMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Drag", this.dragScalarStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, vSpeed, pMin, pMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourDragScalarN(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        float vSpeed,
        void* pMin,
        void* pMax,
        byte* format,
        ImGuiSliderFlags flags)
    {
        var original = this.dragScalarNHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, components, vSpeed, pMin, pMax, format, flags);
        }

        this.dragScalarNStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.dragScalarNStatus.IncrementPassthrough();
            return original(label, dataType, pData, components, vSpeed, pMin, pMax, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Drag", this.dragScalarNStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, vSpeed, pMin, pMax, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourDragFloatRange2(
        byte* label,
        float* vCurrentMin,
        float* vCurrentMax,
        float vSpeed,
        float vMin,
        float vMax,
        byte* format,
        byte* formatMax,
        ImGuiSliderFlags flags)
    {
        var original = this.dragFloatRange2Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        this.dragFloatRange2Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.dragFloatRange2Status.IncrementPassthrough();
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Drag", this.dragFloatRange2Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourDragIntRange2(
        byte* label,
        int* vCurrentMin,
        int* vCurrentMax,
        float vSpeed,
        int vMin,
        int vMax,
        byte* format,
        byte* formatMax,
        ImGuiSliderFlags flags)
    {
        var original = this.dragIntRange2Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        this.dragIntRange2Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.dragIntRange2Status.IncrementPassthrough();
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "Drag", this.dragIntRange2Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourInputTextEx(
        byte* label,
        byte* hint,
        byte* buf,
        int bufSize,
        Vector2 sizeArg,
        ImGuiInputTextFlags flags,
        nint callback,
        void* userData)
    {
        var original = this.inputTextExHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, hint, buf, bufSize, sizeArg, flags, callback, userData);
        }

        this.inputTextExStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            (label == null && hint == null) ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.inputTextExStatus.IncrementPassthrough();
            return original(label, hint, buf, bufSize, sizeArg, flags, callback, userData);
        }

        var callLabel = label;
        var callHint = hint;
        ImFont* fallbackFont = null;
        try
        {
            var isPassthrough = !this.configuration.GlobalEnabled || ctx.Snapshot == null;
            if (isPassthrough)
            {
                this.inputTextExStatus.IncrementPassthrough();
            }

            if (label != null && this.TryTranslateIdSafeControl(ctx, label, "InputLabel", this.inputTextExStatus, out var transLabel, out var labelFallback, countPassthrough: false))
            {
                callLabel = transLabel;
                if (labelFallback != null)
                {
                    fallbackFont = labelFallback;
                }
            }

            if (hint != null && this.TryTranslateRawControl(ctx, hint, "InputHint", this.inputTextExStatus, out var transHint, out var hintFallback, countPassthrough: false))
            {
                callHint = transHint;
                if (hintFallback != null)
                {
                    fallbackFont = hintFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, callHint, buf, bufSize, sizeArg, flags, callback, userData);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourInputScalar(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        void* pStep,
        void* pStepFast,
        byte* format,
        ImGuiInputTextFlags flags)
    {
        var original = this.inputScalarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, pStep, pStepFast, format, flags);
        }

        this.inputScalarStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.inputScalarStatus.IncrementPassthrough();
            return original(label, dataType, pData, pStep, pStepFast, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "InputScalar", this.inputScalarStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, pStep, pStepFast, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourInputScalarN(
        byte* label,
        ImGuiDataType dataType,
        void* pData,
        int components,
        void* pStep,
        void* pStepFast,
        byte* format,
        ImGuiInputTextFlags flags)
    {
        var original = this.inputScalarNHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, dataType, pData, components, pStep, pStepFast, format, flags);
        }

        this.inputScalarNStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.inputScalarNStatus.IncrementPassthrough();
            return original(label, dataType, pData, components, pStep, pStepFast, format, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "InputScalar", this.inputScalarNStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, pStep, pStepFast, format, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourColorEdit3(byte* label, float* col, ImGuiColorEditFlags flags)
    {
        var original = this.colorEdit3Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, col, flags);
        }

        this.colorEdit3Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.colorEdit3Status.IncrementPassthrough();
            return original(label, col, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "ColorEdit", this.colorEdit3Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, col, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourColorEdit4(byte* label, float* col, ImGuiColorEditFlags flags)
    {
        var original = this.colorEdit4Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, col, flags);
        }

        this.colorEdit4Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.colorEdit4Status.IncrementPassthrough();
            return original(label, col, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "ColorEdit", this.colorEdit4Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, col, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourColorPicker3(byte* label, float* col, ImGuiColorEditFlags flags)
    {
        var original = this.colorPicker3Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, col, flags);
        }

        this.colorPicker3Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.colorPicker3Status.IncrementPassthrough();
            return original(label, col, flags);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "ColorPicker", this.colorPicker3Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, col, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourColorPicker4(byte* label, float* col, ImGuiColorEditFlags flags, float* refCol)
    {
        var original = this.colorPicker4Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, col, flags, refCol);
        }

        this.colorPicker4Status.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.colorPicker4Status.IncrementPassthrough();
            return original(label, col, flags, refCol);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "ColorPicker", this.colorPicker4Status, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, col, flags, refCol);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBeginMenu(byte* label, byte enabled)
    {
        var original = this.beginMenuHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(label, enabled);
        }

        this.beginMenuStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            label == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.beginMenuStatus.IncrementPassthrough();
            return original(label, enabled);
        }

        var callLabel = label;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, label, "MenuItem", this.beginMenuStatus, out var transPtr, out fallbackFont))
            {
                callLabel = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, enabled);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBeginPopupModal(byte* name, byte* pOpen, ImGuiWindowFlags flags)
    {
        var original = this.beginPopupModalHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(name, pOpen, flags);
        }

        this.beginPopupModalStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            name == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            if (name != null && !this.translatedWindowNames.IsEmpty)
            {
                this.RemoveTranslatedWindowName(name);
            }

            if (highLevelHookDepth == 0 && name != null && !this.windowGeometryStates.IsEmpty)
            {
                this.SyncWindowGeometryBackToOriginal(name, flags);
            }

            this.beginPopupModalStatus.IncrementPassthrough();
            return original(name, pOpen, flags);
        }

        var callName = name;
        WindowGeometrySyncState? geometrySyncState = null;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateIdSafeControl(ctx, name, "WindowTitle", this.beginPopupModalStatus, out var transPtr, out fallbackFont))
            {
                callName = transPtr;
                this.RecordTranslatedWindowName(name, transPtr);
                geometrySyncState = this.PrepareTranslatedWindowGeometry(name, transPtr, flags);
            }
            else if (this.SyncWindowGeometryBackToOriginal(name, flags) || !this.translatedWindowNames.IsEmpty)
            {
                this.RemoveTranslatedWindowName(name);
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            var result = original(callName, pOpen, flags);
            if (geometrySyncState != null && callName != name)
            {
                this.MirrorTranslatedWindowToOriginalSettings(name, callName, flags, geometrySyncState);
            }

            return result;
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private void DetourProgressBar(float fraction, Vector2 sizeArg, byte* overlay)
    {
        var original = this.progressBarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            original(fraction, sizeArg, overlay);
            return;
        }

        this.progressBarStatus.IncrementIntercept();

        if (highLevelHookDepth > 0 ||
            overlay == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            this.progressBarStatus.IncrementPassthrough();
            original(fraction, sizeArg, overlay);
            return;
        }

        var callOverlay = overlay;
        ImFont* fallbackFont = null;
        try
        {
            if (this.TryTranslateRawControl(ctx, overlay, "ProgressBar", this.progressBarStatus, out var transPtr, out fallbackFont))
            {
                callOverlay = transPtr;
            }
        }
        catch
        {
            // Fallback to original
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            original(fraction, sizeArg, callOverlay);
        }
        finally
        {
            highLevelHookDepth--;
        }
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
    private static bool TryCreateSpanFromNullTerminated(byte* ptr, out ReadOnlySpan<byte> span)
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
        this.translatedWindowNames.Clear();
        this.windowGeometryStates.Clear();
    }

    private nint DetourFindWindowByName(byte* name)
    {
        var original = this.findWindowByNameHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return original(name);
        }

        this.findWindowByNameStatus.IncrementIntercept();

        var found = original(name);
        if (found != 0 || name == null || inWindowNameLookup || this.translatedWindowNames.IsEmpty)
        {
            this.findWindowByNameStatus.IncrementPassthrough();
            return found;
        }

        inWindowNameLookup = true;
        try
        {
            if (this.TryGetTranslatedWindowName(name, out var translatedUtf8))
            {
                fixed (byte* transPtr = translatedUtf8)
                {
                    var remapped = original(transPtr);
                    if (remapped != 0)
                    {
                        this.findWindowByNameStatus.IncrementTranslationHit();
                        return remapped;
                    }
                }
            }
        }
        catch
        {
            // Fallback to original result
        }
        finally
        {
            inWindowNameLookup = false;
        }

        this.findWindowByNameStatus.IncrementPassthrough();
        return 0;
    }

    private void DetourSetWindowPosStr(byte* name, Vector2 pos, ImGuiCond cond)
    {
        var original = this.setWindowPosStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 || name == null || this.translatedWindowNames.IsEmpty)
        {
            original(name, pos, cond);
            return;
        }

        this.setWindowPosStrStatus.IncrementIntercept();
        try
        {
            if (this.TryGetTranslatedWindowName(name, out var translatedUtf8))
            {
                this.setWindowPosStrStatus.IncrementTranslationHit();
                fixed (byte* transPtr = translatedUtf8)
                {
                    original(transPtr, pos, cond);
                    return;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        this.setWindowPosStrStatus.IncrementPassthrough();
        original(name, pos, cond);
    }

    private void DetourSetWindowSizeStr(byte* name, Vector2 size, ImGuiCond cond)
    {
        var original = this.setWindowSizeStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 || name == null || this.translatedWindowNames.IsEmpty)
        {
            original(name, size, cond);
            return;
        }

        this.setWindowSizeStrStatus.IncrementIntercept();
        try
        {
            if (this.TryGetTranslatedWindowName(name, out var translatedUtf8))
            {
                this.setWindowSizeStrStatus.IncrementTranslationHit();
                fixed (byte* transPtr = translatedUtf8)
                {
                    original(transPtr, size, cond);
                    return;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        this.setWindowSizeStrStatus.IncrementPassthrough();
        original(name, size, cond);
    }

    private void DetourSetWindowCollapsedStr(byte* name, byte collapsed, ImGuiCond cond)
    {
        var original = this.setWindowCollapsedStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 || name == null || this.translatedWindowNames.IsEmpty)
        {
            original(name, collapsed, cond);
            return;
        }

        this.setWindowCollapsedStrStatus.IncrementIntercept();
        try
        {
            if (this.TryGetTranslatedWindowName(name, out var translatedUtf8))
            {
                this.setWindowCollapsedStrStatus.IncrementTranslationHit();
                fixed (byte* transPtr = translatedUtf8)
                {
                    original(transPtr, collapsed, cond);
                    return;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        this.setWindowCollapsedStrStatus.IncrementPassthrough();
        original(name, collapsed, cond);
    }

    private void DetourSetWindowFocusStr(byte* name)
    {
        var original = this.setWindowFocusStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 || name == null || this.translatedWindowNames.IsEmpty)
        {
            original(name);
            return;
        }

        this.setWindowFocusStrStatus.IncrementIntercept();
        try
        {
            if (this.TryGetTranslatedWindowName(name, out var translatedUtf8))
            {
                this.setWindowFocusStrStatus.IncrementTranslationHit();
                fixed (byte* transPtr = translatedUtf8)
                {
                    original(transPtr);
                    return;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        this.setWindowFocusStrStatus.IncrementPassthrough();
        original(name);
    }

    private void RecordTranslatedWindowName(byte* originalPtr, byte* translatedPtr)
    {
        if (originalPtr == null || translatedPtr == null || originalPtr == translatedPtr)
        {
            return;
        }

        if (!TryCreateSpanFromNullTerminated(originalPtr, out var origSpan) ||
            !TryCreateSpanFromNullTerminated(translatedPtr, out var transSpan))
        {
            return;
        }

        if (origSpan.SequenceEqual(transSpan))
        {
            return;
        }

        var origKey = Encoding.UTF8.GetString(origSpan);
        if (this.translatedWindowNames.TryGetValue(origKey, out var existing) &&
            existing.Length == transSpan.Length + 1 &&
            existing.AsSpan(0, transSpan.Length).SequenceEqual(transSpan))
        {
            return;
        }

        if (this.translatedWindowNames.Count >= MaxTrackedWindowNames &&
            !this.translatedWindowNames.ContainsKey(origKey))
        {
            return;
        }

        var nullTerminated = new byte[transSpan.Length + 1];
        transSpan.CopyTo(nullTerminated);
        nullTerminated[transSpan.Length] = 0;
        this.translatedWindowNames[origKey] = nullTerminated;
    }

    private void RemoveTranslatedWindowName(byte* originalPtr)
    {
        if (originalPtr == null || this.translatedWindowNames.IsEmpty)
        {
            return;
        }

        if (TryCreateSpanFromNullTerminated(originalPtr, out var origSpan))
        {
            var origKey = Encoding.UTF8.GetString(origSpan);
            this.translatedWindowNames.TryRemove(origKey, out _);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ImGuiWindow* FindWindowByNameRaw(byte* windowName)
    {
        if (windowName == null || this.findWindowByNameHook is null)
        {
            return null;
        }

        var ptr = this.findWindowByNameHook.Original(windowName);
        return ptr != 0 ? (ImGuiWindow*)ptr : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFiniteVector(Vector2 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidSize(Vector2 size)
        => float.IsFinite(size.X) && float.IsFinite(size.Y) && size.X > 0f && size.Y > 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ImVec2Ih ToImVec2Ih(Vector2 value)
    {
        return new ImVec2Ih
        {
            X = (short)Math.Clamp(MathF.Round(value.X), (float)short.MinValue, (float)short.MaxValue),
            Y = (short)Math.Clamp(MathF.Round(value.Y), (float)short.MinValue, (float)short.MaxValue),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ResetMirroredSnapshot(WindowGeometrySyncState state)
    {
        state.LastMirroredPos = new Vector2(float.NaN, float.NaN);
        state.LastMirroredSize = new Vector2(float.NaN, float.NaN);
        state.LastMirroredCollapsed = byte.MaxValue;
        state.LastMirroredDockId = uint.MaxValue;
    }

    private WindowGeometrySyncState? PrepareTranslatedWindowGeometry(
        byte* origName,
        byte* transName,
        ImGuiWindowFlags flags)
    {
        if (origName == null ||
            transName == null ||
            origName == transName ||
            (flags & ImGuiWindowFlags.NoSavedSettings) != 0)
        {
            return null;
        }

        try
        {
            var origId = ImGuiP.ImHashStr(origName, 0u);
            var transId = ImGuiP.ImHashStr(transName, 0u);
            if (origId == 0 || transId == 0 || origId == transId)
            {
                return null;
            }

            if (!TryCreateSpanFromNullTerminated(origName, out var origSpan) ||
                !TryCreateSpanFromNullTerminated(transName, out var transSpan))
            {
                return null;
            }

            var origKey = Encoding.UTF8.GetString(origSpan);
            if (!this.windowGeometryStates.TryGetValue(origKey, out var state))
            {
                if (this.windowGeometryStates.Count >= MaxTrackedWindowNames)
                {
                    return null;
                }

                state = this.windowGeometryStates.GetOrAdd(origKey, static _ => new WindowGeometrySyncState());
            }

            var needsTransUtf8Update = state.LastTranslatedUtf8 == null ||
                                       state.LastTranslatedUtf8.Length != transSpan.Length + 1 ||
                                       !state.LastTranslatedUtf8.AsSpan(0, transSpan.Length).SequenceEqual(transSpan);

            if (!state.LastRenderedTranslated)
            {
                this.SyncWindowGeometryCore(origName, origId, transName, flags);
                state.LastRenderedTranslated = true;
                ResetMirroredSnapshot(state);
            }
            else if (needsTransUtf8Update && state.LastTranslatedUtf8 is { Length: > 1 } prevTransUtf8)
            {
                fixed (byte* prevTransPtr = prevTransUtf8)
                {
                    var prevTransId = ImGuiP.ImHashStr(prevTransPtr, 0u);
                    if (prevTransId != 0 && prevTransId != transId)
                    {
                        if (!this.SyncWindowGeometryCore(prevTransPtr, prevTransId, transName, flags))
                        {
                            this.SyncWindowGeometryCore(origName, origId, transName, flags);
                        }

                        ResetMirroredSnapshot(state);
                    }
                }
            }

            if (needsTransUtf8Update)
            {
                var nullTerminated = new byte[transSpan.Length + 1];
                transSpan.CopyTo(nullTerminated);
                nullTerminated[transSpan.Length] = 0;
                state.LastTranslatedUtf8 = nullTerminated;
            }

            return state;
        }
        catch
        {
            // Never propagate managed exceptions into ImGui rendering
            return null;
        }
    }

    private bool SyncWindowGeometryBackToOriginal(byte* origName, ImGuiWindowFlags flags)
    {
        if (origName == null ||
            this.windowGeometryStates.IsEmpty ||
            (flags & ImGuiWindowFlags.NoSavedSettings) != 0)
        {
            return false;
        }

        try
        {
            if (!TryCreateSpanFromNullTerminated(origName, out var origSpan))
            {
                return false;
            }

            var origKey = Encoding.UTF8.GetString(origSpan);
            if (!this.windowGeometryStates.TryGetValue(origKey, out var state) ||
                !state.LastRenderedTranslated)
            {
                return false;
            }

            state.LastRenderedTranslated = false;
            ResetMirroredSnapshot(state);

            var transUtf8 = state.LastTranslatedUtf8;
            if (transUtf8 is null || transUtf8.Length <= 1)
            {
                return false;
            }

            fixed (byte* transPtr = transUtf8)
            {
                var origId = ImGuiP.ImHashStr(origName, 0u);
                var transId = ImGuiP.ImHashStr(transPtr, 0u);
                if (origId == 0 || transId == 0 || origId == transId)
                {
                    return false;
                }

                this.SyncWindowGeometryCore(transPtr, transId, origName, flags);
            }
        }
        catch
        {
            // Never propagate managed exceptions into ImGui rendering
        }

        return false;
    }

    private bool SyncWindowGeometryCore(
        byte* srcName,
        uint srcId,
        byte* dstName,
        ImGuiWindowFlags flags)
    {
        if (srcName == null || dstName == null || srcId == 0)
        {
            return false;
        }

        var isAutoResize = (flags & ImGuiWindowFlags.AlwaysAutoResize) != 0;

        // Prefer live source ImGuiWindow* when it has valid positive SizeFull
        var srcWin = this.FindWindowByNameRaw(srcName);
        if (srcWin != null && IsFiniteVector(srcWin->Pos) && IsValidSize(srcWin->SizeFull))
        {
            var srcPos = srcWin->Pos;
            var srcSizeFull = srcWin->SizeFull;
            var srcCollapsed = srcWin->Collapsed;
            var srcDockId = srcWin->DockId;

            ImGuiWindowSettings* dstSettings = ImGuiP.FindOrCreateWindowSettings(dstName);
            if (dstSettings != null)
            {
                dstSettings->Pos = ToImVec2Ih(srcPos);
                dstSettings->Size = ToImVec2Ih(srcSizeFull);
                dstSettings->Collapsed = srcCollapsed;
                dstSettings->DockId = srcDockId;
                dstSettings->WantApply = 1;
            }

            var dstWin = this.FindWindowByNameRaw(dstName);
            if (dstWin != null && dstWin != srcWin)
            {
                dstWin->Pos = srcPos;
                dstWin->Collapsed = srcCollapsed;
                if (!isAutoResize)
                {
                    dstWin->SizeFull = srcSizeFull;
                    if (srcCollapsed == 0)
                    {
                        dstWin->Size = srcSizeFull;
                    }
                }
            }

            return true;
        }

        // Fall back to persisted ImGuiWindowSettings* (e.g. loaded from imgui.ini)
        ImGuiWindowSettings* persistedSrc = ImGuiP.FindWindowSettings(srcId);
        if (persistedSrc == null)
        {
            return false;
        }

        // Copy by value before FindOrCreateWindowSettings may reallocate ImGui's SettingsWindows chunk stream
        var srcCopy = *persistedSrc;
        var hasValidSize = srcCopy.Size.X > 0 && srcCopy.Size.Y > 0;
        var hasAnyGeometry = hasValidSize || srcCopy.Pos.X != 0 || srcCopy.Pos.Y != 0 || srcCopy.DockId != 0;
        if (!hasAnyGeometry)
        {
            return false;
        }

        ImGuiWindowSettings* targetSettings = ImGuiP.FindOrCreateWindowSettings(dstName);
        if (targetSettings != null)
        {
            targetSettings->Pos = srcCopy.Pos;
            if (hasValidSize)
            {
                targetSettings->Size = srcCopy.Size;
            }

            targetSettings->ViewportPos = srcCopy.ViewportPos;
            targetSettings->ViewportId = srcCopy.ViewportId;
            targetSettings->DockId = srcCopy.DockId;
            targetSettings->ClassId = srcCopy.ClassId;
            targetSettings->DockOrder = srcCopy.DockOrder;
            targetSettings->Collapsed = srcCopy.Collapsed;
            targetSettings->WantApply = 1;
        }

        var existingDstWin = this.FindWindowByNameRaw(dstName);
        if (existingDstWin != null)
        {
            existingDstWin->Pos = new Vector2(srcCopy.Pos.X, srcCopy.Pos.Y);
            existingDstWin->Collapsed = srcCopy.Collapsed;
            if (!isAutoResize && hasValidSize)
            {
                var sizeVec = new Vector2(srcCopy.Size.X, srcCopy.Size.Y);
                existingDstWin->SizeFull = sizeVec;
                if (srcCopy.Collapsed == 0)
                {
                    existingDstWin->Size = sizeVec;
                }
            }
        }

        return true;
    }

    private void MirrorTranslatedWindowToOriginalSettings(
        byte* origName,
        byte* transName,
        ImGuiWindowFlags flags,
        WindowGeometrySyncState state)
    {
        if (origName == null ||
            transName == null ||
            (flags & ImGuiWindowFlags.NoSavedSettings) != 0)
        {
            return;
        }

        try
        {
            var transWin = this.FindWindowByNameRaw(transName);
            if (transWin == null)
            {
                return;
            }

            var pos = transWin->Pos;
            var sizeFull = transWin->SizeFull;
            var collapsed = transWin->Collapsed;
            var dockId = transWin->DockId;
            if (!IsFiniteVector(pos) || !IsValidSize(sizeFull))
            {
                return;
            }

            if (state.LastMirroredCollapsed == collapsed &&
                state.LastMirroredDockId == dockId &&
                state.LastMirroredPos == pos &&
                state.LastMirroredSize == sizeFull)
            {
                return;
            }

            ImGuiWindowSettings* origSettings = ImGuiP.FindOrCreateWindowSettings(origName);
            if (origSettings == null)
            {
                return;
            }

            var isAutoResize = (flags & ImGuiWindowFlags.AlwaysAutoResize) != 0;
            origSettings->Pos = ToImVec2Ih(pos);
            if (!isAutoResize || origSettings->Size.X <= 0 || origSettings->Size.Y <= 0)
            {
                origSettings->Size = ToImVec2Ih(sizeFull);
            }

            origSettings->Collapsed = collapsed;
            origSettings->DockId = dockId;

            // Keep any dormant original ImGuiWindow* in sync so ImGui's imgui.ini flush on exit does not overwrite with stale geometry
            var origWin = this.FindWindowByNameRaw(origName);
            if (origWin != null && origWin != transWin)
            {
                origWin->Pos = pos;
                origWin->Collapsed = collapsed;
                if (!isAutoResize)
                {
                    origWin->SizeFull = sizeFull;
                    if (collapsed == 0)
                    {
                        origWin->Size = sizeFull;
                    }
                }
            }

            state.LastMirroredPos = pos;
            state.LastMirroredSize = sizeFull;
            state.LastMirroredCollapsed = collapsed;
            state.LastMirroredDockId = dockId;
        }
        catch
        {
            // Never propagate managed exceptions into ImGui rendering
        }
    }

    private bool TryGetTranslatedWindowName(byte* originalPtr, out byte[] translatedUtf8)
    {
        if (originalPtr != null &&
            !this.translatedWindowNames.IsEmpty &&
            TryCreateSpanFromNullTerminated(originalPtr, out var origSpan))
        {
            var origKey = Encoding.UTF8.GetString(origSpan);
            if (this.translatedWindowNames.TryGetValue(origKey, out var mapped) && mapped.Length > 1)
            {
                translatedUtf8 = mapped;
                return true;
            }
        }

        translatedUtf8 = Array.Empty<byte>();
        return false;
    }

    private byte* DetourCalcWordWrapPositionA(ImFont* self, float scale, byte* text, byte* textEnd, float wrapWidth)
    {
        var original = this.calcWordWrapHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.configuration.GlobalEnabled ||
            !this.configuration.EnableCjkWordWrap ||
            self == null ||
            text == null ||
            scale <= 0f ||
            wrapWidth <= 0f)
        {
            return original(self, scale, text, textEnd, wrapWidth);
        }

        this.calcWordWrapStatus.IncrementIntercept();

        try
        {
            if (!CjkWordWrapHelper.ContainsCjkOrFullwidthInLine(text, textEnd))
            {
                this.calcWordWrapStatus.IncrementPassthrough();
                return original(self, scale, text, textEnd, wrapWidth);
            }

            var wrapPos = CjkWordWrapHelper.CalcWordWrapPosition(self, scale, text, textEnd, wrapWidth);
            this.calcWordWrapStatus.IncrementTranslationHit();
            return wrapPos;
        }
        catch
        {
            this.calcWordWrapStatus.IncrementPassthrough();
            return original(self, scale, text, textEnd, wrapWidth);
        }
    }
}
