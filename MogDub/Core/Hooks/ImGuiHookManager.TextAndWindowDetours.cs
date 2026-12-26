using System;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;

namespace MogDub.Core;

public sealed unsafe partial class ImGuiHookManager
{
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

                if (!this.configuration.GlobalEnabled)
                {
                    this.drawListAddTextVec2Status.IncrementPassthrough();
                }
                else if (ctx.Snapshot != null &&
                         GlyphGuard.CanTranslateWithFallback(utf8Span, out var candidateFallback) &&
                         ctx.Snapshot.TryGetRawTranslation(utf8Span, out var transPtr, out var transLen) &&
                         transPtr != null)
                {
                    this.drawListAddTextVec2Status.IncrementTranslationHit();
                    callBegin = transPtr;
                    callEnd = transPtr + transLen;
                    fallbackFont = candidateFallback;
                }
                else
                {
                    if (ctx.Snapshot == null)
                    {
                        this.drawListAddTextVec2Status.IncrementPassthrough();
                    }

                    if (GlyphGuard.TryGetUntranslatedCjkFallbackFont(utf8Span, null, out var cjkFallback))
                    {
                        fallbackFont = cjkFallback;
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

                if (!this.configuration.GlobalEnabled)
                {
                    this.drawListAddTextFontPtrStatus.IncrementPassthrough();
                }
                else if (ctx.Snapshot != null &&
                         GlyphGuard.CanTranslateWithFallback(utf8Span, font, out var fallbackFont) &&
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
                else
                {
                    if (ctx.Snapshot == null)
                    {
                        this.drawListAddTextFontPtrStatus.IncrementPassthrough();
                    }

                    if (GlyphGuard.TryGetUntranslatedCjkFallbackFont(utf8Span, font, out var cjkFallback))
                    {
                        callFont = cjkFallback;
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

    private byte DetourBegin(byte* name, byte* pOpen, ImGuiWindowFlags flags)
    {
        var original = this.beginHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareWindowBeginDetour(this.beginStatus, name, flags, out var callName, out var fallbackFont, out var geometrySyncState))
        {
            return original(name, pOpen, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            var result = original(callName, pOpen, flags);
            if (geometrySyncState != null && callName != name)
            {
                this.windowGeometry.MirrorTranslatedWindowToOriginalSettings(name, callName, flags, geometrySyncState);
            }

            return result;
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private byte DetourBeginPopupModal(byte* name, byte* pOpen, ImGuiWindowFlags flags)
    {
        var original = this.beginPopupModalHook!.Original;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.TryPrepareWindowBeginDetour(this.beginPopupModalStatus, name, flags, out var callName, out var fallbackFont, out var geometrySyncState))
        {
            return original(name, pOpen, flags);
        }

        highLevelHookDepth++;
        try
        {
            using var _ = new GlyphGuard.ScopedFallbackFont(fallbackFont);
            var result = original(callName, pOpen, flags);
            if (geometrySyncState != null && callName != name)
            {
                this.windowGeometry.MirrorTranslatedWindowToOriginalSettings(name, callName, flags, geometrySyncState);
            }

            return result;
        }
        finally
        {
            highLevelHookDepth--;
        }
    }

    private bool TryPrepareWindowBeginDetour(
        HookEntryStatus status,
        byte* name,
        ImGuiWindowFlags flags,
        out byte* callName,
        out ImFont* fallbackFont,
        out ImGuiWindowGeometrySynchronizer.WindowGeometrySyncState? geometrySyncState)
    {
        status.IncrementIntercept();
        callName = name;
        fallbackFont = null;
        geometrySyncState = null;

        if (highLevelHookDepth > 0 ||
            name == null ||
            !PluginContextTracker.TryGetCurrent(out var ctx) ||
            ctx.IsBypassed)
        {
            if (name != null && this.windowGeometry.HasTranslatedWindowNames)
            {
                this.windowGeometry.RemoveTranslatedWindowName(name);
            }

            if (highLevelHookDepth == 0 && name != null && this.windowGeometry.HasGeometryStates)
            {
                this.windowGeometry.SyncWindowGeometryBackToOriginal(name, flags);
            }

            status.IncrementPassthrough();
            return false;
        }

        try
        {
            if (this.TryTranslateIdSafeControl(ctx, name, "WindowTitle", status, out var transPtr, out fallbackFont))
            {
                callName = transPtr;
                this.windowGeometry.RecordTranslatedWindowName(name, transPtr);
                geometrySyncState = this.windowGeometry.PrepareTranslatedWindowGeometry(name, transPtr, flags);
            }
            else
            {
                if (this.windowGeometry.HasGeometryStates)
                {
                    this.windowGeometry.SyncWindowGeometryBackToOriginal(name, flags);
                }

                if (this.windowGeometry.HasTranslatedWindowNames)
                {
                    this.windowGeometry.RemoveTranslatedWindowName(name);
                }
            }
        }
        catch
        {
            // Fallback to original
        }

        return true;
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
        if (found != 0 || name == null || inWindowNameLookup || !this.windowGeometry.HasTranslatedWindowNames)
        {
            this.findWindowByNameStatus.IncrementPassthrough();
            return found;
        }

        inWindowNameLookup = true;
        try
        {
            if (this.windowGeometry.TryGetTranslatedWindowName(name, out var translatedUtf8))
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
        if (Volatile.Read(ref this.disposed) != 0 || name == null || !this.windowGeometry.HasTranslatedWindowNames)
        {
            original(name, pos, cond);
            return;
        }

        this.setWindowPosStrStatus.IncrementIntercept();
        try
        {
            if (this.windowGeometry.TryGetTranslatedWindowName(name, out var translatedUtf8))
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
        if (Volatile.Read(ref this.disposed) != 0 || name == null || !this.windowGeometry.HasTranslatedWindowNames)
        {
            original(name, size, cond);
            return;
        }

        this.setWindowSizeStrStatus.IncrementIntercept();
        try
        {
            if (this.windowGeometry.TryGetTranslatedWindowName(name, out var translatedUtf8))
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
        if (Volatile.Read(ref this.disposed) != 0 || name == null || !this.windowGeometry.HasTranslatedWindowNames)
        {
            original(name, collapsed, cond);
            return;
        }

        this.setWindowCollapsedStrStatus.IncrementIntercept();
        try
        {
            if (this.windowGeometry.TryGetTranslatedWindowName(name, out var translatedUtf8))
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
        if (Volatile.Read(ref this.disposed) != 0 || name == null || !this.windowGeometry.HasTranslatedWindowNames)
        {
            original(name);
            return;
        }

        this.setWindowFocusStrStatus.IncrementIntercept();
        try
        {
            if (this.windowGeometry.TryGetTranslatedWindowName(name, out var translatedUtf8))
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
