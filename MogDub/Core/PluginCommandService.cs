using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace MogDub.Core;

public sealed record PluginCommandEntry(
    string PluginInternalName,
    string Command,
    string RawHelpMessage,
    string? TranslatedHelpMessage,
    bool ShowInHelp);

public sealed class PluginCommandService
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly PluginContextTracker contextTracker;
    private readonly TranslationRepository repository;
    private readonly IPluginLog log;
    private readonly MethodInfo? getPluginByAssemblyMethod;

    public PluginCommandService(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        PluginContextTracker contextTracker,
        TranslationRepository repository,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.contextTracker = contextTracker;
        this.repository = repository;
        this.log = log;

        const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;
        const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        this.getPluginByAssemblyMethod =
            typeof(IDalamudPluginInterface).GetMethod("GetPlugin", PublicInstance, binder: null, types: [typeof(Assembly)], modifiers: null)
            ?? this.pluginInterface.GetType().GetMethod("GetPlugin", AllInstance, binder: null, types: [typeof(Assembly)], modifiers: null);
    }

    public IReadOnlyList<PluginCommandEntry> GetPluginCommands(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return Array.Empty<PluginCommandEntry>();
        }

        var grouped = this.CollectRawCommandsByPlugin(internalName);
        if (!grouped.TryGetValue(internalName, out var rawList) || rawList.Count == 0)
        {
            return Array.Empty<PluginCommandEntry>();
        }

        var snapshot = this.repository.GetSnapshot(internalName);
        return BuildSortedEntries(internalName, rawList, snapshot);
    }

    public IReadOnlyDictionary<string, IReadOnlyList<PluginCommandEntry>> GetAllPluginCommands()
    {
        var result = new Dictionary<string, IReadOnlyList<PluginCommandEntry>>(StringComparer.OrdinalIgnoreCase);
        var discovered = this.contextTracker.GetDiscoveredPluginInfos();
        for (var i = 0; i < discovered.Count; i++)
        {
            var name = discovered[i].InternalName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                result[name] = Array.Empty<PluginCommandEntry>();
            }
        }

        var grouped = this.CollectRawCommandsByPlugin(targetPluginFilter: null);
        foreach (var (pluginName, rawList) in grouped)
        {
            if (rawList.Count == 0)
            {
                continue;
            }

            var snapshot = this.repository.GetSnapshot(pluginName);
            result[pluginName] = BuildSortedEntries(pluginName, rawList, snapshot);
        }

        return result;
    }

    public IReadOnlyList<string> GetCommandHelpMessagesForScan(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return Array.Empty<string>();
        }

        var grouped = this.CollectRawCommandsByPlugin(internalName);
        if (!grouped.TryGetValue(internalName, out var rawList) || rawList.Count == 0)
        {
            return Array.Empty<string>();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var messages = new List<string>(rawList.Count);
        for (var i = 0; i < rawList.Count; i++)
        {
            var trimmed = rawList[i].RawHelpMessage.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                messages.Add(trimmed);
            }
        }

        return messages;
    }

    public bool TryExecuteCommand(string fullCommandLine, out string statusMessage)
    {
        if (string.IsNullOrWhiteSpace(fullCommandLine))
        {
            statusMessage = "指令不能为空。";
            return false;
        }

        var normalized = fullCommandLine.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        try
        {
            if (this.commandManager.ProcessCommand(normalized))
            {
                statusMessage = $"已执行指令 {normalized}。";
                return true;
            }

            statusMessage = $"未能执行指令 {normalized}（指令未注册或未被处理）。";
            return false;
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 执行指令 {normalized} 异常: {ex.Message}");
            statusMessage = $"执行指令 {normalized} 失败：{ex.Message}";
            return false;
        }
    }

    private readonly record struct RawCommandRecord(string Command, string RawHelpMessage, bool ShowInHelp);

    private sealed class FallbackOwnerLookup
    {
        public readonly Dictionary<string, string> PathToPlugin = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<AssemblyLoadContext, string> AlcToPlugin = new();
        public readonly Dictionary<string, string> AssemblyNameToPlugin = new(StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, List<RawCommandRecord>> CollectRawCommandsByPlugin(string? targetPluginFilter)
    {
        var grouped = new Dictionary<string, List<RawCommandRecord>>(StringComparer.OrdinalIgnoreCase);
        FallbackOwnerLookup? fallbackLookup = null;

        try
        {
            foreach (var (command, commandInfo) in this.commandManager.Commands)
            {
                if (string.IsNullOrWhiteSpace(command) || commandInfo is null)
                {
                    continue;
                }

                Delegate? handler = commandInfo.Handler;
                if (handler is null)
                {
                    continue;
                }

                var owner = this.ResolveCommandOwner(handler, ref fallbackLookup);
                if (string.IsNullOrWhiteSpace(owner) ||
                    string.Equals(owner, "MogDub", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (targetPluginFilter is not null &&
                    !string.Equals(owner, targetPluginFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var normalizedCommand = command.Trim();
                if (!normalizedCommand.StartsWith('/'))
                {
                    normalizedCommand = "/" + normalizedCommand;
                }

                string? helpMessage = commandInfo.HelpMessage;
                var rawHelp = helpMessage ?? string.Empty;
                if (!grouped.TryGetValue(owner, out var list))
                {
                    list = new List<RawCommandRecord>();
                    grouped[owner] = list;
                }

                list.Add(new RawCommandRecord(normalizedCommand, rawHelp, commandInfo.ShowInHelp));
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 读取插件指令列表异常: {ex.Message}");
        }

        return grouped;
    }

    private string? ResolveCommandOwner(Delegate handler, ref FallbackOwnerLookup? fallbackLookup)
    {
        var methodAsm = handler.Method.DeclaringType?.Assembly;
        var targetAsm = handler.Target?.GetType().Assembly;

        var primary = this.TryResolveByPluginInterface(methodAsm)
                      ?? (!ReferenceEquals(targetAsm, methodAsm) ? this.TryResolveByPluginInterface(targetAsm) : null);
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary;
        }

        fallbackLookup ??= this.BuildFallbackLookup();
        return TryResolveByFallback(methodAsm, fallbackLookup)
               ?? (!ReferenceEquals(targetAsm, methodAsm) ? TryResolveByFallback(targetAsm, fallbackLookup) : null);
    }

    private string? TryResolveByPluginInterface(Assembly? assembly)
    {
        if (assembly is null || this.getPluginByAssemblyMethod is null || IsExcludedAssembly(assembly))
        {
            return null;
        }

        try
        {
            var result = this.getPluginByAssemblyMethod.Invoke(this.pluginInterface, [assembly]);
            if (result is null)
            {
                return null;
            }

            string? internalName = result is IExposedPlugin exposed
                ? exposed.InternalName
                : result.GetType()
                    .GetProperty("InternalName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.GetValue(result) as string;

            if (string.IsNullOrWhiteSpace(internalName) ||
                string.Equals(internalName, "MogDub", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return internalName;
        }
        catch
        {
            return null;
        }
    }

    private FallbackOwnerLookup BuildFallbackLookup()
    {
        var lookup = new FallbackOwnerLookup();
        var discovered = this.contextTracker.GetDiscoveredPluginInfos();

        for (var i = 0; i < discovered.Count; i++)
        {
            var internalName = discovered[i].InternalName;
            if (string.IsNullOrWhiteSpace(internalName) ||
                string.Equals(internalName, "MogDub", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lookup.AssemblyNameToPlugin[internalName] = internalName;
            if (this.contextTracker.TryGetPluginAssemblyPath(internalName, out var asmPath) &&
                !string.IsNullOrWhiteSpace(asmPath))
            {
                var fullPath = TryNormalizePath(asmPath);
                if (!string.IsNullOrEmpty(fullPath))
                {
                    lookup.PathToPlugin[fullPath] = internalName;
                }
            }
        }

        try
        {
            foreach (var alc in AssemblyLoadContext.All)
            {
                if (ReferenceEquals(alc, AssemblyLoadContext.Default))
                {
                    continue;
                }

                string? matchedPlugin = null;
                foreach (var asm in alc.Assemblies)
                {
                    if (IsExcludedAssembly(asm))
                    {
                        continue;
                    }

                    var loc = TryNormalizePath(asm.Location);
                    if (!string.IsNullOrEmpty(loc) && lookup.PathToPlugin.TryGetValue(loc, out var byPath))
                    {
                        matchedPlugin = byPath;
                        break;
                    }

                    var asmName = asm.GetName().Name;
                    if (!string.IsNullOrWhiteSpace(asmName) &&
                        lookup.AssemblyNameToPlugin.TryGetValue(asmName, out var byName))
                    {
                        matchedPlugin = byName;
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(matchedPlugin))
                {
                    lookup.AlcToPlugin[alc] = matchedPlugin;
                }
            }
        }
        catch
        {
            // Ignore AssemblyLoadContext enumeration races
        }

        return lookup;
    }

    private static string? TryResolveByFallback(Assembly? assembly, FallbackOwnerLookup lookup)
    {
        if (assembly is null || IsExcludedAssembly(assembly))
        {
            return null;
        }

        try
        {
            var loc = TryNormalizePath(assembly.Location);
            if (!string.IsNullOrEmpty(loc) && lookup.PathToPlugin.TryGetValue(loc, out var byPath))
            {
                return byPath;
            }

            var alc = AssemblyLoadContext.GetLoadContext(assembly);
            if (alc is not null &&
                !ReferenceEquals(alc, AssemblyLoadContext.Default) &&
                lookup.AlcToPlugin.TryGetValue(alc, out var byAlc))
            {
                return byAlc;
            }

            var asmName = assembly.GetName().Name;
            if (!string.IsNullOrWhiteSpace(asmName) &&
                lookup.AssemblyNameToPlugin.TryGetValue(asmName, out var byName))
            {
                return byName;
            }
        }
        catch
        {
            // Ignore assembly inspection issues
        }

        return null;
    }

    private static IReadOnlyList<PluginCommandEntry> BuildSortedEntries(
        string internalName,
        List<RawCommandRecord> rawList,
        TranslationSnapshot? snapshot)
    {
        var entries = new List<PluginCommandEntry>(rawList.Count);
        for (var i = 0; i < rawList.Count; i++)
        {
            var item = rawList[i];
            string? translated = null;
            if (snapshot is not null && !string.IsNullOrWhiteSpace(item.RawHelpMessage))
            {
                if (snapshot.TryTranslatePlainText(item.RawHelpMessage, out var exact))
                {
                    translated = exact;
                }
                else
                {
                    var trimmed = item.RawHelpMessage.Trim();
                    if (!string.Equals(trimmed, item.RawHelpMessage, StringComparison.Ordinal) &&
                        snapshot.TryTranslatePlainText(trimmed, out var trimmedTranslated))
                    {
                        translated = trimmedTranslated;
                    }
                }
            }

            entries.Add(new PluginCommandEntry(
                internalName,
                item.Command,
                item.RawHelpMessage,
                translated,
                item.ShowInHelp));
        }

        return entries
            .OrderBy(static e => e.Command, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsExcludedAssembly(Assembly assembly)
    {
        if (assembly.IsDynamic)
        {
            return true;
        }

        var name = assembly.GetName().Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return string.Equals(name, "MogDub", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "Dalamud", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Dalamud.", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase);
    }

    private static string TryNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
