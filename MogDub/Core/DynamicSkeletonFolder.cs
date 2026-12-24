using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace MogDub.Core;

internal sealed class DynamicSkeletonFolder
{
    private const int MaxDynamicSkeletonsPerPlugin = 4096;
    private const int DynamicCollapseThreshold = 3;
    private const int MaxDynamicTokensPerText = 12;
    private const int MaxDynamicTextLength = 512;

    private readonly record struct DynamicToken(int Start, int Length, bool IsHex, int PrefixLength);

    private sealed class DynamicSkeletonState
    {
        public readonly object SyncRoot = new();
        public volatile bool Collapsed;
        public List<string>? Samples;
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DynamicSkeletonState>> skeletonsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    public void ClearPlugin(string internalName)
        => this.skeletonsByPlugin.TryRemove(internalName, out _);

    public void ClearAll()
        => this.skeletonsByPlugin.Clear();

    public bool TryFold(
        string internalName,
        string visibleText,
        out List<string>? collapsedSamplesToRemove,
        out string upgradedRuleKey,
        out bool upgradedIsTemplate)
    {
        collapsedSamplesToRemove = null;
        upgradedRuleKey = string.Empty;
        upgradedIsTemplate = false;

        if (visibleText.Length > MaxDynamicTextLength || !ContainsNumericOrHexCandidate(visibleText))
        {
            return false;
        }

        if (!TryBuildDynamicSkeleton(visibleText, out var skeletonKey, out var tokens))
        {
            return false;
        }

        var skeletonMap = this.skeletonsByPlugin.GetOrAdd(
            internalName,
            static _ => new ConcurrentDictionary<string, DynamicSkeletonState>(StringComparer.Ordinal));

        if (skeletonMap.TryGetValue(skeletonKey, out var existingState))
        {
            if (existingState.Collapsed)
            {
                return true;
            }
        }
        else
        {
            if (skeletonMap.Count >= MaxDynamicSkeletonsPerPlugin)
            {
                return false;
            }

            existingState = skeletonMap.GetOrAdd(skeletonKey, static _ => new DynamicSkeletonState());
            if (existingState.Collapsed)
            {
                return true;
            }
        }

        List<string>? samplesToCollapse;
        lock (existingState.SyncRoot)
        {
            if (existingState.Collapsed)
            {
                return true;
            }

            existingState.Samples ??= new List<string>(DynamicCollapseThreshold);
            for (var i = 0; i < existingState.Samples.Count; i++)
            {
                if (string.Equals(existingState.Samples[i], visibleText, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (existingState.Samples.Count + 1 < DynamicCollapseThreshold)
            {
                existingState.Samples.Add(visibleText);
                return false;
            }

            samplesToCollapse = new List<string>(existingState.Samples.Count + 1);
            samplesToCollapse.AddRange(existingState.Samples);
            samplesToCollapse.Add(visibleText);
            existingState.Samples = null;
            existingState.Collapsed = true;
        }

        collapsedSamplesToRemove = samplesToCollapse;
        _ = TryBuildUpgradedRule(samplesToCollapse, tokens.Count, out upgradedRuleKey, out upgradedIsTemplate);
        return true;
    }

    private static bool ContainsNumericOrHexCandidate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is >= '0' and <= '9')
            {
                return true;
            }

            if (ch == '+' && i + 4 < text.Length && IsHexDigit(text[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryBuildDynamicSkeleton(
        string text,
        out string skeletonKey,
        out List<DynamicToken> tokens)
    {
        skeletonKey = string.Empty;
        tokens = new List<DynamicToken>(4);

        var len = text.Length;
        var sb = new StringBuilder(len + 8);
        var staticAsciiLetters = 0;
        var i = 0;

        while (i < len)
        {
            if (TryReadDynamicToken(text, i, out var token))
            {
                tokens.Add(token);
                if (tokens.Count > MaxDynamicTokensPerText)
                {
                    return false;
                }

                if (token.PrefixLength > 0)
                {
                    sb.Append(text, token.Start, token.PrefixLength);
                }

                sb.Append(token.IsHex ? "\u001FX" : "\u001F#");
                i = token.Start + token.Length;
                continue;
            }

            var ch = text[i];
            if (TranslationTextPolicy.IsAsciiLetter(ch))
            {
                staticAsciiLetters++;
            }

            sb.Append(ch);
            i++;
        }

        if (tokens.Count == 0 || staticAsciiLetters < TranslationTextPolicy.MinTemplateStaticAsciiLetters)
        {
            return false;
        }

        skeletonKey = sb.ToString();
        return true;
    }

    private static bool TryReadDynamicToken(string text, int pos, out DynamicToken token)
    {
        token = default;
        var len = text.Length;
        var ch = text[pos];

        // 1. Hex with 0x / 0X prefix: 0x[0-9A-Fa-f]{4,}
        if (ch == '0' &&
            pos + 5 < len &&
            (text[pos + 1] == 'x' || text[pos + 1] == 'X') &&
            !IsWordCharBefore(text, pos))
        {
            var end = pos + 2;
            while (end < len && IsHexDigit(text[end]))
            {
                end++;
            }

            if (end - (pos + 2) >= 4 && !IsIdentifierContinuation(text, end))
            {
                token = new DynamicToken(pos, end - pos, IsHex: true, PrefixLength: 2);
                return true;
            }
        }

        // 2. Hex offset with + prefix: +[0-9A-Fa-f]{4,}
        if (ch == '+' && pos + 4 < len)
        {
            var end = pos + 1;
            var hasHexLetter = false;
            while (end < len && IsHexDigit(text[end]))
            {
                if (text[end] is (>= 'A' and <= 'F') or (>= 'a' and <= 'f'))
                {
                    hasHexLetter = true;
                }

                end++;
            }

            if (end - (pos + 1) >= 4 && !IsIdentifierContinuation(text, end))
            {
                if (hasHexLetter || (pos > 0 && !char.IsWhiteSpace(text[pos - 1]) && text[pos - 1] is not ('(' or '[' or ':' or '=' or ',')))
                {
                    token = new DynamicToken(pos, end - pos, IsHex: true, PrefixLength: 1);
                    return true;
                }
            }
        }

        // 3. Signed or unsigned integer / decimal
        var numStart = pos;
        var hasSign = false;
        if ((ch == '-' || ch == '+') &&
            pos + 1 < len &&
            text[pos + 1] is >= '0' and <= '9' &&
            CanPrecedeSignedNumber(text, pos))
        {
            hasSign = true;
            numStart = pos + 1;
        }
        else if (ch is not (>= '0' and <= '9') || IsWordCharBefore(text, pos))
        {
            return false;
        }

        var numEnd = numStart;
        while (numEnd < len && text[numEnd] is >= '0' and <= '9')
        {
            numEnd++;
        }

        while (numEnd + 1 < len &&
               (text[numEnd] == '.' || text[numEnd] == ',') &&
               text[numEnd + 1] is >= '0' and <= '9')
        {
            numEnd++;
            while (numEnd < len && text[numEnd] is >= '0' and <= '9')
            {
                numEnd++;
            }
        }

        token = new DynamicToken(pos, numEnd - pos, IsHex: false, PrefixLength: 0);
        return numEnd > (hasSign ? pos + 1 : pos);
    }

    private static bool TryBuildUpgradedRule(
        List<string> samples,
        int expectedTokenCount,
        out string ruleKey,
        out bool isTemplate)
    {
        ruleKey = string.Empty;
        isTemplate = false;

        if (samples.Count == 0 || expectedTokenCount == 0)
        {
            return false;
        }

        var sampleTokens = new List<List<DynamicToken>>(samples.Count);
        for (var s = 0; s < samples.Count; s++)
        {
            if (!TryBuildDynamicSkeleton(samples[s], out _, out var tList) || tList.Count != expectedTokenCount)
            {
                return false;
            }

            sampleTokens.Add(tList);
        }

        var baseSample = samples[0];
        var baseTokens = sampleTokens[0];
        var dynamicMask = new bool[expectedTokenCount];
        var numericSlotMask = new bool[expectedTokenCount];
        var dynamicSlotCount = 0;

        for (var t = 0; t < expectedTokenCount; t++)
        {
            var baseTok = baseTokens[t];
            var baseSlice = baseSample.AsSpan(baseTok.Start + baseTok.PrefixLength, baseTok.Length - baseTok.PrefixLength);
            var varied = false;
            var allNumCompatible = !baseTok.IsHex && TextGeneralizer.IsTemplateNumCompatible(baseSlice);

            for (var s = 1; s < samples.Count; s++)
            {
                var otherTok = sampleTokens[s][t];
                var otherSlice = samples[s].AsSpan(otherTok.Start + otherTok.PrefixLength, otherTok.Length - otherTok.PrefixLength);
                if (!baseSlice.SequenceEqual(otherSlice))
                {
                    varied = true;
                }

                if (allNumCompatible && (otherTok.IsHex || !TextGeneralizer.IsTemplateNumCompatible(otherSlice)))
                {
                    allNumCompatible = false;
                }
            }

            if (varied || baseTok.IsHex)
            {
                dynamicMask[t] = true;
                numericSlotMask[t] = allNumCompatible;
                dynamicSlotCount++;
            }
        }

        if (dynamicSlotCount == 0)
        {
            return false;
        }

        var canUseTemplate = dynamicSlotCount <= TranslationTextPolicy.MaxTemplateSlots &&
                             !baseSample.Contains('{') &&
                             !baseSample.Contains('}');

        if (canUseTemplate)
        {
            var sb = new StringBuilder(baseSample.Length + 16);
            var cursor = 0;
            var slotIdx = 0;
            var lastWasSlot = false;
            var hasAdjacentSlots = false;

            for (var t = 0; t < expectedTokenCount; t++)
            {
                var tok = baseTokens[t];
                var staticEnd = dynamicMask[t] ? tok.Start + tok.PrefixLength : tok.Start + tok.Length;
                if (staticEnd > cursor)
                {
                    sb.Append(baseSample, cursor, staticEnd - cursor);
                    lastWasSlot = false;
                }

                if (dynamicMask[t])
                {
                    if (lastWasSlot)
                    {
                        hasAdjacentSlots = true;
                        break;
                    }

                    sb.Append('{');
                    sb.Append(slotIdx);
                    if (numericSlotMask[t])
                    {
                        sb.Append(":num");
                    }

                    sb.Append('}');
                    slotIdx++;
                    lastWasSlot = true;
                }

                cursor = tok.Start + tok.Length;
            }

            if (!hasAdjacentSlots)
            {
                if (cursor < baseSample.Length)
                {
                    sb.Append(baseSample, cursor, baseSample.Length - cursor);
                }

                var candidateTemplate = sb.ToString();
                if (!string.IsNullOrWhiteSpace(candidateTemplate) &&
                    !candidateTemplate.Contains("##", StringComparison.Ordinal) &&
                    PatternRuleEngine.TryCompileTemplate(candidateTemplate, string.Empty, out _, out _, out _))
                {
                    ruleKey = candidateTemplate;
                    isTemplate = true;
                    return true;
                }
            }
        }

        var patSb = new StringBuilder(baseSample.Length * 2 + 16);
        patSb.Append('^');
        var patCursor = 0;
        for (var t = 0; t < expectedTokenCount; t++)
        {
            var tok = baseTokens[t];
            var staticEnd = dynamicMask[t] ? tok.Start + tok.PrefixLength : tok.Start + tok.Length;
            if (staticEnd > patCursor)
            {
                patSb.Append(Regex.Escape(baseSample[patCursor..staticEnd]));
            }

            if (dynamicMask[t])
            {
                patSb.Append(tok.IsHex
                    ? "([0-9A-Fa-f]+)"
                    : numericSlotMask[t]
                        ? @"(-?\d+(?:[.,]\d+)?)"
                        : "(.+?)");
            }

            patCursor = tok.Start + tok.Length;
        }

        if (patCursor < baseSample.Length)
        {
            patSb.Append(Regex.Escape(baseSample[patCursor..]));
        }

        patSb.Append('$');
        var candidatePattern = patSb.ToString();
        if (string.Equals(candidatePattern, "^(.+?)$", StringComparison.Ordinal))
        {
            return false;
        }

        ruleKey = candidatePattern;
        isTemplate = false;
        return true;
    }

    private static bool IsHexDigit(char ch)
        => ch is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');

    private static bool IsWordCharBefore(string text, int pos)
        => pos > 0 && text[pos - 1] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool IsIdentifierContinuation(string text, int pos)
        => pos < text.Length && text[pos] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';

    private static bool CanPrecedeSignedNumber(string text, int pos)
        => pos == 0 ||
           char.IsWhiteSpace(text[pos - 1]) ||
           text[pos - 1] is '(' or '[' or ':' or '=' or ',' or '/' or '|';
}
