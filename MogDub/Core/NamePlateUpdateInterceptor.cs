using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace MogDub.Core;

internal sealed class NamePlateHandlerListProxy : IReadOnlyList<INamePlateUpdateHandler>
{
    private readonly IReadOnlyList<INamePlateUpdateHandler> inner;
    private readonly NamePlateInterceptContext interceptContext;
    private readonly NamePlateUpdateInterceptor?[] wrappers;

    public NamePlateHandlerListProxy(
        IReadOnlyList<INamePlateUpdateHandler> inner,
        NamePlateInterceptContext interceptContext)
    {
        this.inner = inner;
        this.interceptContext = interceptContext;
        this.wrappers = new NamePlateUpdateInterceptor?[inner.Count];
    }

    public int Count => this.inner.Count;

    public INamePlateUpdateHandler this[int index] => this.GetOrCreate(index);

    public IEnumerator<INamePlateUpdateHandler> GetEnumerator()
    {
        for (var i = 0; i < this.inner.Count; i++)
        {
            yield return this.GetOrCreate(i);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    public void FinalizeTouchedParts()
    {
        for (var i = 0; i < this.wrappers.Length; i++)
        {
            this.wrappers[i]?.FinalizeTouchedParts();
        }
    }

    private NamePlateUpdateInterceptor GetOrCreate(int index)
    {
        var existing = this.wrappers[index];
        if (existing is not null)
        {
            return existing;
        }

        var created = new NamePlateUpdateInterceptor(this.inner[index], this.interceptContext);
        this.wrappers[index] = created;
        return created;
    }
}

internal sealed class NamePlateInterceptContext
{
    private long hitCountDelta;

    public string OwnerName { get; }

    public bool AllowTranslate { get; }

    public bool ShouldRecord { get; }

    public TranslationSnapshot? Snapshot { get; }

    public TextRecorder Recorder { get; }

    public long HitCountDelta => Volatile.Read(ref this.hitCountDelta);

    public NamePlateInterceptContext(
        string ownerName,
        bool allowTranslate,
        bool shouldRecord,
        TranslationSnapshot? snapshot,
        TextRecorder recorder)
    {
        this.OwnerName = ownerName;
        this.AllowTranslate = allowTranslate;
        this.ShouldRecord = shouldRecord;
        this.Snapshot = snapshot;
        this.Recorder = recorder;
    }

    public void IncrementHit() => Interlocked.Increment(ref this.hitCountDelta);
}

internal sealed unsafe class NamePlateUpdateInterceptor : INamePlateUpdateHandler
{
    private const string RecordKind = "NamePlate";

    [Flags]
    private enum TouchedPartsMask : byte
    {
        None = 0,
        Name = 1,
        Title = 2,
        FreeCompanyTag = 4,
    }

    private readonly INamePlateUpdateHandler inner;
    private readonly NamePlateInterceptContext ctx;

    private TouchedPartsMask touchedParts;
    private SeString? beforeNamePartsText;
    private (SeString, SeString)? beforeNamePartsWrap;
    private SeString? beforeTitlePartsText;
    private (SeString, SeString)? beforeTitlePartsWrap;
    private (SeString, SeString)? beforeTitlePartsOuterWrap;
    private SeString? beforeFcPartsText;
    private (SeString, SeString)? beforeFcPartsWrap;
    private (SeString, SeString)? beforeFcPartsOuterWrap;

    public NamePlateUpdateInterceptor(INamePlateUpdateHandler inner, NamePlateInterceptContext ctx)
    {
        this.inner = inner;
        this.ctx = ctx;
    }

    public ulong GameObjectId => this.inner.GameObjectId;

    public IGameObject? GameObject => this.inner.GameObject;

    public INamePlateInfoView InfoView => this.inner.InfoView;

    public int ArrayIndex => this.inner.ArrayIndex;

    public IBattleChara? BattleChara => this.inner.BattleChara;

    public IPlayerCharacter? PlayerCharacter => this.inner.PlayerCharacter;

    public nint NamePlateInfoAddress => this.inner.NamePlateInfoAddress;

    public nint NamePlateObjectAddress => this.inner.NamePlateObjectAddress;

    public NamePlateKind NamePlateKind => this.inner.NamePlateKind;

    public int UpdateFlags => this.inner.UpdateFlags;

    public uint TextColor
    {
        get => this.inner.TextColor;
        set => this.inner.TextColor = value;
    }

    public uint EdgeColor
    {
        get => this.inner.EdgeColor;
        set => this.inner.EdgeColor = value;
    }

    public int MarkerIconId
    {
        get => this.inner.MarkerIconId;
        set => this.inner.MarkerIconId = value;
    }

    public int NameIconId
    {
        get => this.inner.NameIconId;
        set => this.inner.NameIconId = value;
    }

    public int NamePlateIndex => this.inner.NamePlateIndex;

    public int DrawFlags => this.inner.DrawFlags;

    public int VisibilityFlags
    {
        get => this.inner.VisibilityFlags;
        set => this.inner.VisibilityFlags = value;
    }

    public bool IsUpdating => this.inner.IsUpdating;

    public bool IsPrefixTitle
    {
        get => this.inner.IsPrefixTitle;
        set => this.inner.IsPrefixTitle = value;
    }

    public bool DisplayTitle
    {
        get => this.inner.DisplayTitle;
        set => this.inner.DisplayTitle = value;
    }

    public SeString Name
    {
        get => this.inner.Name;
        set => this.inner.Name = this.ProcessSeStringForField(NamePlateStringField.Name, value, out _);
    }

    public NamePlateSimpleParts NameParts
    {
        get
        {
            var parts = this.inner.NameParts;
            if ((this.touchedParts & TouchedPartsMask.Name) == 0)
            {
                this.touchedParts |= TouchedPartsMask.Name;
                this.beforeNamePartsText = parts.Text;
                this.beforeNamePartsWrap = parts.TextWrap;
            }

            return parts;
        }
    }

    public SeString Title
    {
        get => this.inner.Title;
        set => this.inner.Title = this.ProcessSeStringForField(NamePlateStringField.Title, value, out _);
    }

    public NamePlateQuotedParts TitleParts
    {
        get
        {
            var parts = this.inner.TitleParts;
            if ((this.touchedParts & TouchedPartsMask.Title) == 0)
            {
                this.touchedParts |= TouchedPartsMask.Title;
                this.beforeTitlePartsText = parts.Text;
                this.beforeTitlePartsWrap = parts.TextWrap;
                this.beforeTitlePartsOuterWrap = parts.OuterWrap;
            }

            return parts;
        }
    }

    public SeString FreeCompanyTag
    {
        get => this.inner.FreeCompanyTag;
        set => this.inner.FreeCompanyTag = this.ProcessSeStringForField(NamePlateStringField.FreeCompanyTag, value, out _);
    }

    public NamePlateQuotedParts FreeCompanyTagParts
    {
        get
        {
            var parts = this.inner.FreeCompanyTagParts;
            if ((this.touchedParts & TouchedPartsMask.FreeCompanyTag) == 0)
            {
                this.touchedParts |= TouchedPartsMask.FreeCompanyTag;
                this.beforeFcPartsText = parts.Text;
                this.beforeFcPartsWrap = parts.TextWrap;
                this.beforeFcPartsOuterWrap = parts.OuterWrap;
            }

            return parts;
        }
    }

    public SeString StatusPrefix
    {
        get => this.inner.StatusPrefix;
        set => this.inner.StatusPrefix = this.ProcessSeStringForField(NamePlateStringField.StatusPrefix, value, out _);
    }

    public SeString TargetSuffix
    {
        get => this.inner.TargetSuffix;
        set => this.inner.TargetSuffix = this.ProcessSeStringForField(NamePlateStringField.TargetSuffix, value, out _);
    }

    public SeString LevelPrefix
    {
        get => this.inner.LevelPrefix;
        set => this.inner.LevelPrefix = this.ProcessSeStringForField(NamePlateStringField.LevelPrefix, value, out _);
    }

    public void RemoveName() => this.inner.RemoveName();

    public void RemoveTitle() => this.inner.RemoveTitle();

    public void RemoveFreeCompanyTag() => this.inner.RemoveFreeCompanyTag();

    public void RemoveStatusPrefix() => this.inner.RemoveStatusPrefix();

    public void RemoveTargetSuffix() => this.inner.RemoveTargetSuffix();

    public void RemoveLevelPrefix() => this.inner.RemoveLevelPrefix();

    public byte* GetFieldAsPointer(NamePlateStringField field) => this.inner.GetFieldAsPointer(field);

    public ReadOnlySpan<byte> GetFieldAsSpan(NamePlateStringField field) => this.inner.GetFieldAsSpan(field);

    public string GetFieldAsString(NamePlateStringField field) => this.inner.GetFieldAsString(field);

    public SeString GetFieldAsSeString(NamePlateStringField field) => this.inner.GetFieldAsSeString(field);

    public void SetField(NamePlateStringField field, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            this.inner.SetField(field, value);
            return;
        }

        if (this.ctx.ShouldRecord)
        {
            this.RecordPlainStringDiff(field, value);
        }

        if (this.ctx.AllowTranslate &&
            this.ctx.Snapshot is not null &&
            SeStringTranslationHelper.TryTranslateTextSegment(value, this.ctx.Snapshot, out var translated))
        {
            this.ctx.IncrementHit();
            this.inner.SetField(field, translated);
            return;
        }

        this.inner.SetField(field, value);
    }

    public void SetField(NamePlateStringField field, SeString value)
    {
        var processed = this.ProcessSeStringForField(field, value, out _);
        this.inner.SetField(field, processed);
    }

    public void SetField(NamePlateStringField field, ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            this.inner.SetField(field, value);
            return;
        }

        var trimmed = TrimTrailingNulls(value);
        if (trimmed.IsEmpty)
        {
            this.inner.SetField(field, value);
            return;
        }

        var parsed = SeString.Parse(trimmed);
        var processed = this.ProcessSeStringForField(field, parsed, out var changed);
        if (changed)
        {
            this.inner.SetField(field, processed.Encode());
            return;
        }

        this.inner.SetField(field, value);
    }

    public void SetField(NamePlateStringField field, byte* value)
    {
        if (value == null)
        {
            this.inner.SetField(field, value);
            return;
        }

        var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(value);
        if (span.IsEmpty)
        {
            this.inner.SetField(field, value);
            return;
        }

        var parsed = SeString.Parse(span);
        var processed = this.ProcessSeStringForField(field, parsed, out var changed);
        if (changed)
        {
            this.inner.SetField(field, processed.Encode());
            return;
        }

        this.inner.SetField(field, value);
    }

    public void RemoveField(NamePlateStringField field) => this.inner.RemoveField(field);

    public void FinalizeTouchedParts()
    {
        if (this.touchedParts == TouchedPartsMask.None)
        {
            return;
        }

        if ((this.touchedParts & TouchedPartsMask.Name) != 0)
        {
            var parts = this.inner.NameParts;
            if (!ReferenceEquals(parts.Text, this.beforeNamePartsText) && parts.Text is not null)
            {
                parts.Text = this.ProcessPartSeString(parts.Text, this.beforeNamePartsText);
            }

            if (parts.TextWrap is { } wrap && !IsSameWrap(wrap, this.beforeNamePartsWrap))
            {
                parts.TextWrap = this.ProcessWrapPair(wrap, this.beforeNamePartsWrap);
            }
        }

        if ((this.touchedParts & TouchedPartsMask.Title) != 0)
        {
            var parts = this.inner.TitleParts;
            if (!ReferenceEquals(parts.Text, this.beforeTitlePartsText) && parts.Text is not null)
            {
                parts.Text = this.ProcessPartSeString(parts.Text, this.beforeTitlePartsText);
            }

            if (parts.TextWrap is { } wrap && !IsSameWrap(wrap, this.beforeTitlePartsWrap))
            {
                parts.TextWrap = this.ProcessWrapPair(wrap, this.beforeTitlePartsWrap);
            }

            if (parts.OuterWrap is { } outerWrap && !IsSameWrap(outerWrap, this.beforeTitlePartsOuterWrap))
            {
                parts.OuterWrap = this.ProcessWrapPair(outerWrap, this.beforeTitlePartsOuterWrap);
            }
        }

        if ((this.touchedParts & TouchedPartsMask.FreeCompanyTag) != 0)
        {
            var parts = this.inner.FreeCompanyTagParts;
            if (!ReferenceEquals(parts.Text, this.beforeFcPartsText) && parts.Text is not null)
            {
                parts.Text = this.ProcessPartSeString(parts.Text, this.beforeFcPartsText);
            }

            if (parts.TextWrap is { } wrap && !IsSameWrap(wrap, this.beforeFcPartsWrap))
            {
                parts.TextWrap = this.ProcessWrapPair(wrap, this.beforeFcPartsWrap);
            }

            if (parts.OuterWrap is { } outerWrap && !IsSameWrap(outerWrap, this.beforeFcPartsOuterWrap))
            {
                parts.OuterWrap = this.ProcessWrapPair(outerWrap, this.beforeFcPartsOuterWrap);
            }
        }
    }

    private SeString ProcessSeStringForField(NamePlateStringField field, SeString value, out bool changed)
    {
        changed = false;
        if (value is null || value.Payloads.Count == 0)
        {
            return value!;
        }

        if (this.ctx.ShouldRecord)
        {
            this.RecordSeStringDiff(field, value);
        }

        if (this.ctx.AllowTranslate &&
            this.ctx.Snapshot is not null &&
            SeStringTranslationHelper.TryTranslateSeString(value, this.ctx.Snapshot, out var translated) &&
            translated is not null)
        {
            this.ctx.IncrementHit();
            changed = true;
            return translated;
        }

        return value;
    }

    private SeString ProcessPartSeString(SeString value, SeString? before)
    {
        if (this.ctx.ShouldRecord)
        {
            var excluded = this.BuildExclusionSet(before);
            this.RecordFilteredSeString(value, excluded);
        }

        if (this.ctx.AllowTranslate &&
            this.ctx.Snapshot is not null &&
            SeStringTranslationHelper.TryTranslateSeString(value, this.ctx.Snapshot, out var translated) &&
            translated is not null)
        {
            this.ctx.IncrementHit();
            return translated;
        }

        return value;
    }

    private (SeString, SeString) ProcessWrapPair((SeString, SeString) current, (SeString, SeString)? before)
    {
        var left = current.Item1;
        var right = current.Item2;

        if (left is not null && (!before.HasValue || !ReferenceEquals(left, before.Value.Item1)))
        {
            left = this.ProcessPartSeString(left, before?.Item1);
        }

        if (right is not null && (!before.HasValue || !ReferenceEquals(right, before.Value.Item2)))
        {
            right = this.ProcessPartSeString(right, before?.Item2);
        }

        return (left!, right!);
    }

    private void RecordPlainStringDiff(NamePlateStringField field, string value)
    {
        var excluded = this.BuildExclusionSet(this.SafeGetBeforeField(field));
        this.RecordFilteredSegmentText(value, excluded);
    }

    private void RecordSeStringDiff(NamePlateStringField field, SeString value)
    {
        var excluded = this.BuildExclusionSet(this.SafeGetBeforeField(field));
        this.RecordFilteredSeString(value, excluded);
    }

    private SeString? SafeGetBeforeField(NamePlateStringField field)
    {
        try
        {
            return this.inner.GetFieldAsSeString(field);
        }
        catch
        {
            return null;
        }
    }

    private HashSet<string> BuildExclusionSet(SeString? beforeField)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        AddSeStringLinesToSet(beforeField, excluded);

        try
        {
            var info = this.inner.InfoView;
            if (info is not null)
            {
                AddSeStringLinesToSet(info.Name, excluded);
                AddSeStringLinesToSet(info.Title, excluded);
                AddSeStringLinesToSet(info.QuotedTitle, excluded);
                AddSeStringLinesToSet(info.FreeCompanyTag, excluded);
                AddSeStringLinesToSet(info.QuotedFreeCompanyTag, excluded);
                AddSeStringLinesToSet(info.LevelText, excluded);
            }
        }
        catch
        {
            // Ignore InfoView read issues on partially initialized handlers
        }

        return excluded;
    }

    private void RecordFilteredSeString(SeString value, HashSet<string> excluded)
    {
        var payloads = value.Payloads;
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
            this.RecordFilteredSegmentText(segment, excluded);
        }
    }

    private void RecordFilteredSegmentText(string segment, HashSet<string> excluded)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return;
        }

        if (segment.IndexOf('\n') < 0)
        {
            if (!excluded.Contains(segment))
            {
                this.ctx.Recorder.RecordPlainText(this.ctx.OwnerName, segment, RecordKind, this.ctx.Snapshot);
            }

            return;
        }

        var pos = 0;
        while (pos < segment.Length)
        {
            var nlIdx = segment.IndexOf('\n', pos);
            var lineEnd = nlIdx >= 0 ? nlIdx : segment.Length;
            var hasCr = lineEnd > pos && segment[lineEnd - 1] == '\r';
            var contentEnd = hasCr ? lineEnd - 1 : lineEnd;
            var line = segment[pos..contentEnd];

            if (!string.IsNullOrWhiteSpace(line) && !excluded.Contains(line))
            {
                this.ctx.Recorder.RecordPlainText(this.ctx.OwnerName, line, RecordKind, this.ctx.Snapshot);
            }

            if (nlIdx < 0)
            {
                break;
            }

            pos = nlIdx + 1;
        }
    }

    private static void AddSeStringLinesToSet(SeString? seString, HashSet<string> set)
    {
        if (seString is null)
        {
            return;
        }

        var full = seString.TextValue;
        if (!string.IsNullOrWhiteSpace(full))
        {
            set.Add(full);
        }

        var payloads = seString.Payloads;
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
            if (string.IsNullOrWhiteSpace(segment))
            {
                continue;
            }

            set.Add(segment);
            if (segment.IndexOf('\n') < 0)
            {
                continue;
            }

            var pos = 0;
            while (pos < segment.Length)
            {
                var nlIdx = segment.IndexOf('\n', pos);
                var lineEnd = nlIdx >= 0 ? nlIdx : segment.Length;
                var hasCr = lineEnd > pos && segment[lineEnd - 1] == '\r';
                var contentEnd = hasCr ? lineEnd - 1 : lineEnd;
                var line = segment[pos..contentEnd];
                if (!string.IsNullOrWhiteSpace(line))
                {
                    set.Add(line);
                }

                if (nlIdx < 0)
                {
                    break;
                }

                pos = nlIdx + 1;
            }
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

    private static ReadOnlySpan<byte> TrimTrailingNulls(ReadOnlySpan<byte> span)
    {
        var end = span.Length;
        while (end > 0 && span[end - 1] == 0)
        {
            end--;
        }

        return span[..end];
    }

    private static bool IsSameWrap((SeString, SeString) current, (SeString, SeString)? before)
    {
        return before.HasValue &&
               ReferenceEquals(current.Item1, before.Value.Item1) &&
               ReferenceEquals(current.Item2, before.Value.Item2);
    }
}
