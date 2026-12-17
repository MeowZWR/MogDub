using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using MogDub.Models;

namespace MogDub.Core;

public sealed class TextRecorder
{
    private const long PlayerNameScanIntervalTicks = TimeSpan.TicksPerMillisecond * 1500;
    private const int MaxDynamicSkeletonsPerPlugin = 4096;
    private const int DynamicCollapseThreshold = 3;
    private const int MaxDynamicTokensPerText = 12;
    private const int MaxDynamicTextLength = 512;
    private const int MaxDynamicTemplateSlots = 6;

    private readonly record struct CapturedPatternRecord(string Kind, bool IsTemplate);

    private readonly record struct DynamicToken(int Start, int Length, bool IsHex, int PrefixLength);

    private sealed class DynamicSkeletonState
    {
        public readonly object SyncRoot = new();
        public volatile bool Collapsed;
        public List<string>? Samples;
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> capturedByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CapturedPatternRecord>> capturedPatternsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DynamicSkeletonState>> dynamicSkeletonsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, string> pluginVersions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IObjectTable? objectTable;
    private string[] cachedPlayerNames = Array.Empty<string>();
    private long lastPlayerScanUtcTicks;

    public TextRecorder(IObjectTable? objectTable = null)
    {
        this.objectTable = objectTable;
    }

    public static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (IsCjkChar(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCjkChar(char ch)
        => ch is (>= '\u4E00' and <= '\u9FFF') or
                 (>= '\u3400' and <= '\u4DBF') or
                 (>= '\uF900' and <= '\uFAFF');

    public static bool IsValidEntryKey(string key, string kind)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (key.Contains("##", StringComparison.Ordinal))
        {
            return false;
        }

        if (ContainsCjk(key))
        {
            return false;
        }

        return !ImGuiIdHelper.IsNoiseForRecording(key);
    }

    public void UpdatePlayerNameCache(bool isRecordingActive)
    {
        if (!isRecordingActive || this.objectTable is null)
        {
            if (this.cachedPlayerNames.Length != 0)
            {
                this.cachedPlayerNames = Array.Empty<string>();
            }

            this.lastPlayerScanUtcTicks = 0;
            return;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (this.lastPlayerScanUtcTicks != 0 && nowTicks - this.lastPlayerScanUtcTicks < PlayerNameScanIntervalTicks)
        {
            return;
        }

        this.lastPlayerScanUtcTicks = nowTicks;

        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer != null)
            {
                var localName = localPlayer.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(localName))
                {
                    names.Add(localName);
                }
            }

            var count = this.objectTable.Length;
            for (var i = 0; i < count; i++)
            {
                var obj = this.objectTable[i];
                if (obj is IPlayerCharacter player)
                {
                    var name = player.Name.TextValue;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        names.Add(name);
                    }
                }
            }

            if (names.Count == 0)
            {
                this.cachedPlayerNames = Array.Empty<string>();
                return;
            }

            // Sort longer names first so full names replace before partial substrings
            var snapshot = names
                .OrderByDescending(static n => n.Length)
                .ThenBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            this.cachedPlayerNames = snapshot;
        }
        catch
        {
            // Keep existing snapshot on transient object table access failure
        }
    }

    public static bool TryAnonymizeToPattern(
        string visibleText,
        IReadOnlyList<string>? cachedPlayerNames,
        out string pattern)
    {
        pattern = string.Empty;
        if (string.IsNullOrWhiteSpace(visibleText))
        {
            return false;
        }

        var len = visibleText.Length;
        var mask = new bool[len];
        var hasDynamicSegment = false;

        // 1. Mark cached player names
        if (cachedPlayerNames != null)
        {
            for (var n = 0; n < cachedPlayerNames.Count; n++)
            {
                var playerName = cachedPlayerNames[n];
                if (string.IsNullOrWhiteSpace(playerName) || playerName.Length < 2)
                {
                    continue;
                }

                var searchStart = 0;
                while (searchStart <= len - playerName.Length)
                {
                    var found = visibleText.IndexOf(playerName, searchStart, StringComparison.Ordinal);
                    if (found < 0)
                    {
                        break;
                    }

                    for (var k = found; k < found + playerName.Length; k++)
                    {
                        mask[k] = true;
                    }

                    hasDynamicSegment = true;
                    searchStart = found + playerName.Length;
                }
            }
        }

        // 2. Mark CJK ideograph runs (and bridge adjacent CJK runs separated only by CJK middle dot / space)
        var i = 0;
        while (i < len)
        {
            if (!IsCjkChar(visibleText[i]))
            {
                i++;
                continue;
            }

            var runStart = i;
            var runEnd = i + 1;
            while (runEnd < len)
            {
                if (IsCjkChar(visibleText[runEnd]))
                {
                    runEnd++;
                    continue;
                }

                // Bridge single separator like '·' or '-' or ' ' if immediately followed by another CJK ideograph
                if ((visibleText[runEnd] is '·' or '•' or '・' or '-') &&
                    runEnd + 1 < len &&
                    IsCjkChar(visibleText[runEnd + 1]))
                {
                    runEnd += 2;
                    continue;
                }

                break;
            }

            for (var k = runStart; k < runEnd; k++)
            {
                mask[k] = true;
            }

            hasDynamicSegment = true;
            i = runEnd;
        }

        if (!hasDynamicSegment)
        {
            return false;
        }

        // Verify remaining static context has at least 3 ASCII letters ([A-Za-z])
        var staticAsciiLetters = 0;
        for (var k = 0; k < len; k++)
        {
            if (!mask[k] && visibleText[k] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                staticAsciiLetters++;
            }
        }

        if (staticAsciiLetters < 3)
        {
            return false;
        }

        // Build ^...$ pattern with (.+) for masked segments and Regex.Escape for static parts
        var sb = new StringBuilder(len + 16);
        sb.Append('^');

        var pos = 0;
        var captureCount = 0;
        while (pos < len)
        {
            if (mask[pos])
            {
                while (pos < len && mask[pos])
                {
                    pos++;
                }

                sb.Append("(.+)");
                captureCount++;
            }
            else
            {
                var staticStart = pos;
                while (pos < len && !mask[pos])
                {
                    pos++;
                }

                var staticSlice = visibleText[staticStart..pos];
                sb.Append(Regex.Escape(staticSlice));
            }
        }

        sb.Append('$');

        if (captureCount == 0)
        {
            return false;
        }

        var candidate = sb.ToString();
        if (string.Equals(candidate, "^(.+)$", StringComparison.Ordinal))
        {
            return false;
        }

        pattern = candidate;
        return true;
    }

    private static bool ContainsAnyCachedPlayerName(string text, string[] playerNames)
    {
        if (playerNames.Length == 0 || string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < playerNames.Length; i++)
        {
            var name = playerNames[i];
            if (!string.IsNullOrEmpty(name) && text.Contains(name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public void RecordUtf8(
        string internalName,
        string pluginVersion,
        ReadOnlySpan<byte> rawUtf8,
        string kind,
        bool stripImGuiId,
        TranslationSnapshot? snapshot = null)
    {
        if (string.IsNullOrWhiteSpace(internalName) || rawUtf8.IsEmpty)
        {
            return;
        }

        if (stripImGuiId && ImGuiIdHelper.StartsWithDoubleHashUtf8(rawUtf8))
        {
            return;
        }

        if (GlyphGuard.ContainsPrivateUseIconUtf8(rawUtf8))
        {
            return;
        }

        ReadOnlySpan<byte> visibleUtf8;
        if (stripImGuiId)
        {
            var doubleHashIdx = ImGuiIdHelper.FindDoubleHashUtf8(rawUtf8);
            if (doubleHashIdx == 0)
            {
                return;
            }

            visibleUtf8 = doubleHashIdx > 0 ? rawUtf8[..doubleHashIdx] : rawUtf8;
        }
        else
        {
            visibleUtf8 = rawUtf8;
        }

        if (visibleUtf8.IsEmpty)
        {
            return;
        }

        var visibleText = Encoding.UTF8.GetString(visibleUtf8);
        this.RecordVisibleText(internalName, pluginVersion, visibleText, kind, snapshot);
    }

    public void RecordPlainText(string pluginName, string text, string kind)
    {
        this.RecordPlainText(pluginName, text, kind, snapshot: null);
    }

    internal void RecordPlainText(string pluginName, string text, string kind, TranslationSnapshot? snapshot)
    {
        if (string.IsNullOrWhiteSpace(pluginName) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (ContainsPrivateUseIcon(text))
        {
            return;
        }

        this.RecordVisibleText(pluginName, string.Empty, text, kind, snapshot);
    }

    private static bool ContainsPrivateUseIcon(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is >= '\uE000' and <= '\uF8FF')
            {
                return true;
            }
        }

        return false;
    }

    private void RecordVisibleText(
        string internalName,
        string pluginVersion,
        string visibleText,
        string kind,
        TranslationSnapshot? snapshot)
    {
        if (string.IsNullOrWhiteSpace(visibleText) || visibleText.Contains("##", StringComparison.Ordinal))
        {
            return;
        }

        if (snapshot != null &&
            (snapshot.MatchesAnyPattern(visibleText) || snapshot.IsKnownTranslationValue(visibleText)))
        {
            return;
        }

        var playerSnapshot = this.cachedPlayerNames;
        var hasCjk = ContainsCjk(visibleText);
        var hasPlayerName = ContainsAnyCachedPlayerName(visibleText, playerSnapshot);

        if (hasCjk || hasPlayerName)
        {
            if (TryAnonymizeToPattern(visibleText, playerSnapshot, out var pattern))
            {
                if (!string.IsNullOrWhiteSpace(pluginVersion))
                {
                    this.pluginVersions[internalName] = pluginVersion;
                }

                var patterns = this.capturedPatternsByPlugin.GetOrAdd(
                    internalName,
                    static _ => new ConcurrentDictionary<string, CapturedPatternRecord>(StringComparer.Ordinal));

                patterns.TryAdd(pattern, new CapturedPatternRecord(kind ?? string.Empty, IsTemplate: false));
            }

            return;
        }

        if (!IsValidEntryKey(visibleText, kind))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(pluginVersion))
        {
            this.pluginVersions[internalName] = pluginVersion;
        }

        // Fast-path: if already recorded as a static entry, no need to re-evaluate dynamic skeleton
        var entries = this.capturedByPlugin.GetOrAdd(
            internalName,
            static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));

        if (entries.ContainsKey(visibleText))
        {
            return;
        }

        // Dynamic numeric/hex counter auto-folding: collapse >= 3 distinct variants into a single template/pattern
        if (this.TryHandleDynamicNumericFolding(internalName, visibleText, kind ?? string.Empty, entries))
        {
            return;
        }

        entries.TryAdd(visibleText, kind ?? string.Empty);
    }

    private bool TryHandleDynamicNumericFolding(
        string internalName,
        string visibleText,
        string kind,
        ConcurrentDictionary<string, string> entries)
    {
        if (visibleText.Length > MaxDynamicTextLength || !ContainsNumericOrHexCandidate(visibleText))
        {
            return false;
        }

        if (!TryBuildDynamicSkeleton(visibleText, out var skeletonKey, out var tokens))
        {
            return false;
        }

        var skeletonMap = this.dynamicSkeletonsByPlugin.GetOrAdd(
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

        List<string>? samplesToCollapse = null;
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

        // Remove previously recorded static samples belonging to this skeleton
        for (var i = 0; i < samplesToCollapse.Count - 1; i++)
        {
            entries.TryRemove(samplesToCollapse[i], out _);
        }

        if (TryBuildUpgradedRule(samplesToCollapse, tokens.Count, out var ruleKey, out var isTemplate))
        {
            var patterns = this.capturedPatternsByPlugin.GetOrAdd(
                internalName,
                static _ => new ConcurrentDictionary<string, CapturedPatternRecord>(StringComparer.Ordinal));

            patterns.TryAdd(ruleKey, new CapturedPatternRecord(kind, isTemplate));
        }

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
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                staticAsciiLetters++;
            }

            sb.Append(ch);
            i++;
        }

        if (tokens.Count == 0 || staticAsciiLetters < 3)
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
                // Treat +7B4590 or +004A10 as hex offset; pure decimal like +12345 falls through or is handled as hex/signed
                if (hasHexLetter || (pos > 0 && !char.IsWhiteSpace(text[pos - 1]) && text[pos - 1] is not ('(' or '[' or ':' or '=' or ',')))
                {
                    token = new DynamicToken(pos, end - pos, IsHex: true, PrefixLength: 1);
                    return true;
                }
            }
        }

        // 3. Signed or unsigned integer / decimal: [+-]?\d+(?:[.,]\d+)*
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
            var allNumCompatible = !baseTok.IsHex && IsTemplateNumCompatible(baseSlice);

            for (var s = 1; s < samples.Count; s++)
            {
                var otherTok = sampleTokens[s][t];
                var otherSlice = samples[s].AsSpan(otherTok.Start + otherTok.PrefixLength, otherTok.Length - otherTok.PrefixLength);
                if (!baseSlice.SequenceEqual(otherSlice))
                {
                    varied = true;
                }

                if (allNumCompatible && (otherTok.IsHex || !IsTemplateNumCompatible(otherSlice)))
                {
                    allNumCompatible = false;
                }
            }

            // Placeholderize tokens that actually varied across samples OR are hex addresses/offsets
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

        // Prefer MogDub Template ({0:num} / {0}) when slot count & static content are template-safe
        var canUseTemplate = dynamicSlotCount <= MaxDynamicTemplateSlots &&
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
                    TranslationSnapshot.TryCompileTemplate(candidateTemplate, string.Empty, out _, out _, out _))
                {
                    ruleKey = candidateTemplate;
                    isTemplate = true;
                    return true;
                }
            }
        }

        // Fallback: build anchored ^...$ regex pattern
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

    private static bool IsTemplateNumCompatible(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        var i = 0;
        if (span[0] == '-')
        {
            i = 1;
            if (i >= span.Length)
            {
                return false;
            }
        }

        var digitsBefore = 0;
        while (i < span.Length && span[i] is >= '0' and <= '9')
        {
            digitsBefore++;
            i++;
        }

        if (digitsBefore == 0)
        {
            return false;
        }

        if (i == span.Length)
        {
            return true;
        }

        if (span[i] is not ('.' or ','))
        {
            return false;
        }

        i++;
        var digitsAfter = 0;
        while (i < span.Length && span[i] is >= '0' and <= '9')
        {
            digitsAfter++;
            i++;
        }

        return digitsAfter > 0 && i == span.Length;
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

    public IReadOnlyList<string> GetRecordedPlugins()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in this.capturedByPlugin)
        {
            if (!kv.Value.IsEmpty)
            {
                names.Add(kv.Key);
            }
        }

        foreach (var kv in this.capturedPatternsByPlugin)
        {
            if (!kv.Value.IsEmpty)
            {
                names.Add(kv.Key);
            }
        }

        return names
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public int GetEntryCount(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return 0;
        }

        var entryCount = this.capturedByPlugin.TryGetValue(internalName, out var entries) ? entries.Count : 0;
        var patternCount = this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) ? patterns.Count : 0;
        return entryCount + patternCount;
    }

    public int GetTotalEntryCount()
    {
        var total = 0;
        foreach (var entries in this.capturedByPlugin.Values)
        {
            total += entries.Count;
        }

        foreach (var patterns in this.capturedPatternsByPlugin.Values)
        {
            total += patterns.Count;
        }

        return total;
    }

    public IReadOnlyDictionary<string, string> GetCapturedEntries(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            !this.capturedByPlugin.TryGetValue(internalName, out var entries))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return new Dictionary<string, string>(entries, StringComparer.Ordinal);
    }

    public IReadOnlyList<PatternTranslationEntry> GetCapturedPatterns(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            !this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) ||
            patterns.IsEmpty)
        {
            return Array.Empty<PatternTranslationEntry>();
        }

        return patterns
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => kv.Value.IsTemplate
                ? new PatternTranslationEntry
                {
                    Kind = kv.Value.Kind,
                    Template = kv.Key,
                    Translation = string.Empty,
                }
                : new PatternTranslationEntry
                {
                    Kind = kv.Value.Kind,
                    Pattern = kv.Key,
                    Replace = string.Empty,
                })
            .ToList();
    }

    public void ClearPlugin(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        this.capturedByPlugin.TryRemove(internalName, out _);
        this.capturedPatternsByPlugin.TryRemove(internalName, out _);
        this.dynamicSkeletonsByPlugin.TryRemove(internalName, out _);
        this.pluginVersions.TryRemove(internalName, out _);
    }

    public void ClearAll()
    {
        this.capturedByPlugin.Clear();
        this.capturedPatternsByPlugin.Clear();
        this.dynamicSkeletonsByPlugin.Clear();
        this.pluginVersions.Clear();
    }

    public int GetNewUntranslatedCount(string internalName, TranslationRepository repository)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return 0;
        }

        var hasEntries = this.capturedByPlugin.TryGetValue(internalName, out var entries) && !entries.IsEmpty;
        var hasPatterns = this.capturedPatternsByPlugin.TryGetValue(internalName, out var patterns) && !patterns.IsEmpty;
        if (!hasEntries && !hasPatterns)
        {
            return 0;
        }

        var snapshot = repository.GetSnapshot(internalName);
        var count = 0;

        if (hasEntries && entries != null)
        {
            if (snapshot is null)
            {
                count += entries.Count;
            }
            else
            {
                foreach (var key in entries.Keys)
                {
                    if (!snapshot.ContainsKey(key) && !snapshot.MatchesAnyPattern(key))
                    {
                        count++;
                    }
                }
            }
        }

        if (hasPatterns && patterns != null)
        {
            count += patterns.Count;
        }

        return count;
    }

    public void RemoveEntries(string internalName, IEnumerable<string> keys)
    {
        if (string.IsNullOrWhiteSpace(internalName) || keys is null)
        {
            return;
        }

        if (!this.capturedByPlugin.TryGetValue(internalName, out var entries))
        {
            return;
        }

        foreach (var key in keys)
        {
            if (!string.IsNullOrEmpty(key))
            {
                entries.TryRemove(key, out _);
            }
        }

        if (entries.IsEmpty)
        {
            this.capturedByPlugin.TryRemove(internalName, out _);
        }
    }

    public string GetPluginVersion(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return string.Empty;
        }

        return this.pluginVersions.TryGetValue(internalName, out var ver) ? ver : string.Empty;
    }

    public string ExportPluginToUserOverride(string internalName, TranslationRepository repository)
    {
        var entries = this.GetCapturedEntries(internalName);
        var patterns = this.GetCapturedPatterns(internalName);
        var version = this.pluginVersions.TryGetValue(internalName, out var ver) ? ver : string.Empty;
        return repository.ExportIncrementalToUserOverride(internalName, version, entries, patterns);
    }
}
