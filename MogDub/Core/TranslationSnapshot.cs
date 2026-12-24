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
    private const int DynamicPositiveCacheCapacity = 256;
    private const int DynamicNegativeCacheCapacity = 2048;
    private const int DynamicNegativeCacheMaxEntryBytes = 2048;
    private const int DynamicNegativeCacheMaxTotalBytes = 512 * 1024;
    private const int MaxMultilineFallbackBytes = 8192;
    private const int MaxMultilineFallbackLines = 64;
    private const int MaxDelimitedFallbackBytes = 1024;
    private const int MaxDelimitedFallbackSegments = 32;
    private static readonly byte[][] InlineListDelimitersUtf8 =
    [
        " | "u8.ToArray(),
        " · "u8.ToArray(),
        " • "u8.ToArray(),
        " / "u8.ToArray(),
        ", "u8.ToArray(),
        " + "u8.ToArray(),
    ];
    private static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromMilliseconds(25);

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

    private readonly struct PatternFeatures
    {
        public static readonly PatternFeatures Empty = new(
            minLength: 0,
            requiredPrefix: string.Empty,
            requiredSuffix: string.Empty,
            requiredLiterals: Array.Empty<string>(),
            startsWithNumber: false,
            endsWithNumber: false,
            isSingleMatchAtStart: false);

        public readonly int MinLength;
        public readonly string RequiredPrefix;
        public readonly string RequiredSuffix;
        public readonly string[] RequiredLiterals;
        public readonly bool StartsWithNumber;
        public readonly bool EndsWithNumber;
        public readonly bool IsSingleMatchAtStart;

        public PatternFeatures(
            int minLength,
            string requiredPrefix,
            string requiredSuffix,
            string[] requiredLiterals,
            bool startsWithNumber,
            bool endsWithNumber,
            bool isSingleMatchAtStart)
        {
            this.MinLength = minLength;
            this.RequiredPrefix = requiredPrefix;
            this.RequiredSuffix = requiredSuffix;
            this.RequiredLiterals = requiredLiterals;
            this.StartsWithNumber = startsWithNumber;
            this.EndsWithNumber = endsWithNumber;
            this.IsSingleMatchAtStart = isSingleMatchAtStart;
        }
    }

    private readonly struct TemplateReplaceSegment
    {
        public readonly string LiteralOrGroupName;
        public readonly bool IsSlot;
        public readonly bool IsNumeric;

        public TemplateReplaceSegment(string literalOrGroupName, bool isSlot, bool isNumeric)
        {
            this.LiteralOrGroupName = literalOrGroupName;
            this.IsSlot = isSlot;
            this.IsNumeric = isNumeric;
        }
    }

    private sealed class CompiledPatternRule
    {
        public readonly string PatternText;
        public readonly Regex Regex;
        public readonly string Replace;
        public readonly TemplateReplaceSegment[]? TemplateSegments;
        public readonly int MinLength;
        public readonly string RequiredPrefix;
        public readonly string RequiredSuffix;
        public readonly string[] RequiredLiterals;
        public readonly bool StartsWithNumber;
        public readonly bool EndsWithNumber;
        public readonly bool IsSingleMatchAtStart;

        public CompiledPatternRule(
            string patternText,
            Regex regex,
            string replace,
            in PatternFeatures features,
            TemplateReplaceSegment[]? templateSegments = null)
        {
            this.PatternText = patternText;
            this.Regex = regex;
            this.Replace = replace;
            this.TemplateSegments = templateSegments;
            this.MinLength = features.MinLength;
            this.RequiredPrefix = features.RequiredPrefix;
            this.RequiredSuffix = features.RequiredSuffix;
            this.RequiredLiterals = features.RequiredLiterals;
            this.StartsWithNumber = features.StartsWithNumber;
            this.EndsWithNumber = features.EndsWithNumber;
            this.IsSingleMatchAtStart = features.IsSingleMatchAtStart;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MatchesPrefilter(ReadOnlySpan<char> text)
        {
            if (text.Length < this.MinLength)
            {
                return false;
            }

            if (this.RequiredPrefix.Length > 0 &&
                !text.StartsWith(this.RequiredPrefix.AsSpan(), StringComparison.Ordinal))
            {
                return false;
            }

            if (this.RequiredSuffix.Length > 0 &&
                !EndsWithAllowingTrailingNewline(text, this.RequiredSuffix.AsSpan()))
            {
                return false;
            }

            if (this.EndsWithNumber && !EndsWithNumberCharAllowingTrailingNewline(text))
            {
                return false;
            }

            var literals = this.RequiredLiterals;
            for (var i = 0; i < literals.Length; i++)
            {
                if (text.IndexOf(literals[i].AsSpan(), StringComparison.Ordinal) < 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private sealed class PatternRuleIndex
    {
        public static readonly PatternRuleIndex Empty = CreateEmpty();

        private readonly CompiledPatternRule[] rules;
        private readonly int[][] asciiPrefixBuckets;
        private readonly Dictionary<char, int[]>? unicodePrefixBuckets;
        private readonly int[] numberStartBucket;
        private readonly int[] wildcardBucket;
        private readonly int globalMinLength;

        public int Count => this.rules.Length;

        public long EstimateMemoryBytes()
        {
            if (this.rules.Length == 0)
            {
                return 0;
            }

            long bytes = 64L + ((long)this.rules.Length * 8L) + (128L * 8L) + ((long)this.numberStartBucket.Length * 4L) + ((long)this.wildcardBucket.Length * 4L);
            for (var i = 0; i < this.asciiPrefixBuckets.Length; i++)
            {
                var bucket = this.asciiPrefixBuckets[i];
                if (bucket.Length > 0)
                {
                    bytes += 24L + ((long)bucket.Length * 4L);
                }
            }

            if (this.unicodePrefixBuckets is not null)
            {
                bytes += 64L + ((long)this.unicodePrefixBuckets.Count * 32L);
                foreach (var bucket in this.unicodePrefixBuckets.Values)
                {
                    bytes += 24L + ((long)bucket.Length * 4L);
                }
            }

            for (var i = 0; i < this.rules.Length; i++)
            {
                var rule = this.rules[i];
                bytes += 256L
                    + ((long)rule.PatternText.Length * 2L)
                    + ((long)rule.Replace.Length * 2L)
                    + ((long)rule.RequiredPrefix.Length * 2L)
                    + ((long)rule.RequiredSuffix.Length * 2L);
                for (var j = 0; j < rule.RequiredLiterals.Length; j++)
                {
                    bytes += 24L + ((long)rule.RequiredLiterals[j].Length * 2L);
                }
            }

            return bytes;
        }

        private PatternRuleIndex(
            CompiledPatternRule[] rules,
            int[][] asciiPrefixBuckets,
            Dictionary<char, int[]>? unicodePrefixBuckets,
            int[] numberStartBucket,
            int[] wildcardBucket,
            int globalMinLength)
        {
            this.rules = rules;
            this.asciiPrefixBuckets = asciiPrefixBuckets;
            this.unicodePrefixBuckets = unicodePrefixBuckets;
            this.numberStartBucket = numberStartBucket;
            this.wildcardBucket = wildcardBucket;
            this.globalMinLength = globalMinLength;
        }

        private static PatternRuleIndex CreateEmpty()
        {
            var asciiBuckets = new int[128][];
            Array.Fill(asciiBuckets, Array.Empty<int>());
            return new PatternRuleIndex(
                Array.Empty<CompiledPatternRule>(),
                asciiBuckets,
                null,
                Array.Empty<int>(),
                Array.Empty<int>(),
                globalMinLength: 0);
        }

        public static PatternRuleIndex Create(List<CompiledPatternRule> rules)
        {
            if (rules.Count == 0)
            {
                return Empty;
            }

            var ruleArray = rules.ToArray();
            var asciiLists = new List<int>?[128];
            Dictionary<char, List<int>>? unicodeLists = null;
            var numberList = new List<int>();
            var wildList = new List<int>();
            var minLen = int.MaxValue;

            for (var i = 0; i < ruleArray.Length; i++)
            {
                var rule = ruleArray[i];
                if (rule.MinLength < minLen)
                {
                    minLen = rule.MinLength;
                }

                if (rule.RequiredPrefix.Length > 0)
                {
                    var first = rule.RequiredPrefix[0];
                    if (first < 128)
                    {
                        (asciiLists[first] ??= new List<int>()).Add(i);
                    }
                    else
                    {
                        unicodeLists ??= new Dictionary<char, List<int>>();
                        if (!unicodeLists.TryGetValue(first, out var list))
                        {
                            list = new List<int>();
                            unicodeLists[first] = list;
                        }

                        list.Add(i);
                    }
                }
                else if (rule.StartsWithNumber)
                {
                    numberList.Add(i);
                }
                else
                {
                    wildList.Add(i);
                }
            }

            var asciiBuckets = new int[128][];
            for (var c = 0; c < 128; c++)
            {
                asciiBuckets[c] = asciiLists[c] is { Count: > 0 } list
                    ? list.ToArray()
                    : Array.Empty<int>();
            }

            Dictionary<char, int[]>? unicodeBuckets = null;
            if (unicodeLists is not null && unicodeLists.Count > 0)
            {
                unicodeBuckets = new Dictionary<char, int[]>(unicodeLists.Count);
                foreach (var (ch, list) in unicodeLists)
                {
                    unicodeBuckets[ch] = list.ToArray();
                }
            }

            return new PatternRuleIndex(
                ruleArray,
                asciiBuckets,
                unicodeBuckets,
                numberList.Count > 0 ? numberList.ToArray() : Array.Empty<int>(),
                wildList.Count > 0 ? wildList.ToArray() : Array.Empty<int>(),
                minLen == int.MaxValue ? 0 : minLen);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanPossiblyMatchUtf8(ReadOnlySpan<byte> visibleUtf8)
        {
            if (this.rules.Length == 0 || visibleUtf8.Length < this.globalMinLength)
            {
                return false;
            }

            if (this.wildcardBucket.Length > 0)
            {
                return true;
            }

            var firstByte = visibleUtf8[0];
            if (firstByte >= 0x80)
            {
                return this.unicodePrefixBuckets is not null || this.numberStartBucket.Length > 0;
            }

            if (this.asciiPrefixBuckets[firstByte].Length > 0)
            {
                return true;
            }

            if (this.numberStartBucket.Length > 0)
            {
                if (firstByte is >= (byte)'0' and <= (byte)'9')
                {
                    return true;
                }

                if (firstByte == (byte)'-' &&
                    visibleUtf8.Length >= 2 &&
                    (visibleUtf8[1] >= 0x80 || visibleUtf8[1] is >= (byte)'0' and <= (byte)'9'))
                {
                    return true;
                }
            }

            return false;
        }

        public bool MatchesAny(string visibleText)
        {
            if (this.rules.Length == 0 || string.IsNullOrEmpty(visibleText))
            {
                return false;
            }

            var span = visibleText.AsSpan();
            if (span.Length < this.globalMinLength)
            {
                return false;
            }

            var prefixBucket = this.GetPrefixBucket(span[0]);
            if (prefixBucket.Length > 0 && this.MatchesAnyInBucket(prefixBucket, visibleText, span))
            {
                return true;
            }

            if (this.numberStartBucket.Length > 0 &&
                StartsWithNumberChar(span) &&
                this.MatchesAnyInBucket(this.numberStartBucket, visibleText, span))
            {
                return true;
            }

            if (this.wildcardBucket.Length > 0 &&
                this.MatchesAnyInBucket(this.wildcardBucket, visibleText, span))
            {
                return true;
            }

            return false;
        }

        public bool TryApply(string visibleText, Func<string, string?>? tryTranslateSlot, out string translatedVisible)
        {
            if (this.rules.Length == 0 || string.IsNullOrEmpty(visibleText))
            {
                translatedVisible = string.Empty;
                return false;
            }

            var span = visibleText.AsSpan();
            if (span.Length < this.globalMinLength)
            {
                translatedVisible = string.Empty;
                return false;
            }

            var prefixBucket = this.GetPrefixBucket(span[0]);
            var numberBucket = this.numberStartBucket.Length > 0 && StartsWithNumberChar(span)
                ? this.numberStartBucket
                : Array.Empty<int>();
            var wildBucket = this.wildcardBucket;

            var ia = 0;
            var ib = 0;
            var ic = 0;
            var lenA = prefixBucket.Length;
            var lenB = numberBucket.Length;
            var lenC = wildBucket.Length;

            while (true)
            {
                var nextIdx = int.MaxValue;
                var source = 0;

                if (ia < lenA)
                {
                    nextIdx = prefixBucket[ia];
                    source = 1;
                }

                if (ib < lenB && numberBucket[ib] < nextIdx)
                {
                    nextIdx = numberBucket[ib];
                    source = 2;
                }

                if (ic < lenC && wildBucket[ic] < nextIdx)
                {
                    nextIdx = wildBucket[ic];
                    source = 3;
                }

                if (source == 0)
                {
                    break;
                }

                if (source == 1)
                {
                    ia++;
                }
                else if (source == 2)
                {
                    ib++;
                }
                else
                {
                    ic++;
                }

                var rule = this.rules[nextIdx];
                if (!rule.MatchesPrefilter(span))
                {
                    continue;
                }

                try
                {
                    var match = rule.Regex.Match(visibleText);
                    if (!match.Success)
                    {
                        continue;
                    }

                    string replaced;
                    if (rule.TemplateSegments is not null && tryTranslateSlot is not null)
                    {
                        var coreReplaced = FormatTemplateWithSlotLookup(match, rule.TemplateSegments, tryTranslateSlot);
                        replaced = match.Length == visibleText.Length
                            ? coreReplaced
                            : string.Concat(coreReplaced.AsSpan(), visibleText.AsSpan(match.Length));
                    }
                    else if (rule.IsSingleMatchAtStart)
                    {
                        replaced = match.Length == visibleText.Length
                            ? match.Result(rule.Replace)
                            : string.Concat(match.Result(rule.Replace).AsSpan(), visibleText.AsSpan(match.Length));
                    }
                    else
                    {
                        replaced = rule.Regex.Replace(visibleText, rule.Replace);
                    }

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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int[] GetPrefixBucket(char firstChar)
        {
            if (firstChar < 128)
            {
                return this.asciiPrefixBuckets[firstChar];
            }

            return this.unicodePrefixBuckets is not null &&
                   this.unicodePrefixBuckets.TryGetValue(firstChar, out var bucket)
                ? bucket
                : Array.Empty<int>();
        }

        private bool MatchesAnyInBucket(int[] bucket, string visibleText, ReadOnlySpan<char> span)
        {
            for (var i = 0; i < bucket.Length; i++)
            {
                var rule = this.rules[bucket[i]];
                if (!rule.MatchesPrefilter(span))
                {
                    continue;
                }

                try
                {
                    if (rule.Regex.IsMatch(visibleText))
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
    private readonly PatternRuleIndex translatedPatternIndex;
    private readonly PatternRuleIndex allValidPatternIndex;
    private readonly Action<nint>? enqueueDeferredFree;
    private readonly Lock dynamicCacheLock = new();
    private readonly LinkedList<DynamicPositiveCacheEntry> rawPositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> rawPositiveIndex = new();
    private readonly LinkedList<DynamicPositiveCacheEntry> idSafePositiveLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> idSafePositiveIndex = new();
    private readonly LinkedList<DynamicNegativeCacheEntry> dynamicNegativeLru = new();
    private readonly Dictionary<ulong, List<LinkedListNode<DynamicNegativeCacheEntry>>> dynamicNegativeIndex = new();
    private int dynamicNegativeTotalBytes;
    private readonly long staticMemoryBytes;
    private long dynamicMemoryBytes;

    public string InternalName { get; }

    public TranslationSource Source { get; }

    public int EntryCount { get; }

    public int PatternCount => this.translatedPatternIndex.Count;

    public long EstimatedMemoryBytes => this.staticMemoryBytes + Volatile.Read(ref this.dynamicMemoryBytes);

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

        (this.translatedPatternIndex, this.allValidPatternIndex) = CompilePatterns(internalName, patterns, logWarning);

        long managedTranslationBytes = (long)this.translationValues.Count * 16L;
        foreach (var s in this.translationValues)
        {
            managedTranslationBytes += 24L + ((long)s.Length * 2L);
        }

        var patternMemoryBytes = this.translatedPatternIndex.EstimateMemoryBytes();
        if (!ReferenceEquals(this.allValidPatternIndex, this.translatedPatternIndex))
        {
            patternMemoryBytes += this.allValidPatternIndex.EstimateMemoryBytes();
        }

        this.staticMemoryBytes =
            totalBytes +
            24L + ((long)this.slots.Length * sizeof(Slot)) +
            24L + ((long)this.comboBuckets.Length * 8L) +
            managedTranslationBytes +
            patternMemoryBytes;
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

    internal static bool IsNumericOnlyTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return false;
        }

        var matches = TemplatePlaceholderRegex.Matches(template);
        if (matches.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < matches.Count; i++)
        {
            if (!matches[i].Groups[2].Success)
            {
                return false;
            }
        }

        return true;
    }

    internal static string[] GetNonNumericTemplateGroupNames(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return Array.Empty<string>();
        }

        var matches = TemplatePlaceholderRegex.Matches(template);
        if (matches.Count == 0)
        {
            return Array.Empty<string>();
        }

        List<string>? names = null;
        for (var i = 0; i < matches.Count; i++)
        {
            if (!matches[i].Groups[2].Success)
            {
                (names ??= new List<string>(matches.Count)).Add("p" + matches[i].Groups[1].Value);
            }
        }

        return names is { Count: > 0 } ? names.ToArray() : Array.Empty<string>();
    }

    public static bool TryCompileTemplate(
        string template,
        string translation,
        out Regex? regex,
        out string compiledReplace,
        out string? error)
    {
        return TryCompileTemplateCore(
            template,
            translation,
            out regex,
            out compiledReplace,
            out _,
            out _,
            out error);
    }

    private static bool TryCompileTemplateCore(
        string template,
        string translation,
        out Regex? regex,
        out string compiledReplace,
        out PatternFeatures features,
        out TemplateReplaceSegment[]? templateSegments,
        out string? error)
    {
        regex = null;
        compiledReplace = string.Empty;
        features = PatternFeatures.Empty;
        templateSegments = null;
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
        var totalStaticLen = 0;
        var requiredPrefix = string.Empty;
        var requiredSuffix = string.Empty;
        var startsWithNumber = false;
        var endsWithNumber = false;
        var hasNonNumericSlot = false;
        Dictionary<string, bool>? slotIsNumericMap = null;
        List<string>? internalLiterals = null;

        var matches = TemplatePlaceholderRegex.Matches(template);
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            if (match.Index > lastIndex)
            {
                var literal = template[lastIndex..match.Index];
                patternSb.Append(Regex.Escape(literal));
                totalStaticLen += literal.Length;

                if (i == 0)
                {
                    requiredPrefix = literal;
                }
                else
                {
                    (internalLiterals ??= new List<string>()).Add(literal);
                }
            }
            else if (i == 0)
            {
                startsWithNumber = match.Groups[2].Success;
            }

            var slotIndex = match.Groups[1].Value;
            var isNumeric = match.Groups[2].Success;
            (slotIsNumericMap ??= new Dictionary<string, bool>(matches.Count, StringComparer.Ordinal))[slotIndex] = isNumeric;
            if (!isNumeric)
            {
                hasNonNumericSlot = true;
            }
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
            requiredSuffix = template[lastIndex..];
            totalStaticLen += requiredSuffix.Length;
            patternSb.Append(Regex.Escape(requiredSuffix));
        }
        else
        {
            endsWithNumber = matches[^1].Groups[2].Success;
        }

        patternSb.Append('$');

        try
        {
            regex = new Regex(
                patternSb.ToString(),
                RegexOptions.CultureInvariant,
                PatternMatchTimeout);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        // Escape literal '$' before converting {i} / {i:num} placeholders to named replacement ${p{i}}
        var rawTranslation = translation ?? string.Empty;
        var escapedTranslation = rawTranslation.Replace("$", "$$", StringComparison.Ordinal);
        compiledReplace = TemplatePlaceholderRegex.Replace(
            escapedTranslation,
            static m => "${p" + m.Groups[1].Value + "}");

        if (hasNonNumericSlot && !string.IsNullOrEmpty(rawTranslation))
        {
            templateSegments = BuildTemplateReplaceSegments(rawTranslation, slotIsNumericMap);
        }

        var requiredLiterals = internalLiterals is not null
            ? BuildRequiredLiterals(internalLiterals, requiredPrefix, requiredSuffix)
            : Array.Empty<string>();

        features = new PatternFeatures(
            minLength: totalStaticLen + placeholderCount,
            requiredPrefix: requiredPrefix,
            requiredSuffix: requiredSuffix,
            requiredLiterals: requiredLiterals,
            startsWithNumber: startsWithNumber,
            endsWithNumber: endsWithNumber,
            isSingleMatchAtStart: true);

        return true;
    }

    private static PatternFeatures ExtractHandwrittenRegexFeatures(string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return PatternFeatures.Empty;
        }

        var len = pattern.Length;
        var pos = 0;
        var hasStartAnchor = false;
        var hasEndAnchor = false;

        if (pattern[0] == '^')
        {
            hasStartAnchor = true;
            pos = 1;
        }
        else if (len >= 2 && pattern[0] == '\\' && pattern[1] == 'A')
        {
            hasStartAnchor = true;
            pos = 2;
        }

        var hasAnyAtom = false;
        var firstAtomWasLiteral = false;
        var lastAtomWasLiteral = false;
        var literalRuns = new List<string>();
        var currentLiteral = new StringBuilder();

        void RecordLiteralChar(char ch)
        {
            if (currentLiteral.Length == 0 && !hasAnyAtom)
            {
                firstAtomWasLiteral = true;
            }

            hasAnyAtom = true;
            lastAtomWasLiteral = true;
            currentLiteral.Append(ch);
        }

        void RecordOpaque()
        {
            if (currentLiteral.Length > 0)
            {
                literalRuns.Add(currentLiteral.ToString());
                currentLiteral.Clear();
            }

            hasAnyAtom = true;
            lastAtomWasLiteral = false;
        }

        while (pos < len)
        {
            var ch = pattern[pos];

            if (ch == '|' || ch == '^' || ch == ')' || ch == '?' || ch == '*' || ch == '+' || ch == '{' || ch == '}' || ch == ']')
            {
                return PatternFeatures.Empty;
            }

            if (ch == '$')
            {
                if (pos != len - 1)
                {
                    return PatternFeatures.Empty;
                }

                hasEndAnchor = true;
                pos++;
                break;
            }

            if (ch == '(')
            {
                if (!ScanGroupWithoutInlineOptions(pattern, ref pos))
                {
                    return PatternFeatures.Empty;
                }

                TryConsumeQuantifier(pattern, ref pos, out _);
                RecordOpaque();
                continue;
            }

            if (ch == '[')
            {
                if (!SkipCharacterClass(pattern, ref pos))
                {
                    return PatternFeatures.Empty;
                }

                TryConsumeQuantifier(pattern, ref pos, out _);
                RecordOpaque();
                continue;
            }

            if (ch == '.')
            {
                pos++;
                TryConsumeQuantifier(pattern, ref pos, out _);
                RecordOpaque();
                continue;
            }

            if (ch == '\\')
            {
                if (pos + 1 >= len)
                {
                    return PatternFeatures.Empty;
                }

                var esc = pattern[pos + 1];
                if (esc is 'Z' or 'z')
                {
                    if (pos + 2 != len)
                    {
                        return PatternFeatures.Empty;
                    }

                    hasEndAnchor = true;
                    pos += 2;
                    break;
                }

                if (esc == 'A')
                {
                    return PatternFeatures.Empty;
                }

                if (esc is 'd' or 'D' or 'w' or 'W' or 's' or 'S' or 'b' or 'B' or 'G')
                {
                    pos += 2;
                    TryConsumeQuantifier(pattern, ref pos, out _);
                    RecordOpaque();
                    continue;
                }

                if (esc is 'n' or 'r' or 't')
                {
                    var literal = esc == 'n' ? '\n' : esc == 'r' ? '\r' : '\t';
                    pos += 2;
                    TryConsumeQuantifier(pattern, ref pos, out var hasQuant);
                    if (hasQuant)
                    {
                        RecordOpaque();
                    }
                    else
                    {
                        RecordLiteralChar(literal);
                    }

                    continue;
                }

                if (!char.IsAsciiLetterOrDigit(esc))
                {
                    pos += 2;
                    TryConsumeQuantifier(pattern, ref pos, out var hasQuant);
                    if (hasQuant)
                    {
                        RecordOpaque();
                    }
                    else
                    {
                        RecordLiteralChar(esc);
                    }

                    continue;
                }

                // Exotic escapes (\p, \k, \x, \u, backreferences, etc.): stay strictly conservative
                return PatternFeatures.Empty;
            }

            pos++;
            TryConsumeQuantifier(pattern, ref pos, out var hasCharQuant);
            if (hasCharQuant)
            {
                RecordOpaque();
            }
            else
            {
                RecordLiteralChar(ch);
            }
        }

        if (currentLiteral.Length > 0)
        {
            literalRuns.Add(currentLiteral.ToString());
        }

        var minLength = 0;
        for (var i = 0; i < literalRuns.Count; i++)
        {
            minLength += literalRuns[i].Length;
        }

        var requiredPrefix = hasStartAnchor && firstAtomWasLiteral && literalRuns.Count > 0
            ? literalRuns[0]
            : string.Empty;
        var requiredSuffix = hasEndAnchor && lastAtomWasLiteral && literalRuns.Count > 0
            ? literalRuns[^1]
            : string.Empty;
        var requiredLiterals = BuildRequiredLiterals(literalRuns, requiredPrefix, requiredSuffix);

        return new PatternFeatures(
            minLength: minLength,
            requiredPrefix: requiredPrefix,
            requiredSuffix: requiredSuffix,
            requiredLiterals: requiredLiterals,
            startsWithNumber: false,
            endsWithNumber: false,
            isSingleMatchAtStart: hasStartAnchor);
    }

    private static bool ScanGroupWithoutInlineOptions(string pattern, ref int pos)
    {
        var len = pattern.Length;
        var depth = 0;

        while (pos < len)
        {
            var ch = pattern[pos];
            if (ch == '\\')
            {
                if (pos + 1 >= len)
                {
                    return false;
                }

                pos += 2;
                continue;
            }

            if (ch == '[')
            {
                if (!SkipCharacterClass(pattern, ref pos))
                {
                    return false;
                }

                continue;
            }

            if (ch == '(')
            {
                depth++;
                pos++;

                if (pos < len && pattern[pos] == '?' && pos + 1 < len)
                {
                    var next = pattern[pos + 1];
                    if (next is 'i' or 'm' or 'n' or 's' or 'x' or 'I' or 'M' or 'N' or 'S' or 'X' or '-' or '#')
                    {
                        return false;
                    }
                }

                continue;
            }

            if (ch == ')')
            {
                depth--;
                pos++;
                if (depth == 0)
                {
                    return true;
                }

                continue;
            }

            pos++;
        }

        return false;
    }

    private static bool SkipCharacterClass(string pattern, ref int pos)
    {
        var len = pattern.Length;
        if (pos >= len || pattern[pos] != '[')
        {
            return false;
        }

        pos++;
        if (pos < len && pattern[pos] == '^')
        {
            pos++;
        }

        if (pos < len && pattern[pos] == ']')
        {
            pos++;
        }

        var depth = 1;
        while (pos < len && depth > 0)
        {
            var ch = pattern[pos];
            if (ch == '\\')
            {
                if (pos + 1 >= len)
                {
                    return false;
                }

                pos += 2;
                continue;
            }

            if (ch == '-' && pos + 1 < len && pattern[pos + 1] == '[')
            {
                depth++;
                pos += 2;
                if (pos < len && pattern[pos] == '^')
                {
                    pos++;
                }

                if (pos < len && pattern[pos] == ']')
                {
                    pos++;
                }

                continue;
            }

            if (ch == ']')
            {
                depth--;
                pos++;
                continue;
            }

            pos++;
        }

        return depth == 0;
    }

    private static void TryConsumeQuantifier(string pattern, ref int pos, out bool consumed)
    {
        consumed = false;
        var len = pattern.Length;
        if (pos >= len)
        {
            return;
        }

        var ch = pattern[pos];
        if (ch is '?' or '*' or '+')
        {
            pos++;
            if (pos < len && pattern[pos] is '?' or '+')
            {
                pos++;
            }

            consumed = true;
            return;
        }

        if (ch == '{')
        {
            var scan = pos + 1;
            var digitStart = scan;
            while (scan < len && char.IsAsciiDigit(pattern[scan]))
            {
                scan++;
            }

            if (scan == digitStart || scan >= len)
            {
                return;
            }

            if (pattern[scan] == ',')
            {
                scan++;
                while (scan < len && char.IsAsciiDigit(pattern[scan]))
                {
                    scan++;
                }
            }

            if (scan < len && pattern[scan] == '}')
            {
                pos = scan + 1;
                if (pos < len && pattern[pos] is '?' or '+')
                {
                    pos++;
                }

                consumed = true;
            }
        }
    }

    private static string[] BuildRequiredLiterals(
        List<string> candidates,
        string requiredPrefix,
        string requiredSuffix)
    {
        if (candidates.Count == 0)
        {
            return Array.Empty<string>();
        }

        candidates.Sort(static (a, b) =>
        {
            var lenCmp = b.Length.CompareTo(a.Length);
            return lenCmp != 0 ? lenCmp : string.CompareOrdinal(a, b);
        });

        var result = new List<string>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var lit = candidates[i];
            if (string.IsNullOrEmpty(lit))
            {
                continue;
            }

            if (requiredPrefix.Length > 0 && requiredPrefix.Contains(lit, StringComparison.Ordinal))
            {
                continue;
            }

            if (requiredSuffix.Length > 0 && requiredSuffix.Contains(lit, StringComparison.Ordinal))
            {
                continue;
            }

            var redundant = false;
            for (var j = 0; j < result.Count; j++)
            {
                if (result[j].Contains(lit, StringComparison.Ordinal))
                {
                    redundant = true;
                    break;
                }
            }

            if (!redundant)
            {
                result.Add(lit);
            }
        }

        return result.Count > 0 ? result.ToArray() : Array.Empty<string>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EndsWithAllowingTrailingNewline(ReadOnlySpan<char> text, ReadOnlySpan<char> suffix)
    {
        if (text.EndsWith(suffix, StringComparison.Ordinal))
        {
            return true;
        }

        return text.Length > suffix.Length &&
               text[^1] == '\n' &&
               text[..^1].EndsWith(suffix, StringComparison.Ordinal);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EndsWithNumberCharAllowingTrailingNewline(ReadOnlySpan<char> text)
    {
        var last = text[^1];
        if (char.IsDigit(last))
        {
            return true;
        }

        return last == '\n' && text.Length >= 2 && char.IsDigit(text[^2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartsWithNumberChar(ReadOnlySpan<char> text)
    {
        var first = text[0];
        return char.IsDigit(first) || (first == '-' && text.Length >= 2 && char.IsDigit(text[1]));
    }

    private static (PatternRuleIndex Translated, PatternRuleIndex AllValid) CompilePatterns(
        string internalName,
        IReadOnlyList<PatternTranslationEntry>? patterns,
        Action<string>? logWarning)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return (PatternRuleIndex.Empty, PatternRuleIndex.Empty);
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
        var allValid = new List<CompiledPatternRule>(orderedEntries.Count);
        for (var i = 0; i < orderedEntries.Count; i++)
        {
            var entry = orderedEntries[i].Entry;

            if (entry.IsTemplate)
            {
                if (TryCompileTemplateCore(
                        entry.Template!,
                        entry.Translation ?? string.Empty,
                        out var templateRegex,
                        out var templateReplace,
                        out var templateFeatures,
                        out var templateSegments,
                        out var error) &&
                    templateRegex is not null)
                {
                    var rule = new CompiledPatternRule(entry.Template!, templateRegex, templateReplace, in templateFeatures, templateSegments);
                    allValid.Add(rule);
                    if (!string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        compiled.Add(rule);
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
                    RegexOptions.CultureInvariant,
                    PatternMatchTimeout);
                var features = ExtractHandwrittenRegexFeatures(entry.Pattern);
                var rule = new CompiledPatternRule(entry.Pattern, regex, entry.Replace ?? string.Empty, in features);
                allValid.Add(rule);
                if (!string.IsNullOrWhiteSpace(entry.Replace))
                {
                    compiled.Add(rule);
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

        var translatedIndex = PatternRuleIndex.Create(compiled);
        var allValidIndex = allValid.Count == compiled.Count
            ? translatedIndex
            : PatternRuleIndex.Create(allValid);
        return (translatedIndex, allValidIndex);
    }

    public bool MatchesAnyPattern(string visibleText)
    {
        if (Volatile.Read(ref this.disposed) != 0 ||
            this.allValidPatternIndex.Count == 0 ||
            string.IsNullOrEmpty(visibleText))
        {
            return false;
        }

        return this.allValidPatternIndex.MatchesAny(visibleText);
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
            if (this.EntryCount > 0 && TryFindSlot(originalUtf8, out var slotIndex))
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
        if (this.EntryCount > 0 && TryFindSlot(visibleUtf8, out var visibleSlotIndex))
        {
            var rawTransPtr = this.slots[visibleSlotIndex].RawTranslatedPtr;
            var rawTransLen = this.slots[visibleSlotIndex].RawTranslatedLen;
            var suffixUtf8 = originalUtf8[doubleHashIdx..];

            return this.GetOrCreateComboTranslation(originalUtf8, rawTransPtr, rawTransLen, suffixUtf8, out translatedPtr, out translatedByteLen);
        }

        return this.TryGetDynamicIdSafeTranslation(originalUtf8, doubleHashIdx, out translatedPtr, out translatedByteLen);
    }

    private bool TryGetDynamicRawTranslation(ReadOnlySpan<byte> originalUtf8, out byte* translatedPtr, out int translatedByteLen)
    {
        if (!this.CanAttemptDynamicTranslation(originalUtf8, out var canPattern, out var canMultiline, out var canDelimited))
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var hash = ComputeFnv1a(originalUtf8);
        if (this.TryLookupDynamicCache(
                this.rawPositiveLru,
                this.rawPositiveIndex,
                hash,
                originalUtf8,
                hash,
                originalUtf8,
                out var cacheHit,
                out translatedPtr,
                out translatedByteLen))
        {
            return cacheHit;
        }

        if (!this.TryResolveDynamicVisibleUtf8(originalUtf8, canPattern, canMultiline, canDelimited, out var translatedUtf8))
        {
            this.RecordNegativeLru(hash, originalUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        return this.StorePositiveLru(
            this.rawPositiveLru,
            this.rawPositiveIndex,
            hash,
            originalUtf8,
            translatedUtf8!,
            out translatedPtr,
            out translatedByteLen);
    }

    private bool TryGetDynamicIdSafeTranslation(
        ReadOnlySpan<byte> originalUtf8,
        int doubleHashIdx,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        var visibleUtf8 = doubleHashIdx > 0 ? originalUtf8[..doubleHashIdx] : originalUtf8;
        if (visibleUtf8.IsEmpty || !this.CanAttemptDynamicTranslation(visibleUtf8, out var canPattern, out var canMultiline, out var canDelimited))
        {
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var fullHash = ComputeFnv1a(originalUtf8);
        var visibleHash = doubleHashIdx > 0 ? ComputeFnv1a(visibleUtf8) : fullHash;
        if (this.TryLookupDynamicCache(
                this.idSafePositiveLru,
                this.idSafePositiveIndex,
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

        if (!this.TryResolveDynamicVisibleUtf8(visibleUtf8, canPattern, canMultiline, canDelimited, out var translatedVisibleUtf8))
        {
            this.RecordNegativeLru(visibleHash, visibleUtf8);
            translatedPtr = null;
            translatedByteLen = 0;
            return false;
        }

        var renderedUtf8 = BuildIdSafeUtf8(originalUtf8, doubleHashIdx, translatedVisibleUtf8!);
        return this.StorePositiveLru(
            this.idSafePositiveLru,
            this.idSafePositiveIndex,
            fullHash,
            originalUtf8,
            renderedUtf8,
            out translatedPtr,
            out translatedByteLen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanAttemptDynamicTranslation(
        ReadOnlySpan<byte> visibleUtf8,
        out bool canPattern,
        out bool canMultiline,
        out bool canDelimited)
    {
        canPattern = this.translatedPatternIndex.Count > 0 &&
                     this.translatedPatternIndex.CanPossiblyMatchUtf8(visibleUtf8);
        var hasEntriesOrPatterns = this.EntryCount > 0 || this.translatedPatternIndex.Count > 0;
        canMultiline = hasEntriesOrPatterns &&
                       visibleUtf8.Length <= MaxMultilineFallbackBytes &&
                       visibleUtf8.IndexOf((byte)'\n') >= 0;
        canDelimited = hasEntriesOrPatterns &&
                       visibleUtf8.Length <= MaxDelimitedFallbackBytes &&
                       ContainsInlineListDelimiterUtf8(visibleUtf8);
        return canPattern || canMultiline || canDelimited;
    }

    private bool TryLookupDynamicCache(
        LinkedList<DynamicPositiveCacheEntry> positiveLru,
        Dictionary<ulong, List<LinkedListNode<DynamicPositiveCacheEntry>>> positiveIndex,
        ulong positiveHash,
        ReadOnlySpan<byte> positiveKeyUtf8,
        ulong negativeHash,
        ReadOnlySpan<byte> negativeKeyUtf8,
        out bool positiveHit,
        out byte* translatedPtr,
        out int translatedByteLen)
    {
        lock (this.dynamicCacheLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                positiveHit = false;
                translatedPtr = null;
                translatedByteLen = 0;
                return true;
            }

            if (this.TryLookupPositiveLruLocked(
                    positiveLru,
                    positiveIndex,
                    positiveHash,
                    positiveKeyUtf8,
                    out translatedPtr,
                    out translatedByteLen))
            {
                positiveHit = true;
                return true;
            }

            if (this.IsInNegativeLruLocked(negativeHash, negativeKeyUtf8))
            {
                positiveHit = false;
                translatedPtr = null;
                translatedByteLen = 0;
                return true;
            }
        }

        positiveHit = false;
        translatedPtr = null;
        translatedByteLen = 0;
        return false;
    }

    private bool TryResolveDynamicVisibleUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        bool canPattern,
        bool canMultiline,
        bool canDelimited,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (canPattern)
        {
            var visibleText = Encoding.UTF8.GetString(visibleUtf8);
            if (this.TryApplyPatterns(visibleText, out var translatedVisible))
            {
                translatedUtf8 = Encoding.UTF8.GetBytes(translatedVisible);
            }
        }

        if (translatedUtf8 != null &&
            translatedUtf8.Length <= MaxMultilineFallbackBytes &&
            translatedUtf8.AsSpan().IndexOf((byte)'\n') >= 0 &&
            this.TryTranslateMultilineUtf8(translatedUtf8, out var refinedUtf8) &&
            refinedUtf8 != null)
        {
            translatedUtf8 = refinedUtf8;
        }
        else if (translatedUtf8 is null && canMultiline)
        {
            this.TryTranslateMultilineUtf8(visibleUtf8, out translatedUtf8);
        }

        if (translatedUtf8 is null && canDelimited)
        {
            this.TryTranslateDelimitedListUtf8(visibleUtf8, allowPatterns: true, out translatedUtf8);
        }

        return translatedUtf8 != null;
    }

    private bool TryTranslateMultilineUtf8(ReadOnlySpan<byte> visibleUtf8, out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (visibleUtf8.IsEmpty || visibleUtf8.Length > MaxMultilineFallbackBytes)
        {
            return false;
        }

        var lineCount = 0;
        var anyLineTranslated = false;
        using var buffer = new System.IO.MemoryStream(visibleUtf8.Length + 64);

        var pos = 0;
        while (pos <= visibleUtf8.Length)
        {
            if (++lineCount > MaxMultilineFallbackLines)
            {
                return false;
            }

            var remaining = visibleUtf8[pos..];
            var nlRelIdx = remaining.IndexOf((byte)'\n');
            var hasNewline = nlRelIdx >= 0;
            var rawLine = hasNewline ? remaining[..nlRelIdx] : remaining;
            var hasCr = rawLine.Length > 0 && rawLine[^1] == (byte)'\r';
            var lineUtf8 = hasCr ? rawLine[..^1] : rawLine;

            if (lineUtf8.IsEmpty || IsAsciiWhitespaceOnly(lineUtf8))
            {
                buffer.Write(lineUtf8);
            }
            else if (this.EntryCount > 0 && this.TryFindSlot(lineUtf8, out var lineSlot))
            {
                var rawTransSpan = new ReadOnlySpan<byte>(this.slots[lineSlot].RawTranslatedPtr, this.slots[lineSlot].RawTranslatedLen);
                if (!rawTransSpan.SequenceEqual(lineUtf8))
                {
                    anyLineTranslated = true;
                }

                buffer.Write(rawTransSpan);
            }
            else
            {
                var lineHandled = false;
                if (this.translatedPatternIndex.Count > 0 &&
                    this.translatedPatternIndex.CanPossiblyMatchUtf8(lineUtf8))
                {
                    var lineText = Encoding.UTF8.GetString(lineUtf8);
                    if (this.TryApplyPatterns(lineText, out var translatedLine) &&
                        !string.Equals(translatedLine, lineText, StringComparison.Ordinal))
                    {
                        var lineTransUtf8 = Encoding.UTF8.GetBytes(translatedLine);
                        buffer.Write(lineTransUtf8);
                        anyLineTranslated = true;
                        lineHandled = true;
                    }
                }

                if (!lineHandled &&
                    lineUtf8.Length <= MaxDelimitedFallbackBytes &&
                    ContainsInlineListDelimiterUtf8(lineUtf8) &&
                    this.TryTranslateDelimitedListUtf8(lineUtf8, allowPatterns: true, out var lineDelimitedUtf8) &&
                    lineDelimitedUtf8 != null)
                {
                    buffer.Write(lineDelimitedUtf8);
                    anyLineTranslated = true;
                    lineHandled = true;
                }

                if (!lineHandled)
                {
                    buffer.Write(lineUtf8);
                }
            }

            if (hasCr)
            {
                buffer.WriteByte((byte)'\r');
            }

            if (hasNewline)
            {
                buffer.WriteByte((byte)'\n');
                pos += nlRelIdx + 1;
            }
            else
            {
                break;
            }
        }

        if (!anyLineTranslated)
        {
            return false;
        }

        var result = buffer.ToArray();
        if (result.AsSpan().SequenceEqual(visibleUtf8))
        {
            return false;
        }

        translatedUtf8 = result;
        return true;
    }

    private static byte[] BuildIdSafeUtf8(ReadOnlySpan<byte> originalUtf8, int doubleHashIdx, byte[] translatedVisibleUtf8)
    {
        if (doubleHashIdx < 0)
        {
            var result = new byte[translatedVisibleUtf8.Length + 3 + originalUtf8.Length];
            Buffer.BlockCopy(translatedVisibleUtf8, 0, result, 0, translatedVisibleUtf8.Length);
            var offset = translatedVisibleUtf8.Length;
            result[offset] = (byte)'#';
            result[offset + 1] = (byte)'#';
            result[offset + 2] = (byte)'#';
            originalUtf8.CopyTo(result.AsSpan(offset + 3));
            return result;
        }

        var suffix = originalUtf8[doubleHashIdx..];
        var combined = new byte[translatedVisibleUtf8.Length + suffix.Length];
        Buffer.BlockCopy(translatedVisibleUtf8, 0, combined, 0, translatedVisibleUtf8.Length);
        suffix.CopyTo(combined.AsSpan(translatedVisibleUtf8.Length));
        return combined;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> utf8)
    {
        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\v' && b != (byte)'\f')
            {
                return false;
            }
        }

        return true;
    }

    private static TemplateReplaceSegment[]? BuildTemplateReplaceSegments(
        string translation,
        Dictionary<string, bool>? slotIsNumericMap)
    {
        var matches = TemplatePlaceholderRegex.Matches(translation);
        if (matches.Count == 0)
        {
            return null;
        }

        var segments = new List<TemplateReplaceSegment>(matches.Count * 2 + 1);
        var lastIndex = 0;
        var hasNonNumericRef = false;

        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            if (match.Index > lastIndex)
            {
                segments.Add(new TemplateReplaceSegment(translation[lastIndex..match.Index], isSlot: false, isNumeric: false));
            }

            var slotIndex = match.Groups[1].Value;
            var isNumeric = match.Groups[2].Success ||
                            (slotIsNumericMap is not null && slotIsNumericMap.TryGetValue(slotIndex, out var mapNum) && mapNum);
            if (!isNumeric)
            {
                hasNonNumericRef = true;
            }

            segments.Add(new TemplateReplaceSegment("p" + slotIndex, isSlot: true, isNumeric: isNumeric));
            lastIndex = match.Index + match.Length;
        }

        if (!hasNonNumericRef)
        {
            return null;
        }

        if (lastIndex < translation.Length)
        {
            segments.Add(new TemplateReplaceSegment(translation[lastIndex..], isSlot: false, isNumeric: false));
        }

        return segments.ToArray();
    }

    private static string FormatTemplateWithSlotLookup(
        Match match,
        TemplateReplaceSegment[] segments,
        Func<string, string?> tryTranslateSlot)
    {
        var sb = new StringBuilder(match.Length + 16);
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (!seg.IsSlot)
            {
                sb.Append(seg.LiteralOrGroupName);
                continue;
            }

            var group = match.Groups[seg.LiteralOrGroupName];
            if (!group.Success || group.Length == 0)
            {
                continue;
            }

            var captured = group.Value;
            if (!seg.IsNumeric)
            {
                var translated = tryTranslateSlot(captured);
                if (!string.IsNullOrEmpty(translated))
                {
                    sb.Append(translated);
                    continue;
                }
            }

            sb.Append(captured);
        }

        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsInlineListDelimiterUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length < 4 || utf8.IndexOf((byte)' ') < 0)
        {
            return false;
        }

        for (var i = 0; i < InlineListDelimitersUtf8.Length; i++)
        {
            if (utf8.IndexOf(InlineListDelimitersUtf8[i]) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryTranslateDelimitedListUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        bool allowPatterns,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (visibleUtf8.Length < 4 || visibleUtf8.Length > MaxDelimitedFallbackBytes)
        {
            return false;
        }

        for (var i = 0; i < InlineListDelimitersUtf8.Length; i++)
        {
            var delimiter = InlineListDelimitersUtf8[i];
            if (visibleUtf8.IndexOf(delimiter) >= 0 &&
                this.TryTranslateWithSingleDelimiterUtf8(visibleUtf8, delimiter, allowPatterns, out translatedUtf8))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryTranslateWithSingleDelimiterUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        ReadOnlySpan<byte> delimiter,
        bool allowPatterns,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        var firstDelimIdx = visibleUtf8.IndexOf(delimiter);
        if (firstDelimIdx <= 0)
        {
            return false;
        }

        System.IO.MemoryStream? buffer = null;
        var segmentCount = 0;
        var anyChanged = false;
        var pos = 0;

        try
        {
            while (pos <= visibleUtf8.Length)
            {
                if (++segmentCount > MaxDelimitedFallbackSegments)
                {
                    return false;
                }

                var remaining = visibleUtf8[pos..];
                var delimRelIdx = remaining.IndexOf(delimiter);
                var hasMore = delimRelIdx >= 0;
                var segment = hasMore ? remaining[..delimRelIdx] : remaining;
                if (segment.IsEmpty)
                {
                    return false;
                }

                if (this.EntryCount > 0 && this.TryFindSlot(segment, out var slotIdx))
                {
                    var rawTransSpan = new ReadOnlySpan<byte>(
                        this.slots[slotIdx].RawTranslatedPtr,
                        this.slots[slotIdx].RawTranslatedLen);
                    if (!rawTransSpan.SequenceEqual(segment))
                    {
                        anyChanged = true;
                    }

                    buffer ??= new System.IO.MemoryStream(visibleUtf8.Length + 64);
                    buffer.Write(rawTransSpan);
                }
                else if (allowPatterns &&
                         this.translatedPatternIndex.Count > 0 &&
                         this.translatedPatternIndex.CanPossiblyMatchUtf8(segment))
                {
                    var segmentText = Encoding.UTF8.GetString(segment);
                    if (!this.TryApplyPatterns(segmentText, out var translatedSegment, allowSlotDelimitedFallback: false) ||
                        string.IsNullOrEmpty(translatedSegment))
                    {
                        return false;
                    }

                    if (!string.Equals(translatedSegment, segmentText, StringComparison.Ordinal))
                    {
                        anyChanged = true;
                    }

                    var segTransUtf8 = Encoding.UTF8.GetBytes(translatedSegment);
                    buffer ??= new System.IO.MemoryStream(visibleUtf8.Length + 64);
                    buffer.Write(segTransUtf8);
                }
                else
                {
                    return false;
                }

                if (hasMore)
                {
                    buffer.Write(delimiter);
                    pos += delimRelIdx + delimiter.Length;
                }
                else
                {
                    break;
                }
            }

            if (segmentCount < 2 || !anyChanged || buffer is null)
            {
                return false;
            }

            var result = buffer.ToArray();
            if (result.AsSpan().SequenceEqual(visibleUtf8))
            {
                return false;
            }

            translatedUtf8 = result;
            return true;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private string? TryFindExactStaticTranslation(string slotText)
    {
        return this.TryTranslateTemplateSlot(slotText, allowDelimitedFallback: false);
    }

    private string? TryFindExactOrDelimitedTemplateSlot(string slotText)
    {
        return this.TryTranslateTemplateSlot(slotText, allowDelimitedFallback: true);
    }

    private string? TryTranslateTemplateSlot(string slotText, bool allowDelimitedFallback)
    {
        if (this.EntryCount == 0 || string.IsNullOrEmpty(slotText))
        {
            return null;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(slotText.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stackBuf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(slotText, stackBuf);
            return this.TryFindExactOrDelimitedSlotTranslation(stackBuf[..len], allowDelimitedFallback);
        }

        var heapBuf = Encoding.UTF8.GetBytes(slotText);
        return this.TryFindExactOrDelimitedSlotTranslation(heapBuf, allowDelimitedFallback);
    }

    private string? TryFindExactOrDelimitedSlotTranslation(ReadOnlySpan<byte> slotUtf8, bool allowDelimitedFallback)
    {
        if (this.TryFindSlot(slotUtf8, out var slotIndex))
        {
            var ptr = this.slots[slotIndex].RawTranslatedPtr;
            var byteLen = this.slots[slotIndex].RawTranslatedLen;
            return ptr != null && byteLen > 0
                ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, byteLen))
                : null;
        }

        if (allowDelimitedFallback &&
            slotUtf8.Length <= MaxDelimitedFallbackBytes &&
            ContainsInlineListDelimiterUtf8(slotUtf8) &&
            this.TryTranslateDelimitedListUtf8(slotUtf8, allowPatterns: true, out var delimitedUtf8) &&
            delimitedUtf8 != null)
        {
            return Encoding.UTF8.GetString(delimitedUtf8);
        }

        return null;
    }

    private bool TryApplyPatterns(string visibleText, out string translatedVisible, bool allowSlotDelimitedFallback = true)
    {
        Func<string, string?>? slotLookup = null;
        if (this.EntryCount > 0)
        {
            slotLookup = allowSlotDelimitedFallback
                ? this.TryFindExactOrDelimitedTemplateSlot
                : this.TryFindExactStaticTranslation;
        }

        return this.translatedPatternIndex.TryApply(
            visibleText,
            slotLookup,
            out translatedVisible);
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
        if (keyUtf8.Length > DynamicNegativeCacheMaxEntryBytes ||
            !this.dynamicNegativeIndex.TryGetValue(hash, out var bucket))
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
        if (keyUtf8.Length > DynamicNegativeCacheMaxEntryBytes)
        {
            return;
        }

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

            long deltaBytes = 0;
            while ((this.dynamicNegativeLru.Count >= DynamicNegativeCacheCapacity ||
                    this.dynamicNegativeTotalBytes + keyCopy.Length > DynamicNegativeCacheMaxTotalBytes) &&
                   this.dynamicNegativeLru.Last is { } tail)
            {
                this.dynamicNegativeLru.RemoveLast();
                RemoveFromBucket(this.dynamicNegativeIndex, tail.Value.Hash, tail);
                this.dynamicNegativeTotalBytes -= tail.Value.KeyBytes.Length;
                deltaBytes -= tail.Value.KeyBytes.Length + 48L;
            }

            var newNode = new LinkedListNode<DynamicNegativeCacheEntry>(
                new DynamicNegativeCacheEntry(hash, keyCopy));
            this.dynamicNegativeLru.AddFirst(newNode);
            AddToBucket(this.dynamicNegativeIndex, hash, newNode);
            this.dynamicNegativeTotalBytes += keyCopy.Length;
            deltaBytes += keyCopy.Length + 48L;
            if (deltaBytes != 0)
            {
                Interlocked.Add(ref this.dynamicMemoryBytes, deltaBytes);
            }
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

            long deltaBytes = (long)allocBytes + keyCopy.Length + 64L;
            if (lru.Count >= DynamicPositiveCacheCapacity && lru.Last is { } tail)
            {
                lru.RemoveLast();
                RemoveFromBucket(index, tail.Value.Hash, tail);
                evictedPtr = tail.Value.AllocationPtr;
                deltaBytes -= (long)(tail.Value.ValLen + 1) + tail.Value.KeyBytes.Length + 64L;
            }

            var entry = new DynamicPositiveCacheEntry(hash, keyCopy, allocPtr, rawPtr, translatedUtf8.Length);
            var node = new LinkedListNode<DynamicPositiveCacheEntry>(entry);
            lru.AddFirst(node);
            AddToBucket(index, hash, node);
            if (deltaBytes != 0)
            {
                Interlocked.Add(ref this.dynamicMemoryBytes, deltaBytes);
            }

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
            Interlocked.Add(ref this.dynamicMemoryBytes, (long)allocBytes + 64L);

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
            this.dynamicNegativeTotalBytes = 0;
        }

        Interlocked.Exchange(ref this.dynamicMemoryBytes, 0);
    }
}
