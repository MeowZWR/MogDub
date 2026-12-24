using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace MogDub.Core;

internal static class TextGeneralizer
{
    private static readonly Regex DateTimeRegex = new(
        @"\b\d{4}-\d{2}-\d{2}[ T]\d{2}[:.]\d{2}(?:[:.]\d{2})?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingClockTimeRegex = new(
        @"^\d{1,2}:\d{2}(?::\d{2})?(?=\s+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex StandaloneClockTimeRegex = new(
        @"\b\d{1,2}:\d{2}:\d{2}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SemVerRegex = new(
        @"\bv?\d+\.\d+\.\d+(?:[+-][0-9A-Za-z.-]+)?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex StandaloneNumberRegex = new(
        @"(?<![A-Za-z0-9_])(?:(?<=^|[\s(\[:=,/|])-)?\d+(?:[.,]\d+)*(?![A-Za-z0-9_])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RelativeTimeRegex = new(
        @"(?:\b(?<numAgo>\d+)\s+(?:sec|secs|second|seconds|min|mins|minute|minutes|hr|hrs|h|hour|hours|day|days)\s+ago\b|\bin\s+(?<numIn>\d+)\s+(?:sec|secs|second|seconds|min|mins|minute|minutes|hr|hrs|h|hour|hours|day|days)\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex OpaqueUidTokenRegex = new(
        @"(?<![A-Za-z0-9_])(?=[A-Z0-9-]*\d)(?=[A-Z0-9-]*[A-Z])(?:[A-Z0-9]{3,}(?:-[A-Z0-9]{3,})+|[A-Z0-9]{6,})(?![A-Za-z0-9_])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private enum DynamicSpanKind
    {
        Generic,
        DateTime,
        ClockTime,
        SemVer,
        Number,
    }

    private readonly record struct DynamicSpan(int Start, int Length, DynamicSpanKind Kind)
    {
        public int End => this.Start + this.Length;
    }

    public static bool TryAnonymizeToPattern(
        string visibleText,
        IReadOnlyList<string>? cachedPlayerNames,
        bool preferTemplate,
        out string pattern,
        out bool isTemplate)
    {
        pattern = string.Empty;
        isTemplate = false;
        if (string.IsNullOrWhiteSpace(visibleText) || TranslationTextPolicy.IsHighEntropyRepeatedIdList(visibleText))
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

        // 2. Mark CJK ideograph runs (bridging adjacent CJK runs separated by single dot/hyphen)
        var i = 0;
        while (i < len)
        {
            if (!TranslationTextPolicy.IsCjkChar(visibleText[i]))
            {
                i++;
                continue;
            }

            var runStart = i;
            var runEnd = i + 1;
            while (runEnd < len)
            {
                if (TranslationTextPolicy.IsCjkChar(visibleText[runEnd]))
                {
                    runEnd++;
                    continue;
                }

                if ((visibleText[runEnd] is '·' or '•' or '・' or '-') &&
                    runEnd + 1 < len &&
                    TranslationTextPolicy.IsCjkChar(visibleText[runEnd + 1]))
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

        var staticAsciiLetters = 0;
        for (var k = 0; k < len; k++)
        {
            if (!mask[k] && TranslationTextPolicy.IsAsciiLetter(visibleText[k]))
            {
                staticAsciiLetters++;
            }
        }

        if (staticAsciiLetters < TranslationTextPolicy.MinTemplateStaticAsciiLetters)
        {
            return false;
        }

        var spans = new List<DynamicSpan>(6);
        var pos = 0;
        var captureCount = 0;
        while (pos < len)
        {
            if (mask[pos])
            {
                var spanStart = pos;
                while (pos < len && mask[pos])
                {
                    pos++;
                }

                spans.Add(new DynamicSpan(spanStart, pos - spanStart, DynamicSpanKind.Generic));
                captureCount++;
            }
            else
            {
                while (pos < len && !mask[pos])
                {
                    pos++;
                }
            }
        }

        if (ContainsDigit(visibleText))
        {
            if (visibleText.IndexOf('-') >= 0)
            {
                AddNonOverlappingMatches(spans, DateTimeRegex, visibleText, DynamicSpanKind.DateTime);
            }

            if (visibleText.IndexOf(':') >= 0)
            {
                AddNonOverlappingMatches(spans, LeadingClockTimeRegex, visibleText, DynamicSpanKind.ClockTime);
                AddNonOverlappingMatches(spans, StandaloneClockTimeRegex, visibleText, DynamicSpanKind.ClockTime);
            }

            if (visibleText.IndexOf('.') >= 0)
            {
                AddNonOverlappingMatches(spans, SemVerRegex, visibleText, DynamicSpanKind.SemVer);
            }

            AddNonOverlappingMatches(spans, OpaqueUidTokenRegex, visibleText, DynamicSpanKind.Generic);
            AddNonOverlappingMatches(spans, StandaloneNumberRegex, visibleText, DynamicSpanKind.Number);
        }

        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        if (captureCount == 0)
        {
            return false;
        }

        if (!TryBuildRuleFromSpans(visibleText, spans, preferTemplate, out var candidate, out isTemplate))
        {
            return false;
        }

        pattern = candidate;
        return true;
    }

    public static bool TryGeneralizeTimestampText(
        string visibleText,
        out bool matchedTimestamp,
        out string ruleKey,
        out bool isTemplate)
    {
        matchedTimestamp = false;
        ruleKey = string.Empty;
        isTemplate = false;

        if (string.IsNullOrWhiteSpace(visibleText) ||
            !ContainsDigit(visibleText) ||
            (visibleText.IndexOf('-') < 0 && visibleText.IndexOf(':') < 0) ||
            TranslationTextPolicy.IsHighEntropyRepeatedIdList(visibleText))
        {
            return false;
        }

        var spans = new List<DynamicSpan>(4);
        if (visibleText.IndexOf('-') >= 0)
        {
            AddNonOverlappingMatches(spans, DateTimeRegex, visibleText, DynamicSpanKind.DateTime);
        }

        if (visibleText.IndexOf(':') >= 0)
        {
            AddNonOverlappingMatches(spans, LeadingClockTimeRegex, visibleText, DynamicSpanKind.ClockTime);
            AddNonOverlappingMatches(spans, StandaloneClockTimeRegex, visibleText, DynamicSpanKind.ClockTime);
        }

        if (spans.Count == 0)
        {
            return false;
        }

        matchedTimestamp = true;

        if (visibleText.IndexOf('.') >= 0)
        {
            AddNonOverlappingMatches(spans, SemVerRegex, visibleText, DynamicSpanKind.SemVer);
        }

        AddNonOverlappingMatches(spans, StandaloneNumberRegex, visibleText, DynamicSpanKind.Number);
        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return TryBuildRuleFromSpans(visibleText, spans, preferTemplate: true, out ruleKey, out isTemplate);
    }

    public static bool TryGeneralizeSemVerText(
        string visibleText,
        out bool matchedSemVer,
        out string ruleKey,
        out bool isTemplate)
    {
        matchedSemVer = false;
        ruleKey = string.Empty;
        isTemplate = false;

        if (string.IsNullOrWhiteSpace(visibleText) ||
            visibleText.IndexOf('.') < 0 ||
            !ContainsDigit(visibleText) ||
            TranslationTextPolicy.IsHighEntropyRepeatedIdList(visibleText))
        {
            return false;
        }

        var spans = new List<DynamicSpan>(4);
        AddNonOverlappingMatches(spans, SemVerRegex, visibleText, DynamicSpanKind.SemVer);
        if (spans.Count == 0)
        {
            return false;
        }

        matchedSemVer = true;
        AddNonOverlappingMatches(spans, StandaloneNumberRegex, visibleText, DynamicSpanKind.Number);
        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return TryBuildRuleFromSpans(visibleText, spans, preferTemplate: true, out ruleKey, out isTemplate);
    }

    public static bool TryGeneralizeRelativeTimeText(
        string visibleText,
        out bool matchedRelativeTime,
        out string ruleKey,
        out bool isTemplate)
    {
        matchedRelativeTime = false;
        ruleKey = string.Empty;
        isTemplate = false;

        if (string.IsNullOrWhiteSpace(visibleText) ||
            !ContainsDigit(visibleText) ||
            !ContainsWhitespace(visibleText) ||
            TranslationTextPolicy.IsHighEntropyRepeatedIdList(visibleText))
        {
            return false;
        }

        var spans = new List<DynamicSpan>(2);
        foreach (Match match in RelativeTimeRegex.Matches(visibleText))
        {
            if (!match.Success)
            {
                continue;
            }

            var numGroup = match.Groups["numAgo"];
            if (!numGroup.Success)
            {
                numGroup = match.Groups["numIn"];
            }

            if (numGroup.Success && numGroup.Length > 0)
            {
                AddSpanIfNonOverlapping(spans, new DynamicSpan(numGroup.Index, numGroup.Length, DynamicSpanKind.Number));
            }
        }

        if (spans.Count == 0)
        {
            return false;
        }

        matchedRelativeTime = true;
        spans.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return TryBuildRuleFromSpans(visibleText, spans, preferTemplate: true, out ruleKey, out isTemplate);
    }

    public static bool IsTemplateNumCompatible(ReadOnlySpan<char> span)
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

    private static bool TryBuildRuleFromSpans(
        string visibleText,
        List<DynamicSpan> spans,
        bool preferTemplate,
        out string ruleKey,
        out bool isTemplate)
    {
        ruleKey = string.Empty;
        isTemplate = false;

        if (spans.Count == 0)
        {
            return false;
        }

        var staticAsciiLetters = 0;
        var cursor = 0;
        var hasAdjacentSlots = false;

        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (i > 0 && span.Start <= spans[i - 1].End)
            {
                hasAdjacentSlots = true;
            }

            for (var k = cursor; k < span.Start; k++)
            {
                if (TranslationTextPolicy.IsAsciiLetter(visibleText[k]))
                {
                    staticAsciiLetters++;
                }
            }

            cursor = span.End;
        }

        for (var k = cursor; k < visibleText.Length; k++)
        {
            if (TranslationTextPolicy.IsAsciiLetter(visibleText[k]))
            {
                staticAsciiLetters++;
            }
        }

        if (staticAsciiLetters < TranslationTextPolicy.MinTemplateStaticAsciiLetters)
        {
            return false;
        }

        if (preferTemplate &&
            !hasAdjacentSlots &&
            spans.Count <= TranslationTextPolicy.MaxTemplateSlots &&
            !visibleText.Contains('{') &&
            !visibleText.Contains('}'))
        {
            var sb = new StringBuilder(visibleText.Length + 16);
            var pos = 0;
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                if (span.Start > pos)
                {
                    sb.Append(visibleText, pos, span.Start - pos);
                }

                sb.Append('{');
                sb.Append(i);
                if (span.Kind == DynamicSpanKind.Number &&
                    IsTemplateNumCompatible(visibleText.AsSpan(span.Start, span.Length)))
                {
                    sb.Append(":num");
                }

                sb.Append('}');
                pos = span.End;
            }

            if (pos < visibleText.Length)
            {
                sb.Append(visibleText, pos, visibleText.Length - pos);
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

        var patSb = new StringBuilder(visibleText.Length * 2 + 16);
        patSb.Append('^');
        var patCursor = 0;

        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            if (span.Start > patCursor)
            {
                patSb.Append(Regex.Escape(visibleText[patCursor..span.Start]));
            }

            patSb.Append(GetRegexGroupForSpan(visibleText, span));
            patCursor = span.End;
        }

        if (patCursor < visibleText.Length)
        {
            patSb.Append(Regex.Escape(visibleText[patCursor..]));
        }

        patSb.Append('$');
        var candidatePattern = patSb.ToString();
        if (string.Equals(candidatePattern, "^(.+?)$", StringComparison.Ordinal) ||
            string.Equals(candidatePattern, "^(.+)$", StringComparison.Ordinal))
        {
            return false;
        }

        ruleKey = candidatePattern;
        isTemplate = false;
        return true;
    }

    private static string GetRegexGroupForSpan(string text, DynamicSpan span)
        => span.Kind switch
        {
            DynamicSpanKind.DateTime => @"(\d{4}-\d{2}-\d{2}[ T]\d{2}[:.]\d{2}(?:[:.]\d{2})?)",
            DynamicSpanKind.ClockTime => @"(\d{1,2}:\d{2}(?::\d{2})?)",
            DynamicSpanKind.SemVer => @"(v?\d+\.\d+\.\d+(?:[+-][0-9A-Za-z.-]+)?)",
            DynamicSpanKind.Number => IsTemplateNumCompatible(text.AsSpan(span.Start, span.Length))
                ? @"(-?\d+(?:[.,]\d+)?)"
                : @"(-?\d+(?:[.,]\d+)*)",
            _ => "(.+?)",
        };

    private static void AddNonOverlappingMatches(
        List<DynamicSpan> spans,
        Regex regex,
        string text,
        DynamicSpanKind kind)
    {
        foreach (Match match in regex.Matches(text))
        {
            if (!match.Success || match.Length == 0)
            {
                continue;
            }

            AddSpanIfNonOverlapping(spans, new DynamicSpan(match.Index, match.Length, kind));
        }
    }

    private static void AddSpanIfNonOverlapping(List<DynamicSpan> spans, DynamicSpan candidate)
    {
        for (var i = 0; i < spans.Count; i++)
        {
            var existing = spans[i];
            if (candidate.Start < existing.End && existing.Start < candidate.End)
            {
                return;
            }
        }

        spans.Add(candidate);
    }

    private static bool ContainsDigit(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is >= '0' and <= '9')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsWhitespace(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return true;
            }
        }

        return false;
    }
}
