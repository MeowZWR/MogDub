using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Dalamud.Configuration;
using Dalamud.Plugin;
using MogDub.Models;
using MogDub.UI;

namespace MogDub;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool GlobalEnabled { get; set; } = true;

    public bool IsAuthorMode { get; set; } = false;

    public UiThemeStyle ThemeStyle { get; set; } = UiThemeStyle.Dalamud;

    public bool RecordingEnabled { get; set; } = false;

    public bool EnableDtrTooltipTranslation { get; set; } = true;

    public bool EnableDtrTextTranslation { get; set; } = true;

    public bool EnableContextMenuTranslation { get; set; } = true;

    public bool EnableNamePlateTranslation { get; set; } = true;

    public bool EnableCjkWordWrap { get; set; } = false;

    public HashSet<string> DisabledDtrPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DisabledContextMenuPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DisabledNamePlatePlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DisabledPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DisabledHooks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ManagedPlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> AutoUpdatePlugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, TranslationPriorityMode> PluginPriorityModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> AcknowledgedBundledHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string CustomTranslationBaseUrl { get; set; } = string.Empty;

    public string? RecordingTargetPlugin { get; set; } = null;

    public string LastAuthorExportDir { get; set; } = string.Empty;

    [NonSerialized]
    private readonly Lock stateLock = new();

    [NonSerialized]
    private IDalamudPluginInterface? pluginInterface;

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        lock (this.stateLock)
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

            this.AutoUpdatePlugins = NormalizeTrimmedSet(this.AutoUpdatePlugins);
            this.DisabledDtrPlugins = NormalizeTrimmedSet(this.DisabledDtrPlugins);
            this.DisabledContextMenuPlugins = NormalizeTrimmedSet(this.DisabledContextMenuPlugins);
            this.DisabledNamePlatePlugins = NormalizeTrimmedSet(this.DisabledNamePlatePlugins);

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
            this.CustomTranslationBaseUrl = this.CustomTranslationBaseUrl?.Trim() ?? string.Empty;
            this.ThemeStyle = this.ThemeStyle.Normalize();
        }
    }

    public bool IsAutoUpdateEnabled(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        lock (this.stateLock)
        {
            return this.AutoUpdatePlugins is not null && this.AutoUpdatePlugins.Contains(internalName);
        }
    }

    public void SetAutoUpdateEnabled(string internalName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        lock (this.stateLock)
        {
            this.AutoUpdatePlugins ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (enabled)
            {
                this.AutoUpdatePlugins.Add(internalName);
            }
            else
            {
                this.AutoUpdatePlugins.Remove(internalName);
            }
        }
    }

    public IReadOnlyList<string> GetAutoUpdatePluginsSnapshot()
    {
        lock (this.stateLock)
        {
            if (this.AutoUpdatePlugins is null || this.AutoUpdatePlugins.Count == 0)
            {
                return Array.Empty<string>();
            }

            return this.AutoUpdatePlugins.ToList();
        }
    }

    public bool IsDtrTranslationEnabled(string internalName)
        => this.IsEnabledInDisabledSet(this.DisabledDtrPlugins, internalName);

    public void SetDtrTranslationEnabled(string internalName, bool enabled)
    {
        lock (this.stateLock)
        {
            this.DisabledDtrPlugins = UpdateDisabledSet(this.DisabledDtrPlugins, internalName, enabled);
        }
    }

    public bool IsContextMenuTranslationEnabled(string internalName)
        => this.IsEnabledInDisabledSet(this.DisabledContextMenuPlugins, internalName);

    public void SetContextMenuTranslationEnabled(string internalName, bool enabled)
    {
        lock (this.stateLock)
        {
            this.DisabledContextMenuPlugins = UpdateDisabledSet(this.DisabledContextMenuPlugins, internalName, enabled);
        }
    }

    public bool IsNamePlateTranslationEnabled(string internalName)
        => this.IsEnabledInDisabledSet(this.DisabledNamePlatePlugins, internalName);

    public void SetNamePlateTranslationEnabled(string internalName, bool enabled)
    {
        lock (this.stateLock)
        {
            this.DisabledNamePlatePlugins = UpdateDisabledSet(this.DisabledNamePlatePlugins, internalName, enabled);
        }
    }

    private bool IsEnabledInDisabledSet(HashSet<string>? disabledSet, string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        var normalized = internalName.Trim();
        lock (this.stateLock)
        {
            return disabledSet is null || !disabledSet.Contains(normalized);
        }
    }

    private static HashSet<string> UpdateDisabledSet(HashSet<string>? disabledSet, string internalName, bool enabled)
    {
        disabledSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return disabledSet;
        }

        var normalized = internalName.Trim();
        if (enabled)
        {
            disabledSet.Remove(normalized);
        }
        else
        {
            disabledSet.Add(normalized);
        }

        return disabledSet;
    }

    private static HashSet<string> NormalizeTrimmedSet(HashSet<string>? source)
    {
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (source is null)
        {
            return normalized;
        }

        foreach (var name in source)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                normalized.Add(name.Trim());
            }
        }

        return normalized;
    }

    public TranslationPriorityMode GetPriorityMode(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return TranslationPriorityMode.BundledFirst;
        }

        lock (this.stateLock)
        {
            if (this.PluginPriorityModes is null)
            {
                return TranslationPriorityMode.BundledFirst;
            }

            return this.PluginPriorityModes.TryGetValue(internalName, out var mode)
                ? mode
                : TranslationPriorityMode.BundledFirst;
        }
    }

    public void SetPriorityMode(string internalName, TranslationPriorityMode mode)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        lock (this.stateLock)
        {
            this.PluginPriorityModes ??= new Dictionary<string, TranslationPriorityMode>(StringComparer.OrdinalIgnoreCase);
            this.PluginPriorityModes[internalName] = mode;
        }
    }

    public string? GetAcknowledgedBundledHash(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return null;
        }

        lock (this.stateLock)
        {
            if (this.AcknowledgedBundledHashes is null)
            {
                return null;
            }

            return this.AcknowledgedBundledHashes.TryGetValue(internalName, out var hash)
                ? hash
                : null;
        }
    }

    public void SetAcknowledgedBundledHash(string internalName, string hash)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        lock (this.stateLock)
        {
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
    }

    public void Save()
    {
        lock (this.stateLock)
        {
            this.pluginInterface?.SavePluginConfig(this);
        }
    }
}
