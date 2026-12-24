using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using MogDub.Models;

namespace MogDub.Core;

internal readonly struct PatternFeatures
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

internal readonly struct TemplateReplaceSegment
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

internal sealed class CompiledPatternRule
{
    public readonly string PatternText;
    public readonly Regex Regex;
    public readonly string Replace;
    public readonly TemplateReplaceSegment[]? TemplateSegments;
    public readonly string[] NonNumericGroupNames;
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
        TemplateReplaceSegment[]? templateSegments = null,
        string[]? nonNumericGroupNames = null)
    {
        this.PatternText = patternText;
        this.Regex = regex;
        this.Replace = replace;
        this.TemplateSegments = templateSegments;
        this.NonNumericGroupNames = nonNumericGroupNames ?? Array.Empty<string>();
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
            !PatternRuleEngine.EndsWithAllowingTrailingNewline(text, this.RequiredSuffix.AsSpan()))
        {
            return false;
        }

        if (this.EndsWithNumber && !PatternRuleEngine.EndsWithNumberCharAllowingTrailingNewline(text))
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

internal sealed class PatternRuleIndex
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
            PatternRuleEngine.StartsWithNumberChar(span) &&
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

    public bool MatchesBothWithSameRule(string probeA, string probeB)
    {
        if (this.rules.Length == 0 || string.IsNullOrEmpty(probeA) || string.IsNullOrEmpty(probeB))
        {
            return false;
        }

        var spanA = probeA.AsSpan();
        var spanB = probeB.AsSpan();
        if (spanA.Length < this.globalMinLength || spanB.Length < this.globalMinLength)
        {
            return false;
        }

        var prefixBucket = this.GetPrefixBucket(spanA[0]);
        if (prefixBucket.Length > 0 && this.MatchesBothInBucket(prefixBucket, probeA, spanA, probeB, spanB))
        {
            return true;
        }

        if (this.numberStartBucket.Length > 0 &&
            PatternRuleEngine.StartsWithNumberChar(spanA) &&
            this.MatchesBothInBucket(this.numberStartBucket, probeA, spanA, probeB, spanB))
        {
            return true;
        }

        if (this.wildcardBucket.Length > 0 &&
            this.MatchesBothInBucket(this.wildcardBucket, probeA, spanA, probeB, spanB))
        {
            return true;
        }

        return false;
    }

    public bool IsRedundant(string key, string translation)
    {
        if (this.rules.Length == 0 || string.IsNullOrEmpty(key))
        {
            return false;
        }

        var span = key.AsSpan();
        if (span.Length < this.globalMinLength)
        {
            return false;
        }

        var isUntranslated = string.IsNullOrWhiteSpace(translation);

        var prefixBucket = this.GetPrefixBucket(span[0]);
        if (prefixBucket.Length > 0 && this.IsRedundantInBucket(prefixBucket, key, span, translation, isUntranslated))
        {
            return true;
        }

        if (this.numberStartBucket.Length > 0 &&
            PatternRuleEngine.StartsWithNumberChar(span) &&
            this.IsRedundantInBucket(this.numberStartBucket, key, span, translation, isUntranslated))
        {
            return true;
        }

        if (this.wildcardBucket.Length > 0 &&
            this.IsRedundantInBucket(this.wildcardBucket, key, span, translation, isUntranslated))
        {
            return true;
        }

        return false;
    }

    public bool IsCoveredByStaticCoverage(string visibleText, IReadOnlySet<string> translatedEntryKeys)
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
        if (prefixBucket.Length > 0 && this.IsCoveredInBucket(prefixBucket, visibleText, span, translatedEntryKeys))
        {
            return true;
        }

        if (this.numberStartBucket.Length > 0 &&
            PatternRuleEngine.StartsWithNumberChar(span) &&
            this.IsCoveredInBucket(this.numberStartBucket, visibleText, span, translatedEntryKeys))
        {
            return true;
        }

        if (this.wildcardBucket.Length > 0 &&
            this.IsCoveredInBucket(this.wildcardBucket, visibleText, span, translatedEntryKeys))
        {
            return true;
        }

        return false;
    }

    public bool IsRegexEntryRedundant(
        Regex patternRegex,
        PatternTranslationEntry regexEntry,
        string numericProbe,
        string wordProbe)
    {
        if (this.rules.Length == 0 || string.IsNullOrEmpty(numericProbe) || string.IsNullOrEmpty(wordProbe))
        {
            return false;
        }

        var spanNum = numericProbe.AsSpan();
        var spanWord = wordProbe.AsSpan();
        if (spanNum.Length < this.globalMinLength || spanWord.Length < this.globalMinLength)
        {
            return false;
        }

        var prefixBucket = this.GetPrefixBucket(spanNum[0]);
        if (prefixBucket.Length > 0 && this.IsRegexRedundantInBucket(prefixBucket, patternRegex, regexEntry, numericProbe, spanNum, wordProbe, spanWord))
        {
            return true;
        }

        if (this.numberStartBucket.Length > 0 &&
            PatternRuleEngine.StartsWithNumberChar(spanNum) &&
            this.IsRegexRedundantInBucket(this.numberStartBucket, patternRegex, regexEntry, numericProbe, spanNum, wordProbe, spanWord))
        {
            return true;
        }

        if (this.wildcardBucket.Length > 0 &&
            this.IsRegexRedundantInBucket(this.wildcardBucket, patternRegex, regexEntry, numericProbe, spanNum, wordProbe, spanWord))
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
        var numberBucket = this.numberStartBucket.Length > 0 && PatternRuleEngine.StartsWithNumberChar(span)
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
                    var coreReplaced = PatternRuleEngine.FormatTemplateWithSlotLookup(match, rule.TemplateSegments, tryTranslateSlot);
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

    private bool MatchesBothInBucket(int[] bucket, string probeA, ReadOnlySpan<char> spanA, string probeB, ReadOnlySpan<char> spanB)
    {
        for (var i = 0; i < bucket.Length; i++)
        {
            var rule = this.rules[bucket[i]];
            if (!rule.MatchesPrefilter(spanA) || !rule.MatchesPrefilter(spanB))
            {
                continue;
            }

            try
            {
                if (rule.Regex.IsMatch(probeA) && rule.Regex.IsMatch(probeB))
                {
                    return true;
                }
            }
            catch
            {
                // Skip timed-out or failing regex safely
            }
        }

        return false;
    }

    private bool IsRedundantInBucket(int[] bucket, string key, ReadOnlySpan<char> span, string translation, bool isUntranslated)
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
                if (!rule.Regex.IsMatch(key))
                {
                    continue;
                }

                if (isUntranslated)
                {
                    return true;
                }

                var generated = rule.Regex.Replace(key, rule.Replace);
                if (!string.IsNullOrWhiteSpace(generated) &&
                    TranslationTextPolicy.AreTranslationsEquivalent(translation, generated))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out regex safely
            }
            catch
            {
                // Ignore matching errors safely
            }
        }

        return false;
    }

    private bool IsCoveredInBucket(int[] bucket, string visibleText, ReadOnlySpan<char> span, IReadOnlySet<string> translatedEntryKeys)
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
                var match = rule.Regex.Match(visibleText);
                if (!match.Success)
                {
                    continue;
                }

                if (rule.NonNumericGroupNames.Length == 0)
                {
                    return true;
                }

                var allSlotsTranslated = true;
                for (var g = 0; g < rule.NonNumericGroupNames.Length; g++)
                {
                    var group = match.Groups[rule.NonNumericGroupNames[g]];
                    if (!group.Success || group.Length == 0 || !translatedEntryKeys.Contains(group.Value))
                    {
                        allSlotsTranslated = false;
                        break;
                    }
                }

                if (allSlotsTranslated)
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out regex safely
            }
            catch
            {
                // Ignore matching errors safely
            }
        }

        return false;
    }

    private bool IsRegexRedundantInBucket(
        int[] bucket,
        Regex patternRegex,
        PatternTranslationEntry regexEntry,
        string numericProbe,
        ReadOnlySpan<char> spanNum,
        string wordProbe,
        ReadOnlySpan<char> spanWord)
    {
        for (var i = 0; i < bucket.Length; i++)
        {
            var templateRule = this.rules[bucket[i]];
            if (!templateRule.MatchesPrefilter(spanNum) || !templateRule.MatchesPrefilter(spanWord))
            {
                continue;
            }

            try
            {
                if (!templateRule.Regex.IsMatch(numericProbe) || !templateRule.Regex.IsMatch(wordProbe))
                {
                    continue;
                }

                if (!regexEntry.HasTranslation)
                {
                    return true;
                }

                var patternNumOut = patternRegex.Replace(numericProbe, regexEntry.Replace!);
                var templateNumOut = templateRule.Regex.Replace(numericProbe, templateRule.Replace);
                var patternWordOut = patternRegex.Replace(wordProbe, regexEntry.Replace!);
                var templateWordOut = templateRule.Regex.Replace(wordProbe, templateRule.Replace);

                if (!string.IsNullOrWhiteSpace(patternNumOut) &&
                    !string.IsNullOrWhiteSpace(templateNumOut) &&
                    !string.IsNullOrWhiteSpace(patternWordOut) &&
                    !string.IsNullOrWhiteSpace(templateWordOut) &&
                    TranslationTextPolicy.AreTranslationsEquivalent(patternNumOut, templateNumOut) &&
                    TranslationTextPolicy.AreTranslationsEquivalent(patternWordOut, templateWordOut))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore matching/replacement errors safely
            }
        }

        return false;
    }
}

internal static class PatternRuleEngine
{
    internal static readonly TimeSpan RuntimeMatchTimeout = TimeSpan.FromMilliseconds(25);
    internal static readonly TimeSpan MaintenanceMatchTimeout = TimeSpan.FromMilliseconds(5);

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

    private static readonly Regex ProbeNumericGroupRegex = new(
        @"(?<!\\)\(\?(?:<[^>]+>|:)?-?\\d\+(?:[^)]*)\)|(?<!\\)-?\\d\+(?:\(\?:[.,]\\d\+\)\?)?|(?<!\\)\[0-9\]\+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProbeCaptureGroupRegex = new(
        @"(?<!\\)\(\?(?:<[^>]+>|:)?[^)]+\)|(?<!\\)\([^)]+\)|(?<!\\)\[[^\]]+\][+*]|(?<!\\)\.\+\??|(?<!\\)\.\*\??",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static int ComputeStaticLiteralLength(PatternTranslationEntry? entry)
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

    internal static bool TryBuildTemplateProbes(string? template, out string numericProbe, out string wordProbe)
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

    internal static bool TryBuildProbesForRegexPattern(
        Regex compiledPattern,
        string? patternText,
        out string numericProbe,
        out string wordProbe)
    {
        numericProbe = string.Empty;
        wordProbe = string.Empty;

        if (string.IsNullOrWhiteSpace(patternText))
        {
            return false;
        }

        var body = patternText;
        if (body.StartsWith('^'))
        {
            body = body[1..];
        }

        if (body.EndsWith('$') && !IsEscapedAt(body, body.Length - 1))
        {
            body = body[..^1];
        }

        var numCandidate = ProbeNumericGroupRegex.Replace(body, "12345");
        numCandidate = ProbeCaptureGroupRegex.Replace(numCandidate, "12345");
        numCandidate = RegexUnescapeCommonRegex.Replace(numCandidate, "$1");

        var wordCandidate = ProbeNumericGroupRegex.Replace(body, "12345");
        wordCandidate = ProbeCaptureGroupRegex.Replace(wordCandidate, "MogProbeWord");
        wordCandidate = RegexUnescapeCommonRegex.Replace(wordCandidate, "$1");

        try
        {
            if (!compiledPattern.IsMatch(numCandidate) || !compiledPattern.IsMatch(wordCandidate))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        numericProbe = numCandidate;
        wordProbe = wordCandidate;
        return true;
    }

    internal static bool IsEscapedAt(string text, int index)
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

    internal static bool IsValidRegexPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, MaintenanceMatchTimeout);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryCompileTemplate(
        string template,
        string translation,
        out Regex? regex,
        out string compiledReplace,
        out string? error)
    {
        return TryCompileTemplateCore(
            template,
            translation,
            RuntimeMatchTimeout,
            out regex,
            out compiledReplace,
            out _,
            out _,
            out _,
            out error);
    }

    internal static bool TryCompileTemplateCore(
        string template,
        string translation,
        TimeSpan timeout,
        out Regex? regex,
        out string compiledReplace,
        out PatternFeatures features,
        out TemplateReplaceSegment[]? templateSegments,
        out string[] nonNumericGroupNames,
        out string? error)
    {
        regex = null;
        compiledReplace = string.Empty;
        features = PatternFeatures.Empty;
        templateSegments = null;
        nonNumericGroupNames = Array.Empty<string>();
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
        List<string>? nonNumericNames = null;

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
                (nonNumericNames ??= new List<string>(matches.Count)).Add("p" + slotIndex);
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
                timeout);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        var rawTranslation = translation ?? string.Empty;
        var escapedTranslation = rawTranslation.Replace("$", "$$", StringComparison.Ordinal);
        compiledReplace = TemplatePlaceholderRegex.Replace(
            escapedTranslation,
            static m => "${p" + m.Groups[1].Value + "}");

        if (hasNonNumericSlot && !string.IsNullOrEmpty(rawTranslation))
        {
            templateSegments = BuildTemplateReplaceSegments(rawTranslation, slotIsNumericMap);
        }

        if (nonNumericNames is { Count: > 0 })
        {
            nonNumericGroupNames = nonNumericNames.ToArray();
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

    internal static PatternRuleIndex CompileRuntimeIndex(
        string internalName,
        IReadOnlyList<PatternTranslationEntry>? patterns,
        bool translatedOnly,
        Action<string>? logWarning,
        out bool hasUntranslatedPatterns)
    {
        hasUntranslatedPatterns = false;
        if (patterns is null || patterns.Count == 0)
        {
            return PatternRuleIndex.Empty;
        }

        var orderedEntries = new List<(PatternTranslationEntry Entry, int PriorityTier, int LiteralLength, bool IsTemplate, string Key)>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null)
            {
                continue;
            }

            if (!entry.HasTranslation)
            {
                hasUntranslatedPatterns = true;
                if (translatedOnly)
                {
                    continue;
                }
            }

            orderedEntries.Add((
                entry,
                entry.PriorityTier,
                ComputeStaticLiteralLength(entry),
                entry.IsTemplate,
                entry.EffectiveKey));
        }

        if (orderedEntries.Count == 0)
        {
            return PatternRuleIndex.Empty;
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
        for (var i = 0; i < orderedEntries.Count; i++)
        {
            var entry = orderedEntries[i].Entry;
            if (TryCompileSingleRule(entry, RuntimeMatchTimeout, out var rule, out var error) && rule is not null)
            {
                compiled.Add(rule);
            }
            else if (!string.IsNullOrEmpty(error))
            {
                if (entry.IsTemplate)
                {
                    logWarning?.Invoke($"[MogDub] 插件 {internalName} 模板规则编译失败，已跳过（template=\"{entry.Template}\"）：{error}");
                }
                else
                {
                    logWarning?.Invoke($"[MogDub] 插件 {internalName} 正则规则无效，已跳过（pattern=\"{entry.Pattern}\"）：{error}");
                }
            }
        }

        return PatternRuleIndex.Create(compiled);
    }

    internal static PatternRuleIndex CompileMaintenanceIndex(
        IReadOnlyList<PatternTranslationEntry>? patterns,
        bool translatedOnly,
        bool templatesOnly = false,
        bool rawRegexOnly = false,
        bool numericTemplatesOnly = false)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return PatternRuleIndex.Empty;
        }

        var compiled = new List<CompiledPatternRule>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null)
            {
                continue;
            }

            if (translatedOnly && !entry.HasTranslation)
            {
                continue;
            }

            if (templatesOnly && !entry.IsTemplate)
            {
                continue;
            }

            if (rawRegexOnly && entry.IsTemplate)
            {
                continue;
            }

            if (numericTemplatesOnly && (!entry.IsTemplate || !IsNumericOnlyTemplate(entry.Template)))
            {
                continue;
            }

            if (TryCompileSingleRule(entry, MaintenanceMatchTimeout, out var rule, out _) && rule is not null)
            {
                compiled.Add(rule);
            }
        }

        return PatternRuleIndex.Create(compiled);
    }

    internal static PatternRuleIndex CompileStaticCoverageIndex(IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return PatternRuleIndex.Empty;
        }

        var compiled = new List<CompiledPatternRule>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null || !entry.IsTemplate || string.IsNullOrWhiteSpace(entry.Template))
            {
                continue;
            }

            var isNumericOnly = IsNumericOnlyTemplate(entry.Template);
            if (!isNumericOnly && !entry.HasTranslation)
            {
                continue;
            }

            if (TryCompileSingleRule(entry, MaintenanceMatchTimeout, out var rule, out _) && rule is not null)
            {
                compiled.Add(rule);
            }
        }

        return PatternRuleIndex.Create(compiled);
    }

    internal static bool TryCompileSingleRule(
        PatternTranslationEntry entry,
        TimeSpan timeout,
        out CompiledPatternRule? rule,
        out string? error)
    {
        rule = null;
        error = null;

        if (entry.IsTemplate)
        {
            if (TryCompileTemplateCore(
                    entry.Template!,
                    entry.Translation ?? string.Empty,
                    timeout,
                    out var templateRegex,
                    out var templateReplace,
                    out var templateFeatures,
                    out var templateSegments,
                    out var nonNumericGroupNames,
                    out error) &&
                templateRegex is not null)
            {
                rule = new CompiledPatternRule(
                    entry.Template!,
                    templateRegex,
                    templateReplace,
                    in templateFeatures,
                    templateSegments,
                    nonNumericGroupNames);
                return true;
            }

            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.Pattern))
        {
            return false;
        }

        try
        {
            var regex = new Regex(entry.Pattern, RegexOptions.CultureInvariant, timeout);
            var features = ExtractHandwrittenRegexFeatures(entry.Pattern);
            rule = new CompiledPatternRule(entry.Pattern, regex, entry.Replace ?? string.Empty, in features);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static bool PatternMatchesAnySample(PatternTranslationEntry pattern, IReadOnlyList<string> samples)
    {
        if (samples.Count == 0 || !TryCompileSingleRule(pattern, MaintenanceMatchTimeout, out var rule, out _) || rule is null)
        {
            return false;
        }

        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (string.IsNullOrEmpty(sample) || !rule.MatchesPrefilter(sample.AsSpan()))
            {
                continue;
            }

            try
            {
                if (rule.Regex.IsMatch(sample))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Keep pattern conservatively on timeout
                return true;
            }
        }

        return false;
    }

    internal static bool IsTemplateCoveredByTranslatedPatterns(string template, PatternRuleIndex translatedRegexIndex)
    {
        if (translatedRegexIndex.Count == 0 ||
            !TryBuildTemplateProbes(template, out var numericProbe, out var wordProbe))
        {
            return false;
        }

        return translatedRegexIndex.MatchesBothWithSameRule(numericProbe, wordProbe);
    }

    internal static bool IsRegexPatternRedundantUnderTemplates(
        PatternTranslationEntry? regexEntry,
        PatternRuleIndex translatedTemplatesIndex)
    {
        if (regexEntry is null ||
            regexEntry.IsTemplate ||
            string.IsNullOrWhiteSpace(regexEntry.Pattern) ||
            translatedTemplatesIndex.Count == 0)
        {
            return false;
        }

        Regex patternRegex;
        try
        {
            patternRegex = new Regex(
                regexEntry.Pattern,
                RegexOptions.CultureInvariant,
                MaintenanceMatchTimeout);
        }
        catch
        {
            return false;
        }

        if (!TryBuildProbesForRegexPattern(patternRegex, regexEntry.Pattern, out var numericProbe, out var wordProbe))
        {
            return false;
        }

        return translatedTemplatesIndex.IsRegexEntryRedundant(patternRegex, regexEntry, numericProbe, wordProbe);
    }

    internal static string FormatTemplateWithSlotLookup(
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

    internal static PatternFeatures ExtractHandwrittenRegexFeatures(string pattern)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EndsWithAllowingTrailingNewline(ReadOnlySpan<char> text, ReadOnlySpan<char> suffix)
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
    internal static bool EndsWithNumberCharAllowingTrailingNewline(ReadOnlySpan<char> text)
    {
        var last = text[^1];
        if (char.IsDigit(last))
        {
            return true;
        }

        return last == '\n' && text.Length >= 2 && char.IsDigit(text[^2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool StartsWithNumberChar(ReadOnlySpan<char> text)
    {
        var first = text[0];
        return char.IsDigit(first) || (first == '-' && text.Length >= 2 && char.IsDigit(text[1]));
    }
}
