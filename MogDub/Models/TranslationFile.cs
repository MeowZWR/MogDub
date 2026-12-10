using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MogDub.Models;

public enum TranslationSource
{
    None = 0,
    Bundled = 1,
    UserOverride = 2,
    Merged = 3,
}

public sealed class TranslationEntry
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("translation")]
    public string Translation { get; set; } = string.Empty;
}

public sealed class PatternTranslationEntry
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("template")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Template { get; set; }

    [JsonPropertyName("translation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Translation { get; set; }

    [JsonPropertyName("pattern")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pattern { get; set; }

    [JsonPropertyName("replace")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Replace { get; set; }

    [JsonIgnore]
    public bool IsTemplate => !string.IsNullOrWhiteSpace(this.Template);

    [JsonIgnore]
    public string EffectiveKey => !string.IsNullOrWhiteSpace(this.Template)
        ? this.Template
        : this.Pattern ?? string.Empty;

    [JsonIgnore]
    public string EffectiveTranslation => this.IsTemplate
        ? this.Translation ?? string.Empty
        : this.Replace ?? string.Empty;

    [JsonIgnore]
    public bool HasTranslation => !string.IsNullOrWhiteSpace(this.EffectiveTranslation);

    public PatternTranslationEntry Clone()
    {
        if (this.IsTemplate)
        {
            return new PatternTranslationEntry
            {
                Kind = this.Kind ?? string.Empty,
                Template = this.Template,
                Translation = this.Translation ?? string.Empty,
            };
        }

        return new PatternTranslationEntry
        {
            Kind = this.Kind ?? string.Empty,
            Pattern = this.Pattern,
            Replace = this.Replace ?? string.Empty,
        };
    }
}

public sealed class TranslationFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("internalName")]
    public string InternalName { get; set; } = string.Empty;

    [JsonPropertyName("pluginVersion")]
    public string PluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("entries")]
    public Dictionary<string, TranslationEntry> Entries { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("patterns")]
    public List<PatternTranslationEntry>? Patterns { get; set; }
}

public sealed record PluginTranslationInfo(
    string InternalName,
    string PluginVersion,
    TranslationSource Source,
    int TotalEntries,
    int TranslatedEntries,
    string? BundledPath,
    string? UserOverridePath,
    DateTime LastLoadedUtc,
    int TotalPatterns = 0,
    int TranslatedPatterns = 0);
