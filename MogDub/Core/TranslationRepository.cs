using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MogDub.Models;

namespace MogDub.Core;

public sealed record ImportResult(
    bool Success,
    string Message,
    int AddedCount,
    int UpdatedCount,
    int SkippedEmptyCount,
    IReadOnlyList<string>? ImportedTranslatedKeys = null);

public sealed record CleanupResult(
    bool Success,
    int RemovedCount,
    int PreservedTranslatedCount,
    string? BackupPath,
    string Message,
    int ConvertedToPatternCount = 0,
    int RemovedRedundantByPatternCount = 0);

public sealed record ReleaseExportResult(
    bool Success,
    string? OutputPath,
    int ExportedCount,
    int FilteredInvalidCount,
    int FilteredUntranslatedCount,
    string Message,
    int FilteredRedundantByPatternCount = 0);

public sealed record StaticScanMergeResult(
    bool Success,
    string? TargetPath,
    int AddedEntries,
    int AddedPatterns,
    int TotalEntries,
    int TotalPatterns,
    string Message);

public sealed class TranslationRepository : IDisposable
{
    private const int DeferredDisposeFrames = 4;
    private const int DeferredNativeFreeFrames = 3;
    private const int DebounceMilliseconds = 400;
    private const int FileReadMaxAttempts = 5;
    private const int FileReadRetryDelayMs = 80;
    private static readonly TimeSpan PatternValidationTimeout = TimeSpan.FromMilliseconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class DeferredDisposalEntry
    {
        public readonly TranslationSnapshot Snapshot;
        public int FramesRemaining;

        public DeferredDisposalEntry(TranslationSnapshot snapshot, int framesRemaining)
        {
            this.Snapshot = snapshot;
            this.FramesRemaining = framesRemaining;
        }
    }

    private sealed class DeferredNativeFreeEntry
    {
        public readonly nint Pointer;
        public int FramesRemaining;

        public DeferredNativeFreeEntry(nint pointer, int framesRemaining)
        {
            this.Pointer = pointer;
            this.FramesRemaining = framesRemaining;
        }
    }

    private readonly string bundledDir;
    private readonly string userOverrideDir;
    private readonly string releaseExportDir;
    private readonly Action<string>? logWarning;
    private readonly ConcurrentDictionary<string, TranslationSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PluginTranslationInfo> pluginInfos = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<DeferredDisposalEntry> deferredQueue = new();
    private readonly ConcurrentQueue<DeferredNativeFreeEntry> deferredNativeFreeQueue = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> debounceTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileSystemWatcher watcher;
    private int disposed;

    public string BundledDirectory => this.bundledDir;

    public string UserOverrideDirectory => this.userOverrideDir;

    public string ReleaseExportDirectory => this.releaseExportDir;

    public TranslationRepository(string assemblyDir, string configDir, Action<string>? logWarning = null)
    {
        this.bundledDir = Path.Combine(assemblyDir, "Translations");
        this.userOverrideDir = Path.Combine(configDir, "Translations");
        this.releaseExportDir = Path.Combine(configDir, "ReleaseExport");
        this.logWarning = logWarning;

        Directory.CreateDirectory(this.userOverrideDir);

        this.watcher = new FileSystemWatcher(this.userOverrideDir, "*.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = false,
        };

        this.watcher.Created += this.OnWatcherEvent;
        this.watcher.Changed += this.OnWatcherEvent;
        this.watcher.Deleted += this.OnWatcherEvent;
        this.watcher.Renamed += this.OnWatcherRenamed;
    }

    public void StartWatching()
    {
        if (Volatile.Read(ref this.disposed) == 0)
        {
            this.watcher.EnableRaisingEvents = true;
        }
    }

    public TranslationSnapshot? GetSnapshot(string internalName)
    {
        if (string.IsNullOrEmpty(internalName))
        {
            return null;
        }

        return this.snapshots.TryGetValue(internalName, out var snapshot) ? snapshot : null;
    }

    public IReadOnlyList<PluginTranslationInfo> GetAllPluginInfos()
    {
        return this.pluginInfos.Values
            .OrderBy(static info => info.InternalName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public int CountEnabledTranslationPlugins(HashSet<string> disabledPlugins)
    {
        var count = 0;
        foreach (var kv in this.pluginInfos)
        {
            var info = kv.Value;
            if (info.TranslatedEntries > 0 && !disabledPlugins.Contains(info.InternalName))
            {
                count++;
            }
        }

        return count;
    }

    public void ReloadAll()
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        var discoveredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(this.bundledDir))
        {
            foreach (var file in Directory.EnumerateFiles(this.bundledDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    discoveredNames.Add(name);
                }
            }
        }

        if (Directory.Exists(this.userOverrideDir))
        {
            foreach (var file in Directory.EnumerateFiles(this.userOverrideDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    discoveredNames.Add(name);
                }
            }
        }

        foreach (var existing in this.snapshots.Keys)
        {
            if (!discoveredNames.Contains(existing))
            {
                this.RemovePluginInternal(existing);
            }
        }

        foreach (var name in discoveredNames)
        {
            this.ReloadPlugin(name);
        }
    }

    public void ReloadPlugin(string internalName)
    {
        if (Volatile.Read(ref this.disposed) != 0 || string.IsNullOrWhiteSpace(internalName))
        {
            return;
        }

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);

        TranslationFile? bundledFile = null;
        TranslationFile? userFile = null;

        if (bundledPath != null)
        {
            bundledFile = TryLoadJsonWithRetry(bundledPath);
        }

        if (userPath != null)
        {
            userFile = TryLoadJsonWithRetry(userPath);
        }

        if (bundledFile == null && userFile == null)
        {
            this.RemovePluginInternal(internalName);
            return;
        }

        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var pluginVersion = !string.IsNullOrWhiteSpace(userFile?.PluginVersion)
            ? userFile.PluginVersion
            : bundledFile?.PluginVersion ?? string.Empty;

        var source = (bundledFile != null, userFile != null) switch
        {
            (true, true) => TranslationSource.Merged,
            (true, false) => TranslationSource.Bundled,
            (false, true) => TranslationSource.UserOverride,
            _ => TranslationSource.None,
        };

        var mergedEntries = MergeEntries(bundledFile, userFile);
        var mergedPatterns = MergePatterns(bundledFile, userFile);

        var translatedEntryCount = 0;
        foreach (var entry in mergedEntries.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.Translation))
            {
                translatedEntryCount++;
            }
        }

        var translatedPatternCount = 0;
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            if (mergedPatterns[i].HasTranslation)
            {
                translatedPatternCount++;
            }
        }

        var newSnapshot = new TranslationSnapshot(
            canonicalName,
            source,
            mergedEntries,
            mergedPatterns,
            this.EnqueueDeferredNativeFree,
            this.logWarning);

        if (this.snapshots.TryGetValue(canonicalName, out var oldSnapshot))
        {
            this.snapshots[canonicalName] = newSnapshot;
            this.EnqueueDeferredDisposal(oldSnapshot);
        }
        else
        {
            this.snapshots[canonicalName] = newSnapshot;
        }

        this.pluginInfos[canonicalName] = new PluginTranslationInfo(
            InternalName: canonicalName,
            PluginVersion: pluginVersion,
            Source: source,
            TotalEntries: mergedEntries.Count + mergedPatterns.Count,
            TranslatedEntries: translatedEntryCount + translatedPatternCount,
            BundledPath: bundledPath,
            UserOverridePath: userPath,
            LastLoadedUtc: DateTime.UtcNow,
            TotalPatterns: mergedPatterns.Count,
            TranslatedPatterns: translatedPatternCount);
    }

    public void ProcessDeferredDisposals()
    {
        var count = this.deferredQueue.Count;
        for (var i = 0; i < count; i++)
        {
            if (!this.deferredQueue.TryDequeue(out var entry))
            {
                break;
            }

            entry.FramesRemaining--;
            if (entry.FramesRemaining <= 0)
            {
                entry.Snapshot.Dispose();
            }
            else
            {
                this.deferredQueue.Enqueue(entry);
            }
        }

        var nativeCount = this.deferredNativeFreeQueue.Count;
        for (var i = 0; i < nativeCount; i++)
        {
            if (!this.deferredNativeFreeQueue.TryDequeue(out var nativeEntry))
            {
                break;
            }

            nativeEntry.FramesRemaining--;
            if (nativeEntry.FramesRemaining <= 0)
            {
                if (nativeEntry.Pointer != 0)
                {
                    Marshal.FreeHGlobal(nativeEntry.Pointer);
                }
            }
            else
            {
                this.deferredNativeFreeQueue.Enqueue(nativeEntry);
            }
        }
    }

    public string ExportIncrementalToUserOverride(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
    {
        Directory.CreateDirectory(this.userOverrideDir);

        var existingUserPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        var targetPath = existingUserPath ?? Path.Combine(this.userOverrideDir, $"{internalName}.json");

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var existingUserFile = existingUserPath != null ? TryLoadJsonWithRetry(existingUserPath) : null;

        var resultFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = !string.IsNullOrWhiteSpace(existingUserFile?.InternalName)
                ? existingUserFile.InternalName
                : internalName,
            PluginVersion = !string.IsNullOrWhiteSpace(pluginVersion)
                ? pluginVersion
                : existingUserFile?.PluginVersion ?? bundledFile?.PluginVersion ?? string.Empty,
            Entries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal),
        };

        // Preserve all existing user entries first
        if (existingUserFile?.Entries != null)
        {
            foreach (var (key, entry) in existingUserFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                resultFile.Entries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                };
            }
        }

        // Reference bundled entries if not already present in user file
        if (bundledFile?.Entries != null)
        {
            foreach (var (key, entry) in bundledFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                if (!resultFile.Entries.TryGetValue(key, out var current))
                {
                    resultFile.Entries[key] = new TranslationEntry
                    {
                        Kind = entry.Kind ?? string.Empty,
                        Translation = entry.Translation ?? string.Empty,
                    };
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(current.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
                    {
                        current.Kind = entry.Kind;
                    }

                    if (string.IsNullOrWhiteSpace(current.Translation) && !string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        current.Translation = entry.Translation;
                    }
                }
            }
        }

        // Merge bundled + user patterns first so newly captured entries covered by dynamic rules are skipped
        var mergedPatterns = MergePatterns(bundledFile, existingUserFile);
        var allPatternRegexes = CompilePatternRegexes(mergedPatterns, translatedOnly: false);

        // Append newly captured entries without overwriting existing translations
        foreach (var (visibleText, kind) in capturedKindByVisibleText)
        {
            if (string.IsNullOrEmpty(visibleText) || MatchesAnyRegex(visibleText, allPatternRegexes))
            {
                continue;
            }

            if (!resultFile.Entries.TryGetValue(visibleText, out var existingEntry))
            {
                resultFile.Entries[visibleText] = new TranslationEntry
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

        // Append newly captured patterns without overwriting existing replacements
        var patternMap = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            var p = mergedPatterns[i];
            var key = p.EffectiveKey;
            if (!string.IsNullOrWhiteSpace(key))
            {
                patternMap[key] = p.Clone();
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

                if (!patternMap.TryGetValue(key, out var existingPattern))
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

                    patternMap[key] = cloned;
                }
                else if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(captured.Kind))
                {
                    existingPattern.Kind = captured.Kind;
                }
            }
        }

        resultFile.Entries = SortEntriesByKey(resultFile.Entries);
        resultFile.Patterns = patternMap.Count > 0 ? SortPatternsByKey(patternMap.Values) : null;

        var json = JsonSerializer.Serialize(resultFile, JsonOptions);
        File.WriteAllText(targetPath, json, Utf8NoBom);

        this.ReloadPlugin(internalName);
        return targetPath;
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

        Directory.CreateDirectory(this.userOverrideDir);

        var existingUserPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        var targetPath = existingUserPath ?? Path.Combine(this.userOverrideDir, $"{internalName}.json");

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var existingUserFile = existingUserPath != null ? TryLoadJsonWithRetry(existingUserPath) : null;

        var canonicalName = !string.IsNullOrWhiteSpace(existingUserFile?.InternalName)
            ? existingUserFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var resolvedVersion = !string.IsNullOrWhiteSpace(pluginVersion)
            ? pluginVersion
            : existingUserFile?.PluginVersion ?? bundledFile?.PluginVersion ?? string.Empty;

        var mergedPatterns = MergePatterns(bundledFile, existingUserFile);
        var patternMap = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            var p = mergedPatterns[i];
            var key = p.EffectiveKey;
            if (!string.IsNullOrWhiteSpace(key))
            {
                patternMap[key] = p.Clone();
            }
        }

        var addedPatterns = 0;
        for (var i = 0; i < scannedPatterns.Count; i++)
        {
            var scanned = scannedPatterns[i];
            var key = scanned?.EffectiveKey ?? string.Empty;
            if (scanned is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!patternMap.TryGetValue(key, out var existingPattern))
            {
                var cloned = scanned.Clone();
                if (cloned.IsTemplate)
                {
                    cloned.Translation = string.Empty;
                }
                else
                {
                    cloned.Replace = string.Empty;
                }

                patternMap[key] = cloned;
                addedPatterns++;
            }
            else if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(scanned.Kind))
            {
                existingPattern.Kind = scanned.Kind;
            }
        }

        var finalPatternRegexes = CompilePatternRegexes(patternMap.Values.ToList(), translatedOnly: false);
        var entries = MergeEntries(bundledFile, existingUserFile);
        var addedEntries = 0;

        foreach (var (visibleText, kind) in scannedEntries)
        {
            if (string.IsNullOrEmpty(visibleText))
            {
                continue;
            }

            if (!entries.TryGetValue(visibleText, out var existingEntry))
            {
                if (MatchesAnyRegex(visibleText, finalPatternRegexes))
                {
                    continue;
                }

                entries[visibleText] = new TranslationEntry
                {
                    Kind = kind ?? string.Empty,
                    Translation = string.Empty,
                };
                addedEntries++;
            }
            else if (string.IsNullOrWhiteSpace(existingEntry.Kind) && !string.IsNullOrWhiteSpace(kind))
            {
                existingEntry.Kind = kind;
            }
        }

        var resultFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = resolvedVersion,
            Entries = SortEntriesByKey(entries),
            Patterns = patternMap.Count > 0 ? SortPatternsByKey(patternMap.Values) : null,
        };

        try
        {
            var json = JsonSerializer.Serialize(resultFile, JsonOptions);
            File.WriteAllText(targetPath, json, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return new StaticScanMergeResult(
                false,
                targetPath,
                0,
                0,
                entries.Count,
                patternMap.Count,
                $"静态扫描保存失败：{ex.Message}");
        }

        this.ReloadPlugin(canonicalName);

        var msg = $"静态扫描完成：新增 {addedEntries} 条静态词条、{addedPatterns} 条动态模板";
        return new StaticScanMergeResult(
            true,
            targetPath,
            addedEntries,
            addedPatterns,
            entries.Count,
            patternMap.Count,
            msg);
    }

    public CleanupResult CleanInvalidEntries(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new CleanupResult(false, 0, 0, null, "清理失败：目标插件名不能为空。");
        }

        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new CleanupResult(false, 0, 0, null, $"{internalName} 当前没有可清理的用户词典文件。");
        }

        var backupPath = userPath + ".bak";
        try
        {
            File.Copy(userPath, backupPath, overwrite: true);
        }
        catch (Exception ex)
        {
            return new CleanupResult(false, 0, 0, null, $"清理失败：创建备份文件失败（{ex.Message}）。");
        }

        var userFile = TryLoadJsonWithRetry(userPath);
        if (userFile is null || userFile.Entries is null)
        {
            return new CleanupResult(false, 0, 0, backupPath, $"清理失败：无法解析 {Path.GetFileName(userPath)}。");
        }

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var allMergedPatterns = MergePatterns(bundledFile, userFile);
        var translatedPatternRules = CompileTranslatedPatternRules(allMergedPatterns);
        var allPatternRegexes = CompilePatternRegexes(allMergedPatterns, translatedOnly: false);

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

                patternMap[key] = p.Clone();
            }
        }

        var cleanedEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var removedCount = 0;
        var preservedTranslatedCount = 0;
        var convertedToPatternCount = 0;
        var removedRedundantByPatternCount = 0;

        foreach (var (key, entry) in userFile.Entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                removedCount++;
                continue;
            }

            var kind = entry.Kind ?? string.Empty;
            var translation = entry.Translation ?? string.Empty;

            if (TextRecorder.ContainsCjk(key))
            {
                // Force-remove CJK-contaminated keys from Entries even if they already have a non-empty translation
                removedCount++;
                if (!MatchesAnyRegex(key, allPatternRegexes) &&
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

            if (IsRedundantUnderTranslatedPatterns(key, translation, translatedPatternRules))
            {
                removedCount++;
                removedRedundantByPatternCount++;
                continue;
            }

            if (MatchesAnyRegex(key, allPatternRegexes))
            {
                if (string.IsNullOrWhiteSpace(translation))
                {
                    removedCount++;
                    removedRedundantByPatternCount++;
                    continue;
                }

                // Keep specialized static translation when pattern is untranslated or produces a different result
                if (!MatchesAnyTranslatedRule(key, translatedPatternRules))
                {
                    preservedTranslatedCount++;
                }

                cleanedEntries[key] = new TranslationEntry
                {
                    Kind = kind,
                    Translation = translation,
                };
                continue;
            }

            if (!TextRecorder.IsValidEntryKey(key, kind))
            {
                if (string.IsNullOrWhiteSpace(translation))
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
                Entries = SortEntriesByKey(cleanedEntries),
                Patterns = patternMap.Count > 0 ? SortPatternsByKey(patternMap.Values) : null,
            };

            try
            {
                var json = JsonSerializer.Serialize(updatedFile, JsonOptions);
                File.WriteAllText(userPath, json, Utf8NoBom);
            }
            catch (Exception ex)
            {
                return new CleanupResult(false, 0, preservedTranslatedCount, backupPath, $"清理失败：写入文件失败（{ex.Message}）。");
            }

            this.ReloadPlugin(canonicalName);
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
            ? $"已清理 {removedCount} 条无效/重复词条{detailNote}，原文件已备份为 .bak{preservedNote}"
            : $"未发现需要清理的无效或重复词条，原文件已备份为 .bak{preservedNote}";

        return new CleanupResult(
            true,
            removedCount,
            preservedTranslatedCount,
            backupPath,
            message,
            convertedToPatternCount,
            removedRedundantByPatternCount);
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

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);

        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var userFile = userPath != null ? TryLoadJsonWithRetry(userPath) : null;

        if (bundledFile is null && userFile is null)
        {
            return new ReleaseExportResult(false, null, 0, 0, 0, $"{internalName} 暂无可导出的词典文件。");
        }

        var mergedEntries = MergeEntries(bundledFile, userFile);
        var releaseEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var filteredInvalid = 0;
        var filteredUntranslated = 0;
        var filteredRedundantByPattern = 0;

        var mergedPatterns = MergePatterns(bundledFile, userFile);
        var releasePatterns = new List<PatternTranslationEntry>();
        for (var i = 0; i < mergedPatterns.Count; i++)
        {
            var p = mergedPatterns[i];
            if (p.IsTemplate)
            {
                if (!TranslationSnapshot.TryCompileTemplate(p.Template!, p.Translation ?? string.Empty, out _, out _, out _))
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

            if (string.IsNullOrWhiteSpace(p.Pattern) || !IsValidRegexPattern(p.Pattern))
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

        var translatedReleasePatternRules = CompileTranslatedPatternRules(releasePatterns);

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

            if (!TextRecorder.IsValidEntryKey(key, kind))
            {
                if (!hasTranslation)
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

            if (IsRedundantUnderTranslatedPatterns(key, translation, translatedReleasePatternRules))
            {
                filteredRedundantByPattern++;
                continue;
            }

            releaseEntries[key] = new TranslationEntry
            {
                Kind = kind,
                Translation = translation,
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
            Entries = SortEntriesByKey(releaseEntries),
            Patterns = releasePatterns.Count > 0 ? SortPatternsByKey(releasePatterns) : null,
        };

        try
        {
            Directory.CreateDirectory(this.releaseExportDir);
            var outputPath = Path.Combine(this.releaseExportDir, $"{canonicalName}.json");
            var json = JsonSerializer.Serialize(releaseFile, JsonOptions);
            File.WriteAllText(outputPath, json, Utf8NoBom);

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

    private readonly record struct CompiledTranslatedRule(Regex Regex, string Replace);

    private static CompiledTranslatedRule[] CompileTranslatedPatternRules(
        IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return Array.Empty<CompiledTranslatedRule>();
        }

        var compiled = new List<CompiledTranslatedRule>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null || !entry.HasTranslation)
            {
                continue;
            }

            if (entry.IsTemplate)
            {
                if (TranslationSnapshot.TryCompileTemplate(
                        entry.Template!,
                        entry.Translation!,
                        out var templateRegex,
                        out var templateReplace,
                        out _) &&
                    templateRegex is not null)
                {
                    compiled.Add(new CompiledTranslatedRule(templateRegex, templateReplace));
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Pattern) || string.IsNullOrWhiteSpace(entry.Replace))
            {
                continue;
            }

            try
            {
                var regex = new Regex(
                    entry.Pattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    PatternValidationTimeout);
                compiled.Add(new CompiledTranslatedRule(regex, entry.Replace));
            }
            catch
            {
                // Skip invalid regex safely
            }
        }

        return compiled.Count > 0 ? compiled.ToArray() : Array.Empty<CompiledTranslatedRule>();
    }

    private static bool MatchesAnyTranslatedRule(string visibleText, IReadOnlyList<CompiledTranslatedRule> rules)
    {
        if (string.IsNullOrEmpty(visibleText) || rules.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < rules.Count; i++)
        {
            try
            {
                if (rules[i].Regex.IsMatch(visibleText))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore matching errors safely
            }
        }

        return false;
    }

    private static bool IsRedundantUnderTranslatedPatterns(
        string key,
        string translation,
        IReadOnlyList<CompiledTranslatedRule> rules)
    {
        if (string.IsNullOrEmpty(key) || rules.Count == 0)
        {
            return false;
        }

        var isUntranslated = string.IsNullOrWhiteSpace(translation);
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            try
            {
                if (!rule.Regex.IsMatch(key))
                {
                    continue;
                }

                if (isUntranslated)
                {
                    return true;
                }

                var generated = rule.Regex.Replace(key, rule.Replace);
                if (!string.IsNullOrWhiteSpace(generated) && AreTranslationsEquivalent(translation, generated))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out regex safely
            }
            catch
            {
                // Ignore matching errors safely
            }
        }

        return false;
    }

    private static bool AreTranslationsEquivalent(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(NormalizeWhitespace(a), NormalizeWhitespace(b), StringComparison.Ordinal);
    }

    private static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var prevSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && !prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    internal static Regex[] CompilePatternRegexes(
        IReadOnlyList<PatternTranslationEntry>? patterns,
        bool translatedOnly)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return Array.Empty<Regex>();
        }

        var compiled = new List<Regex>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null)
            {
                continue;
            }

            if (translatedOnly && !entry.HasTranslation)
            {
                continue;
            }

            if (entry.IsTemplate)
            {
                if (TranslationSnapshot.TryCompileTemplate(
                        entry.Template!,
                        entry.Translation ?? string.Empty,
                        out var templateRegex,
                        out _,
                        out _) &&
                    templateRegex is not null)
                {
                    compiled.Add(templateRegex);
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Pattern))
            {
                continue;
            }

            try
            {
                compiled.Add(new Regex(
                    entry.Pattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    PatternValidationTimeout));
            }
            catch
            {
                // Skip invalid regex safely
            }
        }

        return compiled.Count > 0 ? compiled.ToArray() : Array.Empty<Regex>();
    }

    internal static bool MatchesAnyRegex(string visibleText, IReadOnlyList<Regex> regexes)
    {
        if (string.IsNullOrEmpty(visibleText) || regexes.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < regexes.Count; i++)
        {
            try
            {
                if (regexes[i].IsMatch(visibleText))
                {
                    return true;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip timed-out regex safely
            }
            catch
            {
                // Ignore matching errors safely
            }
        }

        return false;
    }

    private static bool IsValidRegexPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, PatternValidationTimeout);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, TranslationEntry> SortEntriesByKey(Dictionary<string, TranslationEntry> source)
    {
        var sorted = new Dictionary<string, TranslationEntry>(source.Count, StringComparer.Ordinal);
        foreach (var kv in source.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            sorted[kv.Key] = kv.Value;
        }

        return sorted;
    }

    private static List<PatternTranslationEntry> SortPatternsByKey(IEnumerable<PatternTranslationEntry> source)
    {
        return source
            .OrderBy(static p => p.EffectiveKey, StringComparer.Ordinal)
            .ToList();
    }

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string GetDefaultExportDirectory()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
        {
            return desktop;
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
        {
            return docs;
        }

        return AppContext.BaseDirectory;
    }

    public string ExportUntranslatedToDesktop(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        out int exportedCount,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
    {
        var outputDir = GetDefaultExportDirectory();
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

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);

        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var userFile = userPath != null ? TryLoadJsonWithRetry(userPath) : null;

        var mergedEntries = MergeEntries(bundledFile, userFile);
        var mergedPatterns = MergePatterns(bundledFile, userFile);
        var allPatternRegexes = CompilePatternRegexes(mergedPatterns, translatedOnly: false);

        var untranslatedEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var untranslatedPatterns = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);

        // Include existing untranslated entries from merged dictionary
        foreach (var (key, entry) in mergedEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Translation) && !MatchesAnyRegex(key, allPatternRegexes))
            {
                untranslatedEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = string.Empty,
                };
            }
        }

        // Include newly captured entries that do not yet have a non-empty translation
        if (capturedKindByVisibleText != null)
        {
            foreach (var (visibleText, kind) in capturedKindByVisibleText)
            {
                if (string.IsNullOrEmpty(visibleText) || MatchesAnyRegex(visibleText, allPatternRegexes))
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

        // Include existing untranslated patterns from merged dictionary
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

        // Include newly captured patterns that do not yet have a non-empty replacement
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
            Entries = SortEntriesByKey(untranslatedEntries),
            Patterns = untranslatedPatterns.Count > 0 ? SortPatternsByKey(untranslatedPatterns.Values) : null,
        };

        var outputPath = Path.Combine(outputDir, $"{canonicalName}_untranslated.json");
        var json = JsonSerializer.Serialize(exportFile, JsonOptions);
        File.WriteAllText(outputPath, json, Utf8NoBom);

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

        TranslationFile? importedFile;
        try
        {
            using var stream = new FileStream(jsonFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            importedFile = JsonSerializer.Deserialize<TranslationFile>(stream, JsonOptions);
        }
        catch (Exception ex)
        {
            return new ImportResult(false, $"导入失败：无法解析 JSON（{ex.Message}）。", 0, 0, 0);
        }

        if (importedFile is null)
        {
            return new ImportResult(false, "导入失败：JSON 内容为空。", 0, 0, 0);
        }

        if (importedFile.SchemaVersion != 1)
        {
            return new ImportResult(false, $"导入失败：不支持的 SchemaVersion ({importedFile.SchemaVersion})，仅支持版本 1。", 0, 0, 0);
        }

        if (importedFile.Entries is null)
        {
            return new ImportResult(false, "导入失败：JSON 缺少 entries 词条字典。", 0, 0, 0);
        }

        var trimmedExpected = expectedInternalName.Trim();
        if (!string.IsNullOrWhiteSpace(importedFile.InternalName) &&
            !string.Equals(importedFile.InternalName.Trim(), trimmedExpected, StringComparison.OrdinalIgnoreCase))
        {
            return new ImportResult(
                false,
                $"导入被拒绝：文件声明的插件为 \"{importedFile.InternalName}\"，与目标插件 \"{trimmedExpected}\" 不匹配。",
                0,
                0,
                0);
        }

        Directory.CreateDirectory(this.userOverrideDir);

        var existingUserPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, trimmedExpected);
        var targetPath = existingUserPath ?? Path.Combine(this.userOverrideDir, $"{trimmedExpected}.json");
        var existingUserFile = existingUserPath != null ? TryLoadJsonWithRetry(existingUserPath) : null;

        var mergedUserEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        if (existingUserFile?.Entries != null)
        {
            foreach (var (key, entry) in existingUserFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                mergedUserEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                };
            }
        }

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

                updatedCount++;
            }
            else
            {
                mergedUserEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation,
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

        var mergedUserPatterns = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        if (existingUserFile?.Patterns != null)
        {
            for (var i = 0; i < existingUserFile.Patterns.Count; i++)
            {
                var p = existingUserFile.Patterns[i];
                var key = p?.EffectiveKey ?? string.Empty;
                if (p is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                mergedUserPatterns[key] = p.Clone();
            }
        }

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

        var updatedUserFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = pluginVersion,
            Entries = SortEntriesByKey(mergedUserEntries),
            Patterns = mergedUserPatterns.Count > 0 ? SortPatternsByKey(mergedUserPatterns.Values) : null,
        };

        try
        {
            var json = JsonSerializer.Serialize(updatedUserFile, JsonOptions);
            File.WriteAllText(targetPath, json, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return new ImportResult(false, $"导入失败：写入内部词典失败（{ex.Message}）。", 0, 0, 0);
        }

        this.ReloadPlugin(canonicalName);

        return new ImportResult(
            true,
            $"已导入 {canonicalName}：新增 {totalAdded} 条，更新 {totalUpdated} 条，跳过空译文 {skippedEmptyCount} 条。",
            totalAdded,
            totalUpdated,
            skippedEmptyCount,
            importedTranslatedKeys);
    }

    public string ExportForAuthorRelease(string internalName, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new ArgumentException("Target directory must not be empty.", nameof(targetDir));
        }

        Directory.CreateDirectory(targetDir);

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);

        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var userFile = userPath != null ? TryLoadJsonWithRetry(userPath) : null;

        var mergedEntries = MergeEntries(bundledFile, userFile);
        var mergedPatterns = MergePatterns(bundledFile, userFile);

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
            Entries = SortEntriesByKey(mergedEntries),
            Patterns = mergedPatterns.Count > 0 ? SortPatternsByKey(mergedPatterns) : null,
        };

        var outputPath = Path.Combine(targetDir, $"{canonicalName}.json");
        var json = JsonSerializer.Serialize(releaseFile, JsonOptions);
        File.WriteAllText(outputPath, json);
        return outputPath;
    }

    private static Dictionary<string, TranslationEntry> MergeEntries(
        TranslationFile? bundledFile,
        TranslationFile? userFile)
    {
        var merged = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);

        if (bundledFile?.Entries != null)
        {
            foreach (var (key, entry) in bundledFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                merged[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                };
            }
        }

        if (userFile?.Entries != null)
        {
            foreach (var (key, entry) in userFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                if (merged.TryGetValue(key, out var existing))
                {
                    if (!string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        existing.Translation = entry.Translation;
                    }

                    if (!string.IsNullOrWhiteSpace(entry.Kind))
                    {
                        existing.Kind = entry.Kind;
                    }
                }
                else
                {
                    merged[key] = new TranslationEntry
                    {
                        Kind = entry.Kind ?? string.Empty,
                        Translation = entry.Translation ?? string.Empty,
                    };
                }
            }
        }

        return merged;
    }

    private static List<PatternTranslationEntry> MergePatterns(
        TranslationFile? bundledFile,
        TranslationFile? userFile)
    {
        var merged = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);

        if (bundledFile?.Patterns != null)
        {
            for (var i = 0; i < bundledFile.Patterns.Count; i++)
            {
                var entry = bundledFile.Patterns[i];
                var key = entry?.EffectiveKey ?? string.Empty;
                if (entry is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                merged[key] = entry.Clone();
            }
        }

        if (userFile?.Patterns != null)
        {
            for (var i = 0; i < userFile.Patterns.Count; i++)
            {
                var entry = userFile.Patterns[i];
                var key = entry?.EffectiveKey ?? string.Empty;
                if (entry is null || string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (merged.TryGetValue(key, out var existing))
                {
                    if (entry.HasTranslation)
                    {
                        if (existing.IsTemplate)
                        {
                            existing.Translation = entry.EffectiveTranslation;
                        }
                        else
                        {
                            existing.Replace = entry.EffectiveTranslation;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(entry.Kind))
                    {
                        existing.Kind = entry.Kind;
                    }
                }
                else
                {
                    merged[key] = entry.Clone();
                }
            }
        }

        return merged.Count > 0 ? SortPatternsByKey(merged.Values) : new List<PatternTranslationEntry>();
    }

    private void RemovePluginInternal(string internalName)
    {
        this.pluginInfos.TryRemove(internalName, out _);
        if (this.snapshots.TryRemove(internalName, out var removed))
        {
            this.EnqueueDeferredDisposal(removed);
        }
    }

    private void EnqueueDeferredDisposal(TranslationSnapshot snapshot)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            snapshot.Dispose();
            return;
        }

        this.deferredQueue.Enqueue(new DeferredDisposalEntry(snapshot, DeferredDisposeFrames));
    }

    private void EnqueueDeferredNativeFree(nint ptr)
    {
        if (ptr == 0)
        {
            return;
        }

        if (Volatile.Read(ref this.disposed) != 0)
        {
            Marshal.FreeHGlobal(ptr);
            return;
        }

        this.deferredNativeFreeQueue.Enqueue(new DeferredNativeFreeEntry(ptr, DeferredNativeFreeFrames));
    }

    private string? FindJsonFileCaseInsensitive(string directory, string internalName)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var directPath = Path.Combine(directory, $"{internalName}.json");
        if (File.Exists(directPath))
        {
            return directPath;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(stem, internalName, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return null;
    }

    private static TranslationFile? TryLoadJsonWithRetry(string path)
    {
        for (var attempt = 0; attempt < FileReadMaxAttempts; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<TranslationFile>(stream, JsonOptions);
            }
            catch (IOException) when (attempt + 1 < FileReadMaxAttempts)
            {
                Thread.Sleep(FileReadRetryDelayMs);
            }
            catch (UnauthorizedAccessException) when (attempt + 1 < FileReadMaxAttempts)
            {
                Thread.Sleep(FileReadRetryDelayMs);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.FullPath) && e.FullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var internalName = Path.GetFileNameWithoutExtension(e.FullPath);
            if (!string.IsNullOrWhiteSpace(internalName))
            {
                this.ScheduleDebouncedReload(internalName);
            }
        }
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.OldFullPath) && e.OldFullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var oldName = Path.GetFileNameWithoutExtension(e.OldFullPath);
            if (!string.IsNullOrWhiteSpace(oldName))
            {
                this.ScheduleDebouncedReload(oldName);
            }
        }

        if (!string.IsNullOrEmpty(e.FullPath) && e.FullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var newName = Path.GetFileNameWithoutExtension(e.FullPath);
            if (!string.IsNullOrWhiteSpace(newName))
            {
                this.ScheduleDebouncedReload(newName);
            }
        }
    }

    private void ScheduleDebouncedReload(string internalName)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var previous = this.debounceTokens.AddOrUpdate(
            internalName,
            cts,
            (_, oldCts) =>
            {
                try
                {
                    oldCts.Cancel();
                }
                catch
                {
                    // Ignore cancellation race
                }

                return cts;
            });

        if (!ReferenceEquals(previous, cts))
        {
            cts.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceMilliseconds, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || Volatile.Read(ref this.disposed) != 0)
                {
                    return;
                }

                this.ReloadPlugin(internalName);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer file event
            }
            catch (ObjectDisposedException)
            {
                // Repository or CTS disposed during shutdown
            }
            finally
            {
                if (this.debounceTokens.TryGetValue(internalName, out var current) && ReferenceEquals(current, cts))
                {
                    this.debounceTokens.TryRemove(internalName, out _);
                }

                try
                {
                    cts.Dispose();
                }
                catch
                {
                    // Ignore
                }
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        try
        {
            this.watcher.EnableRaisingEvents = false;
            this.watcher.Created -= this.OnWatcherEvent;
            this.watcher.Changed -= this.OnWatcherEvent;
            this.watcher.Deleted -= this.OnWatcherEvent;
            this.watcher.Renamed -= this.OnWatcherRenamed;
            this.watcher.Dispose();
        }
        catch
        {
            // Ignore watcher shutdown errors
        }

        foreach (var (_, cts) in this.debounceTokens)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // Ignore
            }
        }

        this.debounceTokens.Clear();

        foreach (var (_, snapshot) in this.snapshots)
        {
            snapshot.Dispose();
        }

        this.snapshots.Clear();
        this.pluginInfos.Clear();

        while (this.deferredQueue.TryDequeue(out var entry))
        {
            entry.Snapshot.Dispose();
        }

        while (this.deferredNativeFreeQueue.TryDequeue(out var nativeEntry))
        {
            if (nativeEntry.Pointer != 0)
            {
                Marshal.FreeHGlobal(nativeEntry.Pointer);
            }
        }
    }
}
