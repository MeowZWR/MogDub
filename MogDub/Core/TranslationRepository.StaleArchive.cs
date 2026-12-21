using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using MogDub.Models;

namespace MogDub.Core;

public sealed partial class TranslationRepository
{
    private const int MaxStalePreviewItems = 30;

    public string GetStaleArchiveFilePath(string internalName)
        => Path.Combine(this.archiveDir, $"{internalName}.stale.json");

    public string GetObservedCaptureCacheFilePath(string internalName)
        => Path.Combine(this.archiveDir, $"{internalName}.seen.json");

    public StaleArchiveFile? TryLoadStaleArchive(string internalName)
        => string.IsNullOrWhiteSpace(internalName)
            ? null
            : TryDeserializeJsonFile<StaleArchiveFile>(this.GetStaleArchiveFilePath(internalName));

    public ObservedCaptureCacheFile? LoadObservedCaptureCache(string internalName, string expectedPluginVersion)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return null;
        }

        var cache = TryDeserializeJsonFile<ObservedCaptureCacheFile>(this.GetObservedCaptureCacheFilePath(internalName));
        if (cache is null)
        {
            return null;
        }

        // Strictly scope persisted capture hits to the matching plugin version so stale hits
        // from older plugin versions never keep newly removed entries alive.
        if (!string.IsNullOrWhiteSpace(expectedPluginVersion) &&
            !string.IsNullOrWhiteSpace(cache.PluginVersion) &&
            !string.Equals(cache.PluginVersion, expectedPluginVersion, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return cache;
    }

    public void MergeObservedCaptureCache(
        string internalName,
        string pluginVersion,
        IReadOnlyCollection<string>? observedTexts,
        IReadOnlyCollection<string>? observedPatternSamples)
    {
        if (string.IsNullOrWhiteSpace(internalName) ||
            ((observedTexts is null || observedTexts.Count == 0) &&
             (observedPatternSamples is null || observedPatternSamples.Count == 0)))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(this.archiveDir);
            var existing = this.LoadObservedCaptureCache(internalName, pluginVersion);

            var textSet = new HashSet<string>(StringComparer.Ordinal);
            AddNonEmptyRange(textSet, existing?.ObservedTexts);
            AddNonEmptyRange(textSet, observedTexts);

            var sampleSet = new HashSet<string>(StringComparer.Ordinal);
            AddNonEmptyRange(sampleSet, existing?.ObservedPatternSamples);
            AddNonEmptyRange(sampleSet, observedPatternSamples);

            var updated = new ObservedCaptureCacheFile
            {
                SchemaVersion = 1,
                InternalName = internalName,
                PluginVersion = !string.IsNullOrWhiteSpace(pluginVersion)
                    ? pluginVersion
                    : existing?.PluginVersion ?? string.Empty,
                UpdatedUtc = DateTime.UtcNow,
                ObservedTexts = textSet.OrderBy(static s => s, StringComparer.Ordinal).ToList(),
                ObservedPatternSamples = sampleSet.OrderBy(static s => s, StringComparer.Ordinal).ToList(),
            };

            var path = this.GetObservedCaptureCacheFilePath(internalName);
            File.WriteAllText(path, JsonSerializer.Serialize(updated, JsonOptions), Utf8NoBom);
        }
        catch (Exception ex)
        {
            this.logWarning?.Invoke($"[MogDub] 保存 {internalName} 捕获活跃记录失败：{ex.Message}");
        }
    }

    public StaleAuditReport AuditStaleEntries(
        string internalName,
        string pluginVersion,
        StaticScanResult scanResult,
        IReadOnlyCollection<string>? commandHelpMessages,
        IReadOnlyCollection<string>? liveObservedTexts,
        IReadOnlyCollection<string>? liveObservedPatternSamples)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return CreateFailedAuditReport(internalName, pluginVersion, "过期词条审计失败：插件名不能为空。");
        }

        if (!scanResult.Success)
        {
            return CreateFailedAuditReport(internalName, pluginVersion, scanResult.Message);
        }

        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var userFile = userPath != null ? TryLoadJsonWithRetry(userPath) : null;
        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;

        if (userFile is null && bundledFile is null)
        {
            return CreateFailedAuditReport(internalName, pluginVersion, $"{internalName} 当前没有任何词典文件可审计。");
        }

        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        // 1. Persist and merge live capture observations with same-version disk cache
        this.MergeObservedCaptureCache(canonicalName, pluginVersion, liveObservedTexts, liveObservedPatternSamples);
        var persistedCache = this.LoadObservedCaptureCache(canonicalName, pluginVersion);

        var captureTexts = new HashSet<string>(StringComparer.Ordinal);
        AddNonEmptyRange(captureTexts, persistedCache?.ObservedTexts);
        AddNonEmptyRange(captureTexts, liveObservedTexts);

        var patternMatchSamples = new HashSet<string>(StringComparer.Ordinal);
        AddNonEmptyRange(patternMatchSamples, persistedCache?.ObservedPatternSamples);
        AddNonEmptyRange(patternMatchSamples, liveObservedPatternSamples);

        // 2. Build static-scan entry set (including Dalamud command help messages) and literal pool
        var staticEntries = new HashSet<string>(scanResult.Entries.Keys, StringComparer.Ordinal);
        AddNonEmptyRange(staticEntries, commandHelpMessages);

        var literalPool = scanResult.LiteralPool ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.Ordinal);
        var staticPatternKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < scanResult.Patterns.Count; i++)
        {
            var pk = scanResult.Patterns[i]?.EffectiveKey;
            if (!string.IsNullOrWhiteSpace(pk))
            {
                staticPatternKeys.Add(pk);
            }
        }

        AddNonEmptyRange(patternMatchSamples, captureTexts);
        AddNonEmptyRange(patternMatchSamples, staticEntries);
        AddNonEmptyRange(patternMatchSamples, literalPool);
        var sampleList = patternMatchSamples.ToList();

        // 3. Classify all unique entry keys across UserOverride & OfficialTranslations
        var allEntryKeys = new HashSet<string>(StringComparer.Ordinal);
        AddNonEmptyRange(allEntryKeys, userFile?.Entries?.Keys);
        AddNonEmptyRange(allEntryKeys, bundledFile?.Entries?.Keys);

        var keptByStaticScan = 0;
        var keptByLiteralPool = 0;
        var keptByCapture = 0;
        var staleEntryKeySet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in allEntryKeys)
        {
            if (staticEntries.Contains(key))
            {
                keptByStaticScan++;
            }
            else if (literalPool.Contains(key))
            {
                keptByLiteralPool++;
            }
            else if (captureTexts.Contains(key))
            {
                keptByCapture++;
            }
            else
            {
                staleEntryKeySet.Add(key);
            }
        }

        CollectStaleEntries(userFile, staleEntryKeySet, out var staleUserEntryKeys, out var staleUserTranslatedEntries);
        CollectStaleEntries(bundledFile, staleEntryKeySet, out var staleOfficialEntryKeys, out var staleOfficialTranslatedEntries);

        // 4. Classify patterns across UserOverride & OfficialTranslations
        var patternStatusCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        var keptPatterns = 0;

        bool IsPatternAlive(PatternTranslationEntry pattern)
        {
            var pk = pattern.EffectiveKey;
            if (string.IsNullOrWhiteSpace(pk))
            {
                return false;
            }

            if (patternStatusCache.TryGetValue(pk, out var cached))
            {
                return cached;
            }

            var alive = staticPatternKeys.Contains(pk) || PatternMatchesAnySample(pattern, sampleList);
            patternStatusCache[pk] = alive;
            if (alive)
            {
                keptPatterns++;
            }

            return alive;
        }

        CollectStalePatterns(userFile, IsPatternAlive, out var staleUserPatternKeys, out var staleUserTranslatedPatterns);
        CollectStalePatterns(bundledFile, IsPatternAlive, out var staleOfficialPatternKeys, out var staleOfficialTranslatedPatterns);

        // 5. Build preview list (prioritize translated stale items for easy human inspection)
        var previewItems = BuildStalePreviewItems(
            userFile,
            bundledFile,
            staleEntryKeySet,
            staleUserEntryKeys,
            staleOfficialEntryKeys,
            staleUserPatternKeys,
            staleOfficialPatternKeys);

        var totalStalePatterns = new HashSet<string>(staleUserPatternKeys, StringComparer.Ordinal);
        totalStalePatterns.UnionWith(staleOfficialPatternKeys);

        var totalStaleCount = staleEntryKeySet.Count + totalStalePatterns.Count;
        var summaryMsg = totalStaleCount == 0
            ? $"{canonicalName} 审计完成：未发现过期词条。"
            : $"{canonicalName} 审计完成：发现 {staleEntryKeySet.Count} 条疑似过期词条、{totalStalePatterns.Count} 条疑似过期规则。";

        return new StaleAuditReport(
            Success: true,
            InternalName: canonicalName,
            PluginVersion: pluginVersion ?? string.Empty,
            Message: summaryMsg,
            ScannedMethodCount: scanResult.ScannedMethodCount,
            ScannedAssemblyCount: scanResult.ScannedAssemblyCount,
            LiteralPoolCount: literalPool.Count,
            CaptureObservedCount: captureTexts.Count,
            KeptByStaticScanCount: keptByStaticScan,
            KeptByLiteralPoolCount: keptByLiteralPool,
            KeptByCaptureCount: keptByCapture,
            KeptPatternsCount: keptPatterns,
            StaleUserEntryKeys: staleUserEntryKeys,
            StaleUserTranslatedEntryCount: staleUserTranslatedEntries,
            StaleUserPatternKeys: staleUserPatternKeys,
            StaleUserTranslatedPatternCount: staleUserTranslatedPatterns,
            StaleOfficialEntryKeys: staleOfficialEntryKeys,
            StaleOfficialTranslatedEntryCount: staleOfficialTranslatedEntries,
            StaleOfficialPatternKeys: staleOfficialPatternKeys,
            StaleOfficialTranslatedPatternCount: staleOfficialTranslatedPatterns,
            PreviewItems: previewItems);
    }

    public StalePruneResult ApplyStalePrune(
        StaleAuditReport report,
        bool pruneUserOverride,
        bool pruneOfficial,
        bool includePatterns)
    {
        if (report is null || !report.Success || string.IsNullOrWhiteSpace(report.InternalName))
        {
            return new StalePruneResult(false, 0, 0, 0, 0, 0, 0, null, null, "归档清理失败：审计报告无效。");
        }

        if (!pruneUserOverride && !pruneOfficial)
        {
            return new StalePruneResult(false, 0, 0, 0, 0, 0, 0, null, null, "未选择任何清理目标。");
        }

        var canonicalName = report.InternalName;
        var nowUtc = DateTime.UtcNow;

        var userStaleEntries = BuildFilterSet(pruneUserOverride, report.StaleUserEntryKeys);
        var userStalePatterns = BuildFilterSet(pruneUserOverride && includePatterns, report.StaleUserPatternKeys);
        var officialStaleEntries = BuildFilterSet(pruneOfficial, report.StaleOfficialEntryKeys);
        var officialStalePatterns = BuildFilterSet(pruneOfficial && includePatterns, report.StaleOfficialPatternKeys);

        if (userStaleEntries.Count == 0 && userStalePatterns.Count == 0 &&
            officialStaleEntries.Count == 0 && officialStalePatterns.Count == 0)
        {
            return new StalePruneResult(true, 0, 0, 0, 0, 0, 0, null, null, $"{canonicalName} 在所选范围内没有需要归档的过期词条。");
        }

        var archiveFile = this.TryLoadStaleArchive(canonicalName) ?? new StaleArchiveFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            Entries = new Dictionary<string, StaleArchiveEntry>(StringComparer.Ordinal),
            Patterns = new List<StaleArchivePattern>(),
        };

        archiveFile.Entries ??= new Dictionary<string, StaleArchiveEntry>(StringComparer.Ordinal);
        var archivePatternMap = BuildStaleArchivePatternMap(archiveFile);

        var archivedEntriesAdded = 0;
        var archivedPatternsAdded = 0;
        var removedUserEntries = 0;
        var removedUserPatterns = 0;
        var removedOfficialEntries = 0;
        var removedOfficialPatterns = 0;
        string? lastBackupPath = null;

        void ArchiveEntry(string key, TranslationEntry entry)
        {
            if (MergeEntryIntoArchive(archiveFile.Entries, key, entry, report.PluginVersion, nowUtc))
            {
                archivedEntriesAdded++;
            }
        }

        void ArchivePattern(PatternTranslationEntry pattern)
        {
            if (MergePatternIntoArchive(archivePatternMap, pattern, report.PluginVersion, nowUtc))
            {
                archivedPatternsAdded++;
            }
        }

        try
        {
            if (userStaleEntries.Count > 0 || userStalePatterns.Count > 0)
            {
                var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, canonicalName);
                lastBackupPath = this.PruneSingleTranslationFile(
                    canonicalName,
                    userPath,
                    isOfficial: false,
                    report.PluginVersion,
                    userStaleEntries,
                    userStalePatterns,
                    ArchiveEntry,
                    ArchivePattern,
                    out removedUserEntries,
                    out removedUserPatterns) ?? lastBackupPath;
            }

            if (officialStaleEntries.Count > 0 || officialStalePatterns.Count > 0)
            {
                var officialPath = this.FindJsonFileCaseInsensitive(this.bundledDir, canonicalName);
                var officialBackup = this.PruneSingleTranslationFile(
                    canonicalName,
                    officialPath,
                    isOfficial: true,
                    report.PluginVersion,
                    officialStaleEntries,
                    officialStalePatterns,
                    ArchiveEntry,
                    ArchivePattern,
                    out removedOfficialEntries,
                    out removedOfficialPatterns);
                lastBackupPath ??= officialBackup;
            }

            Directory.CreateDirectory(this.archiveDir);
            archiveFile.InternalName = canonicalName;
            archiveFile.LastArchivedPluginVersion = report.PluginVersion;
            archiveFile.LastArchivedUtc = nowUtc;
            archiveFile.Entries = archiveFile.Entries
                .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
            archiveFile.Patterns = archivePatternMap.Count > 0
                ? archivePatternMap.Values.OrderBy(static p => p.EffectiveKey, StringComparer.Ordinal).ToList()
                : null;

            var archivePath = this.GetStaleArchiveFilePath(canonicalName);
            File.WriteAllText(archivePath, JsonSerializer.Serialize(archiveFile, JsonOptions), Utf8NoBom);

            this.ReloadPlugin(canonicalName);

            var totalRemovedEntries = removedUserEntries + removedOfficialEntries;
            var totalRemovedPatterns = removedUserPatterns + removedOfficialPatterns;
            var msg = $"已为 {canonicalName} 归档清理 {totalRemovedEntries} 条过期词条、{totalRemovedPatterns} 条过期规则至 _archive/{Path.GetFileName(archivePath)}。";

            return new StalePruneResult(
                true,
                archivedEntriesAdded,
                archivedPatternsAdded,
                removedUserEntries,
                removedUserPatterns,
                removedOfficialEntries,
                removedOfficialPatterns,
                archivePath,
                lastBackupPath,
                msg);
        }
        catch (Exception ex)
        {
            return new StalePruneResult(
                false,
                archivedEntriesAdded,
                archivedPatternsAdded,
                removedUserEntries,
                removedUserPatterns,
                removedOfficialEntries,
                removedOfficialPatterns,
                null,
                lastBackupPath,
                $"归档清理失败：{ex.Message}");
        }
    }

    private string? PruneSingleTranslationFile(
        string canonicalName,
        string? filePath,
        bool isOfficial,
        string pluginVersion,
        HashSet<string> staleEntries,
        HashSet<string> stalePatterns,
        Action<string, TranslationEntry> archiveEntry,
        Action<PatternTranslationEntry> archivePattern,
        out int removedEntries,
        out int removedPatterns)
    {
        removedEntries = 0;
        removedPatterns = 0;
        if (filePath is null || !File.Exists(filePath))
        {
            return null;
        }

        var file = TryLoadJsonWithRetry(filePath);
        if (file is null)
        {
            return null;
        }

        string backupPath;
        if (isOfficial)
        {
            Directory.CreateDirectory(this.backupDir);
            backupPath = Path.Combine(this.backupDir, $"{canonicalName}_official_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            File.Copy(filePath, backupPath, overwrite: true);
        }
        else
        {
            backupPath = this.BackupUserOverrideToArchive(canonicalName, filePath);
        }

        var keptEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        if (file.Entries != null)
        {
            foreach (var (key, entry) in file.Entries)
            {
                if (entry is null)
                {
                    continue;
                }

                if (staleEntries.Contains(key))
                {
                    archiveEntry(key, entry);
                    removedEntries++;
                }
                else
                {
                    keptEntries[key] = entry;
                }
            }
        }

        var keptPatterns = new List<PatternTranslationEntry>();
        if (file.Patterns != null)
        {
            for (var i = 0; i < file.Patterns.Count; i++)
            {
                var p = file.Patterns[i];
                if (p is null)
                {
                    continue;
                }

                if (stalePatterns.Contains(p.EffectiveKey))
                {
                    archivePattern(p);
                    removedPatterns++;
                }
                else
                {
                    keptPatterns.Add(p);
                }
            }
        }

        var updatedFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = !string.IsNullOrWhiteSpace(file.InternalName) ? file.InternalName : canonicalName,
            PluginVersion = !string.IsNullOrWhiteSpace(pluginVersion) ? pluginVersion : file.PluginVersion,
            Entries = SortEntriesByKey(keptEntries),
            Patterns = keptPatterns.Count > 0 ? SortPatternsByKey(keptPatterns) : null,
        };

        File.WriteAllText(filePath, JsonSerializer.Serialize(updatedFile, JsonOptions), Utf8NoBom);
        return backupPath;
    }

    private static T? TryDeserializeJsonFile<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void AddNonEmptyRange(HashSet<string> target, IEnumerable<string>? items)
    {
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                target.Add(item);
            }
        }
    }

    private static HashSet<string> BuildFilterSet(bool enabled, IReadOnlyList<string> keys)
        => enabled && keys.Count > 0
            ? new HashSet<string>(keys, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    private static void CollectStaleEntries(
        TranslationFile? file,
        HashSet<string> staleEntryKeySet,
        out List<string> staleKeys,
        out int translatedCount)
    {
        staleKeys = new List<string>();
        translatedCount = 0;
        if (file?.Entries is null)
        {
            return;
        }

        foreach (var (key, entry) in file.Entries)
        {
            if (!staleEntryKeySet.Contains(key))
            {
                continue;
            }

            staleKeys.Add(key);
            if (entry != null && !string.IsNullOrWhiteSpace(entry.Translation))
            {
                translatedCount++;
            }
        }

        staleKeys.Sort(StringComparer.Ordinal);
    }

    private static void CollectStalePatterns(
        TranslationFile? file,
        Func<PatternTranslationEntry, bool> isPatternAlive,
        out List<string> staleKeys,
        out int translatedCount)
    {
        staleKeys = new List<string>();
        translatedCount = 0;
        if (file?.Patterns is null)
        {
            return;
        }

        for (var i = 0; i < file.Patterns.Count; i++)
        {
            var p = file.Patterns[i];
            if (p is null || string.IsNullOrWhiteSpace(p.EffectiveKey) || isPatternAlive(p))
            {
                continue;
            }

            staleKeys.Add(p.EffectiveKey);
            if (p.HasTranslation)
            {
                translatedCount++;
            }
        }

        staleKeys.Sort(StringComparer.Ordinal);
    }

    private static List<StalePreviewItem> BuildStalePreviewItems(
        TranslationFile? userFile,
        TranslationFile? bundledFile,
        HashSet<string> staleEntryKeySet,
        List<string> staleUserEntryKeys,
        List<string> staleOfficialEntryKeys,
        List<string> staleUserPatternKeys,
        List<string> staleOfficialPatternKeys)
    {
        var candidates = new List<StalePreviewItem>();
        var userStaleEntrySet = new HashSet<string>(staleUserEntryKeys, StringComparer.Ordinal);
        var officialStaleEntrySet = new HashSet<string>(staleOfficialEntryKeys, StringComparer.Ordinal);

        foreach (var key in staleEntryKeySet)
        {
            var inUser = userStaleEntrySet.Contains(key);
            var inOfficial = officialStaleEntrySet.Contains(key);
            var trans = inUser && userFile?.Entries != null && userFile.Entries.TryGetValue(key, out var ue) && !string.IsNullOrWhiteSpace(ue?.Translation)
                ? ue.Translation
                : inOfficial && bundledFile?.Entries != null && bundledFile.Entries.TryGetValue(key, out var be) && !string.IsNullOrWhiteSpace(be?.Translation)
                    ? be.Translation
                    : string.Empty;

            candidates.Add(new StalePreviewItem(key, trans, IsPattern: false, FromOfficial: inOfficial, FromUserOverride: inUser));
        }

        var userPatternMap = BuildPatternMap(userFile?.Patterns);
        var officialPatternMap = BuildPatternMap(bundledFile?.Patterns);
        var allStalePatternKeys = new HashSet<string>(staleUserPatternKeys, StringComparer.Ordinal);
        allStalePatternKeys.UnionWith(staleOfficialPatternKeys);

        foreach (var pk in allStalePatternKeys)
        {
            var inUser = userPatternMap.TryGetValue(pk, out var up);
            var inOfficial = officialPatternMap.TryGetValue(pk, out var bp);
            var trans = inUser && up!.HasTranslation
                ? up.EffectiveTranslation
                : inOfficial && bp!.HasTranslation
                    ? bp.EffectiveTranslation
                    : string.Empty;

            candidates.Add(new StalePreviewItem(pk, trans, IsPattern: true, FromOfficial: inOfficial, FromUserOverride: inUser));
        }

        return candidates
            .OrderByDescending(static item => !string.IsNullOrWhiteSpace(item.Translation))
            .ThenBy(static item => item.IsPattern)
            .ThenBy(static item => item.Key, StringComparer.Ordinal)
            .Take(MaxStalePreviewItems)
            .ToList();
    }

    private static bool MergeEntryIntoArchive(
        Dictionary<string, StaleArchiveEntry> archiveEntries,
        string key,
        TranslationEntry entry,
        string pluginVersion,
        DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (archiveEntries.TryGetValue(key, out var existing))
        {
            if (string.IsNullOrWhiteSpace(existing.Translation) && !string.IsNullOrWhiteSpace(entry.Translation))
            {
                existing.Translation = entry.Translation;
            }

            if (string.IsNullOrWhiteSpace(existing.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
            {
                existing.Kind = entry.Kind;
            }

            existing.ArchivedPluginVersion = pluginVersion;
            existing.ArchivedUtc = nowUtc;
            return false;
        }

        archiveEntries[key] = new StaleArchiveEntry
        {
            Kind = entry.Kind ?? string.Empty,
            Translation = entry.Translation ?? string.Empty,
            ArchivedPluginVersion = pluginVersion,
            ArchivedUtc = nowUtc,
        };
        return true;
    }

    private static bool MergePatternIntoArchive(
        Dictionary<string, StaleArchivePattern> archivePatterns,
        PatternTranslationEntry pattern,
        string pluginVersion,
        DateTime nowUtc)
    {
        var pk = pattern.EffectiveKey;
        if (string.IsNullOrWhiteSpace(pk))
        {
            return false;
        }

        if (archivePatterns.TryGetValue(pk, out var existing))
        {
            if (!existing.HasTranslation && pattern.HasTranslation)
            {
                if (existing.IsTemplate)
                {
                    existing.Translation = pattern.EffectiveTranslation;
                }
                else
                {
                    existing.Replace = pattern.EffectiveTranslation;
                }
            }

            existing.ArchivedPluginVersion = pluginVersion;
            existing.ArchivedUtc = nowUtc;
            return false;
        }

        archivePatterns[pk] = StaleArchivePattern.FromPatternEntry(pattern, pluginVersion, nowUtc);
        return true;
    }

    private static bool PatternMatchesAnySample(PatternTranslationEntry pattern, List<string> samples)
    {
        var regex = TryCompilePatternForAudit(pattern);
        if (regex is null)
        {
            return false;
        }

        for (var i = 0; i < samples.Count; i++)
        {
            try
            {
                if (regex.IsMatch(samples[i]))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Keep pattern conservatively on timeout
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, StaleArchivePattern> BuildStaleArchivePatternMap(StaleArchiveFile? archiveFile)
    {
        var map = new Dictionary<string, StaleArchivePattern>(StringComparer.Ordinal);
        if (archiveFile?.Patterns is null)
        {
            return map;
        }

        for (var i = 0; i < archiveFile.Patterns.Count; i++)
        {
            var p = archiveFile.Patterns[i];
            if (p != null && !string.IsNullOrWhiteSpace(p.EffectiveKey))
            {
                map[p.EffectiveKey] = p;
            }
        }

        return map;
    }

    private static Regex? TryCompilePatternForAudit(PatternTranslationEntry entry)
    {
        try
        {
            if (entry.IsTemplate)
            {
                return TranslationSnapshot.TryCompileTemplate(
                    entry.Template!,
                    entry.Translation ?? string.Empty,
                    out var compiledRegex,
                    out _,
                    out _)
                    ? compiledRegex
                    : null;
            }

            return !string.IsNullOrWhiteSpace(entry.Pattern)
                ? new Regex(entry.Pattern, RegexOptions.CultureInvariant, PatternValidationTimeout)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static StaleAuditReport CreateFailedAuditReport(string internalName, string pluginVersion, string message)
    {
        return new StaleAuditReport(
            Success: false,
            InternalName: internalName ?? string.Empty,
            PluginVersion: pluginVersion ?? string.Empty,
            Message: message,
            ScannedMethodCount: 0,
            ScannedAssemblyCount: 0,
            LiteralPoolCount: 0,
            CaptureObservedCount: 0,
            KeptByStaticScanCount: 0,
            KeptByLiteralPoolCount: 0,
            KeptByCaptureCount: 0,
            KeptPatternsCount: 0,
            StaleUserEntryKeys: Array.Empty<string>(),
            StaleUserTranslatedEntryCount: 0,
            StaleUserPatternKeys: Array.Empty<string>(),
            StaleUserTranslatedPatternCount: 0,
            StaleOfficialEntryKeys: Array.Empty<string>(),
            StaleOfficialTranslatedEntryCount: 0,
            StaleOfficialPatternKeys: Array.Empty<string>(),
            StaleOfficialTranslatedPatternCount: 0,
            PreviewItems: Array.Empty<StalePreviewItem>());
    }
}
