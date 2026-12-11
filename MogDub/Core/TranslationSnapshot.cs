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
    private const int DynamicPositiveCacheCapacity = 128;
    private const int DynamicNegativeCacheCapacity = 256;
    private static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromMilliseconds(5);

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

    private sealed class CompiledPatternRule
    {
        public readonly string PatternText;
        public readonly Regex Regex;
        public readonly string Replace;

        public CompiledPatternRule(string patternText, Regex regex, string replace)
        {
            this.PatternText = patternText;
            this.Regex = regex;
            this.Replace = replace;
        }
    }

    private sealed class DynamicPositiveCacheEntry
    {
        public readonly ulong Hash;
        public readonly byte[] KeyBytes;
        public readonly nint AllocationPtr;
        public readonly byte* ValPtr;
        public readonly int ValLen;

        public DynamicPositiveCacheEntry(ulong hash, byte[] keyBytes, nint allocationPtr, byte* valPtr, int valLen)
        {
            this.Hash = hash;
            this.KeyBytes = keyBytes;
            this.AllocationPtr = allocationPtr;
            this.ValPtr = valPtr;
            this.ValLen = valLen;
        }
    }

    private sealed class DynamicNegativeCacheEntry
    {
        public readonly ulong Hash;
        public readonly byte[] KeyBytes;

        public DynamicNegativeCacheEntry(ulong hash, byte[] keyBytes)
        {
            this.Hash = hash;
            this.KeyBytes = keyBytes;
        }
    }

    private readonly Slot[] slots;
    private readonly int slotMask;
    private readonly HashSet<string> translationValues = new(StringComparer.Ordinal);
    private byte* arenaBase;
    private int disposed;

    // On-demand unmanaged cache for "visible##id" keys encountered at runtime
    private readonly Lock comboLock = new();
    private readonly List<nint> comboAllocations = new();
    private ComboCacheNode?[] comboBuckets;

    // Compiled dynamic regex rules + dual positive/negative LRU caches
    private readonly CompiledPatternRule[] compiledPatterns;
    private readonly Regex[] allValidPatternRegexes;
    private readonly Action<nint>? enqueueDeferredFree;
    private readonly Lock dynamicCacheLock = new();
    private readonly LinkedList<DynamicPositiveCacheEntry> rawPositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> rawPositiveIndex = new();
    private readonly LinkedList<DynamicPositiveCacheEntry> idSafePositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> idSafePositiveIndex = new();
    private readonly LinkedList<DynamicNegativeCacheEntry> dynamicNegativeLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicNegativeCacheEntry>>> dynamicNegativeIndex = new();

    public string InternalName { get; }

    public TranslationSource Source { get; }

    public int EntryCount { get; }

    public int PatternCount => this.compiledPatterns.Length;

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
        this.enqueueDeferredFree = enqueueDeferredFree;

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

            this.translationValues.Add(entry.Translation);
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
        this.comboBuckets = new ComboCacheNode?[64];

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

        (this.compiledPatterns, this.allValidPatternRegexes) = CompilePatterns(internalName, patterns, logWarning);
    }

    private static readonly Regex TemplatePlaceholderRegex = new(
        @"\{(\d+)(:num)?\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RegexGroupSegmentRegex = new(
        @"(?<!\\)\(\?(?:<[^>]+>|:)?[^)]*\)|(?<!\\)\([^)]*\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RegexWildcardSegmentRegex = new(
        @"(?<!\\)\[[^\]]+\][+*?]?|(?<!\\)\\[dDwWsS][+*?]?|(?<!\\)\.[+*]\??",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RegexUnescapeCommonRegex = new(
        @"\\([.*+?^${}()|\[\]\\ ])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static int ComputeStaticLiteralLength(PatternTranslationEntry entry)
    {
        if (entry is null)
        {
            return 0;
        }

        if (entry.IsTemplate)
        {
            var template = entry.Template ?? string.Empty;
            return TemplatePlaceholderRegex.Replace(template, string.Empty).Length;
        }

        var pattern = entry.Pattern ?? string.Empty;
        if (string.IsNullOrEmpty(pattern))
        {
            return 0;
        }

        var stripped = pattern;
        if (stripped.StartsWith('^'))
        {
            stripped = stripped[1..];
        }

        if (stripped.EndsWith('$') && !IsEscapedAt(stripped, stripped.Length - 1))
        {
            stripped = stripped[..^1];
        }

        stripped = RegexGroupSegmentRegex.Replace(stripped, string.Empty);
        stripped = RegexWildcardSegmentRegex.Replace(stripped, string.Empty);
        stripped = RegexUnescapeCommonRegex.Replace(stripped, "$1");
        return stripped.Length;
    }

    internal static bool TryBuildTemplateProbes(string template, out string numericProbe, out string wordProbe)
    {
        numericProbe = string.Empty;
        wordProbe = string.Empty;

        if (string.IsNullOrWhiteSpace(template) || !TemplatePlaceholderRegex.IsMatch(template))
        {
            return false;
        }

        numericProbe = TemplatePlaceholderRegex.Replace(template, static _ => "12345");
        wordProbe = TemplatePlaceholderRegex.Replace(
            template,
            static m => m.Groups[2].Success ? "12345" : "MogProbeWord");
        return true;
    }

    private static bool IsEscapedAt(string text, int index)
    {
        var backslashCount = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--)
        {
            backslashCount++;
        }

        return (backslashCount & 1) == 1;
    }

    public static bool TryCompileTemplate(
        string template,
        string translation,
        out Regex? regex,
        out string compiledReplace,
        out string? error)
    {
        regex = null;
        compiledReplace = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(template))
        {
            error = "模板不能为空";
            return false;
        }

        var patternSb = new StringBuilder(template.Length * 2 + 16);
        patternSb.Append('^');

        var lastIndex = 0;
        var placeholderCount = 0;
        var matches = TemplatePlaceholderRegex.Matches(template);
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            if (match.Index > lastIndex)
            {
                patternSb.Append(Regex.Escape(template[lastIndex..match.Index]));
            }

            var slotIndex = match.Groups[1].Value;
            var isNumeric = match.Groups[2].Success;
            if (isNumeric)
            {
                patternSb.Append("(?<p");
                patternSb.Append(slotIndex);
                patternSb.Append(@">-?\d+(?:[.,]\d+)?)");
            }
            else
            {
                patternSb.Append("(?<p");
                patternSb.Append(slotIndex);
                patternSb.Append(">.+?)");
            }

            placeholderCount++;
            lastIndex = match.Index + match.Length;
        }

        if (placeholderCount == 0)
        {
            error = "模板不含占位符";
            return false;
        }

        if (lastIndex < template.Length)
        {
            patternSb.Append(Regex.Escape(template[lastIndex..]));
        }

        patternSb.Append('$');

        try
        {
            regex = new Regex(
                patternSb.ToString(),
                RegexOptions.Compiled | RegexOptions.CultureInvariant,
                PatternMatchTimeout);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        // Escape literal '$' before converting {i} / {i:num} placeholders to named replacement ${p{i}}
        var escapedTranslation = (translation ?? string.Empty).Replace("$", "$$", StringComparison.Ordinal);
        compiledReplace = TemplatePlaceholderRegex.Replace(
            escapedTranslation,
            static m => "${p" + m.Groups[1].Value + "}");

        return true;
    }

    private static (CompiledPatternRule[] Translated, Regex[] AllValid) CompilePatterns(
        string internalName,
        IReadOnlyList<PatternTranslationEntry>? patterns,
        Action<string>? logWarning)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return (Array.Empty<CompiledPatternRule>(), Array.Empty<Regex>());
        }

        var orderedEntries = new List<(PatternTranslationEntry Entry, int PriorityTier, int LiteralLength, bool IsTemplate, string Key)>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null)
            {
                continue;
            }

            orderedEntries.Add((
                entry,
                entry.PriorityTier,
                ComputeStaticLiteralLength(entry),
                entry.IsTemplate,
                entry.EffectiveKey));
        }

        orderedEntries.Sort(static (a, b) =>
        {
            var tierCmp = a.PriorityTier.CompareTo(b.PriorityTier);
            if (tierCmp != 0)
            {
                return tierCmp;
            }

            var lenCmp = b.LiteralLength.CompareTo(a.LiteralLength);
            if (lenCmp != 0)
            {
                return lenCmp;
            }

            var templateCmp = b.IsTemplate.CompareTo(a.IsTemplate);
            if (templateCmp != 0)
            {
                return templateCmp;
            }

            return string.CompareOrdinal(a.Key, b.Key);
        });

        var compiled = new List<CompiledPatternRule>(orderedEntries.Count);
        var allValid = new List<Regex>(orderedEntries.Count);
        for (var i = 0; i < orderedEntries.Count; i++)
        {
            var entry = orderedEntries[i].Entry;

            if (entry.IsTemplate)
            {
                if (TryCompileTemplate(entry.Template!, entry.Translation ?? string.Empty, out var templateRegex, out var templateReplace, out var error) &&
                    templateRegex is not null)
                {
                    allValid.Add(templateRegex);
                    if (!string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        compiled.Add(new CompiledPatternRule(entry.Template!, templateRegex, templateReplace));
                    }
                }
                else
                {
                    logWarning?.Invoke($"[MogDub] 插件 {internalName} 模板规则编译失败，已跳过（template=\"{entry.Template}\"）：{error}");
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Pattern))
            {
                continue;
            }

            try
            {
                var regex = new Regex(
                    entry.Pattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    PatternMatchTimeout);
                allValid.Add(regex);
                if (!string.IsNullOrWhiteSpace(entry.Replace))
                {
                    compiled.Add(new CompiledPatternRule(entry.Pattern, regex, entry.Replace));
                }
            }
            catch (RegexParseException ex)
            {
                logWarning?.Invoke($"[MogDub] 插件 {internalName} 正则规则语法无效，已跳过（pattern=\"{entry.Pattern}\"）：{ex.Message}");
            }
            catch (Exception ex)
            {
                logWarning?.Invoke($"[MogDub] 插件 {internalName} 编译正则规则失败，已跳过（pattern=\"{entry.Pattern}\"）：{ex.Message}");
            }
        }

        return (
            compiled.Count > 0 ? compiled.ToArray() : Array.Empty<CompiledPatternRule>(),
            allValid.Count > 0 ? allValid.ToArray() : Array.Empty<Regex>());
    }

    public bool MatchesAnyPattern(string visibleText)
    {
        if (Volatile.Read(ref this.disposed) != 0 ||
            this.allValidPatternRegexes.Length == 0 ||
            string.IsNullOrEmpty(visibleText))
        {
            return false;
        }

        for (var i = 0; i < this.allValidPatternRegexes.Length; i++)
        {
            try
            {
                if (this.allValidPatternRegexes[i].IsMatch(visibleText))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out rule safely
            }
            catch
            {
                // Never propagate regex errors
            }
        }

        return false;
    }

    public bool MatchesTranslatedPattern(string visibleText)
    {
        if (Volatile.Read(ref this.disposed) != 0 ||
            this.compiledPatterns.Length == 0 ||
            string.IsNullOrEmpty(visibleText))
        {
            return false;
        }

        for (var i = 0; i < this.compiledPatterns.Length; i++)
        {
            try
            {
                if (this.compiledPatterns[i].Regex.IsMatch(visibleText))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out rule safely
            }
            catch
            {
                // Never propagate regex errors
            }
        }

        return false;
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

    public bool TryGetRawTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        if (Volatile.Read(ref this.disposed) != 0 || originalUtf8.IsEmpty)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        if (this.EntryCount > 0 && TryFindSlot(originalUtf8, out var slotIndex))
        {
            translatedPtr = this.slots[slotIndex].RawTranslatedPtr;
            translatedByteLen = this.slots[slotIndex].RawTranslatedLen;
            return true;
        }

        if (this.compiledPatterns.Length > 0)
        {
            return this.TryGetPatternRawTranslation(originalUtf8, out translatedPtr, out translatedByteLen);
        }

        translatedPtr = null;
        translatedByteLen = 0;
        return false;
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
            if (this.EntryCount > 0 && TryFindSlot(originalUtf8, out var slotIndex))
            {
                translatedPtr = this.slots[slotIndex].IdSafeTranslatedPtr;
                translatedByteLen = this.slots[slotIndex].IdSafeTranslatedLen;
                return true;
            }

            if (this.compiledPatterns.Length > 0)
            {
                return this.TryGetPatternIdSafeTranslation(originalUtf8, doubleHashIdx: -1, out translatedPtr, out translatedByteLen);
            }

            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        if (doubleHashIdx == 0)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var visibleUtf8 = originalUtf8[..doubleHashIdx];
        if (this.EntryCount > 0 && TryFindSlot(visibleUtf8, out var visibleSlotIndex))
        {
            var rawTransPtr = this.slots[visibleSlotIndex].RawTranslatedPtr;
            var rawTransLen = this.slots[visibleSlotIndex].RawTranslatedLen;
            var suffixUtf8 = originalUtf8[doubleHashIdx..];

            return this.GetOrCreateComboTranslation(originalUtf8, rawTransPtr, rawTransLen, suffixUtf8, out translatedPtr, out translatedByteLen);
        }

        if (this.compiledPatterns.Length > 0)
        {
            return this.TryGetPatternIdSafeTranslation(originalUtf8, doubleHashIdx, out translatedPtr, out translatedByteLen);
        }

        translatedPtr = null;
        translatedByteLen = 0;
        return false;
    }

    private bool TryGetPatternRawTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        var hash = ComputeFnv1a(originalUtf8);

        lock (this.dynamicCacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }

            if (this.TryLookupPositiveLruLocked(
                    this.rawPositiveLru,
                    this.rawPositiveIndex,
                    hash,
                    originalUtf8,
                    out translatedPtr,
                    out translatedByteLen))
            {
                return true;
            }

            if (this.IsInNegativeLruLocked(hash, originalUtf8))
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }
        }

        var visibleText = Encoding.UTF8.GetString(originalUtf8);
        if (!this.TryApplyPatterns(visibleText, out var translatedVisible))
        {
            this.RecordNegativeLru(hash, originalUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var translatedUtf8 = Encoding.UTF8.GetBytes(translatedVisible);
        return this.StorePositiveLru(
            this.rawPositiveLru,
            this.rawPositiveIndex,
            hash,
            originalUtf8,
            translatedUtf8,
            out translatedPtr,
            out translatedByteLen);
    }

    private bool TryGetPatternIdSafeTranslation(
        ReadOnlySpan<byte> originalUtf8,
        int doubleHashIdx,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        var visibleUtf8 = doubleHashIdx > 0 ? originalUtf8[..doubleHashIdx] : originalUtf8;
        if (visibleUtf8.IsEmpty)
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var fullHash = ComputeFnv1a(originalUtf8);
        var visibleHash = doubleHashIdx > 0 ? ComputeFnv1a(visibleUtf8) : fullHash;

        lock (this.dynamicCacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }

            if (this.TryLookupPositiveLruLocked(
                    this.idSafePositiveLru,
                    this.idSafePositiveIndex,
                    fullHash,
                    originalUtf8,
                    out translatedPtr,
                    out translatedByteLen))
            {
                return true;
            }

            if (this.IsInNegativeLruLocked(visibleHash, visibleUtf8))
            {
                translatedPtr = null;
                translatedByteLen = 0;
                return false;
            }
        }

        var originalRawText = Encoding.UTF8.GetString(originalUtf8);
        var visibleText = doubleHashIdx > 0
            ? Encoding.UTF8.GetString(visibleUtf8)
            : originalRawText;

        if (!this.TryApplyPatterns(visibleText, out var translatedVisible))
        {
            this.RecordNegativeLru(visibleHash, visibleUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var renderedText = ImGuiIdHelper.BuildRenderedTranslation(originalRawText, translatedVisible, preserveImGuiId: true);
        var renderedUtf8 = Encoding.UTF8.GetBytes(renderedText);

        return this.StorePositiveLru(
            this.idSafePositiveLru,
            this.idSafePositiveIndex,
            fullHash,
            originalUtf8,
            renderedUtf8,
            out translatedPtr,
            out translatedByteLen);
    }

    private bool TryApplyPatterns(string visibleText, out string translatedVisible)
    {
        for (var i = 0; i < this.compiledPatterns.Length; i++)
        {
            var rule = this.compiledPatterns[i];
            try
            {
                if (!rule.Regex.IsMatch(visibleText))
                {
                    continue;
                }

                var replaced = rule.Regex.Replace(visibleText, rule.Replace);
                if (!string.IsNullOrWhiteSpace(replaced))
                {
                    translatedVisible = replaced;
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out rule safely
            }
            catch
            {
                // Never propagate regex errors to cimgui stack frames
            }
        }

        translatedVisible = string.Empty;
        return false;
    }

    private bool TryLookupPositiveLruLocked(
        LinkedList<DynamicPositiveCacheEntry> lru,
        Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> index,
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        out byte* valPtr,
        out int valLen)
    {
        if (index.TryGetValue(hash, out var bucket))
        {
            for (var i = 0; i < bucket.Count; i++)
            {
                var node = bucket[i];
                if (node.Value.KeyBytes.AsSpan().SequenceEqual(keyUtf8))
                {
                    if (!ReferenceEquals(lru.First, node))
                    {
                        lru.Remove(node);
                        lru.AddFirst(node);
                    }

                    valPtr = node.Value.ValPtr;
                    valLen = node.Value.ValLen;
                    return true;
                }
            }
        }

        valPtr = null;
        valLen = 0;
        return false;
    }

    private bool IsInNegativeLruLocked(ulong hash, ReadOnlySpan<byte> keyUtf8)
    {
        if (!this.dynamicNegativeIndex.TryGetValue(hash, out var bucket))
        {
            return false;
        }

        for (var i = 0; i < bucket.Count; i++)
        {
            var node = bucket[i];
            if (node.Value.KeyBytes.AsSpan().SequenceEqual(keyUtf8))
            {
                if (!ReferenceEquals(this.dynamicNegativeLru.First, node))
                {
                    this.dynamicNegativeLru.Remove(node);
                    this.dynamicNegativeLru.AddFirst(node);
                }

                return true;
            }
        }

        return false;
    }

    private void RecordNegativeLru(ulong hash, ReadOnlySpan<byte> keyUtf8)
    {
        var keyCopy = keyUtf8.ToArray();
        lock (this.dynamicCacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                return;
            }

            if (this.IsInNegativeLruLocked(hash, keyCopy))
            {
                return;
            }

            if (this.dynamicNegativeLru.Count >= DynamicNegativeCacheCapacity &&
                this.dynamicNegativeLru.Last is { } tail)
            {
                this.dynamicNegativeLru.RemoveLast();
                RemoveFromBucket(this.dynamicNegativeIndex, tail.Value.Hash, tail);
            }

            var newNode = new LinkedListNode<DynamicNegativeCacheEntry>(
                new DynamicNegativeCacheEntry(hash, keyCopy));
            this.dynamicNegativeLru.AddFirst(newNode);
            AddToBucket(this.dynamicNegativeIndex, hash, newNode);
        }
    }

    private bool StorePositiveLru(
        LinkedList<DynamicPositiveCacheEntry> lru,
        Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> index,
        ulong hash,
        ReadOnlySpan<byte> keyUtf8,
        byte[] translatedUtf8,
        out byte* valPtr,
        out int valLen)
    {
        var keyCopy = keyUtf8.ToArray();
        nint evictedPtr = 0;

        lock (this.dynamicCacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                valPtr = null;
                valLen = 0;
                return false;
            }

            if (this.TryLookupPositiveLruLocked(lru, index, hash, keyCopy, out valPtr, out valLen))
            {
                return true;
            }

            var allocBytes = translatedUtf8.Length + 1;
            var allocPtr = Marshal.AllocHGlobal(allocBytes);
            var rawPtr = (byte*)allocPtr;
            WriteNullTerminated(translatedUtf8, rawPtr);

            if (lru.Count >= DynamicPositiveCacheCapacity && lru.Last is { } tail)
            {
                lru.RemoveLast();
                RemoveFromBucket(index, tail.Value.Hash, tail);
                evictedPtr = tail.Value.AllocationPtr;
            }

            var entry = new DynamicPositiveCacheEntry(hash, keyCopy, allocPtr, rawPtr, translatedUtf8.Length);
            var node = new LinkedListNode<DynamicPositiveCacheEntry>(entry);
            lru.AddFirst(node);
            AddToBucket(index, hash, node);

            valPtr = rawPtr;
            valLen = translatedUtf8.Length;
        }

        if (evictedPtr != 0)
        {
            this.ScheduleOrFreeNativePointer(evictedPtr);
        }

        return true;
    }

    private void ScheduleOrFreeNativePointer(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        if (this.enqueueDeferredFree != null)
        {
            this.enqueueDeferredFree(ptr);
        }
        else
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static void AddToBucket<T>(
        Dictionary<ulong, List<LinkedListNode<T>>> index,
        ulong hash,
        LinkedListNode<T> node)
    {
        if (!index.TryGetValue(hash, out var list))
        {
            list = new List<LinkedListNode<T>>(1);
            index[hash] = list;
        }

        list.Add(node);
    }

    private static void RemoveFromBucket<T>(
        Dictionary<ulong, List<LinkedListNode<T>>> index,
        ulong hash,
        LinkedListNode<T> node)
    {
        if (!index.TryGetValue(hash, out var list))
        {
            return;
        }

        list.Remove(node);
        if (list.Count == 0)
        {
            index.Remove(hash);
        }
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

        // Slow path: allocate once in unmanaged memory and publish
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

            translatedPtr = valPtr;
            translatedByteLen = valLen;
            return true;
        }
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

    public bool IsKnownTranslationValue(string text)
        => !string.IsNullOrEmpty(text) && this.translationValues.Contains(text);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        if (this.arenaBase != null)
        {
            NativeMemory.Free(this.arenaBase);
            this.arenaBase = null;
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
        }

        lock (this.dynamicCacheLock)
        {
            for (var node = this.rawPositiveLru.First; node != null; node = node.Next)
            {
                if (node.Value.AllocationPtr != 0)
                {
                    Marshal.FreeHGlobal(node.Value.AllocationPtr);
                }
            }

            this.rawPositiveLru.Clear();
            this.rawPositiveIndex.Clear();

            for (var node = this.idSafePositiveLru.First; node != null; node = node.Next)
            {
                if (node.Value.AllocationPtr != 0)
                {
                    Marshal.FreeHGlobal(node.Value.AllocationPtr);
                }
            }

            this.idSafePositiveLru.Clear();
            this.idSafePositiveIndex.Clear();

            this.dynamicNegativeLru.Clear();
            this.dynamicNegativeIndex.Clear();
        }
    }
}
