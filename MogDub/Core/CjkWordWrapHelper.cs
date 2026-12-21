using System;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;

namespace MogDub.Core;

internal static unsafe class CjkWordWrapHelper
{
    private const float MinBreakWidthRatio = 0.30f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsCjkOrFullwidthInLine(byte* text, byte* textEnd)
    {
        var s = text;
        while ((textEnd == null || s < textEnd) && *s != 0)
        {
            var b0 = *s;
            if (b0 == (byte)'\n')
            {
                break;
            }

            if (b0 < 0x80)
            {
                s++;
                continue;
            }

            // 3-byte UTF-8 covering CJK punctuation (U+2000..U+303F), CJK ideographs (U+3400..U+9FFF),
            // and Fullwidth forms (U+FF00..U+FFEF).
            if (b0 is >= 0xE2 and <= 0xEF)
            {
                var cp = DecodeUtf8CodePoint(s, textEnd, out var len);
                if (IsCjkOrFullwidth(cp))
                {
                    return true;
                }

                s += len;
                continue;
            }

            _ = DecodeUtf8CodePoint(s, textEnd, out var skipLen);
            s += skipLen;
        }

        return false;
    }

    public static byte* CalcWordWrapPosition(
        ImFont* font,
        float scale,
        byte* text,
        byte* textEnd,
        float wrapWidth)
    {
        var unscaledWrapWidth = wrapWidth / scale;
        var s = text;
        var lineWidth = 0f;
        byte* bestBreakPos = null;
        var bestBreakWidth = 0f;
        uint prevCp = 0;

        while ((textEnd == null || s < textEnd) && *s != 0)
        {
            var cp = DecodeUtf8CodePoint(s, textEnd, out var charLen);
            if (cp == '\n')
            {
                return s;
            }

            var nextS = s + charLen;
            if (cp == '\r')
            {
                s = nextS;
                continue;
            }

            var charWidth = cp <= 0xFFFF
                ? font->GetCharAdvance((ushort)cp)
                : font->GetCharAdvance(font->FallbackChar);

            // Allow breaking BEFORE current character on space/tab or CJK/opening-bracket boundaries
            if (s > text)
            {
                if (cp is ' ' or '\t')
                {
                    bestBreakPos = s;
                    bestBreakWidth = lineWidth;
                }
                else if (CanBreakBetween(prevCp, cp))
                {
                    bestBreakPos = s;
                    bestBreakWidth = lineWidth;
                }
            }

            if (lineWidth + charWidth > unscaledWrapWidth)
            {
                if (bestBreakPos != null &&
                    bestBreakPos > text &&
                    bestBreakWidth >= unscaledWrapWidth * MinBreakWidthRatio)
                {
                    return bestBreakPos;
                }

                // Fallback: break before current char if we already advanced, otherwise advance 1 char
                // to guarantee forward progress and prevent infinite loops in ImGui callers.
                return s > text ? s : nextS;
            }

            lineWidth += charWidth;
            prevCp = cp;
            s = nextS;
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanBreakBetween(uint prevCp, uint nextCp)
    {
        if (prevCp is 0 or ' ' or '\t')
        {
            return false;
        }

        if (IsNoBreakBefore(nextCp) || IsNoBreakAfter(prevCp))
        {
            return false;
        }

        var prevCjk = IsCjkOrFullwidth(prevCp);
        var nextCjk = IsCjkOrFullwidth(nextCp);

        // Between two CJK/fullwidth chars, or transitioning between CJK and non-CJK
        // (e.g. "米内）" -> "——", "手。" -> "(/slappy", "5" -> "米内")
        if (prevCjk || nextCjk)
        {
            return true;
        }

        // Allow breaking after ASCII '/' or '-' only if not starting a slash command like "(/slappy"
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCjkOrFullwidth(uint cp)
    {
        return cp is
            (>= 0x3000 and <= 0x303F) or   // CJK Symbols and Punctuation
            (>= 0x3400 and <= 0x4DBF) or   // CJK Unified Ideographs Extension A
            (>= 0x4E00 and <= 0x9FFF) or   // CJK Unified Ideographs
            (>= 0xF900 and <= 0xFAFF) or   // CJK Compatibility Ideographs
            (>= 0xFF00 and <= 0xFFEF) or   // Halfwidth and Fullwidth Forms
            0x2014 or 0x2026 or 0x2018 or 0x2019 or 0x201C or 0x201D; // — … ‘ ’ “ ”
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNoBreakBefore(uint cp)
    {
        // Characters that should not appear at the start of a wrapped line
        return cp is
            ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '%' or
            0x3001 or // 、
            0x3002 or // 。
            0xFF0C or // ，
            0xFF0E or // ．
            0xFF1A or // ：
            0xFF1B or // ；
            0xFF01 or // ！
            0xFF1F or // ？
            0xFF09 or // ）
            0x3009 or // 〉
            0x300B or // 》
            0x300D or // 」
            0x300F or // 』
            0x3011 or // 】
            0x3015 or // 〕
            0x2019 or // ’
            0x201D or // ”
            0x2026 or // …
            0x00B7;   // ·
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNoBreakAfter(uint cp)
    {
        // Opening brackets/quotes that should not be stranded at the end of a line
        return cp is
            '(' or '[' or '{' or
            0xFF08 or // （
            0x3008 or // 〈
            0x300A or // 《
            0x300C or // 「
            0x300E or // 『
            0x3010 or // 【
            0x3014 or // 〔
            0x2018 or // ‘
            0x201C;   // “
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DecodeUtf8CodePoint(byte* s, byte* textEnd, out int byteLen)
    {
        var b0 = s[0];
        if (b0 < 0x80)
        {
            byteLen = 1;
            return b0;
        }

        var avail = textEnd != null ? (int)(textEnd - s) : 4;
        if ((b0 & 0xE0) == 0xC0 && avail >= 2 && s[1] != 0)
        {
            byteLen = 2;
            return (uint)(((b0 & 0x1F) << 6) | (s[1] & 0x3F));
        }

        if ((b0 & 0xF0) == 0xE0 && avail >= 3 && s[1] != 0 && s[2] != 0)
        {
            byteLen = 3;
            return (uint)(((b0 & 0x0F) << 12) | ((s[1] & 0x3F) << 6) | (s[2] & 0x3F));
        }

        if ((b0 & 0xF8) == 0xF0 && avail >= 4 && s[1] != 0 && s[2] != 0 && s[3] != 0)
        {
            byteLen = 4;
            return (uint)(((b0 & 0x07) << 18) | ((s[1] & 0x3F) << 12) | ((s[2] & 0x3F) << 6) | (s[3] & 0x3F));
        }

        byteLen = 1;
        return b0;
    }
}
