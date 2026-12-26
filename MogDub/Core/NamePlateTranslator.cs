using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Dalamud.Game.Gui.NamePlate;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed class NamePlateTranslator : IDisposable
{
    private const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PruneIntervalSyncs = 20;

    private sealed class EventSlot
    {
        public INamePlateGui.OnPlateUpdateDelegate? OriginalHandlers;
        public INamePlateGui.OnPlateUpdateDelegate? WrapperDelegate;
        public INamePlateGui.OnPlateUpdateDelegate? LastWrappedDelegate;
    }

    private sealed class TrackedScopedNamePlate
    {
        public string? OwnerName;
        public readonly EventSlot OnNamePlateUpdate = new();
        public readonly EventSlot OnDataUpdate = new();
    }

    private sealed class ParentEventCache
    {
        public Delegate? LastParentDelegate;
        public (object ScopedObj, TrackedScopedNamePlate Tracked)[] Targets = Array.Empty<(object, TrackedScopedNamePlate)>();

        public void Clear()
        {
            this.LastParentDelegate = null;
            this.Targets = Array.Empty<(object, TrackedScopedNamePlate)>();
        }
    }

    private readonly INamePlateGui namePlateGui;
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly PluginContextTracker contextTracker;
    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly TextRecorder recorder;
    private readonly IPluginLog log;
    private readonly Lock syncLock = new();

    private readonly ConditionalWeakTable<object, TrackedScopedNamePlate> trackedScoped = new();
    private readonly List<WeakReference<object>> scopedRefs = new();
    private readonly HashSet<string> syncOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ParentEventCache onNamePlateUpdateCache = new();
    private readonly ParentEventCache onDataUpdateCache = new();

    private readonly Dictionary<string, string> assemblyPathToPlugin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> assemblyNameToPlugin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssemblyLoadContext, string> alcToPlugin = new();

    private volatile HashSet<string> detectedOwners = new(StringComparer.OrdinalIgnoreCase);
    private NamePlateHandlerListProxy? pooledProxy;

    private object? parentService;
    private Type? scopedType;
    private FieldInfo? parentOnNamePlateUpdateField;
    private FieldInfo? parentOnDataUpdateField;
    private FieldInfo? scopedOnNamePlateUpdateField;
    private FieldInfo? scopedOnDataUpdateField;

    private int detectedPluginCount;
    private long translationHitCount;
    private int syncCounter;
    private int disposed;

    public bool IsHealthy { get; private set; }

    public string StatusMessage { get; private set; } = "未初始化";

    public int DetectedPluginCount => Volatile.Read(ref this.detectedPluginCount);

    public long TranslationHitCount => Volatile.Read(ref this.translationHitCount);

    public NamePlateTranslator(
        INamePlateGui namePlateGui,
        IDalamudPluginInterface pluginInterface,
        PluginContextTracker contextTracker,
        Configuration configuration,
        TranslationRepository repository,
        TextRecorder recorder,
        IPluginLog log)
    {
        this.namePlateGui = namePlateGui;
        this.pluginInterface = pluginInterface;
        this.contextTracker = contextTracker;
        this.configuration = configuration;
        this.repository = repository;
        this.recorder = recorder;
        this.log = log;

        this.TryInitializeReflection();
        if (this.IsHealthy)
        {
            this.Sync();
        }
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref this.translationHitCount, 0);
    }

    public bool HasNamePlate(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        return this.detectedOwners.Contains(internalName);
    }

    public void RequestRedraw()
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        try
        {
            this.namePlateGui.RequestRedraw();
        }
        catch
        {
            // Ignore best-effort redraw failures
        }
    }

    public void Sync()
    {
        if (Volatile.Read(ref this.disposed) != 0 || !this.IsHealthy)
        {
            return;
        }

        var needRedraw = false;

        try
        {
            lock (this.syncLock)
            {
                if (Volatile.Read(ref this.disposed) != 0 ||
                    this.parentService is null ||
                    this.parentOnNamePlateUpdateField is null ||
                    this.scopedOnNamePlateUpdateField is null)
                {
                    return;
                }

                var ownershipIndexRefreshed = false;
                this.syncOwners.Clear();

                this.ScanParentDelegate(
                    this.parentOnNamePlateUpdateField,
                    this.scopedOnNamePlateUpdateField,
                    this.onNamePlateUpdateCache,
                    static t => t.OnNamePlateUpdate,
                    ref ownershipIndexRefreshed,
                    ref needRedraw);

                if (this.parentOnDataUpdateField is not null && this.scopedOnDataUpdateField is not null)
                {
                    this.ScanParentDelegate(
                        this.parentOnDataUpdateField,
                        this.scopedOnDataUpdateField,
                        this.onDataUpdateCache,
                        static t => t.OnDataUpdate,
                        ref ownershipIndexRefreshed,
                        ref needRedraw);
                }

                this.PublishSyncMetrics(this.syncOwners.Count);

                this.syncCounter++;
                if (this.syncCounter >= PruneIntervalSyncs)
                {
                    this.syncCounter = 0;
                    this.PruneDeadRefs();
                }
            }

            if (needRedraw)
            {
                this.RequestRedraw();
            }
        }
        catch (Exception ex)
        {
            this.TripCircuit($"同步 NamePlate 异常: {ex.Message}");
            this.PublishSyncMetrics(0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        lock (this.syncLock)
        {
            for (var i = this.scopedRefs.Count - 1; i >= 0; i--)
            {
                if (this.scopedRefs[i].TryGetTarget(out var scopedObj))
                {
                    this.RestoreScopedDelegates(scopedObj);
                }
            }

            this.scopedRefs.Clear();
            this.syncOwners.Clear();
            this.onNamePlateUpdateCache.Clear();
            this.onDataUpdateCache.Clear();
            this.assemblyPathToPlugin.Clear();
            this.assemblyNameToPlugin.Clear();
            this.alcToPlugin.Clear();
            this.pooledProxy = null;
            this.detectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Volatile.Write(ref this.detectedPluginCount, 0);
        }

        try
        {
            this.namePlateGui.RequestRedraw();
        }
        catch
        {
            // Ignore teardown redraw errors
        }
    }

    private void TryInitializeReflection()
    {
        try
        {
            var currentScopedType = this.namePlateGui.GetType();
            var parentField = currentScopedType.GetField("parentService", InstanceAll);
            if (parentField is null)
            {
                this.TripCircuit($"未找到 {currentScopedType.FullName}.parentService 字段");
                return;
            }

            var parent = parentField.GetValue(this.namePlateGui);
            if (parent is null)
            {
                this.TripCircuit("NamePlate parentService 实例为空");
                return;
            }

            var parentType = parent.GetType();
            var parentOnPlate = parentType.GetField("OnNamePlateUpdate", InstanceAll);
            if (parentOnPlate is null || !typeof(Delegate).IsAssignableFrom(parentOnPlate.FieldType))
            {
                this.TripCircuit($"未找到 {parentType.FullName}.OnNamePlateUpdate 字段");
                return;
            }

            var scopedOnPlate = currentScopedType.GetField("OnNamePlateUpdateScoped", InstanceAll);
            if (scopedOnPlate is null || !typeof(Delegate).IsAssignableFrom(scopedOnPlate.FieldType))
            {
                this.TripCircuit($"未找到 {currentScopedType.FullName}.OnNamePlateUpdateScoped 字段");
                return;
            }

            var parentOnData = parentType.GetField("OnDataUpdate", InstanceAll);
            var scopedOnData = currentScopedType.GetField("OnDataUpdateScoped", InstanceAll);

            this.parentService = parent;
            this.scopedType = currentScopedType;
            this.parentOnNamePlateUpdateField = parentOnPlate;
            this.scopedOnNamePlateUpdateField = scopedOnPlate;
            this.parentOnDataUpdateField = parentOnData is not null && typeof(Delegate).IsAssignableFrom(parentOnData.FieldType)
                ? parentOnData
                : null;
            this.scopedOnDataUpdateField = scopedOnData is not null && typeof(Delegate).IsAssignableFrom(scopedOnData.FieldType)
                ? scopedOnData
                : null;
            this.IsHealthy = true;
            this.StatusMessage = "正常";
        }
        catch (Exception ex)
        {
            this.TripCircuit($"NamePlate 反射探测异常: {ex.Message}");
        }
    }

    private void ScanParentDelegate(
        FieldInfo parentEventField,
        FieldInfo scopedEventField,
        ParentEventCache cache,
        Func<TrackedScopedNamePlate, EventSlot> slotSelector,
        ref bool ownershipIndexRefreshed,
        ref bool needRedraw)
    {
        if (parentEventField.GetValue(this.parentService) is not Delegate parentDelegate)
        {
            cache.Clear();
            return;
        }

        if (!ReferenceEquals(parentDelegate, cache.LastParentDelegate))
        {
            var invocationList = parentDelegate.GetInvocationList();
            var list = new List<(object ScopedObj, TrackedScopedNamePlate Tracked)>(invocationList.Length);
            for (var i = 0; i < invocationList.Length; i++)
            {
                var target = invocationList[i].Target;
                if (target is null ||
                    ReferenceEquals(target, this.namePlateGui) ||
                    (this.scopedType is not null && !this.scopedType.IsInstanceOfType(target)))
                {
                    continue;
                }

                list.Add((target, this.GetOrTrackScoped(target)));
            }

            cache.Targets = list.Count > 0
                ? list.ToArray()
                : Array.Empty<(object, TrackedScopedNamePlate)>();
            cache.LastParentDelegate = parentDelegate;
        }

        var targets = cache.Targets;
        for (var i = 0; i < targets.Length; i++)
        {
            var (target, tracked) = targets[i];
            var slot = slotSelector(tracked);
            if (this.SyncScopedSlot(target, tracked, slot, scopedEventField, ref ownershipIndexRefreshed, out var wrappedNow))
            {
                if (wrappedNow)
                {
                    needRedraw = true;
                }

                if (!string.IsNullOrWhiteSpace(tracked.OwnerName) &&
                    !string.Equals(tracked.OwnerName, "MogDub", StringComparison.OrdinalIgnoreCase))
                {
                    this.syncOwners.Add(tracked.OwnerName);
                }
            }
        }
    }

    private bool SyncScopedSlot(
        object scopedObj,
        TrackedScopedNamePlate tracked,
        EventSlot slot,
        FieldInfo scopedEventField,
        ref bool ownershipIndexRefreshed,
        out bool newlyWrapped)
    {
        newlyWrapped = false;
        var current = scopedEventField.GetValue(scopedObj) as INamePlateGui.OnPlateUpdateDelegate;
        if (current is null)
        {
            slot.OriginalHandlers = null;
            slot.LastWrappedDelegate = null;
            return false;
        }

        if (ReferenceEquals(current, slot.LastWrappedDelegate))
        {
            return slot.OriginalHandlers is not null;
        }

        var originalHandlers = ExtractNonWrapperHandlers(current, slot);
        if (originalHandlers is null)
        {
            scopedEventField.SetValue(scopedObj, null);
            slot.OriginalHandlers = null;
            slot.LastWrappedDelegate = null;
            return false;
        }

        if (string.IsNullOrWhiteSpace(tracked.OwnerName))
        {
            this.EnsureAssemblyOwnershipIndex(ref ownershipIndexRefreshed);
            tracked.OwnerName = this.TryResolveOwnerFromDelegate(originalHandlers);
        }

        if (string.IsNullOrWhiteSpace(tracked.OwnerName) ||
            string.Equals(tracked.OwnerName, "MogDub", StringComparison.OrdinalIgnoreCase))
        {
            if (!ReferenceEquals(current, originalHandlers))
            {
                scopedEventField.SetValue(scopedObj, originalHandlers);
            }

            slot.OriginalHandlers = null;
            slot.LastWrappedDelegate = null;
            return false;
        }

        slot.OriginalHandlers = originalHandlers;
        slot.WrapperDelegate ??= (ctx, handlers) => this.InvokeWrappedOnUpdate(tracked, slot, ctx, handlers);
        scopedEventField.SetValue(scopedObj, slot.WrapperDelegate);
        slot.LastWrappedDelegate = slot.WrapperDelegate;
        newlyWrapped = true;
        return true;
    }

    private void InvokeWrappedOnUpdate(
        TrackedScopedNamePlate tracked,
        EventSlot slot,
        INamePlateUpdateContext context,
        IReadOnlyList<INamePlateUpdateHandler> handlers)
    {
        var originalHandlers = slot.OriginalHandlers;
        if (originalHandlers is null)
        {
            return;
        }

        var ownerName = tracked.OwnerName;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.IsHealthy ||
            string.IsNullOrWhiteSpace(ownerName) ||
            handlers is null ||
            handlers.Count == 0)
        {
            originalHandlers(context, handlers!);
            return;
        }

        var allowTranslate = this.IsPluginNamePlateTranslationEnabled(ownerName);
        var shouldRecord = SeStringTranslationHelper.ShouldRecordForPlugin(this.configuration, ownerName);
        if (!allowTranslate && !shouldRecord)
        {
            originalHandlers(context, handlers);
            return;
        }

        var snapshot = this.repository.GetSnapshot(ownerName);
        if (!shouldRecord && snapshot is null)
        {
            originalHandlers(context, handlers);
            return;
        }

        var proxyList = Interlocked.Exchange(ref this.pooledProxy, null) ?? new NamePlateHandlerListProxy();
        proxyList.Reset(
            handlers,
            ownerName,
            allowTranslate && snapshot is not null,
            shouldRecord,
            snapshot,
            this.recorder);

        try
        {
            originalHandlers(context, proxyList);
            proxyList.FinalizeTouchedParts();
        }
        finally
        {
            var delta = proxyList.HitCountDelta;
            if (delta > 0)
            {
                Interlocked.Add(ref this.translationHitCount, delta);
            }

            proxyList.Clear();
            Interlocked.CompareExchange(ref this.pooledProxy, proxyList, null);
        }
    }

    private bool IsPluginNamePlateTranslationEnabled(string ownerName)
    {
        return this.configuration.GlobalEnabled &&
               this.configuration.EnableNamePlateTranslation &&
               (this.configuration.DisabledPlugins is null || !this.configuration.DisabledPlugins.Contains(ownerName)) &&
               this.configuration.IsNamePlateTranslationEnabled(ownerName);
    }

    private void RestoreScopedDelegates(object scopedObj)
    {
        if (!this.trackedScoped.TryGetValue(scopedObj, out var tracked))
        {
            return;
        }

        RestoreSlot(scopedObj, tracked.OnNamePlateUpdate, this.scopedOnNamePlateUpdateField);
        RestoreSlot(scopedObj, tracked.OnDataUpdate, this.scopedOnDataUpdateField);
    }

    private static void RestoreSlot(object scopedObj, EventSlot slot, FieldInfo? field)
    {
        if (field is null)
        {
            return;
        }

        try
        {
            if (field.GetValue(scopedObj) is INamePlateGui.OnPlateUpdateDelegate current)
            {
                var restored = RebuildOriginalHandlers(current, slot);
                if (!ReferenceEquals(current, restored))
                {
                    field.SetValue(scopedObj, restored);
                }
            }
        }
        catch
        {
            // Ignore teardown errors on unloaded plugin scopes
        }
        finally
        {
            slot.OriginalHandlers = null;
            slot.LastWrappedDelegate = null;
        }
    }

    private static INamePlateGui.OnPlateUpdateDelegate? ExtractNonWrapperHandlers(
        INamePlateGui.OnPlateUpdateDelegate current,
        EventSlot slot)
    {
        var list = current.GetInvocationList();
        var hasWrapper = false;
        INamePlateGui.OnPlateUpdateDelegate? combined = null;

        for (var i = 0; i < list.Length; i++)
        {
            var item = (INamePlateGui.OnPlateUpdateDelegate)list[i];
            if (slot.WrapperDelegate is not null && item == slot.WrapperDelegate)
            {
                hasWrapper = true;
                continue;
            }

            combined = (INamePlateGui.OnPlateUpdateDelegate?)Delegate.Combine(combined, item);
        }

        if (hasWrapper && slot.OriginalHandlers is not null)
        {
            combined = (INamePlateGui.OnPlateUpdateDelegate?)Delegate.Combine(slot.OriginalHandlers, combined);
        }

        return combined;
    }

    private static INamePlateGui.OnPlateUpdateDelegate? RebuildOriginalHandlers(
        INamePlateGui.OnPlateUpdateDelegate current,
        EventSlot slot)
    {
        var list = current.GetInvocationList();
        INamePlateGui.OnPlateUpdateDelegate? combined = null;

        for (var i = 0; i < list.Length; i++)
        {
            var item = (INamePlateGui.OnPlateUpdateDelegate)list[i];
            if (slot.WrapperDelegate is not null && item == slot.WrapperDelegate)
            {
                if (slot.OriginalHandlers is not null)
                {
                    combined = (INamePlateGui.OnPlateUpdateDelegate?)Delegate.Combine(combined, slot.OriginalHandlers);
                }

                continue;
            }

            combined = (INamePlateGui.OnPlateUpdateDelegate?)Delegate.Combine(combined, item);
        }

        return combined;
    }

    private TrackedScopedNamePlate GetOrTrackScoped(object scopedObj)
    {
        if (this.trackedScoped.TryGetValue(scopedObj, out var existing))
        {
            return existing;
        }

        var created = new TrackedScopedNamePlate();
        this.trackedScoped.Add(scopedObj, created);
        this.scopedRefs.Add(new WeakReference<object>(scopedObj));
        return created;
    }

    private void EnsureAssemblyOwnershipIndex(ref bool refreshed)
    {
        if (refreshed)
        {
            return;
        }

        refreshed = true;
        this.assemblyPathToPlugin.Clear();
        this.assemblyNameToPlugin.Clear();
        this.alcToPlugin.Clear();

        var discovered = this.contextTracker.GetDiscoveredPlugins();
        foreach (var internalName in discovered)
        {
            if (string.IsNullOrWhiteSpace(internalName))
            {
                continue;
            }

            if (this.contextTracker.TryGetPluginAssemblyPath(internalName, out var assemblyLocation) &&
                !string.IsNullOrWhiteSpace(assemblyLocation))
            {
                this.assemblyPathToPlugin[NormalizePath(assemblyLocation)] = internalName;
                var fileNameNoExt = Path.GetFileNameWithoutExtension(assemblyLocation);
                if (!string.IsNullOrWhiteSpace(fileNameNoExt))
                {
                    this.assemblyNameToPlugin[fileNameNoExt] = internalName;
                }
            }

            this.assemblyNameToPlugin[internalName] = internalName;
        }

        try
        {
            foreach (var installed in this.pluginInterface.InstalledPlugins)
            {
                if (string.IsNullOrWhiteSpace(installed.InternalName))
                {
                    continue;
                }

                this.assemblyNameToPlugin.TryAdd(installed.InternalName, installed.InternalName);
            }
        }
        catch
        {
            // Ignore InstalledPlugins transient exceptions
        }

        try
        {
            var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (var i = 0; i < loadedAssemblies.Length; i++)
            {
                var asm = loadedAssemblies[i];
                if (asm.IsDynamic)
                {
                    continue;
                }

                var location = SafeGetAssemblyLocation(asm);
                if (string.IsNullOrWhiteSpace(location))
                {
                    continue;
                }

                if (!this.assemblyPathToPlugin.TryGetValue(NormalizePath(location), out var pluginName))
                {
                    continue;
                }

                var alc = AssemblyLoadContext.GetLoadContext(asm);
                if (alc is not null && alc != AssemblyLoadContext.Default)
                {
                    this.alcToPlugin.TryAdd(alc, pluginName);
                }
            }
        }
        catch
        {
            // Ignore AppDomain enumeration errors
        }
    }

    private string? TryResolveOwnerFromDelegate(Delegate del)
    {
        var list = del.GetInvocationList();
        for (var i = 0; i < list.Length; i++)
        {
            var item = list[i];
            var owner = this.TryResolveOwnerFromType(item.Target?.GetType()) ??
                        this.TryResolveOwnerFromType(item.Method.DeclaringType);
            if (!string.IsNullOrWhiteSpace(owner))
            {
                return owner;
            }
        }

        return null;
    }

    private string? TryResolveOwnerFromType(Type? type)
    {
        if (type is null)
        {
            return null;
        }

        var asm = type.Assembly;
        if (asm == typeof(NamePlateTranslator).Assembly)
        {
            return "MogDub";
        }

        var asmName = asm.GetName().Name;
        if (string.IsNullOrWhiteSpace(asmName) ||
            asmName.Equals("Dalamud", StringComparison.OrdinalIgnoreCase) ||
            asmName.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
            asmName.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var location = SafeGetAssemblyLocation(asm);
        if (!string.IsNullOrWhiteSpace(location) &&
            this.assemblyPathToPlugin.TryGetValue(NormalizePath(location), out var byPath))
        {
            return byPath;
        }

        var alc = AssemblyLoadContext.GetLoadContext(asm);
        if (alc is not null &&
            alc != AssemblyLoadContext.Default &&
            this.alcToPlugin.TryGetValue(alc, out var byAlc))
        {
            return byAlc;
        }

        if (this.assemblyNameToPlugin.TryGetValue(asmName, out var byName))
        {
            return byName;
        }

        return null;
    }

    private void PublishSyncMetrics(int detectedPlugins)
    {
        Volatile.Write(ref this.detectedPluginCount, detectedPlugins);
        var current = this.detectedOwners;
        if (current.Count == this.syncOwners.Count && current.SetEquals(this.syncOwners))
        {
            return;
        }

        this.detectedOwners = this.syncOwners.Count > 0
            ? new HashSet<string>(this.syncOwners, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void PruneDeadRefs()
    {
        for (var i = this.scopedRefs.Count - 1; i >= 0; i--)
        {
            if (!this.scopedRefs[i].TryGetTarget(out _))
            {
                this.scopedRefs.RemoveAt(i);
            }
        }
    }

    private void TripCircuit(string reason)
    {
        if (!this.IsHealthy && !string.Equals(this.StatusMessage, "未初始化", StringComparison.Ordinal))
        {
            return;
        }

        this.IsHealthy = false;
        this.StatusMessage = reason;
        this.log.Warning($"[MogDub] NamePlate 汉化已熔断降级：{reason}");
    }

    private static string SafeGetAssemblyLocation(Assembly asm)
    {
        try
        {
            return asm.Location;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path;
        }
    }
}
