using System;
using System.Text.RegularExpressions;

namespace MogDub.Core;

public static partial class ImGuiIdHelper
{
    [GeneratedRegex(@"^\d{1,2}:\d{2}(:\d{2})?(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"^[+-]?\d+(\.\d+)?\s*%$", RegexOptions.CultureInvariant)]
    private static partial Regex PercentagePattern();

    [GeneratedRegex(@"^[+-]?\d+(\.\d+)?\s*/\s*[+-]?\d+(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex RatioPattern();

    [GeneratedRegex(@"^[+-]?\d+(\.\d+)?\s*(B|KB|MB|GB|TB|KiB|MiB|GiB|fps|ms|s|m|h|d|px|pt|hz|khz|mhz|ghz|k|w|hp|mp|gp|xp|gil|ilvl|lv|lvl|x)\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumericWithUnitPattern();

    [GeneratedRegex(@"^v?\d+(\.\d+)+([+-][0-9A-Za-z.-]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^/[A-Za-z][A-Za-z0-9_-]*(?:\s+[a-z0-9][a-z0-9_-]*){0,5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlashCommandPattern();

    public static bool SplitVisibleAndId(string raw, out string visible, out string idSuffix)
    {
        if (string.IsNullOrEmpty(raw) || raw.StartsWith("##", StringComparison.Ordinal))
        {
            visible = string.Empty;
            idSuffix = string.Empty;
            return false;
        }

        var idx = raw.IndexOf("##", StringComparison.Ordinal);
        if (idx >= 0)
        {
            visible = raw[..idx];
            idSuffix = raw[idx..];
        }
        else
        {
            visible = raw;
            idSuffix = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(visible))
        {
            return false;
        }

        return true;
    }

    public static string BuildRenderedTranslation(string originalRaw, string translatedVisible, bool preserveImGuiId)
    {
        if (!preserveImGuiId)
        {
            return translatedVisible;
        }

        var idx = originalRaw.IndexOf("##", StringComparison.Ordinal);
        if (idx < 0)
        {
            return string.Concat(translatedVisible, "###", originalRaw);
        }

        var idSuffix = originalRaw[idx..];
        return string.Concat(translatedVisible, idSuffix);
    }

    public static int FindDoubleHashUtf8(ReadOnlySpan<byte> utf8)
    {
        for (var i = 0; i + 1 < utf8.Length; i++)
        {
            if (utf8[i] == (byte)'#' && utf8[i + 1] == (byte)'#')
            {
                return i;
            }
        }

        return -1;
    }

    public static bool StartsWithDoubleHashUtf8(ReadOnlySpan<byte> utf8)
        => utf8.Length >= 2 && utf8[0] == (byte)'#' && utf8[1] == (byte)'#';

    public static bool ContainsCjkUtf8(ReadOnlySpan<byte> utf8)
    {
        for (var i = 0; i < utf8.Length; i++)
        {
            var b0 = utf8[i];
            if (b0 < 0xE3)
            {
                continue;
            }

            if (i + 2 >= utf8.Length)
            {
                break;
            }

            var b1 = utf8[i + 1];
            var b2 = utf8[i + 2];
            if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80)
            {
                continue;
            }

            // CJK Unified Ideographs: U+4E00..U+9FFF (E4 B8 80 .. E9 BF BF)
            if (b0 >= 0xE5 && b0 <= 0xE9)
            {
                return true;
            }

            if (b0 == 0xE4)
            {
                // U+4E00..U+4FFF (E4 B8 80 .. E4 BF BF) or Extension A U+4000..U+4DBF (E4 80 80 .. E4 B6 BF)
                if (b1 >= 0xB8 || b1 <= 0xB6)
                {
                    return true;
                }
            }
            else if (b0 == 0xE3)
            {
                // CJK Extension A: U+3400..U+3FFF (E3 90 80 .. E3 BF BF)
                if (b1 >= 0x90)
                {
                    return true;
                }
            }
            else if (b0 == 0xEF)
            {
                // CJK Compatibility Ideographs: U+F900..U+FAFF (EF A4 80 .. EF AB BF)
                if (b1 >= 0xA4 && b1 <= 0xAB)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsNoiseForRecording(string visibleText)
    {
        if (string.IsNullOrWhiteSpace(visibleText))
        {
            return true;
        }

        var trimmed = visibleText.Trim();
        if (trimmed.Length <= 1)
        {
            return true;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(":\\", StringComparison.Ordinal))
        {
            return true;
        }

        if (trimmed[0] == '/' && SlashCommandPattern().IsMatch(trimmed))
        {
            return true;
        }

        var hasAsciiLetter = false;
        var hasUpper = false;
        var hasDigit = false;
        var hasHyphen = false;
        var allUpperDigitHyphen = true;

        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch is (>= '\uE000' and <= '\uF8FF') or
                (>= '\u4E00' and <= '\u9FFF') or
                (>= '\u3400' and <= '\u4DBF') or
                (>= '\uF900' and <= '\uFAFF'))
            {
                return true;
            }

            if (ch is >= 'A' and <= 'Z')
            {
                hasAsciiLetter = true;
                hasUpper = true;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                hasAsciiLetter = true;
                allUpperDigitHyphen = false;
            }
            else if (ch is >= '0' and <= '9')
            {
                hasDigit = true;
            }
            else if (ch == '-')
            {
                hasHyphen = true;
            }
            else
            {
                allUpperDigitHyphen = false;
            }
        }

        // Skip text without any Latin letters (pure symbols, numbers, or non-Latin scripts)
        if (!hasAsciiLetter)
        {
            return true;
        }

        // Random sync codes / uppercase alphanumeric codes with hyphens (e.g., B2XTB-RJ9HJ, 3BHBU-HFY3T)
        if (allUpperDigitHyphen && hasUpper && hasDigit && hasHyphen && trimmed.Length <= 32)
        {
            return true;
        }

        // GUIDs
        if (trimmed.Length is >= 32 and <= 38 && Guid.TryParse(trimmed, out _))
        {
            return true;
        }

        // High-frequency numeric/metric/version patterns
        if (hasDigit)
        {
            if (VersionPattern().IsMatch(trimmed) ||
                TimePattern().IsMatch(trimmed) ||
                PercentagePattern().IsMatch(trimmed) ||
                RatioPattern().IsMatch(trimmed) ||
                NumericWithUnitPattern().IsMatch(trimmed))
            {
                return true;
            }
        }

        return false;
    }
}
