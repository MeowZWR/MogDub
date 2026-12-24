using System;
using System.Collections.Generic;
using System.IO;
using MogDub.Models;

namespace MogDub.Core;

internal sealed class TranslationImportExportService
{
    private readonly TranslationFileStore store;
    private readonly Func<string, TranslationPriorityMode> getPriorityMode;
    private readonly Action<string, string?> acknowledgeBundledHashIfUnset;
    private readonly Action<string, string?> suppressWatcher;
    private readonly Action<string> reloadPlugin;

    public TranslationImportExportService(
        TranslationFileStore store,
        Func<string, TranslationPriorityMode> getPriorityMode,
        Action<string, string?> acknowledgeBundledHashIfUnset,
        Action<string, string?> suppressWatcher,
        Action<string> reloadPlugin)
    {
        this.store = store;
        this.getPriorityMode = getPriorityMode;
        this.acknowledgeBundledHashIfUnset = acknowledgeBundledHashIfUnset;
        this.suppressWatcher = suppressWatcher;
        this.reloadPlugin = reloadPlugin;
    }

    public string ExportIncrementalToUserOverride(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
    {
        Directory.CreateDirectory(this.store.UserOverrideDirectory);

        var existingUserPath = this.store.GetUserOverrideFilePath(internalName);
        var targetPath = existingUserPath ?? Path.Combine(this.store.UserOverrideDirectory, $"{internalName}.json");

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var existingUserFile = existingUserPath != null ? TranslationFileStore.TryLoadTranslationFile(existingUserPath) : null;

        var canonicalName = !string.IsNullOrWhiteSpace(existingUserFile?.InternalName)
            ? existingUserFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var userEntries = CopyEntries(existingUserFile?.Entries);
        var bundledPatternMap = TranslationMergeEngine.BuildPatternMap(bundledFile?.Patterns);
        var userPatternMap = TranslationMergeEngine.BuildPatternMap(existingUserFile?.Patterns);

        var mergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, existingUserFile, this.getPriorityMode(canonicalName));
        var allPatternsIndex = PatternRuleEngine.CompileMaintenanceIndex(mergedPatterns, translatedOnly: false);

        foreach (var (visibleText, kind) in capturedKindByVisibleText)
        {
            if (string.IsNullOrEmpty(visibleText) || allPatternsIndex.MatchesAny(visibleText))
            {
                continue;
            }

            if (userEntries.TryGetValue(visibleText, out var existingEntry))
            {
                if (string.IsNullOrWhiteSpace(existingEntry.Kind) && !string.IsNullOrWhiteSpace(kind))
                {
                    existingEntry.Kind = kind;
                }

                continue;
            }

            if (bundledFile?.Entries != null &&
                bundledFile.Entries.TryGetValue(visibleText, out var bundledEntry) &&
                bundledEntry != null &&
                !string.IsNullOrWhiteSpace(bundledEntry.Translation))
            {
                continue;
            }

            userEntries[visibleText] = new TranslationEntry
            {
                Kind = kind ?? string.Empty,
                Translation = string.Empty,
            };
        }

        if (capturedPatterns != null)
        {
            for (var i = 0; i < capturedPatterns.Count; i++)
            {
                var captured = capturedPatterns[i];
                var key = captured?.EffectiveKey ?? string.Empty;
                if (captured is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (userPatternMap.TryGetValue(key, out var existingPattern))
                {
                    if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(captured.Kind))
                    {
                        existingPattern.Kind = captured.Kind;
                    }

                    continue;
                }

                if (bundledPatternMap.TryGetValue(key, out var bundledPattern) && bundledPattern.HasTranslation)
                {
                    continue;
                }

                var cloned = captured.Clone();
                if (cloned.IsTemplate)
                {
                    cloned.Translation = string.Empty;
                }
                else
                {
                    cloned.Replace = string.Empty;
                }

                userPatternMap[key] = cloned;
            }
        }

        var deltaEntries = TranslationMergeEngine.FilterDeltaEntries(userEntries, bundledFile);
        var deltaPatterns = TranslationMergeEngine.FilterDeltaPatterns(userPatternMap.Values, bundledFile);

        if (bundledFile != null && deltaEntries.Count == 0 && deltaPatterns.Count == 0)
        {
            this.ArchiveAndDeleteEmptyUserOverride(canonicalName, existingUserPath, bundledPath);
            return targetPath;
        }

        var resultFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = !string.IsNullOrWhiteSpace(pluginVersion)
                ? pluginVersion
                : existingUserFile?.PluginVersion ?? bundledFile?.PluginVersion ?? string.Empty,
            Entries = TranslationMergeEngine.SortEntriesByKey(deltaEntries),
            Patterns = deltaPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(deltaPatterns) : null,
        };

        this.suppressWatcher(canonicalName, targetPath);
        TranslationFileStore.WriteJsonAtomic(targetPath, TranslationFileStore.SerializeJson(resultFile));

        if (existingUserPath is null && bundledPath != null)
        {
            this.acknowledgeBundledHashIfUnset(canonicalName, bundledPath);
        }

        this.reloadPlugin(canonicalName);
        return targetPath;
    }

    public string ExportUntranslatedToDesktop(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        out int exportedCount,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
    {
        var outputDir = TranslationFileStore.GetDefaultExportDirectory();
        return this.ExportUntranslatedToDirectory(
            internalName,
            pluginVersion,
            capturedKindByVisibleText,
            outputDir,
            out exportedCount,
            capturedPatterns);
    }

    public string ExportUntranslatedToDirectory(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        string outputDir,
        out int exportedCount,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            throw new ArgumentException("Plugin internal name must not be empty.", nameof(internalName));
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            throw new ArgumentException("Output directory must not be empty.", nameof(outputDir));
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        var userPath = this.store.GetUserOverrideFilePath(internalName);

        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var userFile = userPath != null ? TranslationFileStore.TryLoadTranslationFile(userPath) : null;

        var priorityMode = this.getPriorityMode(internalName);
        var mergedEntries = TranslationMergeEngine.MergeEntries(bundledFile, userFile, priorityMode);
        var mergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, userFile, priorityMode);
        var allPatternsIndex = PatternRuleEngine.CompileMaintenanceIndex(mergedPatterns, translatedOnly: false);
        var staticCoverageIndex = PatternRuleEngine.CompileStaticCoverageIndex(mergedPatterns);

        var translatedEntryKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, e) in mergedEntries)
        {
            if (!string.IsNullOrEmpty(k) && e != null && !string.IsNullOrWhiteSpace(e.Translation))
            {
                translatedEntryKeys.Add(k);
            }
        }

        var untranslatedEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var untranslatedPatterns = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);

        foreach (var (key, entry) in mergedEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Translation) && !staticCoverageIndex.IsCoveredByStaticCoverage(key, translatedEntryKeys))
            {
                untranslatedEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = string.Empty,
                };
            }
        }

        if (capturedKindByVisibleText != null)
        {
            foreach (var (visibleText, kind) in capturedKindByVisibleText)
            {
                if (string.IsNullOrEmpty(visibleText) || allPatternsIndex.MatchesAny(visibleText))
                {
                    continue;
                }

                if (mergedEntries.TryGetValue(visibleText, out var existingMerged) &&
                    !string.IsNullOrWhiteSpace(existingMerged.Translation))
                {
                    continue;
                }

                if (!untranslatedEntries.TryGetValue(visibleText, out var existingEntry))
                {
                    untranslatedEntries[visibleText] = new TranslationEntry
                    {
                        Kind = kind ?? string.Empty,
                        Translation = string.Empty,
                    };
                }
                else if (string.IsNullOrWhiteSpace(existingEntry.Kind) && !string.IsNullOrWhiteSpace(kind))
                {
                    existingEntry.Kind = kind;
                }
            }
        }

        var mergedPatternByKey = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            var p = mergedPatterns[i];
            var key = p?.EffectiveKey ?? string.Empty;
            if (p is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            mergedPatternByKey[key] = p;
            if (!p.HasTranslation)
            {
                var cloned = p.Clone();
                if (cloned.IsTemplate)
                {
                    cloned.Translation = string.Empty;
                }
                else
                {
                    cloned.Replace = string.Empty;
                }

                untranslatedPatterns[key] = cloned;
            }
        }

        if (capturedPatterns != null)
        {
            for (var i = 0; i < capturedPatterns.Count; i++)
            {
                var captured = capturedPatterns[i];
                var key = captured?.EffectiveKey ?? string.Empty;
                if (captured is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (mergedPatternByKey.TryGetValue(key, out var existingMergedPattern) &&
                    existingMergedPattern.HasTranslation)
                {
                    continue;
                }

                if (!untranslatedPatterns.TryGetValue(key, out var existingPattern))
                {
                    var cloned = captured.Clone();
                    if (cloned.IsTemplate)
                    {
                        cloned.Translation = string.Empty;
                    }
                    else
                    {
                        cloned.Replace = string.Empty;
                    }

                    untranslatedPatterns[key] = cloned;
                }
                else if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(captured.Kind))
                {
                    existingPattern.Kind = captured.Kind;
                }
            }
        }

        exportedCount = untranslatedEntries.Count + untranslatedPatterns.Count;
        if (exportedCount == 0)
        {
            return string.Empty;
        }

        Directory.CreateDirectory(outputDir);

        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var resolvedVersion = !string.IsNullOrWhiteSpace(pluginVersion)
            ? pluginVersion
            : !string.IsNullOrWhiteSpace(userFile?.PluginVersion)
                ? userFile.PluginVersion
                : bundledFile?.PluginVersion ?? string.Empty;

        var exportFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = resolvedVersion,
            Entries = TranslationMergeEngine.SortEntriesByKey(untranslatedEntries),
            Patterns = untranslatedPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(untranslatedPatterns.Values) : null,
        };

        var outputPath = Path.Combine(outputDir, $"{canonicalName}_untranslated.json");
        TranslationFileStore.WriteJsonAtomic(outputPath, TranslationFileStore.SerializeJson(exportFile));
        return outputPath;
    }

    public ImportResult ImportAndMergeJson(string expectedInternalName, string jsonFilePath)
    {
        if (string.IsNullOrWhiteSpace(expectedInternalName))
        {
            return new ImportResult(false, "导入失败：目标插件名不能为空。", 0, 0, 0);
        }

        if (string.IsNullOrWhiteSpace(jsonFilePath) || !File.Exists(jsonFilePath))
        {
            return new ImportResult(false, "导入失败：所选 JSON 文件不存在。", 0, 0, 0);
        }

        var trimmedExpected = expectedInternalName.Trim();
        if (!TranslationFileStore.TryValidateTranslationFile(jsonFilePath, trimmedExpected, out var importedFile, out var validationError) ||
            importedFile is null)
        {
            return new ImportResult(false, $"导入失败：{validationError}", 0, 0, 0);
        }

        Directory.CreateDirectory(this.store.UserOverrideDirectory);

        var existingUserPath = this.store.GetUserOverrideFilePath(trimmedExpected);
        var targetPath = existingUserPath ?? Path.Combine(this.store.UserOverrideDirectory, $"{trimmedExpected}.json");
        var existingUserFile = existingUserPath != null ? TranslationFileStore.TryLoadTranslationFile(existingUserPath) : null;

        var mergedUserEntries = CopyEntries(existingUserFile?.Entries);

        var addedCount = 0;
        var updatedCount = 0;
        var skippedEmptyCount = 0;
        var importedTranslatedKeys = new List<string>();

        foreach (var (key, entry) in importedFile.Entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Translation))
            {
                skippedEmptyCount++;
                continue;
            }

            importedTranslatedKeys.Add(key);

            if (mergedUserEntries.TryGetValue(key, out var existingEntry))
            {
                existingEntry.Translation = entry.Translation;
                if (string.IsNullOrWhiteSpace(existingEntry.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
                {
                    existingEntry.Kind = entry.Kind;
                }

                if (entry.Pinned)
                {
                    existingEntry.Pinned = true;
                }

                updatedCount++;
            }
            else
            {
                mergedUserEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation,
                    Pinned = entry.Pinned,
                };

                addedCount++;
            }
        }

        var canonicalName = !string.IsNullOrWhiteSpace(existingUserFile?.InternalName)
            ? existingUserFile.InternalName
            : trimmedExpected;

        var pluginVersion = !string.IsNullOrWhiteSpace(importedFile.PluginVersion)
            ? importedFile.PluginVersion
            : existingUserFile?.PluginVersion ?? string.Empty;

        var mergedUserPatterns = TranslationMergeEngine.BuildPatternMap(existingUserFile?.Patterns);
        var patternAddedCount = 0;
        var patternUpdatedCount = 0;

        if (importedFile.Patterns != null)
        {
            for (var i = 0; i < importedFile.Patterns.Count; i++)
            {
                var p = importedFile.Patterns[i];
                var key = p?.EffectiveKey ?? string.Empty;
                if (p is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (!p.HasTranslation)
                {
                    skippedEmptyCount++;
                    continue;
                }

                if (mergedUserPatterns.TryGetValue(key, out var existingPattern))
                {
                    if (existingPattern.IsTemplate)
                    {
                        existingPattern.Translation = p.EffectiveTranslation;
                    }
                    else
                    {
                        existingPattern.Replace = p.EffectiveTranslation;
                    }

                    if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(p.Kind))
                    {
                        existingPattern.Kind = p.Kind;
                    }

                    patternUpdatedCount++;
                }
                else
                {
                    mergedUserPatterns[key] = p.Clone();
                    patternAddedCount++;
                }
            }
        }

        var totalAdded = addedCount + patternAddedCount;
        var totalUpdated = updatedCount + patternUpdatedCount;

        var bundledPath = this.store.GetOfficialFilePath(canonicalName);
        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var finalUserEntries = TranslationMergeEngine.FilterDeltaEntries(mergedUserEntries, bundledFile);
        var finalUserPatterns = TranslationMergeEngine.FilterDeltaPatterns(mergedUserPatterns.Values, bundledFile);

        if (bundledFile != null && finalUserEntries.Count == 0 && finalUserPatterns.Count == 0)
        {
            this.ArchiveAndDeleteEmptyUserOverride(canonicalName, existingUserPath, bundledPath);

            return new ImportResult(
                true,
                $"已导入 {canonicalName}：所有有效译文均与当前在线词库一致，已保持纯在线词库状态。",
                totalAdded,
                totalUpdated,
                skippedEmptyCount,
                importedTranslatedKeys);
        }

        var updatedUserFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = pluginVersion,
            Entries = TranslationMergeEngine.SortEntriesByKey(finalUserEntries),
            Patterns = finalUserPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(finalUserPatterns) : null,
        };

        try
        {
            this.suppressWatcher(canonicalName, targetPath);
            TranslationFileStore.WriteJsonAtomic(targetPath, TranslationFileStore.SerializeJson(updatedUserFile));
        }
        catch (Exception ex)
        {
            return new ImportResult(false, $"导入失败：写入内部词典失败（{ex.Message}）。", 0, 0, 0);
        }

        if (existingUserPath is null && bundledPath != null)
        {
            this.acknowledgeBundledHashIfUnset(canonicalName, bundledPath);
        }

        this.reloadPlugin(canonicalName);

        return new ImportResult(
            true,
            $"已导入 {canonicalName}：新增 {totalAdded} 条，更新 {totalUpdated} 条，跳过空译文 {skippedEmptyCount} 条。",
            totalAdded,
            totalUpdated,
            skippedEmptyCount,
            importedTranslatedKeys);
    }

    public ReleaseExportResult ExportForRelease(
        string internalName,
        string currentPluginVersion,
        bool includeUntranslated = false)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new ReleaseExportResult(false, null, 0, 0, 0, "发版导出失败：目标插件名不能为空。");
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        var userPath = this.store.GetUserOverrideFilePath(internalName);

        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var userFile = userPath != null ? TranslationFileStore.TryLoadTranslationFile(userPath) : null;

        if (bundledFile is null && userFile is null)
        {
            return new ReleaseExportResult(false, null, 0, 0, 0, $"{internalName} 暂无可导出的词典文件。");
        }

        var mergedEntries = TranslationMergeEngine.MergeEntries(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
        var releaseEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var filteredInvalid = 0;
        var filteredUntranslated = 0;
        var filteredRedundantByPattern = 0;

        var mergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
        var releasePatterns = new List<PatternTranslationEntry>();
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            var p = mergedPatterns[i];
            if (p.IsTemplate)
            {
                if (!PatternRuleEngine.TryCompileTemplate(p.Template!, p.Translation ?? string.Empty, out _, out _, out _))
                {
                    filteredInvalid++;
                    continue;
                }

                if (!includeUntranslated && !p.HasTranslation)
                {
                    filteredUntranslated++;
                    continue;
                }

                releasePatterns.Add(p.Clone());
                continue;
            }

            if (string.IsNullOrWhiteSpace(p.Pattern) || !PatternRuleEngine.IsValidRegexPattern(p.Pattern))
            {
                filteredInvalid++;
                continue;
            }

            if (!includeUntranslated && !p.HasTranslation)
            {
                filteredUntranslated++;
                continue;
            }

            releasePatterns.Add(p.Clone());
        }

        var translatedReleasePatternIndex = PatternRuleEngine.CompileMaintenanceIndex(releasePatterns, translatedOnly: true);

        foreach (var (key, entry) in mergedEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                filteredInvalid++;
                continue;
            }

            var kind = entry.Kind ?? string.Empty;
            var translation = entry.Translation ?? string.Empty;
            var hasTranslation = !string.IsNullOrWhiteSpace(translation);

            if (!TranslationTextPolicy.IsValidEntryKey(key, kind))
            {
                if (!hasTranslation ||
                    string.Equals(translation.Trim(), key.Trim(), StringComparison.Ordinal))
                {
                    filteredInvalid++;
                    continue;
                }
            }

            if (!includeUntranslated && !hasTranslation)
            {
                filteredUntranslated++;
                continue;
            }

            if (translatedReleasePatternIndex.IsRedundant(key, translation))
            {
                filteredRedundantByPattern++;
                continue;
            }

            releaseEntries[key] = new TranslationEntry
            {
                Kind = kind,
                Translation = translation,
                Pinned = entry.Pinned,
            };
        }

        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var resolvedVersion = !string.IsNullOrWhiteSpace(currentPluginVersion)
            ? currentPluginVersion
            : !string.IsNullOrWhiteSpace(userFile?.PluginVersion)
                ? userFile.PluginVersion
                : bundledFile?.PluginVersion ?? string.Empty;

        var releaseFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = resolvedVersion,
            Entries = TranslationMergeEngine.SortEntriesByKey(releaseEntries),
            Patterns = releasePatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(releasePatterns) : null,
        };

        try
        {
            Directory.CreateDirectory(this.store.ReleaseExportDirectory);
            var outputPath = Path.Combine(this.store.ReleaseExportDirectory, $"{canonicalName}.json");
            TranslationFileStore.WriteJsonAtomic(outputPath, TranslationFileStore.SerializeJson(releaseFile));

            var totalExported = releaseEntries.Count + releasePatterns.Count;
            var patternNote = releasePatterns.Count > 0 ? $" + {releasePatterns.Count} 条动态正则" : string.Empty;
            var redundantNote = filteredRedundantByPattern > 0 ? $"、动态规则覆盖冗余 {filteredRedundantByPattern} 条" : string.Empty;
            var msg = $"已导出随包发版文件：{canonicalName}.json（{releaseEntries.Count} 条有效译文{patternNote}，过滤无效 {filteredInvalid} 条、未翻译 {filteredUntranslated} 条{redundantNote}）";
            return new ReleaseExportResult(true, outputPath, totalExported, filteredInvalid, filteredUntranslated, msg, filteredRedundantByPattern);
        }
        catch (Exception ex)
        {
            return new ReleaseExportResult(false, null, 0, filteredInvalid, filteredUntranslated, $"发版导出失败：{ex.Message}", filteredRedundantByPattern);
        }
    }

    public string ExportForAuthorRelease(string internalName, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new ArgumentException("Target directory must not be empty.", nameof(targetDir));
        }

        Directory.CreateDirectory(targetDir);

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        var userPath = this.store.GetUserOverrideFilePath(internalName);

        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var userFile = userPath != null ? TranslationFileStore.TryLoadTranslationFile(userPath) : null;

        var mergedEntries = TranslationMergeEngine.MergeEntries(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
        var mergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, userFile, TranslationPriorityMode.LocalFirst);

        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var pluginVersion = !string.IsNullOrWhiteSpace(userFile?.PluginVersion)
            ? userFile.PluginVersion
            : bundledFile?.PluginVersion ?? string.Empty;

        var releaseFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = pluginVersion,
            Entries = TranslationMergeEngine.SortEntriesByKey(mergedEntries),
            Patterns = mergedPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(mergedPatterns) : null,
        };

        var outputPath = Path.Combine(targetDir, $"{canonicalName}.json");
        TranslationFileStore.WriteJsonAtomic(outputPath, TranslationFileStore.SerializeJson(releaseFile));
        return outputPath;
    }

    internal void ArchiveAndDeleteEmptyUserOverride(string canonicalName, string? existingUserPath, string? bundledPath)
    {
        if (existingUserPath != null && File.Exists(existingUserPath))
        {
            try
            {
                _ = this.store.BackupUserOverrideToArchive(canonicalName, existingUserPath);
                this.suppressWatcher(canonicalName, existingUserPath);
                File.Delete(existingUserPath);
            }
            catch
            {
                // Keep existing file if archive/delete fails
            }
        }

        this.acknowledgeBundledHashIfUnset(canonicalName, bundledPath);
        this.reloadPlugin(canonicalName);
    }

    internal static Dictionary<string, TranslationEntry> CopyEntries(Dictionary<string, TranslationEntry>? source)
    {
        var copy = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        if (source is null)
        {
            return copy;
        }

        foreach (var (key, entry) in source)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            copy[key] = new TranslationEntry
            {
                Kind = entry.Kind ?? string.Empty,
                Translation = entry.Translation ?? string.Empty,
                Pinned = entry.Pinned,
            };
        }

        return copy;
    }
}
