using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MogDub.Models;

public sealed class StaleArchiveEntry
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("translation")]
    public string Translation { get; set; } = string.Empty;

    [JsonPropertyName("archivedPluginVersion")]
    public string ArchivedPluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("archivedUtc")]
    public DateTime ArchivedUtc { get; set; }
}

public sealed class StaleArchivePattern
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

    [JsonPropertyName("archivedPluginVersion")]
    public string ArchivedPluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("archivedUtc")]
    public DateTime ArchivedUtc { get; set; }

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

    public PatternTranslationEntry ToPatternEntry()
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

    public static StaleArchivePattern FromPatternEntry(
        PatternTranslationEntry entry,
        string pluginVersion,
        DateTime archivedUtc)
    {
        if (entry.IsTemplate)
        {
            return new StaleArchivePattern
            {
                Kind = entry.Kind ?? string.Empty,
                Template = entry.Template,
                Translation = entry.Translation ?? string.Empty,
                ArchivedPluginVersion = pluginVersion ?? string.Empty,
                ArchivedUtc = archivedUtc,
            };
        }

        return new StaleArchivePattern
        {
            Kind = entry.Kind ?? string.Empty,
            Pattern = entry.Pattern,
            Replace = entry.Replace ?? string.Empty,
            ArchivedPluginVersion = pluginVersion ?? string.Empty,
            ArchivedUtc = archivedUtc,
        };
    }
}

public sealed class StaleArchiveFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("internalName")]
    public string InternalName { get; set; } = string.Empty;

    [JsonPropertyName("lastArchivedPluginVersion")]
    public string LastArchivedPluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("lastArchivedUtc")]
    public DateTime LastArchivedUtc { get; set; }

    [JsonPropertyName("entries")]
    public Dictionary<string, StaleArchiveEntry> Entries { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("patterns")]
    public List<StaleArchivePattern>? Patterns { get; set; }
}

public sealed class ObservedCaptureCacheFile
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("internalName")]
    public string InternalName { get; set; } = string.Empty;

    [JsonPropertyName("pluginVersion")]
    public string PluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("updatedUtc")]
    public DateTime UpdatedUtc { get; set; }

    [JsonPropertyName("observedTexts")]
    public List<string> ObservedTexts { get; set; } = new();

    [JsonPropertyName("observedPatternSamples")]
    public List<string> ObservedPatternSamples { get; set; } = new();
}

public sealed record StalePreviewItem(
    string Key,
    string Translation,
    bool IsPattern,
    bool FromOfficial,
    bool FromUserOverride);

public sealed record StaleAuditReport(
    bool Success,
    string InternalName,
    string PluginVersion,
    string Message,
    int ScannedMethodCount,
    int ScannedAssemblyCount,
    int LiteralPoolCount,
    int CaptureObservedCount,
    int KeptByStaticScanCount,
    int KeptByLiteralPoolCount,
    int KeptByCaptureCount,
    int KeptByPinnedCount,
    int KeptPatternsCount,
    IReadOnlyList<string> StaleUserEntryKeys,
    int StaleUserTranslatedEntryCount,
    IReadOnlyList<string> StaleUserPatternKeys,
    int StaleUserTranslatedPatternCount,
    IReadOnlyList<string> StaleOfficialEntryKeys,
    int StaleOfficialTranslatedEntryCount,
    IReadOnlyList<string> StaleOfficialPatternKeys,
    int StaleOfficialTranslatedPatternCount,
    IReadOnlyList<StalePreviewItem> PreviewItems)
{
    public bool HasAnyUserStale => this.StaleUserEntryKeys.Count > 0 || this.StaleUserPatternKeys.Count > 0;

    public bool HasAnyOfficialStale => this.StaleOfficialEntryKeys.Count > 0 || this.StaleOfficialPatternKeys.Count > 0;

    public bool HasAnyStale => this.HasAnyUserStale || this.HasAnyOfficialStale;
}

public sealed record StalePruneResult(
    bool Success,
    int ArchivedEntriesCount,
    int ArchivedPatternsCount,
    int RemovedUserEntriesCount,
    int RemovedUserPatternsCount,
    int RemovedOfficialEntriesCount,
    int RemovedOfficialPatternsCount,
    string? ArchivePath,
    string? BackupPath,
    string Message);
