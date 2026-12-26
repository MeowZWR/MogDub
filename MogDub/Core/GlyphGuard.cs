using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace MogDub.Core;

public static unsafe class GlyphGuard
{
    private const ushort ProbeCharZhong = 0x4E2D; // '中'
    private const ushort ProbeCharDe = 0x7684;    // '的'
    private const ushort ProbeCharShe = 0x8BBE;   // '设'
    private const ushort ProbeCharZhi = 0x7F6E;   // '置'

    private const ushort ProbeCharA = 0x0041;     // 'A'
    private const ushort ProbeChara = 0x0061;     // 'a'
    private const ushort ProbeChare = 0x0065;     // 'e'
    private const ushort ProbeChar0 = 0x0030;     // '0'

    private struct FontCacheSlot
    {
        public nint FontPtr;
        public int GlyphCount;
        public byte SupportsCjk;
        public byte SupportsAscii;
    }

    public unsafe ref struct ScopedFallbackFont
    {
        private ImFont* font;
        private float savedScale;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ScopedFallbackFont(ImFont* fallbackFont)
        {
            this.font = null;
            this.savedScale = 1f;
            if (fallbackFont == null)
            {
                return;
            }

            var current = ImGuiNative.GetFont();
            if (current == null || current == fallbackFont)
            {
                return;
            }

            this.font = fallbackFont;
            this.savedScale = fallbackFont->Scale;

            var origEffective = current->FontSize * current->Scale;
            var fallbackBase = fallbackFont->FontSize;
            if (origEffective > 0f && fallbackBase > 0f)
            {
                fallbackFont->Scale = origEffective / fallbackBase;
            }

            ImGuiNative.PushFont(fallbackFont);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (this.font != null)
            {
                ImGuiNative.PopFont();
                this.font->Scale = this.savedScale;
                this.font = null;
            }
        }
    }

    private const int CacheSize = 8;
    private static readonly FontCacheSlot[] FontCache = new FontCacheSlot[CacheSize];
    private static int nextEvictIndex;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsCjkUtf8(ReadOnlySpan<byte> utf8)
    {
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
                    if (b1 >= 0x80 && b1 <= 0xBF && b2 >= 0x80 && b2 <= 0xBF)
                    {
                        // U+3000..U+9FFF (CJK punctuation, kana, CJK Unified Ideographs + Ext A)
                        // or U+FF00..U+FFEF (Fullwidth forms)
                        if ((b0 >= 0xE3 && b0 <= 0xE9) || (b0 == 0xEF && b1 >= 0xBC))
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
    public static bool TryGetUntranslatedCjkFallbackFont(ReadOnlySpan<byte> utf8, ImFont* font, out ImFont* fallbackFont)
    {
        fallbackFont = null;
        if (!ContainsCjkUtf8(utf8))
        {
            return false;
        }

        return CanTranslateWithFallback(utf8, font, out fallbackFont) && fallbackFont != null;
    }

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
    private static bool TryGetFontCapabilities(ImFont* font, out bool supportsCjk, out bool supportsAscii)
    {
        if (font == null)
        {
            font = ImGuiNative.GetFont();
            if (font == null)
            {
                supportsCjk = false;
                supportsAscii = false;
                return false;
            }
        }

        var fontAddr = (nint)font;
        var glyphCount = font->Glyphs.Size;

        for (var i = 0; i < CacheSize; i++)
        {
            if (FontCache[i].FontPtr == fontAddr && FontCache[i].GlyphCount == glyphCount)
            {
                supportsCjk = FontCache[i].SupportsCjk != 0;
                supportsAscii = FontCache[i].SupportsAscii != 0;
                return true;
            }
        }

        supportsCjk =
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharZhong) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharDe) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharShe) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharZhi) != null;

        supportsAscii =
            ImGuiNative.FindGlyphNoFallback(font, ProbeCharA) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeChara) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeChare) != null &&
            ImGuiNative.FindGlyphNoFallback(font, ProbeChar0) != null;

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
            SupportsCjk = supportsCjk ? (byte)1 : (byte)0,
            SupportsAscii = supportsAscii ? (byte)1 : (byte)0,
        };

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool FontSupportsCjk(ImFont* font)
    {
        return TryGetFontCapabilities(font, out var supportsCjk, out _) && supportsCjk;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ImFont* TryGetFallbackCjkFont()
    {
        try
        {
            var defaultFontPtr = UiBuilder.DefaultFont;
            var defaultFont = defaultFontPtr.Handle;
            if (defaultFont != null && FontSupportsCjk(defaultFont))
            {
                return defaultFont;
            }
        }
        catch
        {
            // Ignore if DefaultFont is temporarily unavailable during atlas rebuild
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanTranslateWithFallback(ReadOnlySpan<byte> originalUtf8, out ImFont* fallbackFont)
    {
        return CanTranslateWithFallback(originalUtf8, ImGuiNative.GetFont(), out fallbackFont);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanTranslateWithFallback(ReadOnlySpan<byte> originalUtf8, ImFont* font, out ImFont* fallbackFont)
    {
        fallbackFont = null;
        if (ContainsPrivateUseIconUtf8(originalUtf8))
        {
            return false;
        }

        if (font == null)
        {
            font = ImGuiNative.GetFont();
            if (font == null)
            {
                return false;
            }
        }

        if (!TryGetFontCapabilities(font, out var supportsCjk, out var supportsAscii))
        {
            return false;
        }

        if (supportsCjk)
        {
            return true;
        }

        if (!supportsAscii)
        {
            return false;
        }

        var cjkFallback = TryGetFallbackCjkFont();
        if (cjkFallback == null || cjkFallback == font)
        {
            return false;
        }

        fallbackFont = cjkFallback;
        return true;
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
