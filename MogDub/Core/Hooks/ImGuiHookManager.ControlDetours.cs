using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Bindings.ImGui;

namespace MogDub.Core;

public sealed unsafe partial class ImGuiHookManager
{
    private byte DetourButton(byte* label, Vector2 size)
    {
        var original = this.buttonHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "Button", this.buttonStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, size);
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

    private byte DetourSmallButton(byte* label)
    {
        var original = this.smallButtonHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "Button", this.smallButtonStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label);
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

    private byte DetourCheckbox(byte* label, byte* v)
    {
        var original = this.checkboxHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "Checkbox", this.checkboxStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, v);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "CollapsingHeader", this.collapsingHeaderFlagsStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "CollapsingHeader", this.collapsingHeaderBoolPtrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, pVisible, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "Selectable", this.selectableBoolStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, selected, flags, size);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "Selectable", this.selectableBoolPtrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, pSelected, flags, size);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "TabItem", this.beginTabItemStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, pOpen, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "MenuItem", this.menuItemBoolStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, shortcut, selected, enabled);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "MenuItem", this.menuItemBoolPtrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, shortcut, pSelected, enabled);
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

    private byte DetourBeginMenu(byte* label, byte enabled)
    {
        var original = this.beginMenuHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "MenuItem", this.beginMenuStatus, checkReentrancy: true, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, enabled);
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

    private byte DetourRadioButtonBool(byte* label, byte active)
    {
        var original = this.radioButtonBoolHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "RadioButton", this.radioButtonBoolStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, active);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "RadioButton", this.radioButtonIntPtrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, v, vButton);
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

    private byte DetourBeginCombo(byte* label, byte* previewValue, ImGuiComboFlags flags)
    {
        var original = this.beginComboHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareDualLabelDetour(label, "ComboLabel", previewValue, "ComboPreview", this.beginComboStatus, checkReentrancy: false, out var callLabel, out var callPreview, out var fallbackFont))
        {
            return original(label, previewValue, flags);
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

    private struct ComboGetterContext
    {
        public delegate* unmanaged[Cdecl]<void*, int, byte**, byte> OriginalGetter;
        public void* OriginalData;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ComboItemsGetterProxy(void* userData, int idx, byte** outText)
    {
        var proxyCtx = (ComboGetterContext*)userData;
        if (proxyCtx == null || proxyCtx->OriginalGetter == null)
        {
            return 0;
        }

        var ok = proxyCtx->OriginalGetter(proxyCtx->OriginalData, idx, outText);
        if (ok == 0 || outText == null || *outText == null)
        {
            return ok;
        }

        var manager = activeComboHookManager;
        if (manager is null || Volatile.Read(ref manager.disposed) != 0)
        {
            return ok;
        }

        try
        {
            if (manager.TryTranslateComboItem(activeComboDrawContext, *outText, manager.comboFnBoolPtrStatus, out var transPtr, out _) &&
                transPtr != null)
            {
                *outText = transPtr;
            }
        }
        catch
        {
            // Never propagate managed exceptions into native cimgui stack frames
        }

        return ok;
    }

    private byte DetourComboFnBoolPtr(
        byte* label,
        int* currentItem,
        nint itemsGetter,
        void* data,
        int itemsCount,
        int popupMaxHeightInItems)
    {
        var original = this.comboFnBoolPtrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareComboDetour(label, this.comboFnBoolPtrStatus, invalidArgs: itemsGetter == 0, out var ctx, out var callLabel, out var fallbackFont))
        {
            return original(label, currentItem, itemsGetter, data, itemsCount, popupMaxHeightInItems);
        }

        try
        {
            if (fallbackFont == null &&
                this.configuration.GlobalEnabled &&
                ctx.Snapshot != null &&
                !GlyphGuard.CurrentFontSupportsCjk() &&
                itemsCount > 0 &&
                currentItem != null &&
                *currentItem >= 0 &&
                *currentItem < itemsCount)
            {
                var getterFn = (delegate* unmanaged[Cdecl]<void*, int, byte**, byte>)itemsGetter;
                byte* probeText = null;
                if (getterFn(data, *currentItem, &probeText) != 0 &&
                    probeText != null &&
                    TryCreateSpanFromNullTerminated(probeText, out var probeSpan) &&
                    GlyphGuard.CanTranslateWithFallback(probeSpan, out var probeFallback) &&
                    probeFallback != null)
                {
                    fallbackFont = probeFallback;
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        var prevManager = activeComboHookManager;
        var prevDrawCtx = activeComboDrawContext;
        activeComboHookManager = this;
        activeComboDrawContext = ctx;

        var proxyCtx = new ComboGetterContext
        {
            OriginalGetter = (delegate* unmanaged[Cdecl]<void*, int, byte**, byte>)itemsGetter,
            OriginalData = data,
        };

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(
                callLabel,
                currentItem,
                (nint)(delegate* unmanaged[Cdecl]<void*, int, byte**, byte>)&ComboItemsGetterProxy,
                &proxyCtx,
                itemsCount,
                popupMaxHeightInItems);
        }
        finally
        {
            highLevelHookDepth--;
            activeComboHookManager = prevManager;
            activeComboDrawContext = prevDrawCtx;
        }
    }

    private bool TranslateComboItemArray(
        in PluginDrawContext ctx,
        byte** srcItems,
        byte** dstItems,
        int itemsCount,
        HookEntryStatus status,
        ref ImFont* fallbackFont)
    {
        var anyTranslated = false;
        for (var i = 0; i < itemsCount; i++)
        {
            var itemPtr = srcItems[i];
            if (itemPtr != null &&
                this.TryTranslateComboItem(ctx, itemPtr, status, out var transItem, out var itemFallback) &&
                transItem != null)
            {
                dstItems[i] = transItem;
                anyTranslated = true;
                if (itemFallback != null)
                {
                    fallbackFont = itemFallback;
                }
            }
            else
            {
                dstItems[i] = itemPtr;
            }
        }

        return anyTranslated;
    }

    private byte DetourComboStrArr(
        byte* label,
        int* currentItem,
        byte** items,
        int itemsCount,
        int popupMaxHeightInItems)
    {
        var original = this.comboStrArrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareComboDetour(label, this.comboStrArrStatus, invalidArgs: false, out var ctx, out var callLabel, out var fallbackFont))
        {
            return original(label, currentItem, items, itemsCount, popupMaxHeightInItems);
        }

        if (items != null && itemsCount is > 0 and <= 256)
        {
            byte** stackItems = stackalloc byte*[itemsCount];
            var anyTranslated = false;
            try
            {
                anyTranslated = this.TranslateComboItemArray(ctx, items, stackItems, itemsCount, this.comboStrArrStatus, ref fallbackFont);
            }
            catch
            {
                anyTranslated = false;
            }

            highLevelHookDepth++;
            try
            {
                using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
                return original(callLabel, currentItem, anyTranslated ? stackItems : items, itemsCount, popupMaxHeightInItems);
            }
            finally
            {
                highLevelHookDepth--;
            }
        }

        byte*[]? heapItems = null;
        var anyHeapTranslated = false;
        if (items != null && itemsCount is > 256 and <= 4096)
        {
            try
            {
                heapItems = new byte*[itemsCount];
                fixed (byte** pinnedDst = heapItems)
                {
                    anyHeapTranslated = this.TranslateComboItemArray(ctx, items, pinnedDst, itemsCount, this.comboStrArrStatus, ref fallbackFont);
                }
            }
            catch
            {
                anyHeapTranslated = false;
            }
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            if (anyHeapTranslated && heapItems is not null)
            {
                fixed (byte** pinnedItems = heapItems)
                {
                    return original(callLabel, currentItem, pinnedItems, itemsCount, popupMaxHeightInItems);
                }
            }

            return original(callLabel, currentItem, items, itemsCount, popupMaxHeightInItems);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourComboStr(
        byte* label,
        int* currentItem,
        byte* itemsSeparatedByZeros,
        int popupMaxHeightInItems)
    {
        var original = this.comboStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareComboDetour(label, this.comboStrStatus, invalidArgs: false, out var ctx, out var callLabel, out var fallbackFont))
        {
            return original(label, currentItem, itemsSeparatedByZeros, popupMaxHeightInItems);
        }

        byte[]? rebuiltItems = null;
        try
        {
            if (itemsSeparatedByZeros != null && itemsSeparatedByZeros[0] != 0)
            {
                var p = itemsSeparatedByZeros;
                var totalScanned = 0;
                var itemCount = 0;
                var anyTranslated = false;
                using var ms = new MemoryStream(256);

                while (*p != 0 && itemCount < 512 && totalScanned < MaxNullTerminatedProbeBytes * 4)
                {
                    if (!TryCreateSpanFromNullTerminated(p, out var segSpan))
                    {
                        anyTranslated = false;
                        break;
                    }

                    if (this.TryTranslateComboItem(ctx, p, this.comboStrStatus, out var transItem, out var itemFallback) &&
                        transItem != null &&
                        TryCreateSpanFromNullTerminated(transItem, out var transSpan))
                    {
                        ms.Write(transSpan);
                        anyTranslated = true;
                        if (itemFallback != null)
                        {
                            fallbackFont = itemFallback;
                        }
                    }
                    else
                    {
                        ms.Write(segSpan);
                    }

                    ms.WriteByte(0);
                    p += segSpan.Length + 1;
                    totalScanned += segSpan.Length + 1;
                    itemCount++;
                }

                if (anyTranslated)
                {
                    ms.WriteByte(0);
                    rebuiltItems = ms.ToArray();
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
            if (rebuiltItems is not null)
            {
                fixed (byte* pinnedBuf = rebuiltItems)
                {
                    return original(callLabel, currentItem, pinnedBuf, popupMaxHeightInItems);
                }
            }

            return original(callLabel, currentItem, itemsSeparatedByZeros, popupMaxHeightInItems);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourTreeNodeStr(byte* label)
    {
        var original = this.treeNodeStrHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "TreeNode", this.treeNodeStrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "TreeNode", this.treeNodeExStrStatus, checkReentrancy: false, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareDualLabelDetour(label, "InputLabel", hint, "InputHint", this.inputTextWithHintStatus, checkReentrancy: false, out var callLabel, out var callHint, out var fallbackFont))
        {
            return original(label, hint, buf, bufSize, flags, callback, userData);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareDualLabelDetour(label, "InputLabel", hint, "InputHint", this.inputTextExStatus, checkReentrancy: true, out var callLabel, out var callHint, out var fallbackFont))
        {
            return original(label, hint, buf, bufSize, sizeArg, flags, callback, userData);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Slider", format, null, this.sliderScalarStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, pMin, pMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, pMin, pMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Slider", format, null, this.sliderScalarNStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, components, pMin, pMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, pMin, pMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Slider", format, null, this.sliderAngleStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, vRad, vDegreesMin, vDegreesMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vRad, vDegreesMin, vDegreesMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Slider", format, null, this.vSliderScalarStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, size, dataType, pData, pMin, pMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, size, dataType, pData, pMin, pMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Drag", format, null, this.dragScalarStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, vSpeed, pMin, pMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, vSpeed, pMin, pMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Drag", format, null, this.dragScalarNStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, components, vSpeed, pMin, pMax, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, vSpeed, pMin, pMax, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Drag", format, formatMax, this.dragFloatRange2Status, checkReentrancy: true, out var callLabel, out var callFormat, out var callFormatMax, out var fallbackFont))
        {
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, callFormat, callFormatMax, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "Drag", format, formatMax, this.dragIntRange2Status, checkReentrancy: true, out var callLabel, out var callFormat, out var callFormatMax, out var fallbackFont))
        {
            return original(label, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, format, formatMax, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, vCurrentMin, vCurrentMax, vSpeed, vMin, vMax, callFormat, callFormatMax, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "InputScalar", format, null, this.inputScalarStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, pStep, pStepFast, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, pStep, pStepFast, callFormat, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareFormatLabelDetour(label, "InputScalar", format, null, this.inputScalarNStatus, checkReentrancy: true, out var callLabel, out var callFormat, out _, out var fallbackFont))
        {
            return original(label, dataType, pData, components, pStep, pStepFast, format, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            return original(callLabel, dataType, pData, components, pStep, pStepFast, callFormat, flags);
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourColorEdit3(byte* label, float* col, ImGuiColorEditFlags flags)
    {
        var original = this.colorEdit3Hook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "ColorEdit", this.colorEdit3Status, checkReentrancy: true, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, col, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "ColorEdit", this.colorEdit4Status, checkReentrancy: true, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, col, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "ColorPicker", this.colorPicker3Status, checkReentrancy: true, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, col, flags);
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
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(label, "ColorPicker", this.colorPicker4Status, checkReentrancy: true, idSafe: true, out var callLabel, out var fallbackFont))
        {
            return original(label, col, flags, refCol);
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

    private void DetourProgressBar(float fraction, Vector2 sizeArg, byte* overlay)
    {
        var original = this.progressBarHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareSingleLabelDetour(overlay, "ProgressBar", this.progressBarStatus, checkReentrancy: true, idSafe: false, out var callOverlay, out var fallbackFont))
        {
            original(fraction, sizeArg, overlay);
            return;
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
}
