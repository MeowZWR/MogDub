using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed record DiscoveredPluginInfo(
    string InternalName,
    string DisplayName,
    string Version,
    bool IsLoaded,
    bool HasMainUi = false,
    bool HasConfigUi = false)
{
    public bool CanOpenUi => this.IsLoaded && (this.HasMainUi || this.HasConfigUi);
}

public readonly struct PluginDrawContext
{
    public string InternalName { get; }

    public string PluginVersion { get; }

    public TranslationSnapshot? Snapshot { get; }

    public bool IsBypassed { get; }

    public PluginDrawContext(
        string internalName,
        string pluginVersion,
        TranslationSnapshot? snapshot,
        bool isBypassed)
    {
        this.InternalName = internalName;
        this.PluginVersion = pluginVersion;
        this.Snapshot = snapshot;
        this.IsBypassed = isBypassed;
    }
}

public sealed class PluginContextTracker : IDisposable
{
    private const int StackCapacity = 16;

    [ThreadStatic]
    private static PluginDrawContext[]? threadStack;

    [ThreadStatic]
    private static int threadDepth;

    private sealed class TrackedUiBuilder
    {
        public readonly string InternalName;
        public readonly string PluginVersion;
        public readonly bool IsBypassed;
        public readonly Action EnterAction;
        public readonly Action ExitAction;
        public Action? LastWrappedDraw;

        public TrackedUiBuilder(
            string internalName,
            string pluginVersion,
            bool isBypassed,
            Action enterAction,
            Action exitAction)
        {
            this.InternalName = internalName;
            this.PluginVersion = pluginVersion;
            this.IsBypassed = isBypassed;
            this.EnterAction = enterAction;
            this.ExitAction = exitAction;
        }
    }

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly IPluginLog log;
    private readonly Lock syncLock = new();

    private readonly ConditionalWeakTable<object, TrackedUiBuilder> trackedBuilders = new();
    private readonly List<WeakReference<object>> builderRefs = new();

    private object? interfaceManager;
    private FieldInfo? interfaceManagerDrawField;
    private FieldInfo? uiBuilderPluginField;
    private FieldInfo? uiBuilderNamespaceField;
    private FieldInfo? uiBuilderDrawField;
    private PropertyInfo? localPluginInternalNameProp;
    private PropertyInfo? localPluginManifestProp;
    private PropertyInfo? manifestAssemblyVersionProp;

    private Delegate? lastObservedManagerDraw;
    private int disposed;

    public bool IsHealthy { get; private set; }

    public string StatusMessage { get; private set; } = "未初始化";

    public PluginContextTracker(
        IDalamudPluginInterface pluginInterface,
        Configuration configuration,
        TranslationRepository repository,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.configuration = configuration;
        this.repository = repository;
        this.log = log;

        try
        {
            var uiBuilder = pluginInterface.UiBuilder;
            if (uiBuilder is null)
            {
                this.TripCircuit("UiBuilder 实例为空");
                return;
            }

            var uiBuilderType = uiBuilder.GetType();
            const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            this.interfaceManager = this.FindFieldValueByNameOrType(uiBuilder, uiBuilderType, "interfaceManager", "InterfaceManager", out _);
            if (this.interfaceManager is null)
            {
                this.TripCircuit("未找到 UiBuilder.interfaceManager 字段");
                return;
            }

            var managerType = this.interfaceManager.GetType();
            this.interfaceManagerDrawField = managerType.GetField("Draw", InstanceAll);
            if (this.interfaceManagerDrawField is null || !typeof(Delegate).IsAssignableFrom(this.interfaceManagerDrawField.FieldType))
            {
                this.TripCircuit("未找到 InterfaceManager.Draw 字段");
                return;
            }

            this.uiBuilderPluginField = uiBuilderType.GetField("plugin", InstanceAll);
            if (this.uiBuilderPluginField is null)
            {
                this.TripCircuit("未找到 UiBuilder.plugin 字段");
                return;
            }

            this.uiBuilderNamespaceField = uiBuilderType.GetField("namespaceName", InstanceAll);
            if (this.uiBuilderNamespaceField is null)
            {
                this.TripCircuit("未找到 UiBuilder.namespaceName 字段");
                return;
            }

            this.uiBuilderDrawField = uiBuilderType.GetField("Draw", InstanceAll);
            if (this.uiBuilderDrawField is null || this.uiBuilderDrawField.FieldType != typeof(Action))
            {
                this.TripCircuit("未找到 UiBuilder.Draw (Action) 字段");
                return;
            }

            var localPluginType = this.uiBuilderPluginField.FieldType;
            this.localPluginInternalNameProp = localPluginType.GetProperty("InternalName", InstanceAll);
            this.localPluginManifestProp = localPluginType.GetProperty("Manifest", InstanceAll);
            if (this.localPluginInternalNameProp is null || this.localPluginManifestProp is null)
            {
                this.TripCircuit("未找到 LocalPlugin.InternalName 或 Manifest 属性");
                return;
            }

            var manifestType = this.localPluginManifestProp.PropertyType;
            this.manifestAssemblyVersionProp = manifestType.GetProperty("AssemblyVersion", InstanceAll);

            this.IsHealthy = true;
            this.StatusMessage = "正常";
            this.SyncPlugins();
        }
        catch (Exception ex)
        {
            this.TripCircuit($"反射探测异常: {ex.Message}");
        }
    }

    public static bool TryGetCurrent(out PluginDrawContext context)
    {
        var depth = threadDepth;
        var stack = threadStack;
        if (depth > 0 && stack is not null && depth <= stack.Length)
        {
            context = stack[depth - 1];
            return true;
        }

        context = default;
        return false;
    }

    public static void ResetThreadContext()
    {
        threadDepth = 0;
    }

    public void SyncPlugins()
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
                    this.interfaceManager is null ||
                    this.interfaceManagerDrawField is null)
                {
                    return;
                }

                var managerDraw = this.interfaceManagerDrawField.GetValue(this.interfaceManager) as Delegate;
                if (!ReferenceEquals(managerDraw, this.lastObservedManagerDraw))
                {
                    this.DiscoverFromManagerDelegate(managerDraw);
                    this.lastObservedManagerDraw = managerDraw;
                }

                this.RefreshAllTrackedBuilders();
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] SyncPlugins 异常: {ex.Message}");
        }
    }

    public IReadOnlyList<DiscoveredPluginInfo> GetDiscoveredPluginInfos()
    {
        var byInternalName = new Dictionary<string, DiscoveredPluginInfo>(StringComparer.OrdinalIgnoreCase);
        var installedPluginsAvailable = false;

        try
        {
            foreach (var plugin in this.pluginInterface.InstalledPlugins)
            {
                if (!plugin.IsLoaded || string.IsNullOrWhiteSpace(plugin.InternalName))
                {
                    continue;
                }

                if (string.Equals(plugin.InternalName, "MogDub", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var displayName = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.InternalName : plugin.Name;
                var version = plugin.Version?.ToString() ?? string.Empty;
                byInternalName[plugin.InternalName] = new DiscoveredPluginInfo(
                    plugin.InternalName,
                    displayName,
                    version,
                    IsLoaded: true,
                    HasMainUi: plugin.HasMainUi,
                    HasConfigUi: plugin.HasConfigUi);
            }

            installedPluginsAvailable = true;
        }
        catch
        {
            // Fall back to tracked builders below if InstalledPlugins is temporarily unavailable
        }

        if (!installedPluginsAvailable)
        {
            lock (this.syncLock)
            {
                for (var i = this.builderRefs.Count - 1; i >= 0; i--)
                {
                    if (!this.builderRefs[i].TryGetTarget(out var builder))
                    {
                        this.builderRefs.RemoveAt(i);
                        continue;
                    }

                    if (this.trackedBuilders.TryGetValue(builder, out var tracked) &&
                        !tracked.IsBypassed &&
                        !string.IsNullOrWhiteSpace(tracked.InternalName) &&
                        !byInternalName.ContainsKey(tracked.InternalName))
                    {
                        byInternalName[tracked.InternalName] = new DiscoveredPluginInfo(
                            tracked.InternalName,
                            tracked.InternalName,
                            tracked.PluginVersion,
                            IsLoaded: true);
                    }
                }
            }
        }

        return byInternalName.Values
            .OrderBy(static p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static p => p.InternalName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public int GetLoadedPluginCount()
    {
        var seenInternalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedPluginsAvailable = false;

        try
        {
            foreach (var plugin in this.pluginInterface.InstalledPlugins)
            {
                if (!plugin.IsLoaded || string.IsNullOrWhiteSpace(plugin.InternalName))
                {
                    continue;
                }

                if (string.Equals(plugin.InternalName, "MogDub", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                seenInternalNames.Add(plugin.InternalName);
            }

            installedPluginsAvailable = true;
        }
        catch
        {
            // Fall back to tracked builders below if InstalledPlugins is temporarily unavailable
        }

        if (!installedPluginsAvailable)
        {
            lock (this.syncLock)
            {
                for (var i = this.builderRefs.Count - 1; i >= 0; i--)
                {
                    if (!this.builderRefs[i].TryGetTarget(out var builder))
                    {
                        this.builderRefs.RemoveAt(i);
                        continue;
                    }

                    if (this.trackedBuilders.TryGetValue(builder, out var tracked) &&
                        !tracked.IsBypassed &&
                        !string.IsNullOrWhiteSpace(tracked.InternalName))
                    {
                        seenInternalNames.Add(tracked.InternalName);
                    }
                }
            }
        }

        return seenInternalNames.Count;
    }

    public bool TryGetLoadedPluginInfo(string internalName, out DiscoveredPluginInfo info)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            info = default!;
            return false;
        }

        var all = this.GetDiscoveredPluginInfos();
        for (var i = 0; i < all.Count; i++)
        {
            if (string.Equals(all[i].InternalName, internalName, StringComparison.OrdinalIgnoreCase))
            {
                info = all[i];
                return true;
            }
        }

        info = default!;
        return false;
    }

    public IReadOnlyList<string> GetDiscoveredPlugins()
    {
        return this.GetDiscoveredPluginInfos()
            .Select(static p => p.InternalName)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool TryOpenPluginUi(string internalName, bool preferConfigUi, out string statusMessage)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            statusMessage = "未指定目标插件。";
            return false;
        }

        IExposedPlugin? matchedPlugin = null;
        try
        {
            foreach (var plugin in this.pluginInterface.InstalledPlugins)
            {
                if (!plugin.IsLoaded ||
                    !string.Equals(plugin.InternalName, internalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                matchedPlugin = plugin;
                break;
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 查询已加载插件 {internalName} 失败: {ex.Message}");
            statusMessage = $"查询插件 {internalName} 状态失败：{ex.Message}";
            return false;
        }

        if (matchedPlugin is null)
        {
            statusMessage = $"插件 {internalName} 当前未加载，无法打开界面。";
            return false;
        }

        var displayName = string.IsNullOrWhiteSpace(matchedPlugin.Name) ? matchedPlugin.InternalName : matchedPlugin.Name;

        try
        {
            if (preferConfigUi && matchedPlugin.HasConfigUi)
            {
                matchedPlugin.OpenConfigUi();
                statusMessage = $"已打开 {displayName} 的设置界面。";
                return true;
            }

            if (matchedPlugin.HasMainUi)
            {
                matchedPlugin.OpenMainUi();
                statusMessage = $"已打开 {displayName} 的主界面。";
                return true;
            }

            if (matchedPlugin.HasConfigUi)
            {
                matchedPlugin.OpenConfigUi();
                statusMessage = $"已打开 {displayName} 的设置界面。";
                return true;
            }

            statusMessage = $"插件 {displayName} 未注册可打开的主界面或设置界面。";
            return false;
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 打开插件 {internalName} 界面异常: {ex.Message}");
            statusMessage = $"打开 {displayName} 界面失败：{ex.Message}";
            return false;
        }
    }

    public bool TryGetPluginAssemblyPath(string internalName, out string assemblyPath)
    {
        assemblyPath = string.Empty;
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        // 1. Check Dalamud InstalledPlugins (prefer IsLoaded entry when duplicates exist; unwrap ExposedPlugin -> LocalPlugin.DllFile)
        try
        {
            string? unloadedFallbackPath = null;
            foreach (var plugin in this.pluginInterface.InstalledPlugins)
            {
                if (!string.Equals(plugin.InternalName, internalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryExtractAssemblyPathFromObject(plugin, out var foundPath, depth: 0))
                {
                    if (plugin.IsLoaded)
                    {
                        assemblyPath = foundPath;
                        return true;
                    }

                    unloadedFallbackPath ??= foundPath;
                }
            }

            if (!string.IsNullOrEmpty(unloadedFallbackPath))
            {
                assemblyPath = unloadedFallbackPath;
                return true;
            }
        }
        catch
        {
            // Continue to fallback strategies
        }

        // 2. Check tracked UiBuilders -> localPlugin / Draw delegate declaring assembly
        lock (this.syncLock)
        {
            for (var i = this.builderRefs.Count - 1; i >= 0; i--)
            {
                if (!this.builderRefs[i].TryGetTarget(out var uiBuilder))
                {
                    continue;
                }

                if (!this.trackedBuilders.TryGetValue(uiBuilder, out var tracked) ||
                    !string.Equals(tracked.InternalName, internalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var localPlugin = this.uiBuilderPluginField?.GetValue(uiBuilder);
                    if (localPlugin is not null && TryExtractAssemblyPathFromObject(localPlugin, out var localPath))
                    {
                        assemblyPath = localPath;
                        return true;
                    }

                    if (this.uiBuilderDrawField?.GetValue(uiBuilder) is Action drawAction)
                    {
                        var invList = drawAction.GetInvocationList();
                        for (var k = 0; k < invList.Length; k++)
                        {
                            var asm = invList[k].Method.DeclaringType?.Assembly;
                            if (asm is null)
                            {
                                continue;
                            }

                            var asmName = asm.GetName().Name;
                            if (string.Equals(asmName, "MogDub", StringComparison.OrdinalIgnoreCase) ||
                                (asmName?.StartsWith("Dalamud", StringComparison.OrdinalIgnoreCase) ?? false))
                            {
                                continue;
                            }

                            var loc = asm.Location;
                            if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
                            {
                                assemblyPath = loc;
                                return true;
                            }
                        }
                    }
                }
                catch
                {
                    // Continue to next fallback
                }
            }
        }

        // 3. Scan loaded AssemblyLoadContexts and AppDomain assemblies by name
        try
        {
            foreach (var alc in AssemblyLoadContext.All)
            {
                foreach (var asm in alc.Assemblies)
                {
                    var name = asm.GetName().Name;
                    if (!string.Equals(name, internalName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var loc = asm.Location;
                    if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
                    {
                        assemblyPath = loc;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore ALC enumeration issues
        }

        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic)
                {
                    continue;
                }

                var name = asm.GetName().Name;
                if (!string.Equals(name, internalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var loc = asm.Location;
                if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
                {
                    assemblyPath = loc;
                    return true;
                }
            }
        }
        catch
        {
            // Ignore AppDomain enumeration issues
        }

        return false;
    }

    private static bool TryExtractAssemblyPathFromObject(object obj, out string path, int depth = 0)
    {
        path = string.Empty;
        if (depth > 2)
        {
            return false;
        }

        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = obj.GetType();
        string[] propNames = ["DllFile", "AssemblyLocation", "AssemblyFile", "FilePath", "PluginPath"];

        for (var i = 0; i < propNames.Length; i++)
        {
            var prop = type.GetProperty(propNames[i], Flags);
            if (prop is null)
            {
                continue;
            }

            var val = prop.GetValue(obj);
            if (val is FileInfo fi && !string.IsNullOrWhiteSpace(fi.FullName) && File.Exists(fi.FullName))
            {
                path = fi.FullName;
                return true;
            }

            if (val is string str && !string.IsNullOrWhiteSpace(str) && File.Exists(str))
            {
                path = str;
                return true;
            }
        }

        // Check DalamudInterface.AssemblyLocation on LocalPlugin
        var ifaceProp = type.GetProperty("DalamudInterface", Flags);
        if (ifaceProp?.GetValue(obj) is { } dalamudIface &&
            TryExtractAssemblyPathFromObject(dalamudIface, out path, depth + 1))
        {
            return true;
        }

        // Unwrap wrapper objects such as ExposedPlugin (<plugin>P -> LocalPlugin)
        foreach (var field in type.GetFields(Flags))
        {
            if (field.FieldType == typeof(FileInfo) &&
                field.Name.Contains("DllFile", StringComparison.OrdinalIgnoreCase))
            {
                if (field.GetValue(obj) is FileInfo fi && !string.IsNullOrWhiteSpace(fi.FullName) && File.Exists(fi.FullName))
                {
                    path = fi.FullName;
                    return true;
                }

                continue;
            }

            var ftName = field.FieldType.Name;
            if (ftName.Contains("LocalPlugin", StringComparison.OrdinalIgnoreCase) ||
                ftName.Contains("DalamudPluginInterface", StringComparison.OrdinalIgnoreCase))
            {
                var nested = field.GetValue(obj);
                if (nested is not null &&
                    !ReferenceEquals(nested, obj) &&
                    TryExtractAssemblyPathFromObject(nested, out path, depth + 1))
                {
                    return true;
                }
            }
        }

        var loaderProp = type.GetProperty("Loader", Flags);
        if (loaderProp?.GetValue(obj) is { } loader)
        {
            var asmProp = loader.GetType().GetProperty("Assembly", Flags);
            if (asmProp?.GetValue(loader) is Assembly asm && !string.IsNullOrWhiteSpace(asm.Location) && File.Exists(asm.Location))
            {
                path = asm.Location;
                return true;
            }
        }

        return false;
    }

    private void DiscoverFromManagerDelegate(Delegate? managerDraw)
    {
        if (managerDraw is null)
        {
            return;
        }

        var activeBuilders = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var invocationList = managerDraw.GetInvocationList();
        for (var i = 0; i < invocationList.Length; i++)
        {
            var target = invocationList[i].Target;
            if (target is null)
            {
                continue;
            }

            if (this.uiBuilderDrawField is not null &&
                this.uiBuilderDrawField.DeclaringType is not null &&
                this.uiBuilderDrawField.DeclaringType.IsInstanceOfType(target))
            {
                activeBuilders.Add(target);
                this.EnsureTrackedBuilder(target);
            }
        }

        // Prune tracked UiBuilders that were removed from InterfaceManager.Draw (plugin disabled/unloaded)
        for (var i = this.builderRefs.Count - 1; i >= 0; i--)
        {
            if (!this.builderRefs[i].TryGetTarget(out var builder) || !activeBuilders.Contains(builder))
            {
                this.builderRefs.RemoveAt(i);
            }
        }
    }

    private void EnsureTrackedBuilder(object uiBuilder)
    {
        if (this.trackedBuilders.TryGetValue(uiBuilder, out _))
        {
            return;
        }

        var localPlugin = this.uiBuilderPluginField?.GetValue(uiBuilder);
        string internalName;
        string pluginVersion;
        bool isBypassed;

        if (localPlugin is null)
        {
            var ns = this.uiBuilderNamespaceField?.GetValue(uiBuilder) as string;
            internalName = string.IsNullOrWhiteSpace(ns) ? "Dalamud" : ns;
            pluginVersion = string.Empty;
            isBypassed = true;
        }
        else
        {
            internalName = this.localPluginInternalNameProp?.GetValue(localPlugin) as string ?? string.Empty;
            pluginVersion = this.ReadPluginVersion(localPlugin);
            isBypassed = string.IsNullOrWhiteSpace(internalName) ||
                         string.Equals(internalName, "MogDub", StringComparison.OrdinalIgnoreCase);
        }

        Action enterAction = isBypassed
            ? () => PushContext(new PluginDrawContext(internalName, pluginVersion, null, isBypassed: true))
            : () =>
            {
                TranslationSnapshot? snapshot = null;
                if (this.configuration.GlobalEnabled &&
                    !this.configuration.DisabledPlugins.Contains(internalName))
                {
                    snapshot = this.repository.GetSnapshot(internalName);
                }

                PushContext(new PluginDrawContext(internalName, pluginVersion, snapshot, isBypassed: false));
            };

        Action exitAction = PopContext;

        var tracked = new TrackedUiBuilder(internalName, pluginVersion, isBypassed, enterAction, exitAction);
        this.trackedBuilders.Add(uiBuilder, tracked);
        this.builderRefs.Add(new WeakReference<object>(uiBuilder));
    }

    private void RefreshAllTrackedBuilders()
    {
        if (this.uiBuilderDrawField is null)
        {
            return;
        }

        for (var i = this.builderRefs.Count - 1; i >= 0; i--)
        {
            if (!this.builderRefs[i].TryGetTarget(out var uiBuilder))
            {
                this.builderRefs.RemoveAt(i);
                continue;
            }

            if (!this.trackedBuilders.TryGetValue(uiBuilder, out var tracked))
            {
                continue;
            }

            var currentDraw = this.uiBuilderDrawField.GetValue(uiBuilder) as Action;
            if (currentDraw is null)
            {
                tracked.LastWrappedDraw = null;
                continue;
            }

            if (ReferenceEquals(currentDraw, tracked.LastWrappedDraw))
            {
                continue;
            }

            var cleaned = StripBookmarks(currentDraw, tracked.EnterAction, tracked.ExitAction);
            if (cleaned is null)
            {
                this.uiBuilderDrawField.SetValue(uiBuilder, null);
                tracked.LastWrappedDraw = null;
                continue;
            }

            var wrapped = (Action)Delegate.Combine(tracked.EnterAction, cleaned, tracked.ExitAction)!;
            this.uiBuilderDrawField.SetValue(uiBuilder, wrapped);
            tracked.LastWrappedDraw = wrapped;
        }
    }

    private static Action? StripBookmarks(Action? source, Action enterAction, Action exitAction)
    {
        if (source is null)
        {
            return null;
        }

        var list = source.GetInvocationList();
        Action? rebuilt = null;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] is not Action item)
            {
                continue;
            }

            if (item == enterAction || item == exitAction)
            {
                continue;
            }

            rebuilt = rebuilt is null ? item : (Action)Delegate.Combine(rebuilt, item);
        }

        return rebuilt;
    }

    private string ReadPluginVersion(object localPlugin)
    {
        try
        {
            var manifest = this.localPluginManifestProp?.GetValue(localPlugin);
            if (manifest is null || this.manifestAssemblyVersionProp is null)
            {
                return string.Empty;
            }

            var versionObj = this.manifestAssemblyVersionProp.GetValue(manifest);
            return versionObj?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private object? FindFieldValueByNameOrType(
        object instance,
        Type instanceType,
        string preferredFieldName,
        string fallbackTypeNameFragment,
        out FieldInfo? matchedField)
    {
        const BindingFlags InstanceAll = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        var directField = instanceType.GetField(preferredFieldName, InstanceAll);
        if (directField is not null)
        {
            matchedField = directField;
            return directField.GetValue(instance);
        }

        foreach (var field in instanceType.GetFields(InstanceAll))
        {
            if (field.FieldType.Name.Contains(fallbackTypeNameFragment, StringComparison.OrdinalIgnoreCase) ||
                field.Name.Contains(fallbackTypeNameFragment, StringComparison.OrdinalIgnoreCase))
            {
                matchedField = field;
                return field.GetValue(instance);
            }
        }

        matchedField = null;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushContext(in PluginDrawContext context)
    {
        var stack = threadStack;
        if (stack is null)
        {
            stack = new PluginDrawContext[StackCapacity];
            threadStack = stack;
        }

        var depth = threadDepth;
        if (depth < stack.Length)
        {
            stack[depth] = context;
            threadDepth = depth + 1;
        }
        else
        {
            // Overflow guard: overwrite top slot while preserving depth
            stack[stack.Length - 1] = context;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PopContext()
    {
        var depth = threadDepth;
        if (depth > 0)
        {
            depth--;
            threadDepth = depth;
            var stack = threadStack;
            if (stack is not null && depth < stack.Length)
            {
                stack[depth] = default;
            }
        }
    }

    private void TripCircuit(string reason)
    {
        this.IsHealthy = false;
        this.StatusMessage = reason;
        this.log.Warning($"[MogDub] PluginContextTracker 自动熔断降级: {reason}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        lock (this.syncLock)
        {
            if (this.uiBuilderDrawField is not null)
            {
                for (var i = 0; i < this.builderRefs.Count; i++)
                {
                    if (!this.builderRefs[i].TryGetTarget(out var uiBuilder))
                    {
                        continue;
                    }

                    if (!this.trackedBuilders.TryGetValue(uiBuilder, out var tracked))
                    {
                        continue;
                    }

                    try
                    {
                        var currentDraw = this.uiBuilderDrawField.GetValue(uiBuilder) as Action;
                        var cleaned = StripBookmarks(currentDraw, tracked.EnterAction, tracked.ExitAction);
                        this.uiBuilderDrawField.SetValue(uiBuilder, cleaned);
                    }
                    catch
                    {
                        // Ignore cleanup race during plugin unload
                    }
                }
            }

            this.builderRefs.Clear();
            this.lastObservedManagerDraw = null;
        }

        ResetThreadContext();
    }
}
