using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed class DtrBarTranslator : IDisposable
{
    private const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PruneIntervalFrames = 600;

    private sealed class TrackedDtrEntryState
    {
        public readonly SeStringFieldState Tooltip = new();
        public readonly SeStringFieldState Text = new();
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
                var shouldRecord = SeStringTranslationHelper.ShouldRecordForPlugin(this.configuration, ownerName);
                var snapshot = isPluginEnabled || shouldRecord
                    ? this.repository.GetSnapshot(ownerName)
                    : null;

                var tooltipActive = false;
                var textActive = false;

                try
                {
                    tooltipActive = SeStringTranslationHelper.ProcessField(
                        entry,
                        state.Tooltip,
                        ownerName,
                        kind: "DtrTooltip",
                        current: entry.Tooltip,
                        setField: static (e, value) => e.Tooltip = value,
                        allowTranslate: isPluginEnabled && this.configuration.EnableDtrTooltipTranslation,
                        shouldRecord: shouldRecord,
                        snapshot: snapshot,
                        recorder: this.recorder,
                        hitCounter: ref this.tooltipTranslationHitCount);

                    textActive = SeStringTranslationHelper.ProcessField(
                        entry,
                        state.Text,
                        ownerName,
                        kind: "DtrText",
                        current: entry.Text,
                        setField: static (e, value) => e.Text = value,
                        allowTranslate: isPluginEnabled && this.configuration.EnableDtrTextTranslation,
                        shouldRecord: shouldRecord,
                        snapshot: snapshot,
                        recorder: this.recorder,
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

        SeStringTranslationHelper.RestoreIfApplied(entry, state.Tooltip, static e => e.Tooltip, static (e, value) => e.Tooltip = value);
        SeStringTranslationHelper.RestoreIfApplied(entry, state.Text, static e => e.Text, static (e, value) => e.Text = value);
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
