using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MogDub.Core;

public static partial class TranslationTextPolicy
{
    public const int MaxTemplateSlots = 6;
    public const int MinTemplateStaticAsciiLetters = 3;

    private const int MinRepeatedIdListItems = 3;
    private const int MaxCompactIdItemLength = 64;
    private static readonly char[] CommaSeparators = [',', '，'];
    private static readonly HashSet<string> PurePrintfUnitTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "cm", "mm", "m", "km", "px", "pt", "ms", "us", "ns", "s", "sec", "min", "hr", "h",
        "deg", "rad", "fps", "hz", "khz", "mhz", "ghz", "kb", "mb", "gb", "tb", "x", "db", "bpm", "rpm",
    };

    [GeneratedRegex(@"%[-+0-9.*# ]*(?:hh|h|ll|l|j|z|t|L)?[diuoxXfFeEgGaAcspn%]", RegexOptions.CultureInvariant)]
    private static partial Regex PrintfSpecifierRegex();

    [GeneratedRegex(@"^%[-+0-9.*#]*(?:hh|h|ll|l|j|z|t|L)?[diuoxXfFeEgGaAcspn]", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingPrintfSpecifierRegex();

    [GeneratedRegex(@"\{[0-9]+(?::num)?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateSlotRegex();

    [GeneratedRegex(@"(?:^|\s)(?:chara|bg|vfx)/\S+|\S+/\S+\.(?:pap|mdl|mtrl|tex|sklb|avfx)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedGameAssetPathRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_./\\:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PathOrIdentifierLikeRegex();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[ T]\d{2}[:.]\d{2}(?:[:.]\d{2})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex DateTimeStripRegex();

    [GeneratedRegex(@"^\d{1,2}:\d{2}(?::\d{2})?(?=\s+)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex LeadingClockStripRegex();

    [GeneratedRegex(@"\b\d{1,2}:\d{2}:\d{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneClockStripRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:0[xX][0-9A-Fa-f]{4,}|(?=[0-9A-Fa-f]*\d)[0-9A-Fa-f]{4,})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex StrongHexOrNumericIdTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-F]{4,}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex UppercaseHexIdTokenRegex();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsCjkChar(char ch)
    {
        return ch is (>= '\u4E00' and <= '\u9FFF') or
            (>= '\u3400' and <= '\u4DBF') or
            (>= '\uF900' and <= '\uFAFF');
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

    public static bool ContainsPrivateUseIcon(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is >= '\uE000' and <= '\uF8FF')
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAsciiLetter(char ch)
        => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    public static int CountAsciiLetters(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (IsAsciiLetter(text[i]))
            {
                count++;
            }
        }

        return count;
    }

    public static bool IsValidEntryKey(string? key, string? kind = null)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains("##", StringComparison.Ordinal))
        {
            return false;
        }

        if (ContainsCjk(key) || ContainsPrivateUseIcon(key))
        {
            return false;
        }

        if (IsHighEntropyRepeatedIdList(key))
        {
            return false;
        }

        if (IsPurePrintfOrUnitFormat(key))
        {
            return false;
        }

        return !ImGuiIdHelper.IsNoiseForRecording(key);
    }

    public static bool IsPurePrintfOrUnitFormat(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        if (!PrintfSpecifierRegex().IsMatch(text))
        {
            return false;
        }

        var stripped = PrintfSpecifierRegex().Replace(text, " ");
        var i = 0;
        while (i < stripped.Length)
        {
            while (i < stripped.Length && !IsAsciiLetter(stripped[i]))
            {
                i++;
            }

            if (i >= stripped.Length)
            {
                break;
            }

            var start = i;
            while (i < stripped.Length && IsAsciiLetter(stripped[i]))
            {
                i++;
            }

            var token = stripped[start..i];
            if (!PurePrintfUnitTokens.Contains(token))
            {
                return false;
            }
        }

        return true;
    }

    public static bool StartsWithPrintfSpecifier(string? text)
        => !string.IsNullOrEmpty(text) &&
           text[0] == '%' &&
           LeadingPrintfSpecifierRegex().IsMatch(text);

    public static bool IsValidStaticScanTemplate(string? templateText)
    {
        if (string.IsNullOrWhiteSpace(templateText) ||
            templateText.Contains("##", StringComparison.Ordinal) ||
            IsSlashAssetPathOrInternalKey(templateText) ||
            HasUnmatchedClosingParen(templateText) ||
            HasEmptySlotArtifact(templateText))
        {
            return false;
        }

        var staticOnly = TemplateSlotRegex().Replace(templateText, string.Empty);
        return IsValidTemplateStaticContent(staticOnly, rejectBraces: true);
    }

    public static bool IsValidStaticScanEntryKey(string? visible, string? kind = null)
    {
        if (!IsValidEntryKey(visible, kind))
        {
            return false;
        }

        var trimmed = visible!.Trim();

        // Reject control chars other than \n, \r, \t
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                return false;
            }
        }

        // Reject obvious file paths or namespace/code identifiers containing "::" or "\\"
        if (trimmed.Contains("::", StringComparison.Ordinal) ||
            trimmed.Contains("\\\\", StringComparison.Ordinal))
        {
            return false;
        }

        // Reject dot-separated code identifiers like "System.String" or "MyPlugin.Config.Enabled"
        if (!trimmed.Contains(' ', StringComparison.Ordinal) &&
            trimmed.Count(static c => c == '.') >= 2 &&
            PathOrIdentifierLikeRegex().IsMatch(trimmed))
        {
            return false;
        }

        if (IsSlashAssetPathOrInternalKey(trimmed) ||
            HasUnmatchedClosingParen(trimmed) ||
            HasEmptySlotArtifact(trimmed) ||
            IsLeadingWhitespaceGlueFragment(visible!))
        {
            return false;
        }

        return true;
    }

    public static bool HasEmptySlotArtifact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Contains(": .", StringComparison.Ordinal))
        {
            return true;
        }

        var idx = text.IndexOf(" .", StringComparison.Ordinal);
        while (idx >= 0)
        {
            var afterDot = idx + 2;
            if (afterDot >= text.Length || text[afterDot] is '\r' or '\n' or ' ')
            {
                return true;
            }

            idx = text.IndexOf(" .", afterDot, StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsLeadingWhitespaceGlueFragment(string rawVisible)
    {
        return rawVisible.Length > 0 &&
            rawVisible.Length <= 16 &&
            char.IsWhiteSpace(rawVisible[0]) &&
            CountWords(rawVisible) <= 2;
    }

    public static bool IsSlashAssetPathOrInternalKey(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        if (EmbeddedGameAssetPathRegex().IsMatch(text))
        {
            return true;
        }

        if (text.Contains(' ', StringComparison.Ordinal))
        {
            return false;
        }

        // Game asset paths (e.g. chara/human/c{0:num}/animation/...pap)
        if (text.StartsWith("chara/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase) ||
            text.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Whitespace-free all-lowercase slash-separated internal keys (e.g. "classic/black", "retract/{0}/classic")
        // Preserve mixed/uppercase UI labels like "On/Off", "SFW/NSFW", "L/R"
        var hasLower = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is >= 'A' and <= 'Z')
            {
                return false;
            }

            if (ch is >= 'a' and <= 'z')
            {
                hasLower = true;
            }
            else if (ch is not ('/' or '_' or '-' or '.' or '{' or '}' or ':' or '#' or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return hasLower;
    }

    public static bool HasUnmatchedClosingParen(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                else
                {
                    // Allow numbered/lettered list markers at start like "1) Foo" or "a) Bar"
                    if (i is 1 or 2 &&
                        text[..i].All(static c => char.IsAsciiLetterOrDigit(c)))
                    {
                        continue;
                    }

                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsValidTemplateStaticContent(string? staticOnly, bool rejectBraces = true)
    {
        if (string.IsNullOrWhiteSpace(staticOnly))
        {
            return false;
        }

        if (ContainsCjk(staticOnly))
        {
            return false;
        }

        if (staticOnly.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
            staticOnly.Contains("https://", StringComparison.OrdinalIgnoreCase) ||
            staticOnly.Contains(":\\", StringComparison.Ordinal))
        {
            return false;
        }

        if (rejectBraces && (staticOnly.IndexOf('{') >= 0 || staticOnly.IndexOf('}') >= 0))
        {
            return false;
        }

        if (IsPurePrintfOrUnitFormat(staticOnly))
        {
            return false;
        }

        var effectiveStatic = staticOnly.Contains('%', StringComparison.Ordinal)
            ? PrintfSpecifierRegex().Replace(staticOnly, " ")
            : staticOnly;

        var asciiLetters = 0;
        for (var i = 0; i < effectiveStatic.Length; i++)
        {
            var ch = effectiveStatic[i];
            if (ch is >= '\uE000' and <= '\uF8FF')
            {
                return false;
            }

            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                return false;
            }

            if (IsAsciiLetter(ch))
            {
                asciiLetters++;
            }
        }

        return asciiLetters >= MinTemplateStaticAsciiLetters;
    }

    public static bool IsHighEntropyRepeatedIdList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var commaCount = 0;
        var hasDigit = false;
        var hasDashOrColon = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is ',' or '，')
            {
                commaCount++;
            }
            else if (ch is >= '0' and <= '9')
            {
                hasDigit = true;
            }
            else if (ch is '-' or ':')
            {
                hasDashOrColon = true;
            }
        }

        if (commaCount < MinRepeatedIdListItems - 1)
        {
            return false;
        }

        var candidate = text;
        if (hasDigit && hasDashOrColon)
        {
            candidate = DateTimeStripRegex().Replace(candidate, " ");
            candidate = LeadingClockStripRegex().Replace(candidate, " ");
            candidate = StandaloneClockStripRegex().Replace(candidate, " ");
        }

        var parts = candidate.Split(CommaSeparators);
        if (parts.Length < MinRepeatedIdListItems)
        {
            return false;
        }

        var idItemCount = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var segment = parts[i].Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            if (i == 0)
            {
                var colonIdx = segment.LastIndexOf(':');
                if (colonIdx >= 0 && colonIdx + 1 < segment.Length)
                {
                    var afterColon = segment[(colonIdx + 1)..].Trim();
                    if (afterColon.Length > 0)
                    {
                        segment = afterColon;
                    }
                }
            }

            var isEdge = i == 0 || i == parts.Length - 1;
            var maxWords = isEdge ? 6 : 5;
            if (segment.Length > MaxCompactIdItemLength || CountWords(segment) > maxWords)
            {
                continue;
            }

            if (StrongHexOrNumericIdTokenRegex().IsMatch(segment) || UppercaseHexIdTokenRegex().IsMatch(segment))
            {
                idItemCount++;
                if (idItemCount >= MinRepeatedIdListItems)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool AreTranslationsEquivalent(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(NormalizeWhitespace(a), NormalizeWhitespace(b), StringComparison.Ordinal);
    }

    public static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var prevSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static int CountWords(string text)
    {
        var words = 0;
        var inWord = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                words++;
                inWord = true;
            }
        }

        return words;
    }
}
