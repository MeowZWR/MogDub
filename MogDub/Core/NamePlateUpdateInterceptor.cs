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
    private sealed class PooledEnumerator : IEnumerator<INamePlateUpdateHandler>
    {
        private readonly NamePlateHandlerListProxy owner;
        private readonly bool isPooled;
        private int index = -1;

        public PooledEnumerator(NamePlateHandlerListProxy owner, bool isPooled)
        {
            this.owner = owner;
            this.isPooled = isPooled;
        }

        public INamePlateUpdateHandler Current => this.owner.GetOrCreate(this.index);

        object IEnumerator.Current => this.Current;

        public bool MoveNext()
        {
            var next = this.index + 1;
            if (next < this.owner.count)
            {
                this.index = next;
                return true;
            }

            return false;
        }

        public void Reset() => this.index = -1;

        public void Dispose()
        {
            this.index = -1;
            if (this.isPooled)
            {
                this.owner.enumeratorInUse = false;
            }
        }
    }

    private readonly NamePlateInterceptContext interceptContext = new();
    private readonly PooledEnumerator pooledEnumerator;

    private IReadOnlyList<INamePlateUpdateHandler>? inner;
    private int count;
    private NamePlateUpdateInterceptor?[] wrapperPool = Array.Empty<NamePlateUpdateInterceptor?>();
    private bool[] activeFlags = Array.Empty<bool>();
    private int[] activeIndices = Array.Empty<int>();
    private int activeCount;
    private bool enumeratorInUse;

    public NamePlateHandlerListProxy()
    {
        this.pooledEnumerator = new PooledEnumerator(this, isPooled: true);
    }

    public long HitCountDelta => this.interceptContext.HitCountDelta;

    public int Count => this.count;

    public INamePlateUpdateHandler this[int index] => this.GetOrCreate(index);

    public void Reset(
        IReadOnlyList<INamePlateUpdateHandler> innerList,
        string ownerName,
        bool allowTranslate,
        bool shouldRecord,
        TranslationSnapshot? snapshot,
        TextRecorder recorder)
    {
        this.inner = innerList;
        this.count = innerList.Count;
        this.activeCount = 0;
        this.enumeratorInUse = false;
        this.interceptContext.Reset(ownerName, allowTranslate, shouldRecord, snapshot, recorder);

        if (this.wrapperPool.Length < this.count)
        {
            Array.Resize(ref this.wrapperPool, this.count);
            this.activeFlags = new bool[this.count];
            this.activeIndices = new int[this.count];
        }
    }

    public void Clear()
    {
        for (var i = 0; i < this.activeCount; i++)
        {
            var idx = this.activeIndices[i];
            this.wrapperPool[idx]?.Clear();
            this.activeFlags[idx] = false;
        }

        this.activeCount = 0;
        this.inner = null;
        this.count = 0;
        this.enumeratorInUse = false;
        this.interceptContext.Clear();
    }

    public IEnumerator<INamePlateUpdateHandler> GetEnumerator()
    {
        if (!this.enumeratorInUse)
        {
            this.enumeratorInUse = true;
            this.pooledEnumerator.Reset();
            return this.pooledEnumerator;
        }

        return new PooledEnumerator(this, isPooled: false);
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    public void FinalizeTouchedParts()
    {
        if (!this.interceptContext.AnyPartsTouched)
        {
            return;
        }

        for (var i = 0; i < this.activeCount; i++)
        {
            this.wrapperPool[this.activeIndices[i]]?.FinalizeTouchedParts();
        }
    }

    private NamePlateUpdateInterceptor GetOrCreate(int index)
    {
        var wrapper = this.wrapperPool[index];
        if (wrapper is null)
        {
            wrapper = new NamePlateUpdateInterceptor(this.interceptContext);
            this.wrapperPool[index] = wrapper;
        }

        if (!this.activeFlags[index])
        {
            wrapper.Reset(this.inner![index]);
            this.activeFlags[index] = true;
            this.activeIndices[this.activeCount++] = index;
        }

        return wrapper;
    }
}

internal sealed class NamePlateInterceptContext
{
    private long hitCountDelta;

    public string OwnerName { get; private set; } = string.Empty;

    public bool AllowTranslate { get; private set; }

    public bool ShouldRecord { get; private set; }

    public TranslationSnapshot? Snapshot { get; private set; }

    public TextRecorder? Recorder { get; private set; }

    public bool AnyPartsTouched { get; set; }

    public long HitCountDelta => this.hitCountDelta;

    public void Reset(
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
        this.AnyPartsTouched = false;
        this.hitCountDelta = 0;
    }

    public void Clear()
    {
        this.OwnerName = string.Empty;
        this.AllowTranslate = false;
        this.ShouldRecord = false;
        this.Snapshot = null;
        this.Recorder = null;
        this.AnyPartsTouched = false;
        this.hitCountDelta = 0;
    }

    public void IncrementHit() => this.hitCountDelta++;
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

    private readonly NamePlateInterceptContext ctx;
    private INamePlateUpdateHandler inner = null!;

    private TouchedPartsMask touchedParts;
    private SeString? beforeNamePartsText;
    private (SeString, SeString)? beforeNamePartsWrap;
    private SeString? beforeTitlePartsText;
    private (SeString, SeString)? beforeTitlePartsWrap;
    private (SeString, SeString)? beforeTitlePartsOuterWrap;
    private SeString? beforeFcPartsText;
    private (SeString, SeString)? beforeFcPartsWrap;
    private (SeString, SeString)? beforeFcPartsOuterWrap;

    private HashSet<string>? infoViewExclusionCache;
    private HashSet<string>? fieldBeforeExclusionCache;
    private bool infoViewExclusionPopulated;

    public NamePlateUpdateInterceptor(NamePlateInterceptContext ctx)
    {
        this.ctx = ctx;
    }

    public void Reset(INamePlateUpdateHandler innerHandler)
    {
        this.inner = innerHandler;
    }

    public void Clear()
    {
        this.inner = null!;
        this.touchedParts = TouchedPartsMask.None;
        this.beforeNamePartsText = null;
        this.beforeNamePartsWrap = null;
        this.beforeTitlePartsText = null;
        this.beforeTitlePartsWrap = null;
        this.beforeTitlePartsOuterWrap = null;
        this.beforeFcPartsText = null;
        this.beforeFcPartsWrap = null;
        this.beforeFcPartsOuterWrap = null;
        if (this.infoViewExclusionPopulated)
        {
            this.infoViewExclusionCache?.Clear();
            this.infoViewExclusionPopulated = false;
        }

        this.fieldBeforeExclusionCache?.Clear();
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
                this.ctx.AnyPartsTouched = true;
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
                this.ctx.AnyPartsTouched = true;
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
                this.ctx.AnyPartsTouched = true;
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

        if (!this.ctx.ShouldRecord)
        {
            if (!this.ctx.AllowTranslate || this.ctx.Snapshot is null)
            {
                this.inner.SetField(field, value);
                return;
            }

            if (this.TryHandlePlainUtf8Fast(field, trimmed, out var handled))
            {
                return;
            }

            if (handled)
            {
                this.inner.SetField(field, value);
                return;
            }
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

        if (!this.ctx.ShouldRecord)
        {
            if (!this.ctx.AllowTranslate || this.ctx.Snapshot is null)
            {
                this.inner.SetField(field, value);
                return;
            }

            if (this.TryHandlePlainUtf8Fast(field, span, out var handled))
            {
                return;
            }

            if (handled)
            {
                this.inner.SetField(field, value);
                return;
            }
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
            this.PrepareExclusionState(before);
            this.RecordFilteredSeString(value);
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

    private bool TryHandlePlainUtf8Fast(NamePlateStringField field, ReadOnlySpan<byte> trimmed, out bool definitivelyUnmatched)
    {
        definitivelyUnmatched = false;
        if (trimmed.IndexOf((byte)0x02) >= 0)
        {
            return false;
        }

        if (this.ctx.Snapshot!.TryGetRawTranslation(trimmed, out var translatedPtr, out var translatedLen) &&
            translatedPtr != null &&
            translatedLen > 0)
        {
            var translatedSpan = new ReadOnlySpan<byte>(translatedPtr, translatedLen);
            if (!translatedSpan.SequenceEqual(trimmed) && !IsAsciiWhitespaceOnly(translatedSpan))
            {
                this.ctx.IncrementHit();
                this.inner.SetField(field, translatedSpan);
                return true;
            }
        }

        if (trimmed.IndexOf((byte)'\n') < 0)
        {
            definitivelyUnmatched = true;
        }

        return false;
    }

    private void RecordPlainStringDiff(NamePlateStringField field, string value)
    {
        this.PrepareExclusionState(this.SafeGetBeforeField(field));
        this.RecordFilteredSegmentText(value);
    }

    private void RecordSeStringDiff(NamePlateStringField field, SeString value)
    {
        this.PrepareExclusionState(this.SafeGetBeforeField(field));
        this.RecordFilteredSeString(value);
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

    private void PrepareExclusionState(SeString? beforeField)
    {
        if (!this.infoViewExclusionPopulated)
        {
            this.infoViewExclusionPopulated = true;
            this.infoViewExclusionCache ??= new HashSet<string>(StringComparer.Ordinal);
            this.infoViewExclusionCache.Clear();

            try
            {
                var info = this.inner.InfoView;
                if (info is not null)
                {
                    AddSeStringLinesToSet(info.Name, this.infoViewExclusionCache);
                    AddSeStringLinesToSet(info.Title, this.infoViewExclusionCache);
                    AddSeStringLinesToSet(info.QuotedTitle, this.infoViewExclusionCache);
                    AddSeStringLinesToSet(info.FreeCompanyTag, this.infoViewExclusionCache);
                    AddSeStringLinesToSet(info.QuotedFreeCompanyTag, this.infoViewExclusionCache);
                    AddSeStringLinesToSet(info.LevelText, this.infoViewExclusionCache);
                }
            }
            catch
            {
                // Ignore InfoView read issues on partially initialized handlers
            }
        }

        this.fieldBeforeExclusionCache?.Clear();
        if (beforeField is not null)
        {
            this.fieldBeforeExclusionCache ??= new HashSet<string>(StringComparer.Ordinal);
            AddSeStringLinesToSet(beforeField, this.fieldBeforeExclusionCache);
        }
    }

    private bool IsExcluded(string text)
    {
        return (this.infoViewExclusionCache is not null && this.infoViewExclusionCache.Contains(text)) ||
               (this.fieldBeforeExclusionCache is not null && this.fieldBeforeExclusionCache.Contains(text));
    }

    private void RecordFilteredSeString(SeString value)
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
            this.RecordFilteredSegmentText(segment);
        }
    }

    private void RecordFilteredSegmentText(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || this.ctx.Recorder is null)
        {
            return;
        }

        if (segment.IndexOf('\n') < 0)
        {
            if (!this.IsExcluded(segment))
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

            if (!string.IsNullOrWhiteSpace(line) && !this.IsExcluded(line))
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

    private static bool IsAsciiWhitespaceOnly(ReadOnlySpan<byte> utf8)
    {
        for (var i = 0; i < utf8.Length; i++)
        {
            var b = utf8[i];
            if (b != (byte)' ' && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
            {
                return false;
            }
        }

        return true;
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
