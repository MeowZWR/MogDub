using System;
using System.Collections.Generic;
using System.IO;
using MogDub.Models;

namespace MogDub.Core;

internal sealed class TranslationMaintenanceService
{
    private readonly TranslationFileStore store;
    private readonly StaleArchiveService staleArchiveService;
    private readonly TranslationImportExportService importExportService;
    private readonly Configuration? configuration;
    private readonly Func<string, TranslationPriorityMode> getPriorityMode;
    private readonly Action<string, string?> acknowledgeBundledHashIfUnset;
    private readonly Action<string, string?> suppressWatcher;
    private readonly Action<string> reloadPlugin;

    public TranslationMaintenanceService(
        TranslationFileStore store,
        StaleArchiveService staleArchiveService,
        TranslationImportExportService importExportService,
        Configuration? configuration,
        Func<string, TranslationPriorityMode> getPriorityMode,
        Action<string, string?> acknowledgeBundledHashIfUnset,
        Action<string, string?> suppressWatcher,
        Action<string> reloadPlugin)
    {
        this.store = store;
        this.staleArchiveService = staleArchiveService;
        this.importExportService = importExportService;
        this.configuration = configuration;
        this.getPriorityMode = getPriorityMode;
        this.acknowledgeBundledHashIfUnset = acknowledgeBundledHashIfUnset;
        this.suppressWatcher = suppressWatcher;
        this.reloadPlugin = reloadPlugin;
    }

    public bool DeleteOfficialTranslation(string internalName, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        var officialPath = this.store.GetOfficialFilePath(internalName);
        if (officialPath is null || !File.Exists(officialPath))
        {
            return false;
        }

        try
        {
            File.Delete(officialPath);
            this.configuration?.SetAcknowledgedBundledHash(internalName, string.Empty);
            this.reloadPlugin(internalName);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public StaticScanMergeResult MergeStaticScanToUserOverride(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> scannedEntries,
        IReadOnlyList<PatternTranslationEntry> scannedPatterns)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new StaticScanMergeResult(false, null, 0, 0, 0, 0, "静态扫描合并失败：插件名为空。");
        }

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

        var resolvedVersion = !string.IsNullOrWhiteSpace(pluginVersion)
            ? pluginVersion
            : existingUserFile?.PluginVersion ?? bundledFile?.PluginVersion ?? string.Empty;

        var priorityMode = this.getPriorityMode(canonicalName);
        var mergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, existingUserFile, priorityMode);
        var existingTranslatedRegexIndex = PatternRuleEngine.CompileMaintenanceIndex(mergedPatterns, translatedOnly: true, rawRegexOnly: true);

        var bundledPatternMap = TranslationMergeEngine.BuildPatternMap(bundledFile?.Patterns);
        var userPatternMap = TranslationMergeEngine.BuildPatternMap(existingUserFile?.Patterns);
        var staleArchive = this.staleArchiveService.TryLoadStaleArchive(canonicalName);
        var staleArchivePatternMap = StaleArchiveService.BuildStaleArchivePatternMap(staleArchive);
        var revivedCount = 0;

        var addedPatterns = 0;
        for (var i = 0; i < scannedPatterns.Count; i++)
        {
            var scanned = scannedPatterns[i];
            var key = scanned?.EffectiveKey ?? string.Empty;
            if (scanned is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (userPatternMap.TryGetValue(key, out var existingPattern))
            {
                if ((string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(scanned.Kind)) ||
                    (string.Equals(existingPattern.Kind, "Text", StringComparison.Ordinal) &&
                     string.Equals(scanned.Kind, "PrintfFormat", StringComparison.Ordinal)))
                {
                    existingPattern.Kind = scanned.Kind;
                }

                continue;
            }

            if (bundledPatternMap.TryGetValue(key, out var bundledPattern) && bundledPattern.HasTranslation)
            {
                continue;
            }

            if (scanned.IsTemplate &&
                PatternRuleEngine.IsTemplateCoveredByTranslatedPatterns(scanned.Template!, existingTranslatedRegexIndex))
            {
                continue;
            }

            var cloned = scanned.Clone();
            if (staleArchivePatternMap.TryGetValue(key, out var archivedPattern) && archivedPattern.HasTranslation)
            {
                if (cloned.IsTemplate)
                {
                    cloned.Translation = archivedPattern.EffectiveTranslation;
                }
                else
                {
                    cloned.Replace = archivedPattern.EffectiveTranslation;
                }

                revivedCount++;
            }
            else if (cloned.IsTemplate)
            {
                cloned.Translation = string.Empty;
            }
            else
            {
                cloned.Replace = string.Empty;
            }

            userPatternMap[key] = cloned;
            addedPatterns++;
        }

        var effectivePatterns = new List<PatternTranslationEntry>(mergedPatterns.Count + userPatternMap.Count);
        effectivePatterns.AddRange(mergedPatterns);
        foreach (var p in userPatternMap.Values)
        {
            effectivePatterns.Add(p);
        }

        var finalCoverageIndex = PatternRuleEngine.CompileStaticCoverageIndex(effectivePatterns);
        var userEntries = TranslationImportExportService.CopyEntries(existingUserFile?.Entries);

        var translatedEntryKeys = new HashSet<string>(StringComparer.Ordinal);
        if (bundledFile?.Entries != null)
        {
            foreach (var (k, e) in bundledFile.Entries)
            {
                if (!string.IsNullOrEmpty(k) && e != null && !string.IsNullOrWhiteSpace(e.Translation))
                {
                    translatedEntryKeys.Add(k);
                }
            }
        }

        foreach (var (k, e) in userEntries)
        {
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrWhiteSpace(e.Translation))
            {
                translatedEntryKeys.Add(k);
            }
        }

        var addedEntries = 0;
        foreach (var (visibleText, kind) in scannedEntries)
        {
            if (string.IsNullOrEmpty(visibleText))
            {
                continue;
            }

            if (userEntries.TryGetValue(visibleText, out var existingEntry))
            {
                if ((string.IsNullOrWhiteSpace(existingEntry.Kind) && !string.IsNullOrWhiteSpace(kind)) ||
                    (string.Equals(existingEntry.Kind, "Text", StringComparison.Ordinal) &&
                     string.Equals(kind, "PrintfFormat", StringComparison.Ordinal)))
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

            if (finalCoverageIndex.IsCoveredByStaticCoverage(visibleText, translatedEntryKeys))
            {
                continue;
            }

            var revivedTranslation = string.Empty;
            if (staleArchive?.Entries != null &&
                staleArchive.Entries.TryGetValue(visibleText, out var archivedEntry) &&
                archivedEntry != null &&
                !string.IsNullOrWhiteSpace(archivedEntry.Translation))
            {
                revivedTranslation = archivedEntry.Translation;
                revivedCount++;
            }

            userEntries[visibleText] = new TranslationEntry
            {
                Kind = kind ?? string.Empty,
                Translation = revivedTranslation,
            };
            addedEntries++;
        }

        var deltaEntries = TranslationMergeEngine.FilterDeltaEntries(userEntries, bundledFile);
        var deltaPatterns = TranslationMergeEngine.FilterDeltaPatterns(userPatternMap.Values, bundledFile);

        if (bundledFile != null && deltaEntries.Count == 0 && deltaPatterns.Count == 0)
        {
            this.importExportService.ArchiveAndDeleteEmptyUserOverride(canonicalName, existingUserPath, bundledPath);
            return new StaticScanMergeResult(
                true,
                existingUserPath,
                0,
                0,
                0,
                0,
                "静态扫描完成：所有扫描词条均已被当前在线词库覆盖，未生成多余的本地覆盖文件。");
        }

        var resultFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = resolvedVersion,
            Entries = TranslationMergeEngine.SortEntriesByKey(deltaEntries),
            Patterns = deltaPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(deltaPatterns) : null,
        };

        try
        {
            this.suppressWatcher(canonicalName, targetPath);
            TranslationFileStore.WriteJsonAtomic(targetPath, TranslationFileStore.SerializeJson(resultFile));
        }
        catch (Exception ex)
        {
            return new StaticScanMergeResult(
                false,
                targetPath,
                0,
                0,
                deltaEntries.Count,
                deltaPatterns.Count,
                $"静态扫描保存失败：{ex.Message}");
        }

        if (existingUserPath is null && bundledPath != null)
        {
            this.acknowledgeBundledHashIfUnset(canonicalName, bundledPath);
        }

        this.reloadPlugin(canonicalName);

        var msg = revivedCount > 0
            ? $"静态扫描完成：新增 {addedEntries} 条静态词条、{addedPatterns} 条动态模板（已从历史归档自动恢复 {revivedCount} 条译文）"
            : $"静态扫描完成：新增 {addedEntries} 条静态词条、{addedPatterns} 条动态模板";
        return new StaticScanMergeResult(
            true,
            targetPath,
            addedEntries,
            addedPatterns,
            deltaEntries.Count,
            deltaPatterns.Count,
            msg);
    }

    public CleanupResult CleanInvalidEntries(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new CleanupResult(false, 0, 0, null, "清理失败：目标插件名不能为空。");
        }

        var userPath = this.store.GetUserOverrideFilePath(internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new CleanupResult(false, 0, 0, null, $"{internalName} 当前没有可清理的用户词典文件。");
        }

        string backupPath;
        try
        {
            backupPath = this.store.BackupUserOverrideToArchive(internalName, userPath);
        }
        catch (Exception ex)
        {
            return new CleanupResult(false, 0, 0, null, $"清理失败：创建备份文件失败（{ex.Message}）。");
        }

        var userFile = TranslationFileStore.TryLoadTranslationFile(userPath);
        if (userFile is null || userFile.Entries is null)
        {
            return new CleanupResult(false, 0, 0, backupPath, $"清理失败：无法解析 {Path.GetFileName(userPath)}。");
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var priorityMode = this.getPriorityMode(internalName);
        var mergedEntries = TranslationMergeEngine.MergeEntries(bundledFile, userFile, priorityMode);
        var allMergedPatterns = TranslationMergeEngine.MergePatterns(bundledFile, userFile, priorityMode);
        var translatedPatternsIndex = PatternRuleEngine.CompileMaintenanceIndex(allMergedPatterns, translatedOnly: true);
        var translatedTemplatesIndex = PatternRuleEngine.CompileMaintenanceIndex(allMergedPatterns, translatedOnly: true, templatesOnly: true);
        var allPatternsIndex = PatternRuleEngine.CompileMaintenanceIndex(allMergedPatterns, translatedOnly: false);
        var staticCoverageIndex = PatternRuleEngine.CompileStaticCoverageIndex(allMergedPatterns);

        var translatedEntryKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, e) in mergedEntries)
        {
            if (!string.IsNullOrEmpty(k) && e != null && !string.IsNullOrWhiteSpace(e.Translation))
            {
                translatedEntryKeys.Add(k);
            }
        }

        var removedCount = 0;
        var preservedTranslatedCount = 0;
        var convertedToPatternCount = 0;
        var removedRedundantByPatternCount = 0;

        var patternMap = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        if (userFile.Patterns != null)
        {
            for (var i = 0; i < userFile.Patterns.Count; i++)
            {
                var p = userFile.Patterns[i];
                var key = p?.EffectiveKey ?? string.Empty;
                if (p is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (p.IsTemplate && !p.HasTranslation && !TranslationTextPolicy.IsValidStaticScanTemplate(key))
                {
                    removedCount++;
                    continue;
                }

                if (!p.IsTemplate && PatternRuleEngine.IsRegexPatternRedundantUnderTemplates(p, translatedTemplatesIndex))
                {
                    removedCount++;
                    removedRedundantByPatternCount++;
                    continue;
                }

                patternMap[key] = p.Clone();
            }
        }

        var cleanedEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);

        foreach (var (key, entry) in userFile.Entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                removedCount++;
                continue;
            }

            var kind = entry.Kind ?? string.Empty;
            var translation = entry.Translation ?? string.Empty;

            if (TranslationTextPolicy.ContainsCjk(key))
            {
                removedCount++;
                if (!allPatternsIndex.MatchesAny(key) &&
                    TextRecorder.TryAnonymizeToPattern(key, null, out var pattern))
                {
                    if (!patternMap.TryGetValue(pattern, out var existingPattern))
                    {
                        patternMap[pattern] = new PatternTranslationEntry
                        {
                            Kind = kind,
                            Pattern = pattern,
                            Replace = string.Empty,
                        };
                        convertedToPatternCount++;
                    }
                    else if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(kind))
                    {
                        existingPattern.Kind = kind;
                    }
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(translation))
            {
                if (staticCoverageIndex.IsCoveredByStaticCoverage(key, translatedEntryKeys))
                {
                    removedCount++;
                    removedRedundantByPatternCount++;
                    continue;
                }

                if (!TranslationTextPolicy.IsValidStaticScanEntryKey(key, kind))
                {
                    removedCount++;
                    continue;
                }

                cleanedEntries[key] = new TranslationEntry
                {
                    Kind = kind,
                    Translation = translation,
                    Pinned = entry.Pinned,
                };
                continue;
            }

            if (translatedPatternsIndex.IsRedundant(key, translation))
            {
                removedCount++;
                removedRedundantByPatternCount++;
                continue;
            }

            if (!TranslationTextPolicy.IsValidEntryKey(key, kind))
            {
                if (string.Equals(translation.Trim(), key.Trim(), StringComparison.Ordinal))
                {
                    removedCount++;
                    continue;
                }

                preservedTranslatedCount++;
            }

            cleanedEntries[key] = new TranslationEntry
            {
                Kind = kind,
                Translation = translation,
                Pinned = entry.Pinned,
            };
        }

        var canonicalName = !string.IsNullOrWhiteSpace(userFile.InternalName)
            ? userFile.InternalName
            : internalName;

        if (removedCount > 0 || convertedToPatternCount > 0)
        {
            var updatedFile = new TranslationFile
            {
                SchemaVersion = userFile.SchemaVersion == 0 ? 1 : userFile.SchemaVersion,
                InternalName = canonicalName,
                PluginVersion = userFile.PluginVersion ?? string.Empty,
                Entries = TranslationMergeEngine.SortEntriesByKey(cleanedEntries),
                Patterns = patternMap.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(patternMap.Values) : null,
            };

            try
            {
                this.suppressWatcher(canonicalName, userPath);
                TranslationFileStore.WriteJsonAtomic(userPath, TranslationFileStore.SerializeJson(updatedFile));
            }
            catch (Exception ex)
            {
                return new CleanupResult(false, 0, preservedTranslatedCount, backupPath, $"清理失败：写入文件失败（{ex.Message}）。");
            }

            this.reloadPlugin(canonicalName);
        }

        var notes = new List<string>();
        if (removedRedundantByPatternCount > 0)
        {
            notes.Add($"其中 {removedRedundantByPatternCount} 条已被动态规则覆盖");
        }

        if (convertedToPatternCount > 0)
        {
            notes.Add($"其中 {convertedToPatternCount} 条已脱敏转换为动态正则规则");
        }

        var detailNote = notes.Count > 0 ? $"（{string.Join("，", notes)}）" : string.Empty;
        var preservedNote = preservedTranslatedCount > 0
            ? $"（已保留 {preservedTranslatedCount} 条含人工译文的条目）"
            : string.Empty;
        var message = removedCount > 0
            ? $"已清理 {removedCount} 条无效/重复词条{detailNote}，原文件已备份至 _backup{preservedNote}"
            : $"未发现需要清理的无效或重复词条，原文件已备份至 _backup{preservedNote}";

        return new CleanupResult(
            true,
            removedCount,
            preservedTranslatedCount,
            backupPath,
            message,
            convertedToPatternCount,
            removedRedundantByPatternCount);
    }

    public UserOverrideActionResult AdoptBundledAndArchiveUserOverride(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "切回在线词库失败：插件名不能为空。");
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库，无法切回。");
        }

        var bundledFile = TranslationFileStore.TryLoadTranslationFile(bundledPath);
        var canonicalName = !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
            ? bundledFile.InternalName
            : internalName;

        var userPath = this.store.GetUserOverrideFilePath(internalName);
        string? backupPath = null;
        if (userPath != null && File.Exists(userPath))
        {
            try
            {
                backupPath = this.store.BackupUserOverrideToArchive(canonicalName, userPath);
                this.suppressWatcher(canonicalName, userPath);
                File.Delete(userPath);
            }
            catch (Exception ex)
            {
                return new UserOverrideActionResult(false, $"切回在线词库失败：归档本地覆盖文件失败（{ex.Message}）。", backupPath);
            }
        }

        var bundledHash = TranslationFileStore.ComputeFileSha256Hex(bundledPath);
        if (this.configuration != null)
        {
            this.configuration.SetPriorityMode(canonicalName, TranslationPriorityMode.BundledFirst);
            if (!string.IsNullOrEmpty(bundledHash))
            {
                this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            }

            this.configuration.Save();
        }

        this.reloadPlugin(canonicalName);

        var msg = backupPath != null
            ? $"已将 {canonicalName} 切回在线词库，原本地覆盖已归档至 _backup/{Path.GetFileName(backupPath)}。"
            : $"已将 {canonicalName} 设为在线优先并重载。";
        return new UserOverrideActionResult(true, msg, backupPath);
    }

    public UserOverrideActionResult ArchiveUserOverride(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "归档本地覆盖文件失败：插件名不能为空。");
        }

        var userPath = this.store.GetUserOverrideFilePath(internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有本地覆盖文件。");
        }

        var userFile = TranslationFileStore.TryLoadTranslationFile(userPath);
        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : internalName;

        string? backupPath = null;
        try
        {
            backupPath = this.store.BackupUserOverrideToArchive(canonicalName, userPath);
            this.suppressWatcher(canonicalName, userPath);
            File.Delete(userPath);
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"归档本地覆盖文件失败（{ex.Message}）。", backupPath);
        }

        this.reloadPlugin(canonicalName);
        if (!string.Equals(canonicalName, internalName, StringComparison.OrdinalIgnoreCase))
        {
            this.reloadPlugin(internalName);
        }

        return new UserOverrideActionResult(
            true,
            $"已将 {canonicalName} 的本地覆盖文件归档至 _backup/{Path.GetFileName(backupPath)}。",
            backupPath);
    }

    public UserOverrideActionResult CleanUserOverrideAgainstBundled(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "清洗失败：插件名不能为空。");
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库，无法对比清洗。");
        }

        var userPath = this.store.GetUserOverrideFilePath(internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有本地覆盖文件。");
        }

        var bundledFile = TranslationFileStore.TryLoadTranslationFile(bundledPath);
        var userFile = TranslationFileStore.TryLoadTranslationFile(userPath);
        if (bundledFile is null || userFile is null)
        {
            return new UserOverrideActionResult(false, $"清洗失败：无法解析 {internalName} 的词典文件。");
        }

        var canonicalName = !string.IsNullOrWhiteSpace(userFile.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile.InternalName)
                ? bundledFile.InternalName
                : internalName;

        string backupPath;
        try
        {
            backupPath = this.store.BackupUserOverrideToArchive(canonicalName, userPath);
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"清洗失败：备份本地文件失败（{ex.Message}）。");
        }

        var bundledPatternMap = TranslationMergeEngine.BuildPatternMap(bundledFile.Patterns);
        var bundledTranslatedIndex = PatternRuleEngine.CompileMaintenanceIndex(bundledFile.Patterns, translatedOnly: true);
        var mergedPatternsForTemplates = TranslationMergeEngine.MergePatterns(bundledFile, userFile, TranslationPriorityMode.BundledFirst);
        var translatedTemplatesIndex = PatternRuleEngine.CompileMaintenanceIndex(mergedPatternsForTemplates, translatedOnly: true, templatesOnly: true);

        var keptEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var removedCount = 0;

        if (userFile.Entries != null)
        {
            foreach (var (key, entry) in userFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    removedCount++;
                    continue;
                }

                var translation = entry.Translation ?? string.Empty;
                if (bundledFile.Entries != null &&
                    bundledFile.Entries.TryGetValue(key, out var bundledEntry) &&
                    bundledEntry != null &&
                    !string.IsNullOrWhiteSpace(bundledEntry.Translation))
                {
                    if (string.IsNullOrWhiteSpace(translation) ||
                        TranslationTextPolicy.AreTranslationsEquivalent(translation, bundledEntry.Translation))
                    {
                        removedCount++;
                        continue;
                    }
                }

                if (bundledTranslatedIndex.IsRedundant(key, translation))
                {
                    removedCount++;
                    continue;
                }

                keptEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = translation,
                    Pinned = entry.Pinned,
                };
            }
        }

        var keptPatterns = new List<PatternTranslationEntry>();
        if (userFile.Patterns != null)
        {
            for (var i = 0; i < userFile.Patterns.Count; i++)
            {
                var p = userFile.Patterns[i];
                var key = p?.EffectiveKey ?? string.Empty;
                if (p is null || string.IsNullOrWhiteSpace(key))
                {
                    removedCount++;
                    continue;
                }

                if (bundledPatternMap.TryGetValue(key, out var bundledPattern) && bundledPattern.HasTranslation)
                {
                    if (!p.HasTranslation ||
                        TranslationTextPolicy.AreTranslationsEquivalent(p.EffectiveTranslation, bundledPattern.EffectiveTranslation))
                    {
                        removedCount++;
                        continue;
                    }
                }

                if (!p.IsTemplate && PatternRuleEngine.IsRegexPatternRedundantUnderTemplates(p, translatedTemplatesIndex))
                {
                    removedCount++;
                    continue;
                }

                keptPatterns.Add(p.Clone());
            }
        }

        var preservedCount = keptEntries.Count + keptPatterns.Count;
        try
        {
            this.suppressWatcher(canonicalName, userPath);
            if (preservedCount == 0)
            {
                File.Delete(userPath);
            }
            else
            {
                var cleanedFile = new TranslationFile
                {
                    SchemaVersion = userFile.SchemaVersion == 0 ? 1 : userFile.SchemaVersion,
                    InternalName = canonicalName,
                    PluginVersion = userFile.PluginVersion ?? string.Empty,
                    Entries = TranslationMergeEngine.SortEntriesByKey(keptEntries),
                    Patterns = keptPatterns.Count > 0 ? TranslationMergeEngine.SortPatternsByKey(keptPatterns) : null,
                };

                TranslationFileStore.WriteJsonAtomic(userPath, TranslationFileStore.SerializeJson(cleanedFile));
            }
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"清洗失败：更新本地覆盖文件失败（{ex.Message}）。", backupPath);
        }

        var bundledHash = TranslationFileStore.ComputeFileSha256Hex(bundledPath);
        if (this.configuration != null)
        {
            if (!string.IsNullOrEmpty(bundledHash))
            {
                this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            }

            this.configuration.Save();
        }

        this.reloadPlugin(canonicalName);

        var msg = preservedCount == 0
            ? $"清洗完成：已清理 {removedCount} 条冗余项，本地已无差量（原文件已备份至 _backup/{Path.GetFileName(backupPath)}）。"
            : $"清洗完成：清理 {removedCount} 条冗余项，保留 {preservedCount} 条本地差量（已备份至 _backup/{Path.GetFileName(backupPath)}）。";
        return new UserOverrideActionResult(true, msg, backupPath, removedCount, preservedCount);
    }

    public UserOverrideActionResult AcknowledgeBundledUpdate(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "操作失败：插件名不能为空。");
        }

        var bundledPath = this.store.GetOfficialFilePath(internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库文件。");
        }

        var bundledHash = TranslationFileStore.ComputeFileSha256Hex(bundledPath);
        if (string.IsNullOrEmpty(bundledHash))
        {
            return new UserOverrideActionResult(false, $"无法读取 {internalName} 在线词库校验值。");
        }

        if (this.configuration != null)
        {
            this.configuration.SetAcknowledgedBundledHash(internalName, bundledHash);
            this.configuration.Save();
        }

        this.reloadPlugin(internalName);
        return new UserOverrideActionResult(true, $"已忽略 {internalName} 本次在线词库更新提示。");
    }
}
