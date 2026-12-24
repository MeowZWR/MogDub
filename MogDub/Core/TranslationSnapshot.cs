using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using MogDub.Models;

namespace MogDub.Core;

public sealed unsafe class TranslationSnapshot : IDisposable
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;
    private const int ComboBucketCount = 1024;
    private const int MaxComboCacheEntries = 2048;

    private struct Slot
    {
        public ulong Hash;
        public byte* KeyPtr;
        public int KeyLen;
        public byte* RawTranslatedPtr;
        public int RawTranslatedLen;
        public byte* IdSafeTranslatedPtr;
        public int IdSafeTranslatedLen;
    }

    private sealed class ComboCacheNode
    {
        public readonly ulong Hash;
        public readonly byte* KeyPtr;
        public readonly int KeyLen;
        public readonly byte* ValPtr;
        public readonly int ValLen;
        public ComboCacheNode? Next;

        public ComboCacheNode(ulong hash, byte* keyPtr, int keyLen, byte* valPtr, int valLen, ComboCacheNode? next)
        {
            this.Hash = hash;
            this.KeyPtr = keyPtr;
            this.KeyLen = keyLen;
            this.ValPtr = valPtr;
            this.ValLen = valLen;
            this.Next = next;
        }
    }

    private readonly Slot[] slots;
    private readonly int slotMask;
    private readonly Lock translationValuesLock = new();
    private volatile HashSet<string>? translationValues;
    private byte* arenaBase;
    private int disposed;

    // On-demand unmanaged cache for "visible##id" keys (lock-free up to MaxComboCacheEntries, then spills into bounded LRU)
    private readonly Lock comboLock = new();
    private readonly List<nint> comboAllocations = new();
    private ComboCacheNode?[] comboBuckets;
    private int comboEntryCount;
    private int comboOverflowed;

    // Compiled dynamic rules, lazy all-pattern index (recording only), dynamic resolver & bounded LRU cache
    private readonly PatternRuleIndex translatedPatternIndex;
    private readonly Lock allValidPatternLock = new();
    private readonly PatternTranslationEntry[]? rawAllValidPatterns;
    private readonly Action<string>? patternLogWarning;
    private volatile PatternRuleIndex? allValidPatternIndex;
    private readonly DynamicTextTranslator dynamicTranslator;
    private readonly DynamicTranslationCache dynamicCache;

    private readonly long staticMemoryBytes;
    private long extraDynamicMemoryBytes;

    public string InternalName { get; }

    public TranslationSource Source { get; }

    public int EntryCount { get; }

    public int PatternCount => this.translatedPatternIndex.Count;

    public long EstimatedMemoryBytes
        => this.staticMemoryBytes +
           Volatile.Read(ref this.extraDynamicMemoryBytes) +
           this.dynamicCache.EstimatedMemoryBytes;

    public TranslationSnapshot(
        string internalName,
        TranslationSource source,
        IReadOnlyDictionary<string, TranslationEntry> entries,
        IReadOnlyList<PatternTranslationEntry>? patterns = null,
        Action<nint>? enqueueDeferredFree = null,
        Action<string>? logWarning = null)
    {
        this.InternalName = internalName;
        this.Source = source;
        this.patternLogWarning = logWarning;
        this.dynamicCache = new DynamicTranslationCache(enqueueDeferredFree);

        var validPairs = new List<(byte[] KeyUtf8, byte[] RawUtf8, byte[] IdSafeUtf8)>();
        long totalBytes = 0;

        foreach (var (key, entry) in entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null || string.IsNullOrWhiteSpace(entry.Translation))
            {
                continue;
            }

            var keyUtf8 = Encoding.UTF8.GetBytes(key);
            var rawUtf8 = Encoding.UTF8.GetBytes(entry.Translation);
            var idSafeText = string.Concat(entry.Translation, "###", key);
            var idSafeUtf8 = Encoding.UTF8.GetBytes(idSafeText);

            validPairs.Add((keyUtf8, rawUtf8, idSafeUtf8));
            totalBytes += (long)keyUtf8.Length + 1 + rawUtf8.Length + 1 + idSafeUtf8.Length + 1;
        }

        this.EntryCount = validPairs.Count;

        // Power-of-two capacity at <= 50% load factor (minimum 16)
        var capacity = 16;
        while (capacity < validPairs.Count * 2)
        {
            capacity <<= 1;
        }

        this.slots = new Slot[capacity];
        this.slotMask = capacity - 1;
        this.comboBuckets = new ComboCacheNode?[ComboBucketCount];

        if (totalBytes > 0)
        {
            this.arenaBase = (byte*)NativeMemory.Alloc((nuint)totalBytes);
            nuint cursor = 0;

            for (var i = 0; i < validPairs.Count; i++)
            {
                var (keyUtf8, rawUtf8, idSafeUtf8) = validPairs[i];

                var keyPtr = this.arenaBase + cursor;
                WriteNullTerminated(keyUtf8, keyPtr);
                cursor += (nuint)keyUtf8.Length + 1;

                var rawPtr = this.arenaBase + cursor;
                WriteNullTerminated(rawUtf8, rawPtr);
                cursor += (nuint)rawUtf8.Length + 1;

                var idSafePtr = this.arenaBase + cursor;
                WriteNullTerminated(idSafeUtf8, idSafePtr);
                cursor += (nuint)idSafeUtf8.Length + 1;

                var hash = ComputeFnv1a(keyUtf8);
                var idx = (int)(hash & (ulong)this.slotMask);

                while (this.slots[idx].KeyPtr != null)
                {
                    if (this.slots[idx].Hash == hash &&
                        BytesEqual(this.slots[idx].KeyPtr, this.slots[idx].KeyLen, keyUtf8))
                    {
                        break;
                    }

                    idx = (idx + 1) & this.slotMask;
                }

                this.slots[idx] = new Slot
                {
                    Hash = hash,
                    KeyPtr = keyPtr,
                    KeyLen = keyUtf8.Length,
                    RawTranslatedPtr = rawPtr,
                    RawTranslatedLen = rawUtf8.Length,
                    IdSafeTranslatedPtr = idSafePtr,
                    IdSafeTranslatedLen = idSafeUtf8.Length,
                };
            }
        }

        this.translatedPatternIndex = PatternRuleEngine.CompileRuntimeIndex(
            internalName,
            patterns,
            translatedOnly: true,
            logWarning,
            out var hasUntranslatedPatterns);

        if (hasUntranslatedPatterns && patterns is { Count: > 0 })
        {
            var copy = new List<PatternTranslationEntry>(patterns.Count);
            for (var i = 0; i < patterns.Count; i++)
            {
                if (patterns[i] is { } p)
                {
                    copy.Add(p.Clone());
                }
            }

            this.rawAllValidPatterns = copy.Count > 0 ? copy.ToArray() : null;
        }
        else
        {
            this.allValidPatternIndex = this.translatedPatternIndex;
        }

        this.dynamicTranslator = new DynamicTextTranslator(this, this.translatedPatternIndex);

        var patternMemoryBytes = this.translatedPatternIndex.EstimateMemoryBytes();
        this.staticMemoryBytes =
            totalBytes +
            24L + ((long)this.slots.Length * sizeof(Slot)) +
            24L + ((long)this.comboBuckets.Length * 8L) +
            patternMemoryBytes;
    }

    public static bool TryCompileTemplate(
        string template,
        string translation,
        out Regex? regex,
        out string compiledReplace,
        out string? error)
        => PatternRuleEngine.TryCompileTemplate(template, translation, out regex, out compiledReplace, out error);

    public bool MatchesAnyPattern(string visibleText)
    {
        if (Volatile.Read(ref this.disposed) != 0 || string.IsNullOrEmpty(visibleText))
        {
            return false;
        }

        var index = this.GetOrBuildAllValidPatternIndex();
        return index.Count > 0 && index.MatchesAny(visibleText);
    }

    public bool MatchesTranslatedPattern(string visibleText)
    {
        if (Volatile.Read(ref this.disposed) != 0 ||
            this.translatedPatternIndex.Count == 0 ||
            string.IsNullOrEmpty(visibleText))
        {
            return false;
        }

        return this.translatedPatternIndex.MatchesAny(visibleText);
    }

    public bool ContainsKey(string key)
    {
        if (Volatile.Read(ref this.disposed) != 0 || this.EntryCount == 0 || string.IsNullOrEmpty(key))
        {
            return false;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(key.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stackBuf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(key, stackBuf);
            return this.TryFindSlot(stackBuf[..len], out _);
        }

        var heapBuf = Encoding.UTF8.GetBytes(key);
        return this.TryFindSlot(heapBuf, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetStaticRawUtf8(ReadOnlySpan<byte> utf8, out byte* rawPtr, out int rawLen)
    {
        if (this.EntryCount > 0 && this.TryFindSlot(utf8, out var slotIdx))
        {
            rawPtr = this.slots[slotIdx].RawTranslatedPtr;
            rawLen = this.slots[slotIdx].RawTranslatedLen;
            return true;
        }

        rawPtr = null;
        rawLen = 0;
        return false;
    }

    public bool TryGetRawTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        if (Volatile.Read(ref this.disposed) != 0 || originalUtf8.IsEmpty)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        if (this.EntryCount > 0 && this.TryFindSlot(originalUtf8, out var slotIndex))
        {
            translatedPtr = this.slots[slotIndex].RawTranslatedPtr;
            translatedByteLen = this.slots[slotIndex].RawTranslatedLen;
            return true;
        }

        return this.TryGetDynamicRawTranslation(originalUtf8, out translatedPtr, out translatedByteLen);
    }

    public bool TryTranslatePlainText(string originalText, out string translatedText)
    {
        if (Volatile.Read(ref this.disposed) != 0 || string.IsNullOrEmpty(originalText))
        {
            translatedText = string.Empty;
            return false;
        }

        byte* translatedPtr;
        int translatedByteLen;
        bool matched;

        var maxBytes = Encoding.UTF8.GetMaxByteCount(originalText.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stackBuf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(originalText, stackBuf);
            matched = this.TryGetRawTranslation(stackBuf[..len], out translatedPtr, out translatedByteLen);
        }
        else
        {
            var heapBuf = Encoding.UTF8.GetBytes(originalText);
            matched = this.TryGetRawTranslation(heapBuf, out translatedPtr, out translatedByteLen);
        }

        if (!matched || translatedPtr == null || translatedByteLen <= 0)
        {
            translatedText = string.Empty;
            return false;
        }

        var candidate = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(translatedPtr, translatedByteLen));
        if (string.IsNullOrWhiteSpace(candidate) || string.Equals(candidate, originalText, StringComparison.Ordinal))
        {
            translatedText = string.Empty;
            return false;
        }

        translatedText = candidate;
        return true;
    }

    public bool TryGetIdSafeTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        if (Volatile.Read(ref this.disposed) != 0 || originalUtf8.IsEmpty)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var doubleHashIdx = ImGuiIdHelper.FindDoubleHashUtf8(originalUtf8);
        if (doubleHashIdx < 0)
        {
            if (this.EntryCount > 0 && this.TryFindSlot(originalUtf8, out var slotIndex))
            {
                translatedPtr = this.slots[slotIndex].IdSafeTranslatedPtr;
                translatedByteLen = this.slots[slotIndex].IdSafeTranslatedLen;
                return true;
            }

            return this.TryGetDynamicIdSafeTranslation(originalUtf8, doubleHashIdx: -1, out translatedPtr, out translatedByteLen);
        }

        if (doubleHashIdx == 0)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var visibleUtf8 = originalUtf8[..doubleHashIdx];
        if (this.EntryCount > 0 && this.TryFindSlot(visibleUtf8, out var visibleSlotIndex))
        {
            var rawTransPtr = this.slots[visibleSlotIndex].RawTranslatedPtr;
            var rawTransLen = this.slots[visibleSlotIndex].RawTranslatedLen;
            var suffixUtf8 = originalUtf8[doubleHashIdx..];

            return this.GetOrCreateComboTranslation(originalUtf8, rawTransPtr, rawTransLen, suffixUtf8, out translatedPtr, out translatedByteLen);
        }

        return this.TryGetDynamicIdSafeTranslation(originalUtf8, doubleHashIdx, out translatedPtr, out translatedByteLen);
    }

    public bool IsKnownTranslationValue(string text)
    {
        if (Volatile.Read(ref this.disposed) != 0 || this.EntryCount == 0 || string.IsNullOrEmpty(text))
        {
            return false;
        }

        var set = this.translationValues;
        if (set is null)
        {
            lock (this.translationValuesLock)
            {
                set = this.translationValues;
                if (set is null)
                {
                    if (Volatile.Read(ref this.disposed) != 0 || this.arenaBase == null)
                    {
                        return false;
                    }

                    set = new HashSet<string>(this.EntryCount, StringComparer.Ordinal);
                    long bytes = (long)this.EntryCount * 16L;
                    for (var i = 0; i < this.slots.Length; i++)
                    {
                        var rawPtr = this.slots[i].RawTranslatedPtr;
                        var rawLen = this.slots[i].RawTranslatedLen;
                        if (rawPtr != null && rawLen > 0)
                        {
                            var val = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(rawPtr, rawLen));
                            if (set.Add(val))
                            {
                                bytes += 24L + ((long)val.Length * 2L);
                            }
                        }
                    }

                    this.translationValues = set;
                    Interlocked.Add(ref this.extraDynamicMemoryBytes, bytes);
                }
            }
        }

        return set.Contains(text);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        lock (this.translationValuesLock)
        {
            if (this.arenaBase != null)
            {
                NativeMemory.Free(this.arenaBase);
                this.arenaBase = null;
            }

            this.translationValues = null;
        }

        lock (this.comboLock)
        {
            for (var i = 0; i < this.comboAllocations.Count; i++)
            {
                var ptr = (void*)this.comboAllocations[i];
                if (ptr != null)
                {
                    NativeMemory.Free(ptr);
                }
            }

            this.comboAllocations.Clear();
            Array.Clear(this.comboBuckets);
            this.comboEntryCount = 0;
            Volatile.Write(ref this.comboOverflowed, 0);
        }

        this.dynamicCache.Dispose();
        Interlocked.Exchange(ref this.extraDynamicMemoryBytes, 0);
    }

    private PatternRuleIndex GetOrBuildAllValidPatternIndex()
    {
        var existing = this.allValidPatternIndex;
        if (existing is not null)
        {
            return existing;
        }

        lock (this.allValidPatternLock)
        {
            existing = this.allValidPatternIndex;
            if (existing is not null)
            {
                return existing;
            }

            if (Volatile.Read(ref this.disposed) != 0 || this.rawAllValidPatterns is null)
            {
                this.allValidPatternIndex = this.translatedPatternIndex;
                return this.translatedPatternIndex;
            }

            var built = PatternRuleEngine.CompileRuntimeIndex(
                this.InternalName,
                this.rawAllValidPatterns,
                translatedOnly: false,
                this.patternLogWarning,
                out _);
            this.allValidPatternIndex = built;
            if (!ReferenceEquals(built, this.translatedPatternIndex))
            {
                Interlocked.Add(ref this.extraDynamicMemoryBytes, built.EstimateMemoryBytes());
            }

            return built;
        }
    }

    private bool TryGetDynamicRawTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        if (!this.dynamicTranslator.CanAttempt(originalUtf8, out var canPattern, out var canMultiline, out var canDelimited, out var canColonComposite))
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var hash = ComputeFnv1a(originalUtf8);
        if (this.dynamicCache.TryLookupRaw(hash, originalUtf8, out var cacheHit, out translatedPtr, out translatedByteLen))
        {
            return cacheHit;
        }

        if (!this.dynamicTranslator.TryResolveVisibleUtf8(originalUtf8, canPattern, canMultiline, canDelimited, canColonComposite, out var translatedUtf8))
        {
            this.dynamicCache.RecordNegative(hash, originalUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        return this.dynamicCache.StoreRawPositive(hash, originalUtf8, translatedUtf8!, out translatedPtr, out translatedByteLen);
    }

    private bool TryGetDynamicIdSafeTranslation(
        ReadOnlySpan<byte> originalUtf8,
        int doubleHashIdx,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        var visibleUtf8 = doubleHashIdx > 0 ? originalUtf8[..doubleHashIdx] : originalUtf8;
        if (visibleUtf8.IsEmpty ||
            !this.dynamicTranslator.CanAttempt(visibleUtf8, out var canPattern, out var canMultiline, out var canDelimited, out var canColonComposite))
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var fullHash = ComputeFnv1a(originalUtf8);
        var visibleHash = doubleHashIdx > 0 ? ComputeFnv1a(visibleUtf8) : fullHash;
        if (this.dynamicCache.TryLookupIdSafe(
                fullHash,
                originalUtf8,
                visibleHash,
                visibleUtf8,
                out var cacheHit,
                out translatedPtr,
                out translatedByteLen))
        {
            return cacheHit;
        }

        if (!this.dynamicTranslator.TryResolveVisibleUtf8(visibleUtf8, canPattern, canMultiline, canDelimited, canColonComposite, out var translatedVisibleUtf8))
        {
            this.dynamicCache.RecordNegative(visibleHash, visibleUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var renderedUtf8 = DynamicTextTranslator.BuildIdSafeUtf8(originalUtf8, doubleHashIdx, translatedVisibleUtf8!);
        return this.dynamicCache.StoreIdSafePositive(fullHash, originalUtf8, renderedUtf8, out translatedPtr, out translatedByteLen);
    }

    private bool GetOrCreateComboTranslation(
        ReadOnlySpan<byte> fullOriginalUtf8,
        byte* rawTranslatedPtr,
        int rawTranslatedLen,
        ReadOnlySpan<byte> suffixUtf8,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        var hash = ComputeFnv1a(fullOriginalUtf8);

        // Lock-free fast read path
        var buckets = Volatile.Read(ref this.comboBuckets);
        var bucketIdx = (int)(hash & (ulong)(buckets.Length - 1));
        for (var node = Volatile.Read(ref buckets[bucketIdx]); node != null; node = node.Next)
        {
            if (node.Hash == hash && BytesEqual(node.KeyPtr, node.KeyLen, fullOriginalUtf8))
            {
                translatedPtr = node.ValPtr;
                translatedByteLen = node.ValLen;
                return true;
            }
        }

        // If lock-free combo table is full, check bounded LRU overflow cache before acquiring comboLock
        if (Volatile.Read(ref this.comboOverflowed) != 0 &&
            this.dynamicCache.TryLookupIdSafePositiveOnly(hash, fullOriginalUtf8, out translatedPtr, out translatedByteLen))
        {
            return true;
        }

        // Slow path: allocate once in unmanaged memory and publish (or spill into bounded LRU when full)
        var routeToBoundedLru = false;
        lock (this.comboLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }

            buckets = this.comboBuckets;
            bucketIdx = (int)(hash & (ulong)(buckets.Length - 1));
            for (var node = buckets[bucketIdx]; node != null; node = node.Next)
            {
                if (node.Hash == hash && BytesEqual(node.KeyPtr, node.KeyLen, fullOriginalUtf8))
                {
                    translatedPtr = node.ValPtr;
                    translatedByteLen = node.ValLen;
                    return true;
                }
            }

            if (this.comboEntryCount >= MaxComboCacheEntries)
            {
                Volatile.Write(ref this.comboOverflowed, 1);
                routeToBoundedLru = true;
            }
            else
            {
                var keyLen = fullOriginalUtf8.Length;
                var valLen = rawTranslatedLen + suffixUtf8.Length;
                var allocBytes = (nuint)(keyLen + 1 + valLen + 1);
                var block = (byte*)NativeMemory.Alloc(allocBytes);
                this.comboAllocations.Add((nint)block);

                var keyPtr = block;
                fixed (byte* origSrc = fullOriginalUtf8)
                {
                    Buffer.MemoryCopy(origSrc, keyPtr, keyLen, keyLen);
                }
                keyPtr[keyLen] = 0;

                var valPtr = block + keyLen + 1;
                Buffer.MemoryCopy(rawTranslatedPtr, valPtr, rawTranslatedLen, rawTranslatedLen);
                fixed (byte* sufSrc = suffixUtf8)
                {
                    Buffer.MemoryCopy(sufSrc, valPtr + rawTranslatedLen, suffixUtf8.Length, suffixUtf8.Length);
                }
                valPtr[valLen] = 0;

                var newNode = new ComboCacheNode(hash, keyPtr, keyLen, valPtr, valLen, buckets[bucketIdx]);
                Volatile.Write(ref buckets[bucketIdx], newNode);
                this.comboEntryCount++;
                Interlocked.Add(ref this.extraDynamicMemoryBytes, (long)allocBytes + 64L);

                translatedPtr = valPtr;
                translatedByteLen = valLen;
                return true;
            }
        }

        if (routeToBoundedLru)
        {
            var combined = new byte[rawTranslatedLen + suffixUtf8.Length];
            new ReadOnlySpan<byte>(rawTranslatedPtr, rawTranslatedLen).CopyTo(combined);
            suffixUtf8.CopyTo(combined.AsSpan(rawTranslatedLen));
            return this.dynamicCache.StoreIdSafePositive(hash, fullOriginalUtf8, combined, out translatedPtr, out translatedByteLen);
        }

        translatedPtr = null;
        translatedByteLen = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindSlot(ReadOnlySpan<byte> utf8, out int slotIndex)
    {
        var hash = ComputeFnv1a(utf8);
        var idx = (int)(hash & (ulong)this.slotMask);

        while (true)
        {
            var keyPtr = this.slots[idx].KeyPtr;
            if (keyPtr == null)
            {
                slotIndex = -1;
                return false;
            }

            if (this.slots[idx].Hash == hash && BytesEqual(keyPtr, this.slots[idx].KeyLen, utf8))
            {
                slotIndex = idx;
                return true;
            }

            idx = (idx + 1) & this.slotMask;
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool BytesEqual(byte* ptr, int len, ReadOnlySpan<byte> span)
    {
        if (len != span.Length)
        {
            return false;
        }

        return new ReadOnlySpan<byte>(ptr, len).SequenceEqual(span);
    }

    private static void WriteNullTerminated(byte[] source, byte* destination)
    {
        if (source.Length > 0)
        {
            fixed (byte* srcPtr = source)
            {
                Buffer.MemoryCopy(srcPtr, destination, source.Length, source.Length);
            }
        }

        destination[source.Length] = 0;
    }
}
