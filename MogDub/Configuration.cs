using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;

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
    }

    public void Save()
    {
        this.pluginInterface?.SavePluginConfig(this);
    }
}
