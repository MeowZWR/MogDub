using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace MogDub.Core;

internal sealed unsafe class DynamicTextTranslator
{
    private const int MaxMultilineFallbackBytes = 8192;
    private const int MaxMultilineFallbackLines = 64;
    private const int MaxDelimitedFallbackBytes = 1024;
    private const int MaxDelimitedFallbackSegments = 32;

    private static readonly byte[][] InlineListDelimitersUtf8 =
    [
        " | "u8.ToArray(),
        " · "u8.ToArray(),
        " • "u8.ToArray(),
        " / "u8.ToArray(),
        ", "u8.ToArray(),
        " + "u8.ToArray(),
    ];

    private readonly TranslationSnapshot owner;
    private readonly PatternRuleIndex translatedPatternIndex;
    private readonly Func<string, string?> exactSlotLookup;
    private readonly Func<string, string?> exactOrDelimitedSlotLookup;

    public DynamicTextTranslator(TranslationSnapshot owner, PatternRuleIndex translatedPatternIndex)
    {
        this.owner = owner;
        this.translatedPatternIndex = translatedPatternIndex;
        this.exactSlotLookup = this.TryFindExactStaticTranslation;
        this.exactOrDelimitedSlotLookup = this.TryFindExactOrDelimitedTemplateSlot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanAttempt(
        ReadOnlySpan<byte> visibleUtf8,
        out bool canPattern,
        out bool canMultiline,
        out bool canDelimited,
        out bool canColonComposite)
    {
        canPattern = this.translatedPatternIndex.Count > 0 &&
                     this.translatedPatternIndex.CanPossiblyMatchUtf8(visibleUtf8);
        var hasEntriesOrPatterns = this.owner.EntryCount > 0 || this.translatedPatternIndex.Count > 0;
        canMultiline = hasEntriesOrPatterns &&
                       visibleUtf8.Length <= MaxMultilineFallbackBytes &&
                       visibleUtf8.IndexOf((byte)'\n') >= 0;
        canDelimited = hasEntriesOrPatterns &&
                       visibleUtf8.Length <= MaxDelimitedFallbackBytes &&
                       ContainsInlineListDelimiterUtf8(visibleUtf8);
        canColonComposite = hasEntriesOrPatterns &&
                            CanAttemptColonCompositeUtf8(visibleUtf8);
        return canPattern || canMultiline || canDelimited || canColonComposite;
    }

    public bool TryResolveVisibleUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        bool canPattern,
        bool canMultiline,
        bool canDelimited,
        bool canColonComposite,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (canPattern)
        {
            var visibleText = Encoding.UTF8.GetString(visibleUtf8);
            if (this.TryApplyPatterns(visibleText, out var translatedVisible))
            {
                translatedUtf8 = Encoding.UTF8.GetBytes(translatedVisible);
            }
        }

        if (translatedUtf8 != null &&
            translatedUtf8.Length <= MaxMultilineFallbackBytes &&
            translatedUtf8.AsSpan().IndexOf((byte)'\n') >= 0 &&
            this.TryTranslateMultilineUtf8(translatedUtf8, out var refinedUtf8) &&
            refinedUtf8 != null)
        {
            translatedUtf8 = refinedUtf8;
        }
        else if (translatedUtf8 is null && canMultiline)
        {
            this.TryTranslateMultilineUtf8(visibleUtf8, out translatedUtf8);
        }

        if (translatedUtf8 is null && canDelimited)
        {
            this.TryTranslateDelimitedListUtf8(visibleUtf8, allowPatterns: true, out translatedUtf8);
        }

        if (translatedUtf8 is null && canColonComposite)
        {
            this.TryTranslateColonCompositeUtf8(visibleUtf8, allowPatterns: true, out translatedUtf8);
        }

        return translatedUtf8 != null;
    }

    public static byte[] BuildIdSafeUtf8(ReadOnlySpan<byte> originalUtf8, int doubleHashIdx, byte[] translatedVisibleUtf8)
    {
        if (doubleHashIdx < 0)
        {
            var result = new byte[translatedVisibleUtf8.Length + 3 + originalUtf8.Length];
            Buffer.BlockCopy(translatedVisibleUtf8, 0, result, 0, translatedVisibleUtf8.Length);
            var offset = translatedVisibleUtf8.Length;
            result[offset] = (byte)'#';
            result[offset + 1] = (byte)'#';
            result[offset + 2] = (byte)'#';
            originalUtf8.CopyTo(result.AsSpan(offset + 3));
            return result;
        }

        var suffix = originalUtf8[doubleHashIdx..];
        var combined = new byte[translatedVisibleUtf8.Length + suffix.Length];
        Buffer.BlockCopy(translatedVisibleUtf8, 0, combined, 0, translatedVisibleUtf8.Length);
        suffix.CopyTo(combined.AsSpan(translatedVisibleUtf8.Length));
        return combined;
    }

    private bool TryTranslateMultilineUtf8(ReadOnlySpan<byte> visibleUtf8, out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (visibleUtf8.IsEmpty || visibleUtf8.Length > MaxMultilineFallbackBytes)
        {
            return false;
        }

        var lineCount = 0;
        var anyLineTranslated = false;
        using var buffer = new MemoryStream(visibleUtf8.Length + 64);

        var pos = 0;
        while (pos <= visibleUtf8.Length)
        {
            if (++lineCount > MaxMultilineFallbackLines)
            {
                return false;
            }

            var remaining = visibleUtf8[pos..];
            var nlRelIdx = remaining.IndexOf((byte)'\n');
            var hasNewline = nlRelIdx >= 0;
            var rawLine = hasNewline ? remaining[..nlRelIdx] : remaining;
            var hasCr = rawLine.Length > 0 && rawLine[^1] == (byte)'\r';
            var lineUtf8 = hasCr ? rawLine[..^1] : rawLine;

            if (lineUtf8.IsEmpty || IsAsciiWhitespaceOnly(lineUtf8))
            {
                buffer.Write(lineUtf8);
            }
            else if (this.owner.TryGetStaticRawUtf8(lineUtf8, out var rawPtr, out var rawLen))
            {
                var rawTransSpan = new ReadOnlySpan<byte>(rawPtr, rawLen);
                if (!rawTransSpan.SequenceEqual(lineUtf8))
                {
                    anyLineTranslated = true;
                }

                buffer.Write(rawTransSpan);
            }
            else
            {
                var lineHandled = false;
                if (this.translatedPatternIndex.Count > 0 &&
                    this.translatedPatternIndex.CanPossiblyMatchUtf8(lineUtf8))
                {
                    var lineText = Encoding.UTF8.GetString(lineUtf8);
                    if (this.TryApplyPatterns(lineText, out var translatedLine) &&
                        !string.Equals(translatedLine, lineText, StringComparison.Ordinal))
                    {
                        var lineTransUtf8 = Encoding.UTF8.GetBytes(translatedLine);
                        buffer.Write(lineTransUtf8);
                        anyLineTranslated = true;
                        lineHandled = true;
                    }
                }

                if (!lineHandled &&
                    lineUtf8.Length <= MaxDelimitedFallbackBytes &&
                    ContainsInlineListDelimiterUtf8(lineUtf8) &&
                    this.TryTranslateDelimitedListUtf8(lineUtf8, allowPatterns: true, out var lineDelimitedUtf8) &&
                    lineDelimitedUtf8 != null)
                {
                    buffer.Write(lineDelimitedUtf8);
                    anyLineTranslated = true;
                    lineHandled = true;
                }

                if (!lineHandled &&
                    CanAttemptColonCompositeUtf8(lineUtf8) &&
                    this.TryTranslateColonCompositeUtf8(lineUtf8, allowPatterns: true, out var lineColonUtf8) &&
                    lineColonUtf8 != null)
                {
                    buffer.Write(lineColonUtf8);
                    anyLineTranslated = true;
                    lineHandled = true;
                }

                if (!lineHandled)
                {
                    buffer.Write(lineUtf8);
                }
            }

            if (hasCr)
            {
                buffer.WriteByte((byte)'\r');
            }

            if (hasNewline)
            {
                buffer.WriteByte((byte)'\n');
                pos += nlRelIdx + 1;
            }
            else
            {
                break;
            }
        }

        if (!anyLineTranslated)
        {
            return false;
        }

        var result = buffer.ToArray();
        if (result.AsSpan().SequenceEqual(visibleUtf8))
        {
            return false;
        }

        translatedUtf8 = result;
        return true;
    }

    private bool TryTranslateDelimitedListUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        bool allowPatterns,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (visibleUtf8.Length < 4 || visibleUtf8.Length > MaxDelimitedFallbackBytes)
        {
            return false;
        }

        for (var i = 0; i < InlineListDelimitersUtf8.Length; i++)
        {
            var delimiter = InlineListDelimitersUtf8[i];
            if (visibleUtf8.IndexOf(delimiter) >= 0 &&
                this.TryTranslateWithSingleDelimiterUtf8(visibleUtf8, delimiter, allowPatterns, out translatedUtf8))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanAttemptColonCompositeUtf8(ReadOnlySpan<byte> utf8)
        => utf8.Length >= 4 &&
           utf8.Length <= MaxDelimitedFallbackBytes &&
           utf8.IndexOf(": "u8) > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsSentenceBreakUtf8(ReadOnlySpan<byte> utf8)
        => utf8.IndexOf(". "u8) >= 0 ||
           utf8.IndexOf("? "u8) >= 0 ||
           utf8.IndexOf("! "u8) >= 0;

    private bool TryTranslateSingleSegmentUtf8(
        ReadOnlySpan<byte> segment,
        bool allowPatterns,
        bool allowDelimited,
        out ReadOnlySpan<byte> translatedSpan,
        out byte[]? heapOwner)
    {
        heapOwner = null;
        if (this.owner.TryGetStaticRawUtf8(segment, out var rawPtr, out var rawLen) &&
            rawPtr != null &&
            rawLen > 0)
        {
            var candidate = new ReadOnlySpan<byte>(rawPtr, rawLen);
            if (!candidate.SequenceEqual(segment))
            {
                translatedSpan = candidate;
                return true;
            }
        }
        else if (allowPatterns &&
                 this.translatedPatternIndex.Count > 0 &&
                 this.translatedPatternIndex.CanPossiblyMatchUtf8(segment))
        {
            var segText = Encoding.UTF8.GetString(segment);
            if (this.TryApplyPatterns(segText, out var translatedText, allowSlotDelimitedFallback: allowDelimited) &&
                !string.IsNullOrEmpty(translatedText) &&
                !string.Equals(translatedText, segText, StringComparison.Ordinal))
            {
                heapOwner = Encoding.UTF8.GetBytes(translatedText);
                translatedSpan = heapOwner;
                return true;
            }
        }
        else if (allowDelimited &&
                 ContainsInlineListDelimiterUtf8(segment) &&
                 this.TryTranslateDelimitedListUtf8(segment, allowPatterns, out var delimitedUtf8) &&
                 delimitedUtf8 != null)
        {
            heapOwner = delimitedUtf8;
            translatedSpan = heapOwner;
            return true;
        }

        translatedSpan = segment;
        return false;
    }

    private bool TryTranslateColonCompositeUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        bool allowPatterns,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        if (!CanAttemptColonCompositeUtf8(visibleUtf8))
        {
            return false;
        }

        var colonIdx = visibleUtf8.IndexOf(": "u8);
        if (colonIdx <= 0 || colonIdx + 2 >= visibleUtf8.Length)
        {
            return false;
        }

        var prefix = visibleUtf8[..colonIdx];
        var prefixWithColon = visibleUtf8[..(colonIdx + 1)];
        var value = visibleUtf8[(colonIdx + 2)..];
        if (prefix.IsEmpty ||
            value.IsEmpty ||
            prefix.Length > 48 ||
            IsAsciiWhitespaceOnly(prefix) ||
            IsAsciiWhitespaceOnly(value) ||
            ContainsSentenceBreakUtf8(prefix))
        {
            return false;
        }

        var leftIncludesColon = false;
        byte[]? leftHeap = null;
        var leftChanged = this.TryTranslateSingleSegmentUtf8(prefixWithColon, allowPatterns: false, allowDelimited: false, out var leftSpan, out _);
        if (leftChanged)
        {
            leftIncludesColon = true;
        }
        else
        {
            leftChanged = this.TryTranslateSingleSegmentUtf8(prefix, allowPatterns, allowDelimited: false, out leftSpan, out leftHeap);
        }

        var rightChanged = this.TryTranslateSingleSegmentUtf8(value, allowPatterns, allowDelimited: true, out var rightSpan, out var rightHeap);
        if (!leftChanged && !rightChanged)
        {
            return false;
        }

        if (!rightChanged &&
            (ContainsSentenceBreakUtf8(value) || (value.Length > 64 && value[^1] == (byte)'.')))
        {
            return false;
        }

        ReadOnlySpan<byte> separator;
        if (leftIncludesColon)
        {
            var endsWithFullwidthColon = leftSpan.Length >= 3 &&
                                         leftSpan[^3] == 0xEF &&
                                         leftSpan[^2] == 0xBC &&
                                         leftSpan[^1] == 0x9A;
            var endsWithSpace = leftSpan.Length >= 1 && leftSpan[^1] == (byte)' ';
            separator = endsWithFullwidthColon || endsWithSpace ? ReadOnlySpan<byte>.Empty : " "u8;
        }
        else
        {
            separator = ": "u8;
        }

        var result = new byte[leftSpan.Length + separator.Length + rightSpan.Length];
        leftSpan.CopyTo(result);
        separator.CopyTo(result.AsSpan(leftSpan.Length));
        rightSpan.CopyTo(result.AsSpan(leftSpan.Length + separator.Length));

        if (result.AsSpan().SequenceEqual(visibleUtf8))
        {
            return false;
        }

        GC.KeepAlive(leftHeap);
        GC.KeepAlive(rightHeap);
        translatedUtf8 = result;
        return true;
    }

    private bool TryTranslateWithSingleDelimiterUtf8(
        ReadOnlySpan<byte> visibleUtf8,
        ReadOnlySpan<byte> delimiter,
        bool allowPatterns,
        out byte[]? translatedUtf8)
    {
        translatedUtf8 = null;
        var firstDelimIdx = visibleUtf8.IndexOf(delimiter);
        if (firstDelimIdx <= 0)
        {
            return false;
        }

        MemoryStream? buffer = null;
        var segmentCount = 0;
        var anyChanged = false;
        var pos = 0;

        try
        {
            while (pos <= visibleUtf8.Length)
            {
                if (++segmentCount > MaxDelimitedFallbackSegments)
                {
                    return false;
                }

                var remaining = visibleUtf8[pos..];
                var delimRelIdx = remaining.IndexOf(delimiter);
                var hasMore = delimRelIdx >= 0;
                var segment = hasMore ? remaining[..delimRelIdx] : remaining;
                if (segment.IsEmpty)
                {
                    return false;
                }

                if (this.owner.TryGetStaticRawUtf8(segment, out var rawPtr, out var rawLen))
                {
                    var rawTransSpan = new ReadOnlySpan<byte>(rawPtr, rawLen);
                    if (!rawTransSpan.SequenceEqual(segment))
                    {
                        anyChanged = true;
                    }

                    buffer ??= new MemoryStream(visibleUtf8.Length + 64);
                    buffer.Write(rawTransSpan);
                }
                else if (allowPatterns &&
                         this.translatedPatternIndex.Count > 0 &&
                         this.translatedPatternIndex.CanPossiblyMatchUtf8(segment))
                {
                    var segmentText = Encoding.UTF8.GetString(segment);
                    if (!this.TryApplyPatterns(segmentText, out var translatedSegment, allowSlotDelimitedFallback: false) ||
                        string.IsNullOrEmpty(translatedSegment))
                    {
                        return false;
                    }

                    if (!string.Equals(translatedSegment, segmentText, StringComparison.Ordinal))
                    {
                        anyChanged = true;
                    }

                    var segTransUtf8 = Encoding.UTF8.GetBytes(translatedSegment);
                    buffer ??= new MemoryStream(visibleUtf8.Length + 64);
                    buffer.Write(segTransUtf8);
                }
                else
                {
                    return false;
                }

                if (hasMore)
                {
                    buffer.Write(delimiter);
                    pos += delimRelIdx + delimiter.Length;
                }
                else
                {
                    break;
                }
            }

            if (segmentCount < 2 || !anyChanged || buffer is null)
            {
                return false;
            }

            var result = buffer.ToArray();
            if (result.AsSpan().SequenceEqual(visibleUtf8))
            {
                return false;
            }

            translatedUtf8 = result;
            return true;
        }
        finally
        {
            buffer?.Dispose();
        }
    }

    private string? TryFindExactStaticTranslation(string slotText)
        => this.TryTranslateTemplateSlot(slotText, allowDelimitedFallback: false);

    private string? TryFindExactOrDelimitedTemplateSlot(string slotText)
        => this.TryTranslateTemplateSlot(slotText, allowDelimitedFallback: true);

    private string? TryTranslateTemplateSlot(string slotText, bool allowDelimitedFallback)
    {
        if (this.owner.EntryCount == 0 || string.IsNullOrEmpty(slotText))
        {
            return null;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(slotText.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stackBuf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(slotText, stackBuf);
            return this.TryFindExactOrDelimitedSlotTranslation(stackBuf[..len], allowDelimitedFallback);
        }

        var heapBuf = Encoding.UTF8.GetBytes(slotText);
        return this.TryFindExactOrDelimitedSlotTranslation(heapBuf, allowDelimitedFallback);
    }

    private string? TryFindExactOrDelimitedSlotTranslation(ReadOnlySpan<byte> slotUtf8, bool allowDelimitedFallback)
    {
        if (this.owner.TryGetStaticRawUtf8(slotUtf8, out var ptr, out var byteLen))
        {
            return ptr != null && byteLen > 0
                ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, byteLen))
                : null;
        }

        if (allowDelimitedFallback &&
            slotUtf8.Length <= MaxDelimitedFallbackBytes &&
            ContainsInlineListDelimiterUtf8(slotUtf8) &&
            this.TryTranslateDelimitedListUtf8(slotUtf8, allowPatterns: true, out var delimitedUtf8) &&
            delimitedUtf8 != null)
        {
            return Encoding.UTF8.GetString(delimitedUtf8);
        }

        return null;
    }

    private bool TryApplyPatterns(string visibleText, out string translatedVisible, bool allowSlotDelimitedFallback = true)
    {
        Func<string, string?>? slotLookup = null;
        if (this.owner.EntryCount > 0)
        {
            slotLookup = allowSlotDelimitedFallback
                ? this.exactOrDelimitedSlotLookup
                : this.exactSlotLookup;
        }

        return this.translatedPatternIndex.TryApply(
            visibleText,
            slotLookup,
            out translatedVisible);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> utf8)
    {
        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\v' && b != (byte)'\f')
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsInlineListDelimiterUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length < 4 || utf8.IndexOf((byte)' ') < 0)
        {
            return false;
        }

        for (var i = 0; i < InlineListDelimitersUtf8.Length; i++)
        {
            if (utf8.IndexOf(InlineListDelimitersUtf8[i]) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
