using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;
using MogDub.Models;

namespace MogDub;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool GlobalEnabled { get; set; } = true;

    public bool IsAuthorMode { get; set; } = false;

    public bool RecordingEnabled { get; set; } = false;

    public HashSet<string> DisabledPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DisabledHooks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ManagedPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, TranslationPriorityMode> PluginPriorityModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> AcknowledgedBundledHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? RecordingTargetPlugin { get; set; } = null;

    public string LastAuthorExportDir { get; set; } = string.Empty;

    [NonSerialized]
    private IDalamudPluginInterface? pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        this.DisabledPlugins = this.DisabledPlugins is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(this.DisabledPlugins, StringComparer.OrdinalIgnoreCase);
        this.DisabledHooks = this.DisabledHooks is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(this.DisabledHooks, StringComparer.OrdinalIgnoreCase);
        this.ManagedPlugins = this.ManagedPlugins is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(this.ManagedPlugins, StringComparer.OrdinalIgnoreCase);

        var normalizedModes = new Dictionary<string, TranslationPriorityMode>(StringComparer.OrdinalIgnoreCase);
        if (this.PluginPriorityModes is not null)
        {
            foreach (var (key, value) in this.PluginPriorityModes)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    normalizedModes[key] = value;
                }
            }
        }

        this.PluginPriorityModes = normalizedModes;

        var normalizedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (this.AcknowledgedBundledHashes is not null)
        {
            foreach (var (key, value) in this.AcknowledgedBundledHashes)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
                {
                    normalizedHashes[key] = value;
                }
            }
        }

        this.AcknowledgedBundledHashes = normalizedHashes;
    }

    public TranslationPriorityMode GetPriorityMode(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || this.PluginPriorityModes is null)
        {
            return TranslationPriorityMode.BundledFirst;
        }

        return this.PluginPriorityModes.TryGetValue(internalName, out var mode)
            ? mode
            : TranslationPriorityMode.BundledFirst;
    }

    public void SetPriorityMode(string internalName, TranslationPriorityMode mode)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        this.PluginPriorityModes ??= new Dictionary<string, TranslationPriorityMode>(StringComparer.OrdinalIgnoreCase);
        this.PluginPriorityModes[internalName] = mode;
    }

    public string? GetAcknowledgedBundledHash(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || this.AcknowledgedBundledHashes is null)
        {
            return null;
        }

        return this.AcknowledgedBundledHashes.TryGetValue(internalName, out var hash)
            ? hash
            : null;
    }

    public void SetAcknowledgedBundledHash(string internalName, string hash)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        this.AcknowledgedBundledHashes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(hash))
        {
            this.AcknowledgedBundledHashes.Remove(internalName);
        }
        else
        {
            this.AcknowledgedBundledHashes[internalName] = hash;
        }
    }

    public void Save()
    {
        this.pluginInterface?.SavePluginConfig(this);
    }
}
