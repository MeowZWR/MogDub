using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed class DtrBarTranslator : IDisposable
{
    private const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PruneIntervalFrames = 600;

    private sealed class TrackedFieldState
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

    private sealed class TrackedDtrEntryState
    {
        public readonly TrackedFieldState Tooltip = new();
        public readonly TrackedFieldState Text = new();
    }

    private readonly IDtrBar dtrBar;
    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly TextRecorder recorder;
    private readonly IPluginLog log;

    private readonly ConditionalWeakTable<object, TrackedDtrEntryState> trackedEntries = new();
    private readonly List<WeakReference<object>> entryRefs = new();
    private readonly HashSet<string> frameOwners = new(StringComparer.OrdinalIgnoreCase);

    private volatile HashSet<string> detectedOwners = new(StringComparer.OrdinalIgnoreCase);

    private Type? cachedEntryType;
    private PropertyInfo? ownerPluginProperty;
    private FieldInfo? ownerPluginField;
    private Type? cachedLocalPluginType;
    private PropertyInfo? localPluginInternalNameProperty;
    private bool reflectionInitialized;

    private int detectedEntryCount;
    private int activeTranslatedEntryCount;
    private long tooltipTranslationHitCount;
    private long textTranslationHitCount;
    private int updateFrameCounter;
    private int disposed;

    public bool IsHealthy { get; private set; }

    public string StatusMessage { get; private set; } = "未初始化";

    public int DetectedEntryCount => Volatile.Read(ref this.detectedEntryCount);

    public int ActiveTranslatedEntryCount => Volatile.Read(ref this.activeTranslatedEntryCount);

    public long TooltipTranslationHitCount => Volatile.Read(ref this.tooltipTranslationHitCount);

    public long TextTranslationHitCount => Volatile.Read(ref this.textTranslationHitCount);

    public DtrBarTranslator(
        IDtrBar dtrBar,
        Configuration configuration,
        TranslationRepository repository,
        TextRecorder recorder,
        IPluginLog log)
    {
        this.dtrBar = dtrBar;
        this.configuration = configuration;
        this.repository = repository;
        this.recorder = recorder;
        this.log = log;

        this.TryInitializeReflectionFromAssembly();
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref this.tooltipTranslationHitCount, 0);
        Interlocked.Exchange(ref this.textTranslationHitCount, 0);
    }

    public bool HasDtrEntry(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        return this.detectedOwners.Contains(internalName);
    }

    public void Update()
    {
        if (Volatile.Read(ref this.disposed) != 0 || !this.IsHealthy)
        {
            return;
        }

        var detectedCount = 0;
        var activeCount = 0;
        this.frameOwners.Clear();

        try
        {
            var entries = this.dtrBar.Entries;
            if (entries is null)
            {
                this.PublishFrameMetrics(detectedCount: 0, activeCount: 0, hasOwners: false);
                return;
            }

            foreach (var rawEntry in entries)
            {
                if (rawEntry is not IDtrBarEntry entry)
                {
                    continue;
                }

                if (!this.TryResolveOwnerPluginName(entry, out var ownerName))
                {
                    if (!this.IsHealthy)
                    {
                        this.PublishFrameMetrics(detectedCount: 0, activeCount: 0, hasOwners: false);
                        return;
                    }

                    continue;
                }

                if (string.IsNullOrWhiteSpace(ownerName) ||
                    string.Equals(ownerName, "MogDub", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                detectedCount++;
                this.frameOwners.Add(ownerName);

                var state = this.GetOrTrackState(entry);
                var isPluginEnabled = this.configuration.GlobalEnabled &&
                                      (this.configuration.DisabledPlugins is null || !this.configuration.DisabledPlugins.Contains(ownerName)) &&
                                      this.configuration.IsDtrTranslationEnabled(ownerName);
                var shouldRecord = this.ShouldRecordForPlugin(ownerName);
                var snapshot = isPluginEnabled || shouldRecord
                    ? this.repository.GetSnapshot(ownerName)
                    : null;

                var tooltipActive = false;
                var textActive = false;

                try
                {
                    tooltipActive = this.ProcessField(
                        entry,
                        state.Tooltip,
                        ownerName,
                        kind: "DtrTooltip",
                        current: entry.Tooltip,
                        setField: static (e, value) => e.Tooltip = value,
                        allowTranslate: isPluginEnabled && this.configuration.EnableDtrTooltipTranslation,
                        shouldRecord: shouldRecord,
                        snapshot: snapshot,
                        hitCounter: ref this.tooltipTranslationHitCount);

                    textActive = this.ProcessField(
                        entry,
                        state.Text,
                        ownerName,
                        kind: "DtrText",
                        current: entry.Text,
                        setField: static (e, value) => e.Text = value,
                        allowTranslate: isPluginEnabled && this.configuration.EnableDtrTextTranslation,
                        shouldRecord: shouldRecord,
                        snapshot: snapshot,
                        hitCounter: ref this.textTranslationHitCount);
                }
                catch (Exception ex)
                {
                    this.log.Debug($"[MogDub] 处理 DTR 条目（{ownerName}）时跳过异常: {ex.Message}");
                }

                if (tooltipActive || textActive)
                {
                    activeCount++;
                }
            }
        }
        catch (Exception ex)
        {
            this.TripCircuit($"遍历 IDtrBar.Entries 异常: {ex.Message}");
            this.PublishFrameMetrics(detectedCount: 0, activeCount: 0, hasOwners: false);
            return;
        }

        this.PublishFrameMetrics(detectedCount, activeCount, hasOwners: this.frameOwners.Count > 0);

        this.updateFrameCounter++;
        if (this.updateFrameCounter >= PruneIntervalFrames)
        {
            this.updateFrameCounter = 0;
            this.PruneDeadEntryRefs();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        try
        {
            var entries = this.dtrBar.Entries;
            if (entries is not null)
            {
                foreach (var rawEntry in entries)
                {
                    if (rawEntry is IDtrBarEntry entry)
                    {
                        this.RestoreEntryIfTracked(entry);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] Dispose 还原当前 DTR 条目时异常: {ex.Message}");
        }

        for (var i = this.entryRefs.Count - 1; i >= 0; i--)
        {
            if (this.entryRefs[i].TryGetTarget(out var target) && target is IDtrBarEntry entry)
            {
                this.RestoreEntryIfTracked(entry);
            }
        }

        this.entryRefs.Clear();
        this.frameOwners.Clear();
        this.detectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Volatile.Write(ref this.detectedEntryCount, 0);
        Volatile.Write(ref this.activeTranslatedEntryCount, 0);
    }

    private void TryInitializeReflectionFromAssembly()
    {
        try
        {
            var entryType = this.dtrBar.GetType().Assembly.GetType("Dalamud.Game.Gui.Dtr.DtrBarEntry");
            if (entryType is null)
            {
                // Defer reflection initialization until an actual DtrBarEntry instance is observed
                this.IsHealthy = true;
                this.StatusMessage = "正常";
                return;
            }

            if (!this.InitializeReflectionForEntryType(entryType))
            {
                return;
            }

            this.IsHealthy = true;
            this.StatusMessage = "正常";
        }
        catch (Exception ex)
        {
            this.TripCircuit($"DTR 反射探测异常: {ex.Message}");
        }
    }

    private bool InitializeReflectionForEntryType(Type entryType)
    {
        var ownerProp = entryType.GetProperty("OwnerPlugin", InstanceAll);
        FieldInfo? ownerField = null;
        if (ownerProp is null)
        {
            ownerField = entryType.GetField("OwnerPlugin", InstanceAll) ??
                         entryType.GetField("<OwnerPlugin>k__BackingField", InstanceAll);
        }

        if (ownerProp is null && ownerField is null)
        {
            this.TripCircuit($"未找到 {entryType.FullName}.OwnerPlugin 属性");
            return false;
        }

        var ownerDeclaredType = ownerProp?.PropertyType ?? ownerField!.FieldType;
        var internalNameProp = ownerDeclaredType.GetProperty("InternalName", InstanceAll);

        this.cachedEntryType = entryType;
        this.ownerPluginProperty = ownerProp;
        this.ownerPluginField = ownerField;
        if (internalNameProp is not null)
        {
            this.cachedLocalPluginType = ownerDeclaredType;
            this.localPluginInternalNameProperty = internalNameProp;
        }

        this.reflectionInitialized = true;
        return true;
    }

    private bool TryResolveOwnerPluginName(IDtrBarEntry entry, out string ownerName)
    {
        ownerName = string.Empty;

        try
        {
            var entryType = entry.GetType();
            if (!this.reflectionInitialized || this.cachedEntryType != entryType)
            {
                if (!this.InitializeReflectionForEntryType(entryType))
                {
                    return false;
                }
            }

            var ownerPlugin = this.ownerPluginProperty is not null
                ? this.ownerPluginProperty.GetValue(entry)
                : this.ownerPluginField?.GetValue(entry);

            if (ownerPlugin is null)
            {
                return false;
            }

            var ownerType = ownerPlugin.GetType();
            if (this.localPluginInternalNameProperty is null ||
                (this.cachedLocalPluginType is not null && !this.cachedLocalPluginType.IsAssignableFrom(ownerType)))
            {
                var nameProp = ownerType.GetProperty("InternalName", InstanceAll);
                if (nameProp is null)
                {
                    this.TripCircuit($"未找到 {ownerType.FullName}.InternalName 属性");
                    return false;
                }

                this.cachedLocalPluginType = ownerType;
                this.localPluginInternalNameProperty = nameProp;
            }

            ownerName = this.localPluginInternalNameProperty.GetValue(ownerPlugin) as string ?? string.Empty;
            return !string.IsNullOrWhiteSpace(ownerName);
        }
        catch (Exception ex)
        {
            this.TripCircuit($"DTR 归属插件反射异常: {ex.Message}");
            return false;
        }
    }

    private TrackedDtrEntryState GetOrTrackState(IDtrBarEntry entry)
    {
        if (this.trackedEntries.TryGetValue(entry, out var existing))
        {
            return existing;
        }

        var created = new TrackedDtrEntryState();
        this.trackedEntries.Add(entry, created);
        this.entryRefs.Add(new WeakReference<object>(entry));
        return created;
    }

    private bool ProcessField(
        IDtrBarEntry entry,
        TrackedFieldState fieldState,
        string ownerName,
        string kind,
        SeString? current,
        Action<IDtrBarEntry, SeString> setField,
        bool allowTranslate,
        bool shouldRecord,
        TranslationSnapshot? snapshot,
        ref long hitCounter)
    {
        var externalContentUnchanged = false;

        // 1. Detect external updates from the owning plugin
        if (fieldState.LastApplied is not null)
        {
            if (!ReferenceEquals(current, fieldState.LastApplied))
            {
                if (current is not null && AreSeStringsEqual(fieldState.Original, current))
                {
                    // Owning plugin re-created an identical SeString (e.g. per-frame allocation in Framework.Update).
                    // Keep CachedTranslated / LastSnapshot intact so we can re-apply without re-translating.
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

        // 2. Record original text when author recording targets this plugin (deduplicated per text change)
        if (shouldRecord)
        {
            if (!externalContentUnchanged || fieldState.LastRecordedText is null)
            {
                this.RecordSeStringIfChanged(ownerName, kind, original, fieldState, snapshot);
            }
        }
        else if (fieldState.LastRecordedOriginal is not null || fieldState.LastRecordedText is not null)
        {
            fieldState.ClearRecordingState();
        }

        // 3. If translation is disabled or no snapshot is available, restore Original losslessly
        if (!allowTranslate || snapshot is null)
        {
            if (fieldState.LastApplied is not null && ReferenceEquals(current, fieldState.LastApplied))
            {
                setField(entry, original);
            }

            fieldState.ClearTranslationCache();
            return false;
        }

        // 4. Fast path: neither original SeString content nor active TranslationSnapshot changed
        if (ReferenceEquals(fieldState.LastSnapshot, snapshot))
        {
            if (fieldState.CachedTranslated is not null)
            {
                if (!ReferenceEquals(current, fieldState.CachedTranslated))
                {
                    setField(entry, fieldState.CachedTranslated);
                }

                fieldState.LastApplied = fieldState.CachedTranslated;
                return true;
            }

            fieldState.LastApplied = null;
            return false;
        }

        fieldState.LastSnapshot = snapshot;

        // 5. Translate TextPayload segments while preserving all non-TextPayload payloads
        if (TryTranslateSeString(original, snapshot, out var translatedSeString) && translatedSeString is not null)
        {
            setField(entry, translatedSeString);
            fieldState.CachedTranslated = translatedSeString;
            fieldState.LastApplied = translatedSeString;
            Interlocked.Increment(ref hitCounter);
            return true;
        }

        // 6. Miss: restore Original if an older translation was previously applied
        if (fieldState.LastApplied is not null && ReferenceEquals(current, fieldState.LastApplied))
        {
            setField(entry, original);
        }

        fieldState.CachedTranslated = null;
        fieldState.LastApplied = null;
        return false;
    }

    private static bool AreSeStringsEqual(SeString? left, SeString? right)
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

    private void RecordSeStringIfChanged(
        string ownerName,
        string kind,
        SeString original,
        TrackedFieldState fieldState,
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
                this.recorder.RecordPlainText(ownerName, segment, kind, snapshot);
            }
        }
    }

    private static bool TryTranslateSeString(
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

    private static bool TryTranslateTextSegment(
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

    private bool ShouldRecordForPlugin(string ownerName)
    {
        if (!this.configuration.RecordingEnabled)
        {
            return false;
        }

        var target = this.configuration.RecordingTargetPlugin;
        return !string.IsNullOrWhiteSpace(target) &&
               string.Equals(target, ownerName, StringComparison.OrdinalIgnoreCase);
    }

    private void PublishFrameMetrics(int detectedCount, int activeCount, bool hasOwners)
    {
        Volatile.Write(ref this.detectedEntryCount, detectedCount);
        Volatile.Write(ref this.activeTranslatedEntryCount, activeCount);

        var currentOwners = this.detectedOwners;
        if (!hasOwners)
        {
            if (currentOwners.Count != 0)
            {
                this.detectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            return;
        }

        if (currentOwners.Count != this.frameOwners.Count || !currentOwners.SetEquals(this.frameOwners))
        {
            this.detectedOwners = new HashSet<string>(this.frameOwners, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void RestoreEntryIfTracked(IDtrBarEntry entry)
    {
        if (!this.trackedEntries.TryGetValue(entry, out var state))
        {
            return;
        }

        RestoreFieldIfApplied(entry, state.Tooltip, static e => e.Tooltip, static (e, value) => e.Tooltip = value);
        RestoreFieldIfApplied(entry, state.Text, static e => e.Text, static (e, value) => e.Text = value);
    }

    private static void RestoreFieldIfApplied(
        IDtrBarEntry entry,
        TrackedFieldState fieldState,
        Func<IDtrBarEntry, SeString?> getField,
        Action<IDtrBarEntry, SeString> setField)
    {
        try
        {
            if (fieldState.LastApplied is not null &&
                fieldState.Original is not null &&
                ReferenceEquals(getField(entry), fieldState.LastApplied))
            {
                setField(entry, fieldState.Original);
            }
        }
        catch
        {
            // Ignore entries whose underlying Dalamud object was already torn down
        }
        finally
        {
            fieldState.ClearTranslationCache();
        }
    }

    private void PruneDeadEntryRefs()
    {
        for (var i = this.entryRefs.Count - 1; i >= 0; i--)
        {
            if (!this.entryRefs[i].TryGetTarget(out _))
            {
                this.entryRefs.RemoveAt(i);
            }
        }
    }

    private void TripCircuit(string reason)
    {
        var wasHealthy = this.IsHealthy;
        this.IsHealthy = false;
        this.StatusMessage = reason;
        if (wasHealthy || this.reflectionInitialized)
        {
            this.log.Warning($"[MogDub] DtrBarTranslator 已触发安全熔断并静默降级: {reason}");
        }
        else
        {
            this.log.Warning($"[MogDub] DtrBarTranslator 初始化熔断并静默降级: {reason}");
        }
    }
}
