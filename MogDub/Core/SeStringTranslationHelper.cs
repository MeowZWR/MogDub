using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace MogDub.Core;

internal sealed class SeStringFieldState
{
    public SeString? Original;
    public SeString? CachedTranslated;
    public SeString? LastApplied;
    public TranslationSnapshot? LastSnapshot;
    public SeString? LastRecordedOriginal;
    public string? LastRecordedText;

    public void ClearTranslationCache()
    {
        this.CachedTranslated = null;
        this.LastApplied = null;
        this.LastSnapshot = null;
    }

    public void ClearRecordingState()
    {
        this.LastRecordedOriginal = null;
        this.LastRecordedText = null;
    }

    public void Reset()
    {
        this.Original = null;
        this.ClearTranslationCache();
        this.ClearRecordingState();
    }
}

internal static class SeStringTranslationHelper
{
    public static bool ShouldRecordForPlugin(Configuration configuration, string ownerName)
    {
        if (!configuration.RecordingEnabled)
        {
            return false;
        }

        var target = configuration.RecordingTargetPlugin;
        return !string.IsNullOrWhiteSpace(target) &&
               string.Equals(target, ownerName, StringComparison.OrdinalIgnoreCase);
    }

    public static bool ProcessField<TTarget>(
        TTarget target,
        SeStringFieldState fieldState,
        string ownerName,
        string kind,
        SeString? current,
        Action<TTarget, SeString> setField,
        bool allowTranslate,
        bool shouldRecord,
        TranslationSnapshot? snapshot,
        TextRecorder recorder,
        ref long hitCounter,
        bool countCachedHit = false)
    {
        var externalContentUnchanged = false;

        if (fieldState.LastApplied is not null)
        {
            if (!ReferenceEquals(current, fieldState.LastApplied))
            {
                if (current is not null && AreSeStringsEqual(fieldState.Original, current))
                {
                    fieldState.Original = current;
                    fieldState.LastApplied = null;
                    externalContentUnchanged = true;
                }
                else
                {
                    fieldState.Reset();
                    fieldState.Original = current;
                }
            }
        }
        else if (!ReferenceEquals(current, fieldState.Original))
        {
            if (current is not null && AreSeStringsEqual(fieldState.Original, current))
            {
                fieldState.Original = current;
                externalContentUnchanged = true;
            }
            else
            {
                fieldState.Reset();
                fieldState.Original = current;
            }
        }

        var original = fieldState.Original;
        if (original is null)
        {
            fieldState.Reset();
            return false;
        }

        if (shouldRecord)
        {
            if (!externalContentUnchanged || fieldState.LastRecordedText is null)
            {
                RecordIfChanged(ownerName, kind, original, fieldState, recorder, snapshot);
            }
        }
        else if (fieldState.LastRecordedOriginal is not null || fieldState.LastRecordedText is not null)
        {
            fieldState.ClearRecordingState();
        }

        if (!allowTranslate || snapshot is null)
        {
            if (fieldState.LastApplied is not null && ReferenceEquals(current, fieldState.LastApplied))
            {
                setField(target, original);
            }

            fieldState.ClearTranslationCache();
            return false;
        }

        if (ReferenceEquals(fieldState.LastSnapshot, snapshot))
        {
            if (fieldState.CachedTranslated is not null)
            {
                if (!ReferenceEquals(current, fieldState.CachedTranslated))
                {
                    setField(target, fieldState.CachedTranslated);
                }

                fieldState.LastApplied = fieldState.CachedTranslated;
                if (countCachedHit)
                {
                    Interlocked.Increment(ref hitCounter);
                }

                return true;
            }

            fieldState.LastApplied = null;
            return false;
        }

        fieldState.LastSnapshot = snapshot;

        if (TryTranslateSeString(original, snapshot, out var translatedSeString) && translatedSeString is not null)
        {
            setField(target, translatedSeString);
            fieldState.CachedTranslated = translatedSeString;
            fieldState.LastApplied = translatedSeString;
            Interlocked.Increment(ref hitCounter);
            return true;
        }

        if (fieldState.LastApplied is not null && ReferenceEquals(current, fieldState.LastApplied))
        {
            setField(target, original);
        }

        fieldState.CachedTranslated = null;
        fieldState.LastApplied = null;
        return false;
    }

    public static void RestoreIfApplied<TTarget>(
        TTarget target,
        SeStringFieldState fieldState,
        Func<TTarget, SeString?> getField,
        Action<TTarget, SeString> setField)
    {
        try
        {
            if (fieldState.LastApplied is not null &&
                fieldState.Original is not null &&
                ReferenceEquals(getField(target), fieldState.LastApplied))
            {
                setField(target, fieldState.Original);
            }
        }
        catch
        {
            // Ignore teardown errors on already-disposed Dalamud objects
        }
        finally
        {
            fieldState.ClearTranslationCache();
        }
    }

    public static bool AreSeStringsEqual(SeString? left, SeString? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        var leftPayloads = left.Payloads;
        var rightPayloads = right.Payloads;
        if (ReferenceEquals(leftPayloads, rightPayloads))
        {
            return true;
        }

        if (leftPayloads is null || rightPayloads is null || leftPayloads.Count != rightPayloads.Count)
        {
            return false;
        }

        for (var i = 0; i < leftPayloads.Count; i++)
        {
            if (!ArePayloadsEqual(leftPayloads[i], rightPayloads[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static void RecordTextSegments(
        SeString original,
        string ownerName,
        string kind,
        TextRecorder recorder,
        TranslationSnapshot? snapshot)
    {
        var payloads = original.Payloads;
        if (payloads is null || payloads.Count == 0)
        {
            return;
        }

        var i = 0;
        while (i < payloads.Count)
        {
            if (payloads[i] is not TextPayload)
            {
                i++;
                continue;
            }

            var runStart = i;
            while (i < payloads.Count && payloads[i] is TextPayload)
            {
                i++;
            }

            var segment = CombineTextPayloads(payloads, runStart, i);
            if (!string.IsNullOrWhiteSpace(segment))
            {
                recorder.RecordPlainText(ownerName, segment, kind, snapshot);
            }
        }
    }

    public static bool TryTranslateSeString(
        SeString original,
        TranslationSnapshot snapshot,
        out SeString? translated)
    {
        var payloads = original.Payloads;
        if (payloads is null || payloads.Count == 0)
        {
            translated = null;
            return false;
        }

        List<Payload>? rebuilt = null;
        var anyChanged = false;
        var i = 0;

        while (i < payloads.Count)
        {
            if (payloads[i] is not TextPayload)
            {
                rebuilt?.Add(payloads[i]);
                i++;
                continue;
            }

            var runStart = i;
            while (i < payloads.Count && payloads[i] is TextPayload)
            {
                i++;
            }

            var segment = CombineTextPayloads(payloads, runStart, i);
            if (!string.IsNullOrEmpty(segment) &&
                TryTranslateTextSegment(segment, snapshot, out var translatedSegment))
            {
                if (rebuilt is null)
                {
                    rebuilt = new List<Payload>(payloads.Count);
                    for (var prev = 0; prev < runStart; prev++)
                    {
                        rebuilt.Add(payloads[prev]);
                    }
                }

                rebuilt.Add(new TextPayload(translatedSegment));
                anyChanged = true;
            }
            else if (rebuilt is not null)
            {
                for (var j = runStart; j < i; j++)
                {
                    rebuilt.Add(payloads[j]);
                }
            }
        }

        if (!anyChanged || rebuilt is null)
        {
            translated = null;
            return false;
        }

        translated = new SeString(rebuilt);
        return true;
    }

    private static void RecordIfChanged(
        string ownerName,
        string kind,
        SeString original,
        SeStringFieldState fieldState,
        TextRecorder recorder,
        TranslationSnapshot? snapshot)
    {
        if (ReferenceEquals(fieldState.LastRecordedOriginal, original))
        {
            return;
        }

        fieldState.LastRecordedOriginal = original;

        var plainValue = original.TextValue;
        if (string.IsNullOrWhiteSpace(plainValue) ||
            string.Equals(fieldState.LastRecordedText, plainValue, StringComparison.Ordinal))
        {
            return;
        }

        fieldState.LastRecordedText = plainValue;
        RecordTextSegments(original, ownerName, kind, recorder, snapshot);
    }

    private static bool ArePayloadsEqual(Payload left, Payload right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.GetType() != right.GetType())
        {
            return false;
        }

        switch (left)
        {
            case TextPayload leftText:
                return string.Equals(leftText.Text, ((TextPayload)right).Text, StringComparison.Ordinal);
            case IconPayload leftIcon:
                return leftIcon.Icon == ((IconPayload)right).Icon;
            case UIForegroundPayload leftFg:
            {
                var rightFg = (UIForegroundPayload)right;
                return leftFg.ColorKey == rightFg.ColorKey && leftFg.IsEnabled == rightFg.IsEnabled;
            }
            case UIGlowPayload leftGlow:
            {
                var rightGlow = (UIGlowPayload)right;
                return leftGlow.ColorKey == rightGlow.ColorKey && leftGlow.IsEnabled == rightGlow.IsEnabled;
            }
            case NewLinePayload:
                return true;
            default:
                return left.Encode().AsSpan().SequenceEqual(right.Encode());
        }
    }

    private static string CombineTextPayloads(IReadOnlyList<Payload> payloads, int start, int end)
    {
        if (end - start == 1)
        {
            return ((TextPayload)payloads[start]).Text ?? string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var text = ((TextPayload)payloads[i]).Text;
            if (!string.IsNullOrEmpty(text))
            {
                sb.Append(text);
            }
        }

        return sb.ToString();
    }

    internal static bool TryTranslateTextSegment(
        string segmentText,
        TranslationSnapshot snapshot,
        out string translated)
    {
        if (snapshot.TryTranslatePlainText(segmentText, out translated))
        {
            return true;
        }

        if (segmentText.IndexOf('\n') < 0)
        {
            translated = string.Empty;
            return false;
        }

        var sb = new StringBuilder(segmentText.Length);
        var anyLineTranslated = false;
        var pos = 0;

        while (pos < segmentText.Length)
        {
            var nlIdx = segmentText.IndexOf('\n', pos);
            var lineEnd = nlIdx >= 0 ? nlIdx : segmentText.Length;
            var hasCr = lineEnd > pos && segmentText[lineEnd - 1] == '\r';
            var contentEnd = hasCr ? lineEnd - 1 : lineEnd;
            var line = segmentText[pos..contentEnd];

            if (!string.IsNullOrWhiteSpace(line) &&
                snapshot.TryTranslatePlainText(line, out var translatedLine))
            {
                sb.Append(translatedLine);
                anyLineTranslated = true;
            }
            else
            {
                sb.Append(line);
            }

            if (hasCr)
            {
                sb.Append('\r');
            }

            if (nlIdx >= 0)
            {
                sb.Append('\n');
                pos = nlIdx + 1;
            }
            else
            {
                break;
            }
        }

        if (!anyLineTranslated)
        {
            translated = string.Empty;
            return false;
        }

        var candidate = sb.ToString();
        if (string.Equals(candidate, segmentText, StringComparison.Ordinal))
        {
            translated = string.Empty;
            return false;
        }

        translated = candidate;
        return true;
    }
}
