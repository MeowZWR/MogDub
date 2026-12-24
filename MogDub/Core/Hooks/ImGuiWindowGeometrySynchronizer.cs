using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Dalamud.Bindings.ImGui;

namespace MogDub.Core;

internal sealed unsafe class ImGuiWindowGeometrySynchronizer
{
    private const int MaxTrackedWindowNames = 512;
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public sealed class WindowGeometrySyncState
    {
        public readonly byte[] OriginalUtf8;
        public byte[]? LastTranslatedUtf8;
        public bool LastRenderedTranslated;
        public Vector2 LastMirroredPos = new(float.NaN, float.NaN);
        public Vector2 LastMirroredSize = new(float.NaN, float.NaN);
        public byte LastMirroredCollapsed = byte.MaxValue;
        public uint LastMirroredDockId = uint.MaxValue;

        public WindowGeometrySyncState(byte[] originalUtf8)
        {
            this.OriginalUtf8 = originalUtf8;
        }
    }

    private sealed class TranslatedWindowNameEntry
    {
        public readonly byte[] OriginalUtf8;
        public byte[] TranslatedNullTerminatedUtf8;

        public TranslatedWindowNameEntry(byte[] originalUtf8, byte[] translatedNullTerminatedUtf8)
        {
            this.OriginalUtf8 = originalUtf8;
            this.TranslatedNullTerminatedUtf8 = translatedNullTerminatedUtf8;
        }
    }

    public delegate nint FindWindowByNameRawDelegate(byte* windowName);

    private readonly FindWindowByNameRawDelegate findWindowByNameRaw;
    private readonly Lock syncLock = new();
    private readonly Dictionary<ulong, List<TranslatedWindowNameEntry>> translatedNamesByHash = new();
    private readonly Dictionary<ulong, List<WindowGeometrySyncState>> geometryStatesByHash = new();
    private int translatedNameCount;
    private int geometryStateCount;

    public ImGuiWindowGeometrySynchronizer(FindWindowByNameRawDelegate findWindowByNameRaw)
    {
        this.findWindowByNameRaw = findWindowByNameRaw;
    }

    public bool HasTranslatedWindowNames => this.translatedNameCount > 0;

    public bool HasGeometryStates => this.geometryStateCount > 0;

    public void Clear()
    {
        lock (this.syncLock)
        {
            this.translatedNamesByHash.Clear();
            this.geometryStatesByHash.Clear();
            this.translatedNameCount = 0;
            this.geometryStateCount = 0;
        }
    }

    public void RecordTranslatedWindowName(byte* originalPtr, byte* translatedPtr)
    {
        if (originalPtr == null || translatedPtr == null || originalPtr == translatedPtr)
        {
            return;
        }

        if (!ImGuiHookManager.TryCreateSpanFromNullTerminated(originalPtr, out var origSpan) ||
            !ImGuiHookManager.TryCreateSpanFromNullTerminated(translatedPtr, out var transSpan) ||
            origSpan.SequenceEqual(transSpan))
        {
            return;
        }

        var hash = ComputeFnv1a(origSpan);
        lock (this.syncLock)
        {
            if (this.translatedNamesByHash.TryGetValue(hash, out var bucket))
            {
                for (var i = 0; i < bucket.Count; i++)
                {
                    var entry = bucket[i];
                    if (entry.OriginalUtf8.AsSpan().SequenceEqual(origSpan))
                    {
                        var existing = entry.TranslatedNullTerminatedUtf8;
                        if (existing.Length == transSpan.Length + 1 &&
                            existing.AsSpan(0, transSpan.Length).SequenceEqual(transSpan))
                        {
                            return;
                        }

                        entry.TranslatedNullTerminatedUtf8 = CopyNullTerminated(transSpan);
                        return;
                    }
                }
            }

            if (this.translatedNameCount >= MaxTrackedWindowNames)
            {
                return;
            }

            if (bucket is null)
            {
                bucket = new List<TranslatedWindowNameEntry>(1);
                this.translatedNamesByHash[hash] = bucket;
            }

            bucket.Add(new TranslatedWindowNameEntry(origSpan.ToArray(), CopyNullTerminated(transSpan)));
            this.translatedNameCount++;
        }
    }

    public void RemoveTranslatedWindowName(byte* originalPtr)
    {
        if (originalPtr == null || this.translatedNameCount == 0 ||
            !ImGuiHookManager.TryCreateSpanFromNullTerminated(originalPtr, out var origSpan))
        {
            return;
        }

        var hash = ComputeFnv1a(origSpan);
        lock (this.syncLock)
        {
            if (!this.translatedNamesByHash.TryGetValue(hash, out var bucket))
            {
                return;
            }

            for (var i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].OriginalUtf8.AsSpan().SequenceEqual(origSpan))
                {
                    bucket.RemoveAt(i);
                    this.translatedNameCount--;
                    if (bucket.Count == 0)
                    {
                        this.translatedNamesByHash.Remove(hash);
                    }

                    return;
                }
            }
        }
    }

    public bool TryGetTranslatedWindowName(byte* originalPtr, out byte[] translatedUtf8)
    {
        if (originalPtr != null &&
            this.translatedNameCount > 0 &&
            ImGuiHookManager.TryCreateSpanFromNullTerminated(originalPtr, out var origSpan))
        {
            var hash = ComputeFnv1a(origSpan);
            lock (this.syncLock)
            {
                if (this.translatedNamesByHash.TryGetValue(hash, out var bucket))
                {
                    for (var i = 0; i < bucket.Count; i++)
                    {
                        if (bucket[i].OriginalUtf8.AsSpan().SequenceEqual(origSpan))
                        {
                            var mapped = bucket[i].TranslatedNullTerminatedUtf8;
                            if (mapped.Length > 1)
                            {
                                translatedUtf8 = mapped;
                                return true;
                            }

                            break;
                        }
                    }
                }
            }
        }

        translatedUtf8 = Array.Empty<byte>();
        return false;
    }

    public WindowGeometrySyncState? PrepareTranslatedWindowGeometry(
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

            if (!ImGuiHookManager.TryCreateSpanFromNullTerminated(origName, out var origSpan) ||
                !ImGuiHookManager.TryCreateSpanFromNullTerminated(transName, out var transSpan))
            {
                return null;
            }

            var state = this.GetOrCreateGeometryState(origSpan);
            if (state is null)
            {
                return null;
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
                state.LastTranslatedUtf8 = CopyNullTerminated(transSpan);
            }

            return state;
        }
        catch
        {
            return null;
        }
    }

    public void SyncWindowGeometryBackToOriginal(byte* origName, ImGuiWindowFlags flags)
    {
        if (origName == null ||
            this.geometryStateCount == 0 ||
            (flags & ImGuiWindowFlags.NoSavedSettings) != 0)
        {
            return;
        }

        try
        {
            if (!ImGuiHookManager.TryCreateSpanFromNullTerminated(origName, out var origSpan))
            {
                return;
            }

            var state = this.TryFindGeometryState(origSpan);
            if (state is null || !state.LastRenderedTranslated)
            {
                return;
            }

            state.LastRenderedTranslated = false;
            ResetMirroredSnapshot(state);

            var transUtf8 = state.LastTranslatedUtf8;
            if (transUtf8 is null || transUtf8.Length <= 1)
            {
                return;
            }

            fixed (byte* transPtr = transUtf8)
            {
                var origId = ImGuiP.ImHashStr(origName, 0u);
                var transId = ImGuiP.ImHashStr(transPtr, 0u);
                if (origId == 0 || transId == 0 || origId == transId)
                {
                    return;
                }

                this.SyncWindowGeometryCore(transPtr, transId, origName, flags);
            }
        }
        catch
        {
            // Never propagate managed exceptions into ImGui rendering
        }
    }

    public void MirrorTranslatedWindowToOriginalSettings(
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
            var transWin = this.FindWindowRaw(transName);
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

            var origWin = this.FindWindowRaw(origName);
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

    private WindowGeometrySyncState? TryFindGeometryState(ReadOnlySpan<byte> origSpan)
    {
        var hash = ComputeFnv1a(origSpan);
        lock (this.syncLock)
        {
            if (this.geometryStatesByHash.TryGetValue(hash, out var bucket))
            {
                for (var i = 0; i < bucket.Count; i++)
                {
                    if (bucket[i].OriginalUtf8.AsSpan().SequenceEqual(origSpan))
                    {
                        return bucket[i];
                    }
                }
            }
        }

        return null;
    }

    private WindowGeometrySyncState? GetOrCreateGeometryState(ReadOnlySpan<byte> origSpan)
    {
        var hash = ComputeFnv1a(origSpan);
        lock (this.syncLock)
        {
            if (this.geometryStatesByHash.TryGetValue(hash, out var bucket))
            {
                for (var i = 0; i < bucket.Count; i++)
                {
                    if (bucket[i].OriginalUtf8.AsSpan().SequenceEqual(origSpan))
                    {
                        return bucket[i];
                    }
                }
            }

            if (this.geometryStateCount >= MaxTrackedWindowNames)
            {
                return null;
            }

            if (bucket is null)
            {
                bucket = new List<WindowGeometrySyncState>(1);
                this.geometryStatesByHash[hash] = bucket;
            }

            var created = new WindowGeometrySyncState(origSpan.ToArray());
            bucket.Add(created);
            this.geometryStateCount++;
            return created;
        }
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

        var srcWin = this.FindWindowRaw(srcName);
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

            var dstWin = this.FindWindowRaw(dstName);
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

        ImGuiWindowSettings* persistedSrc = ImGuiP.FindWindowSettings(srcId);
        if (persistedSrc == null)
        {
            return false;
        }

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

        var existingDstWin = this.FindWindowRaw(dstName);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ImGuiWindow* FindWindowRaw(byte* windowName)
    {
        if (windowName == null)
        {
            return null;
        }

        var ptr = this.findWindowByNameRaw(windowName);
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

    private static byte[] CopyNullTerminated(ReadOnlySpan<byte> span)
    {
        var copy = new byte[span.Length + 1];
        span.CopyTo(copy);
        copy[span.Length] = 0;
        return copy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeFnv1a(ReadOnlySpan<byte> data)
    {
        var hash = FnvOffsetBasis;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= FnvPrime;
        }

        return hash;
    }
}
