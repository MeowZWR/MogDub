using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Dalamud.Bindings.ImGui;

namespace MogDub.Core;

public static unsafe class GlyphGuard
{
    private const ushort ProbeCharZhong = 0x4E2D; // '中'
    private const ushort ProbeCharDe = 0x7684;    // '的'
    private const ushort ProbeCharShe = 0x8BBE;   // '设'
    private const ushort ProbeCharZhi = 0x7F6E;   // '置'

    private struct FontCacheSlot
    {
        public nint FontPtr;
        public int GlyphCount;
        public byte SupportsCjk;
    }

    private const int CacheSize = 8;
    private static readonly FontCacheSlot[] FontCache = new FontCacheSlot[CacheSize];
    private static int nextEvictIndex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsPrivateUseIconUtf8(ReadOnlySpan<byte> utf8)
    {
        // Unicode Private Use Area U+E000..U+F8FF encodes in UTF-8 as:
        // U+E000 -> EE 80 80
        // U+F8FF -> EF A3 BF
        var i = 0;
        var len = utf8.Length;
        while (i < len)
        {
            var b0 = utf8[i];
            if (b0 < 0x80)
            {
                i++;
                continue;
            }

            if ((b0 & 0xE0) == 0xC0)
            {
                i += 2;
                continue;
            }

            if ((b0 & 0xF0) == 0xE0)
            {
                if (i + 2 < len)
                {
                    var b1 = utf8[i + 1];
                    var b2 = utf8[i + 2];
                    if (b0 == 0xEE)
                    {
                        // EE 80 80 .. EE BF BF (U+E000..U+EFFF)
                        if (b1 >= 0x80 && b1 <= 0xBF && b2 >= 0x80 && b2 <= 0xBF)
                        {
                            return true;
                        }
                    }
                    else if (b0 == 0xEF)
                    {
                        // EF 80 80 .. EF A3 BF (U+F000..U+F8FF)
                        if ((b1 >= 0x80 && b1 < 0xA3 && b2 >= 0x80 && b2 <= 0xBF) ||
                            (b1 == 0xA3 && b2 >= 0x80 && b2 <= 0xBF))
                        {
                            return true;
                        }
                    }
                }

                i += 3;
                continue;
            }

            if ((b0 & 0xF8) == 0xF0)
            {
                i += 4;
                continue;
            }

            i++;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CurrentFontSupportsCjk()
    {
        return FontSupportsCjk(ImGuiNative.GetFont());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool FontSupportsCjk(ImFont* font)
    {
        if (font == null)
        {
            font = ImGuiNative.GetFont();
            if (font == null)
            {
                return false;
            }
        }

        var fontAddr = (nint)font;
        var glyphCount = font->Glyphs.Size;

        for (var i = 0; i < CacheSize; i++)
        {
            if (FontCache[i].FontPtr == fontAddr && FontCache[i].GlyphCount == glyphCount)
            {
                return FontCache[i].SupportsCjk != 0;
            }
        }

        var supports =
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharZhong) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharDe) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharShe) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharZhi) != null;

        var slot = -1;
        for (var i = 0; i < CacheSize; i++)
        {
            if (FontCache[i].FontPtr == 0 || FontCache[i].FontPtr == fontAddr)
            {
                slot = i;
                break;
            }
        }

        if (slot < 0)
        {
            slot = nextEvictIndex;
            nextEvictIndex = (nextEvictIndex + 1) & (CacheSize - 1);
        }

        FontCache[slot] = new FontCacheSlot
        {
            FontPtr = fontAddr,
            GlyphCount = glyphCount,
            SupportsCjk = supports ? (byte)1 : (byte)0,
        };

        return supports;
    }

    public static void InvalidateCache()
    {
        Array.Clear(FontCache);
        nextEvictIndex = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipTranslation(ReadOnlySpan<byte> originalUtf8)
    {
        return ContainsPrivateUseIconUtf8(originalUtf8) || !CurrentFontSupportsCjk();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldSkipTranslation(ReadOnlySpan<byte> originalUtf8, ImFont* font)
    {
        return ContainsPrivateUseIconUtf8(originalUtf8) || !FontSupportsCjk(font);
    }
}
