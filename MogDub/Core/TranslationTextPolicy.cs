using System;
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

    [GeneratedRegex(@"^[^A-Za-z]*(?:%[-+0-9.*# ]*(?:hh|h|ll|l|j|z|t|L)?[diuoxXfFeEgGaAcspn%][^A-Za-z]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PrintfFormatOnlyRegex();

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

        if (PrintfFormatOnlyRegex().IsMatch(key.Trim()))
        {
            return false;
        }

        return !ImGuiIdHelper.IsNoiseForRecording(key);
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

        if (IsSlashAssetPathOrInternalKey(trimmed) || HasUnmatchedClosingParen(trimmed))
        {
            return false;
        }

        return true;
    }

    public static bool IsSlashAssetPathOrInternalKey(string? text)
    {
        if (string.IsNullOrEmpty(text) ||
            text.Contains(' ', StringComparison.Ordinal) ||
            !text.Contains('/', StringComparison.Ordinal))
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

        var asciiLetters = 0;
        for (var i = 0; i < staticOnly.Length; i++)
        {
            var ch = staticOnly[i];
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
