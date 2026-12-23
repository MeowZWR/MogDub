using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed class ContextMenuTranslator : IDisposable
{
    private const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PruneIntervalSyncs = 20;

    private sealed class TrackedScopedContextMenu
    {
        public string? OwnerName;
        public IContextMenu.OnMenuOpenedDelegate? OriginalHandlers;
        public IContextMenu.OnMenuOpenedDelegate? WrapperDelegate;
        public IContextMenu.OnMenuOpenedDelegate? LastWrappedDelegate;
    }

    private sealed class TrackedMenuItemState
    {
        public readonly SeStringFieldState Name = new();
        public Action<IMenuItemClickedArgs>? OriginalOnClicked;
        public Action<IMenuItemClickedArgs>? WrappedOnClicked;
    }

    private sealed class InterceptingMenuOpenedArgs : IMenuOpenedArgs
    {
        private readonly IMenuOpenedArgs inner;
        private readonly Action<MenuItem> onBeforeAdd;

        public InterceptingMenuOpenedArgs(IMenuOpenedArgs inner, Action<MenuItem> onBeforeAdd)
        {
            this.inner = inner;
            this.onBeforeAdd = onBeforeAdd;
        }

        public IReadOnlySet<nint> EventInterfaces => this.inner.EventInterfaces;

        public string? AddonName => this.inner.AddonName;

        public nint AddonPtr => this.inner.AddonPtr;

        public nint AgentPtr => this.inner.AgentPtr;

        public ContextMenuType MenuType => this.inner.MenuType;

        public MenuTarget Target => this.inner.Target;

        public void AddMenuItem(MenuItem item)
        {
            if (item is not null)
            {
                this.onBeforeAdd(item);
            }

            this.inner.AddMenuItem(item!);
        }
    }

    private sealed class InterceptingMenuItemClickedArgs : IMenuItemClickedArgs
    {
        private readonly IMenuItemClickedArgs inner;
        private readonly Func<SeString?, IReadOnlyList<IMenuItem>, SeString?> onBeforeOpenSubmenu;

        public InterceptingMenuItemClickedArgs(
            IMenuItemClickedArgs inner,
            Func<SeString?, IReadOnlyList<IMenuItem>, SeString?> onBeforeOpenSubmenu)
        {
            this.inner = inner;
            this.onBeforeOpenSubmenu = onBeforeOpenSubmenu;
        }

        public IReadOnlySet<nint> EventInterfaces => this.inner.EventInterfaces;

        public string? AddonName => this.inner.AddonName;

        public nint AddonPtr => this.inner.AddonPtr;

        public nint AgentPtr => this.inner.AgentPtr;

        public ContextMenuType MenuType => this.inner.MenuType;

        public MenuTarget Target => this.inner.Target;

        public void OpenSubmenu(SeString name, IReadOnlyList<IMenuItem> items)
        {
            var translatedName = this.onBeforeOpenSubmenu(name, items) ?? name;
            this.inner.OpenSubmenu(translatedName, items);
        }

        public void OpenSubmenu(IReadOnlyList<IMenuItem> items)
        {
            this.onBeforeOpenSubmenu(null, items);
            this.inner.OpenSubmenu(items);
        }
    }

    private readonly IContextMenu contextMenu;
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly PluginContextTracker contextTracker;
    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly TextRecorder recorder;
    private readonly IPluginLog log;
    private readonly Lock syncLock = new();

    private readonly ConditionalWeakTable<object, TrackedScopedContextMenu> trackedScoped = new();
    private readonly List<WeakReference<object>> scopedRefs = new();
    private readonly ConditionalWeakTable<object, TrackedMenuItemState> trackedMenuItems = new();
    private readonly List<WeakReference<object>> menuItemRefs = new();
    private readonly HashSet<string> syncOwners = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> assemblyPathToPlugin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> assemblyNameToPlugin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssemblyLoadContext, string> alcToPlugin = new();

    private volatile HashSet<string> detectedOwners = new(StringComparer.OrdinalIgnoreCase);

    private object? parentService;
    private Type? scopedType;
    private FieldInfo? parentOnMenuOpenedField;
    private FieldInfo? scopedOnMenuOpenedField;
    private PropertyInfo? scopedMenuItemsProp;
    private PropertyInfo? scopedMenuItemsLockProp;
    private bool reflectionInitialized;

    private int detectedPluginCount;
    private int persistentItemCount;
    private long translationHitCount;
    private int syncCounter;
    private int disposed;

    public bool IsHealthy { get; private set; }

    public string StatusMessage { get; private set; } = "未初始化";

    public int DetectedPluginCount => Volatile.Read(ref this.detectedPluginCount);

    public int PersistentItemCount => Volatile.Read(ref this.persistentItemCount);

    public long TranslationHitCount => Volatile.Read(ref this.translationHitCount);

    public ContextMenuTranslator(
        IContextMenu contextMenu,
        IDalamudPluginInterface pluginInterface,
        PluginContextTracker contextTracker,
        Configuration configuration,
        TranslationRepository repository,
        TextRecorder recorder,
        IPluginLog log)
    {
        this.contextMenu = contextMenu;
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

    public bool HasContextMenu(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        return this.detectedOwners.Contains(internalName);
    }

    public void Sync()
    {
        if (Volatile.Read(ref this.disposed) != 0 || !this.IsHealthy)
        {
            return;
        }

        try
        {
            lock (this.syncLock)
            {
                if (Volatile.Read(ref this.disposed) != 0 ||
                    this.parentService is null ||
                    this.parentOnMenuOpenedField is null ||
                    this.scopedOnMenuOpenedField is null)
                {
                    return;
                }

                var ownershipIndexRefreshed = false;
                this.syncOwners.Clear();

                var persistentCount = 0;
                var parentDelegate = this.parentOnMenuOpenedField.GetValue(this.parentService) as Delegate;
                if (parentDelegate is not null)
                {
                    var invocationList = parentDelegate.GetInvocationList();
                    for (var i = 0; i < invocationList.Length; i++)
                    {
                        var target = invocationList[i].Target;
                        if (target is null ||
                            ReferenceEquals(target, this.contextMenu) ||
                            (this.scopedType is not null && !this.scopedType.IsInstanceOfType(target)))
                        {
                            continue;
                        }

                        var tracked = this.GetOrTrackScoped(target);
                        var hasDynamicHandler = this.SyncScopedOnMenuOpened(target, tracked, ref ownershipIndexRefreshed);
                        var scopedPersistentItems = this.CopyScopedPersistentMenuItems(target);

                        if (string.IsNullOrWhiteSpace(tracked.OwnerName) && scopedPersistentItems.Count > 0)
                        {
                            this.EnsureAssemblyOwnershipIndex(ref ownershipIndexRefreshed);
                            tracked.OwnerName = this.TryResolveOwnerFromMenuItems(scopedPersistentItems);
                        }

                        if (!string.IsNullOrWhiteSpace(tracked.OwnerName) &&
                            !string.Equals(tracked.OwnerName, "MogDub", StringComparison.OrdinalIgnoreCase))
                        {
                            if (hasDynamicHandler || scopedPersistentItems.Count > 0)
                            {
                                this.syncOwners.Add(tracked.OwnerName);
                            }

                            if (scopedPersistentItems.Count > 0)
                            {
                                persistentCount += scopedPersistentItems.Count;
                                for (var j = 0; j < scopedPersistentItems.Count; j++)
                                {
                                    if (scopedPersistentItems[j] is MenuItem menuItem)
                                    {
                                        this.ProcessMenuItem(menuItem, tracked.OwnerName, isPersistent: true);
                                    }
                                }
                            }
                        }
                    }
                }

                this.PublishSyncMetrics(this.syncOwners.Count, persistentCount);

                this.syncCounter++;
                if (this.syncCounter >= PruneIntervalSyncs)
                {
                    this.syncCounter = 0;
                    this.PruneDeadRefs();
                }
            }
        }
        catch (Exception ex)
        {
            this.TripCircuit($"同步 ContextMenu 异常: {ex.Message}");
            this.PublishSyncMetrics(0, 0);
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
                    this.RestoreScopedOnMenuOpened(scopedObj);
                }
            }

            for (var i = this.menuItemRefs.Count - 1; i >= 0; i--)
            {
                if (this.menuItemRefs[i].TryGetTarget(out var itemObj) && itemObj is MenuItem menuItem)
                {
                    this.RestoreMenuItemIfTracked(menuItem);
                }
            }

            this.scopedRefs.Clear();
            this.menuItemRefs.Clear();
            this.syncOwners.Clear();
            this.assemblyPathToPlugin.Clear();
            this.assemblyNameToPlugin.Clear();
            this.alcToPlugin.Clear();
            this.detectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Volatile.Write(ref this.detectedPluginCount, 0);
            Volatile.Write(ref this.persistentItemCount, 0);
        }
    }

    private void TryInitializeReflection()
    {
        try
        {
            var currentScopedType = this.contextMenu.GetType();
            var parentField = currentScopedType.GetField("parentService", InstanceAll);
            if (parentField is null)
            {
                this.TripCircuit($"未找到 {currentScopedType.FullName}.parentService 字段");
                return;
            }

            var parent = parentField.GetValue(this.contextMenu);
            if (parent is null)
            {
                this.TripCircuit("ContextMenu parentService 实例为空");
                return;
            }

            var parentType = parent.GetType();
            var parentOnOpened = parentType.GetField("OnMenuOpened", InstanceAll);
            if (parentOnOpened is null || !typeof(Delegate).IsAssignableFrom(parentOnOpened.FieldType))
            {
                this.TripCircuit($"未找到 {parentType.FullName}.OnMenuOpened 字段");
                return;
            }

            var scopedOnOpened = currentScopedType.GetField("OnMenuOpened", InstanceAll);
            if (scopedOnOpened is null || !typeof(Delegate).IsAssignableFrom(scopedOnOpened.FieldType))
            {
                this.TripCircuit($"未找到 {currentScopedType.FullName}.OnMenuOpened 字段");
                return;
            }

            this.parentService = parent;
            this.scopedType = currentScopedType;
            this.parentOnMenuOpenedField = parentOnOpened;
            this.scopedOnMenuOpenedField = scopedOnOpened;
            this.scopedMenuItemsProp = currentScopedType.GetProperty("MenuItems", InstanceAll);
            this.scopedMenuItemsLockProp = currentScopedType.GetProperty("MenuItemsLock", InstanceAll);
            this.reflectionInitialized = true;
            this.IsHealthy = true;
            this.StatusMessage = "正常";
        }
        catch (Exception ex)
        {
            this.TripCircuit($"ContextMenu 反射探测异常: {ex.Message}");
        }
    }

    private bool SyncScopedOnMenuOpened(
        object scopedObj,
        TrackedScopedContextMenu tracked,
        ref bool ownershipIndexRefreshed)
    {
        if (this.scopedOnMenuOpenedField is null)
        {
            return false;
        }

        var current = this.scopedOnMenuOpenedField.GetValue(scopedObj) as IContextMenu.OnMenuOpenedDelegate;
        if (current is null)
        {
            tracked.OriginalHandlers = null;
            tracked.LastWrappedDelegate = null;
            return false;
        }

        if (ReferenceEquals(current, tracked.LastWrappedDelegate))
        {
            return tracked.OriginalHandlers is not null;
        }

        var originalHandlers = ExtractNonWrapperHandlers(current, tracked);
        if (originalHandlers is null)
        {
            this.scopedOnMenuOpenedField.SetValue(scopedObj, null);
            tracked.OriginalHandlers = null;
            tracked.LastWrappedDelegate = null;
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
                this.scopedOnMenuOpenedField.SetValue(scopedObj, originalHandlers);
            }

            tracked.OriginalHandlers = null;
            tracked.LastWrappedDelegate = null;
            return false;
        }

        tracked.OriginalHandlers = originalHandlers;
        tracked.WrapperDelegate ??= args => this.InvokeWrappedOnMenuOpened(tracked, args);
        this.scopedOnMenuOpenedField.SetValue(scopedObj, tracked.WrapperDelegate);
        tracked.LastWrappedDelegate = tracked.WrapperDelegate;
        return true;
    }

    private void RestoreScopedOnMenuOpened(object scopedObj)
    {
        if (this.scopedOnMenuOpenedField is null || !this.trackedScoped.TryGetValue(scopedObj, out var tracked))
        {
            return;
        }

        try
        {
            var current = this.scopedOnMenuOpenedField.GetValue(scopedObj) as IContextMenu.OnMenuOpenedDelegate;
            if (current is null)
            {
                return;
            }

            if (ReferenceEquals(current, tracked.LastWrappedDelegate))
            {
                this.scopedOnMenuOpenedField.SetValue(scopedObj, tracked.OriginalHandlers);
                return;
            }

            var currentNonWrapper = ExtractNonWrapperHandlers(current, tracked);
            if (!ReferenceEquals(currentNonWrapper, current))
            {
                var combined = tracked.OriginalHandlers is not null && currentNonWrapper is not null
                    ? (IContextMenu.OnMenuOpenedDelegate)Delegate.Combine(tracked.OriginalHandlers, currentNonWrapper)
                    : currentNonWrapper ?? tracked.OriginalHandlers;
                this.scopedOnMenuOpenedField.SetValue(scopedObj, combined);
            }
        }
        catch
        {
            // Ignore best-effort restore errors on teardown
        }
        finally
        {
            tracked.OriginalHandlers = null;
            tracked.LastWrappedDelegate = null;
        }
    }

    private static IContextMenu.OnMenuOpenedDelegate? ExtractNonWrapperHandlers(
        IContextMenu.OnMenuOpenedDelegate current,
        TrackedScopedContextMenu tracked)
    {
        var list = current.GetInvocationList();
        IContextMenu.OnMenuOpenedDelegate? combined = null;
        var strippedAny = false;

        for (var i = 0; i < list.Length; i++)
        {
            var entry = (IContextMenu.OnMenuOpenedDelegate)list[i];
            if (tracked.WrapperDelegate is not null && entry == tracked.WrapperDelegate)
            {
                strippedAny = true;
                continue;
            }

            combined = combined is null
                ? entry
                : (IContextMenu.OnMenuOpenedDelegate)Delegate.Combine(combined, entry);
        }

        return strippedAny ? combined : current;
    }

    private void InvokeWrappedOnMenuOpened(TrackedScopedContextMenu tracked, IMenuOpenedArgs args)
    {
        var handlers = tracked.OriginalHandlers;
        if (handlers is null)
        {
            return;
        }

        var ownerName = tracked.OwnerName;
        if (Volatile.Read(ref this.disposed) != 0 ||
            !this.IsHealthy ||
            string.IsNullOrWhiteSpace(ownerName))
        {
            handlers(args);
            return;
        }

        var proxyArgs = new InterceptingMenuOpenedArgs(
            args,
            item => this.ProcessMenuItemSafe(item, ownerName, isPersistent: false));
        handlers(proxyArgs);
    }

    private void ProcessMenuItemSafe(MenuItem menuItem, string ownerName, bool isPersistent)
    {
        try
        {
            this.ProcessMenuItem(menuItem, ownerName, isPersistent);
        }
        catch (Exception ex)
        {
            this.log.Debug($"[MogDub] 处理右键菜单项（{ownerName}）时跳过异常: {ex.Message}");
        }
    }

    private void ProcessMenuItem(MenuItem menuItem, string ownerName, bool isPersistent)
    {
        var state = this.GetOrTrackMenuItemState(menuItem);
        var isPluginEnabled = this.IsTranslationAllowed(ownerName);
        var shouldRecord = SeStringTranslationHelper.ShouldRecordForPlugin(this.configuration, ownerName);
        var snapshot = isPluginEnabled || shouldRecord
            ? this.repository.GetSnapshot(ownerName)
            : null;

        SeStringTranslationHelper.ProcessField(
            menuItem,
            state.Name,
            ownerName,
            kind: "ContextMenu",
            current: menuItem.Name,
            setField: static (item, value) => item.Name = value,
            allowTranslate: isPluginEnabled,
            shouldRecord: shouldRecord,
            snapshot: snapshot,
            recorder: this.recorder,
            hitCounter: ref this.translationHitCount,
            countCachedHit: !isPersistent);

        if (menuItem.IsSubmenu && menuItem.OnClicked is not null)
        {
            this.WrapSubmenuClickHandler(menuItem, state, ownerName);
        }
    }

    private void WrapSubmenuClickHandler(MenuItem menuItem, TrackedMenuItemState state, string ownerName)
    {
        var currentOnClicked = menuItem.OnClicked;
        if (currentOnClicked is null || ReferenceEquals(currentOnClicked, state.WrappedOnClicked))
        {
            return;
        }

        state.OriginalOnClicked = currentOnClicked;
        state.WrappedOnClicked = clickedArgs => this.InvokeWrappedSubmenuClick(state, ownerName, clickedArgs);
        menuItem.OnClicked = state.WrappedOnClicked;
    }

    private void InvokeWrappedSubmenuClick(
        TrackedMenuItemState state,
        string ownerName,
        IMenuItemClickedArgs clickedArgs)
    {
        var original = state.OriginalOnClicked;
        if (original is null)
        {
            return;
        }

        if (Volatile.Read(ref this.disposed) != 0 || !this.IsHealthy)
        {
            original(clickedArgs);
            return;
        }

        var proxyArgs = new InterceptingMenuItemClickedArgs(
            clickedArgs,
            (name, items) => this.ProcessSubmenuOpen(name, items, ownerName));
        original(proxyArgs);
    }

    private SeString? ProcessSubmenuOpen(SeString? title, IReadOnlyList<IMenuItem> items, string ownerName)
    {
        var translatedTitle = title;

        try
        {
            var isPluginEnabled = this.IsTranslationAllowed(ownerName);
            var shouldRecord = SeStringTranslationHelper.ShouldRecordForPlugin(this.configuration, ownerName);
            var snapshot = isPluginEnabled || shouldRecord
                ? this.repository.GetSnapshot(ownerName)
                : null;

            if (title is not null)
            {
                if (shouldRecord)
                {
                    SeStringTranslationHelper.RecordTextSegments(
                        title,
                        ownerName,
                        kind: "ContextMenu",
                        this.recorder,
                        snapshot);
                }

                if (isPluginEnabled &&
                    snapshot is not null &&
                    SeStringTranslationHelper.TryTranslateSeString(title, snapshot, out var candidate) &&
                    candidate is not null)
                {
                    translatedTitle = candidate;
                    Interlocked.Increment(ref this.translationHitCount);
                }
            }

            if (items is not null)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is MenuItem subItem)
                    {
                        this.ProcessMenuItemSafe(subItem, ownerName, isPersistent: false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            this.log.Debug($"[MogDub] 处理右键子菜单（{ownerName}）时跳过异常: {ex.Message}");
        }

        return translatedTitle;
    }

    private List<IMenuItem> CopyScopedPersistentMenuItems(object scopedObj)
    {
        var result = new List<IMenuItem>();
        if (this.scopedMenuItemsProp?.GetValue(scopedObj) is not Dictionary<ContextMenuType, List<IMenuItem>> dict)
        {
            return result;
        }

        var lockObj = this.scopedMenuItemsLockProp?.GetValue(scopedObj) as Lock;
        if (lockObj is not null)
        {
            using (lockObj.EnterScope())
            {
                CopyDictionaryItems(dict, result);
            }
        }
        else
        {
            CopyDictionaryItems(dict, result);
        }

        return result;
    }

    private static void CopyDictionaryItems(
        Dictionary<ContextMenuType, List<IMenuItem>> dict,
        List<IMenuItem> destination)
    {
        foreach (var list in dict.Values)
        {
            if (list is null || list.Count == 0)
            {
                continue;
            }

            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is not null)
                {
                    destination.Add(list[i]);
                }
            }
        }
    }

    private void EnsureAssemblyOwnershipIndex(ref bool refreshedThisSync)
    {
        if (refreshedThisSync)
        {
            return;
        }

        refreshedThisSync = true;
        this.assemblyPathToPlugin.Clear();
        this.assemblyNameToPlugin.Clear();
        this.alcToPlugin.Clear();

        try
        {
            foreach (var plugin in this.pluginInterface.InstalledPlugins)
            {
                if (!plugin.IsLoaded || string.IsNullOrWhiteSpace(plugin.InternalName))
                {
                    continue;
                }

                var internalName = plugin.InternalName;
                this.assemblyNameToPlugin[internalName] = internalName;

                if (this.contextTracker.TryGetPluginAssemblyPath(internalName, out var asmPath) &&
                    !string.IsNullOrWhiteSpace(asmPath))
                {
                    this.assemblyPathToPlugin[NormalizePath(asmPath)] = internalName;

                    var fileNameNoExt = Path.GetFileNameWithoutExtension(asmPath);
                    if (!string.IsNullOrWhiteSpace(fileNameNoExt))
                    {
                        this.assemblyNameToPlugin.TryAdd(fileNameNoExt, internalName);
                    }
                }
            }

            foreach (var alc in AssemblyLoadContext.All)
            {
                if (alc == AssemblyLoadContext.Default)
                {
                    continue;
                }

                foreach (var asm in alc.Assemblies)
                {
                    if (this.TryMatchAssemblyDirect(asm, out var matchedPlugin))
                    {
                        this.alcToPlugin[alc] = matchedPlugin;
                        break;
                    }
                }
            }
        }
        catch
        {
            // Keep partial index if plugin enumeration is temporarily unavailable
        }
    }

    private string? TryResolveOwnerFromDelegate(Delegate del)
    {
        var list = del.GetInvocationList();
        for (var i = 0; i < list.Length; i++)
        {
            var entry = list[i];
            if (this.TryResolveOwnerFromAssembly(entry.Method.DeclaringType?.Assembly, out var owner) ||
                this.TryResolveOwnerFromAssembly(entry.Target?.GetType().Assembly, out owner))
            {
                return owner;
            }
        }

        return null;
    }

    private string? TryResolveOwnerFromMenuItems(List<IMenuItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var onClicked = items[i].OnClicked;
            if (onClicked is null)
            {
                continue;
            }

            var owner = this.TryResolveOwnerFromDelegate(onClicked);
            if (!string.IsNullOrWhiteSpace(owner))
            {
                return owner;
            }
        }

        return null;
    }

    private bool TryResolveOwnerFromAssembly(Assembly? assembly, out string ownerName)
    {
        ownerName = string.Empty;
        if (assembly is null || IsIgnoredFrameworkAssembly(assembly))
        {
            return false;
        }

        if (this.TryMatchAssemblyDirect(assembly, out ownerName))
        {
            return true;
        }

        var alc = AssemblyLoadContext.GetLoadContext(assembly);
        if (alc is not null &&
            alc != AssemblyLoadContext.Default &&
            this.alcToPlugin.TryGetValue(alc, out var alcOwner))
        {
            ownerName = alcOwner;
            return true;
        }

        return false;
    }

    private bool TryMatchAssemblyDirect(Assembly assembly, out string ownerName)
    {
        ownerName = string.Empty;
        if (IsIgnoredFrameworkAssembly(assembly))
        {
            return false;
        }

        var loc = assembly.Location;
        if (!string.IsNullOrWhiteSpace(loc) &&
            this.assemblyPathToPlugin.TryGetValue(NormalizePath(loc), out var byPath))
        {
            ownerName = byPath;
            return true;
        }

        var simpleName = assembly.GetName().Name;
        if (!string.IsNullOrWhiteSpace(simpleName) &&
            this.assemblyNameToPlugin.TryGetValue(simpleName, out var byName))
        {
            ownerName = byName;
            return true;
        }

        return false;
    }

    private static bool IsIgnoredFrameworkAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return string.Equals(name, "MogDub", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "Dalamud", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private bool IsTranslationAllowed(string ownerName)
    {
        return this.configuration.GlobalEnabled &&
               this.configuration.EnableContextMenuTranslation &&
               (this.configuration.DisabledPlugins is null || !this.configuration.DisabledPlugins.Contains(ownerName)) &&
               this.configuration.IsContextMenuTranslationEnabled(ownerName);
    }

    private TrackedScopedContextMenu GetOrTrackScoped(object scopedObj)
    {
        if (this.trackedScoped.TryGetValue(scopedObj, out var existing))
        {
            return existing;
        }

        var created = new TrackedScopedContextMenu();
        this.trackedScoped.Add(scopedObj, created);
        this.scopedRefs.Add(new WeakReference<object>(scopedObj));
        return created;
    }

    private TrackedMenuItemState GetOrTrackMenuItemState(MenuItem menuItem)
    {
        if (this.trackedMenuItems.TryGetValue(menuItem, out var existing))
        {
            return existing;
        }

        var created = new TrackedMenuItemState();
        this.trackedMenuItems.Add(menuItem, created);
        this.menuItemRefs.Add(new WeakReference<object>(menuItem));
        return created;
    }

    private void RestoreMenuItemIfTracked(MenuItem menuItem)
    {
        if (!this.trackedMenuItems.TryGetValue(menuItem, out var state))
        {
            return;
        }

        SeStringTranslationHelper.RestoreIfApplied(
            menuItem,
            state.Name,
            static item => item.Name,
            static (item, value) => item.Name = value);

        try
        {
            if (state.WrappedOnClicked is not null &&
                ReferenceEquals(menuItem.OnClicked, state.WrappedOnClicked))
            {
                menuItem.OnClicked = state.OriginalOnClicked;
            }
        }
        catch
        {
            // Ignore teardown errors
        }
        finally
        {
            state.OriginalOnClicked = null;
            state.WrappedOnClicked = null;
        }
    }

    private void PublishSyncMetrics(int pluginCount, int persistentCount)
    {
        Volatile.Write(ref this.detectedPluginCount, pluginCount);
        Volatile.Write(ref this.persistentItemCount, persistentCount);

        var currentOwners = this.detectedOwners;
        if (pluginCount == 0)
        {
            if (currentOwners.Count != 0)
            {
                this.detectedOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            return;
        }

        if (currentOwners.Count != this.syncOwners.Count || !currentOwners.SetEquals(this.syncOwners))
        {
            this.detectedOwners = new HashSet<string>(this.syncOwners, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void PruneDeadRefs()
    {
        PruneWeakRefList(this.scopedRefs);
        PruneWeakRefList(this.menuItemRefs);
    }

    private static void PruneWeakRefList(List<WeakReference<object>> refs)
    {
        for (var i = refs.Count - 1; i >= 0; i--)
        {
            if (!refs[i].TryGetTarget(out _))
            {
                refs.RemoveAt(i);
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
            this.log.Warning($"[MogDub] ContextMenuTranslator 已触发安全熔断并静默降级: {reason}");
        }
        else
        {
            this.log.Warning($"[MogDub] ContextMenuTranslator 初始化熔断并静默降级: {reason}");
        }
    }
}
