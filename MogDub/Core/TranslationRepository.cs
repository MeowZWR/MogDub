using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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

public sealed record UserOverrideActionResult(
    bool Success,
    string Message,
    string? BackupPath = null,
    int RemovedCount = 0,
    int PreservedCount = 0);

public readonly record struct ResidentMetrics(
    int ActiveSnapshotCount,
    int ResidentEntryCount,
    long EstimatedMemoryBytes);

public sealed partial class TranslationRepository : IDisposable
{
    private const int DeferredDisposeFrames = 4;
    private const int DeferredNativeFreeFrames = 3;
    private const int DebounceMilliseconds = 400;
    private const int FileReadMaxAttempts = 5;
    private const int FileReadRetryDelayMs = 80;
    private const long PluginUnloadGracePeriodMs = 4_000L;
    private const long GlobalDisableGracePeriodMs = 30_000L;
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
    private readonly string backupDir;
    private readonly string archiveDir;
    private readonly string releaseExportDir;
    private readonly Configuration? configuration;
    private readonly Action<string>? logWarning;
    private readonly ConcurrentDictionary<string, TranslationSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PluginTranslationInfo> pluginInfos = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<DeferredDisposalEntry> deferredQueue = new();
    private readonly ConcurrentQueue<DeferredNativeFreeEntry> deferredNativeFreeQueue = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> debounceTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileSystemWatcher watcher;
    private readonly Lock lifecycleLock = new();
    private HashSet<string> loadedPluginNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> pendingUnloadExpiryMs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> pluginGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> inFlightBuildGenerations = new(StringComparer.OrdinalIgnoreCase);
    private long globalDisableExpiryMs;
    private bool lastGlobalEnabled;
    private int hasPendingGraceExpirations;
    private int disposed;

    public string OfficialDirectory => this.bundledDir;

    public string BundledDirectory => this.bundledDir;

    public string UserOverrideDirectory => this.userOverrideDir;

    public string BackupDirectory => this.backupDir;

    public string ArchiveDirectory => this.archiveDir;

    public string ReleaseExportDirectory => this.releaseExportDir;

    public TranslationRepository(
        string configDir,
        Configuration? configuration = null,
        Action<string>? logWarning = null)
    {
        this.bundledDir = Path.Combine(configDir, "OfficialTranslations");
        this.userOverrideDir = Path.Combine(configDir, "Translations");
        this.backupDir = Path.Combine(this.userOverrideDir, "_backup");
        this.archiveDir = Path.Combine(this.userOverrideDir, "_archive");
        this.releaseExportDir = Path.Combine(configDir, "ReleaseExport");
        this.configuration = configuration;
        this.logWarning = logWarning;
        this.lastGlobalEnabled = configuration?.GlobalEnabled ?? true;

        Directory.CreateDirectory(this.bundledDir);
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

    public PluginTranslationInfo? GetPluginInfo(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return null;
        }

        return this.pluginInfos.TryGetValue(internalName, out var info) ? info : null;
    }

    public string? GetOfficialFilePath(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || IsReservedMetadataFileName(internalName))
        {
            return null;
        }

        return this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
    }

    public string? GetUserOverrideFilePath(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || IsReservedMetadataFileName(internalName))
        {
            return null;
        }

        return this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
    }

    public string? GetOfficialFileSha256(string internalName)
    {
        var path = this.GetOfficialFilePath(internalName);
        return path != null ? ComputeFileSha256Hex(path) : null;
    }

    public bool DeleteOfficialTranslation(string internalName, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        var officialPath = this.GetOfficialFilePath(internalName);
        if (officialPath is null || !File.Exists(officialPath))
        {
            return false;
        }

        try
        {
            File.Delete(officialPath);
            this.configuration?.SetAcknowledgedBundledHash(internalName, string.Empty);
            this.ReloadPlugin(internalName);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    public static bool TryValidateTranslationFile(
        string filePath,
        string expectedInternalName,
        out TranslationFile? parsed,
        out string? errorMessage)
    {
        parsed = null;
        errorMessage = null;

        try
        {
            if (!File.Exists(filePath))
            {
                errorMessage = "文件不存在";
                return false;
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var candidate = JsonSerializer.Deserialize<TranslationFile>(stream, JsonOptions);
            if (candidate is null)
            {
                errorMessage = "JSON 内容为空或无法反序列化";
                return false;
            }

            if (candidate.SchemaVersion != 1)
            {
                errorMessage = $"不支持的 schemaVersion：{candidate.SchemaVersion}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(candidate.InternalName))
            {
                errorMessage = "缺少有效的 internalName 字段";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedInternalName) &&
                !string.Equals(candidate.InternalName, expectedInternalName, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = $"词库 internalName ({candidate.InternalName}) 与目标插件 ({expectedInternalName}) 不一致";
                return false;
            }

            if (candidate.Entries is null)
            {
                errorMessage = "缺少 entries 字段";
                return false;
            }

            parsed = candidate;
            return true;
        }
        catch (JsonException ex)
        {
            errorMessage = $"JSON 解析失败：{ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"读取校验失败：{ex.Message}";
            return false;
        }
    }

    public ResidentMetrics GetResidentMetrics()
    {
        var activeCount = 0;
        var residentEntries = 0;
        long totalBytes = 0;

        foreach (var snapshot in this.snapshots.Values)
        {
            activeCount++;
            residentEntries += snapshot.EntryCount + snapshot.PatternCount;
            totalBytes += snapshot.EstimatedMemoryBytes;
        }

        return new ResidentMetrics(activeCount, residentEntries, totalBytes);
    }

    public int GetUserOverrideBackupCount(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || !Directory.Exists(this.backupDir))
        {
            return 0;
        }

        try
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(this.backupDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (IsBackupFileForPlugin(Path.GetFileName(file), internalName))
                {
                    count++;
                }
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    public UserOverrideActionResult ClearUserOverrideBackups(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "清理备份失败：插件名不能为空。");
        }

        if (!Directory.Exists(this.backupDir))
        {
            return new UserOverrideActionResult(true, $"{internalName} 当前没有本地覆盖备份文件。", RemovedCount: 0);
        }

        var deletedCount = 0;
        var failedCount = 0;
        try
        {
            var matchedFiles = new List<string>();
            foreach (var file in Directory.EnumerateFiles(this.backupDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (IsBackupFileForPlugin(Path.GetFileName(file), internalName))
                {
                    matchedFiles.Add(file);
                }
            }

            for (var i = 0; i < matchedFiles.Count; i++)
            {
                try
                {
                    File.Delete(matchedFiles[i]);
                    deletedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"清理 {internalName} 备份失败：{ex.Message}", RemovedCount: deletedCount);
        }

        if (deletedCount == 0 && failedCount == 0)
        {
            return new UserOverrideActionResult(true, $"{internalName} 当前没有可清理的本地覆盖备份。", RemovedCount: 0);
        }

        if (failedCount > 0)
        {
            return new UserOverrideActionResult(
                false,
                $"已清理 {internalName} 的 {deletedCount} 个本地覆盖备份，另有 {failedCount} 个文件删除失败。",
                RemovedCount: deletedCount);
        }

        return new UserOverrideActionResult(
            true,
            $"已清理 {internalName} 的 {deletedCount} 个本地覆盖备份。",
            RemovedCount: deletedCount);
    }

    private static bool IsBackupFileForPlugin(string? fileName, string internalName)
    {
        if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(internalName))
        {
            return false;
        }

        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var prefixLen = internalName.Length;
        if (fileName.Length <= prefixLen + 1 + 5) // "{internalName}_{digit...}.json"
        {
            return false;
        }

        if (!fileName.StartsWith(internalName, StringComparison.OrdinalIgnoreCase) ||
            fileName[prefixLen] != '_')
        {
            return false;
        }

        return char.IsAsciiDigit(fileName[prefixLen + 1]);
    }

    public void SyncActivePlugins(IEnumerable<string> loadedPlugins)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        var newLoaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (loadedPlugins is not null)
        {
            foreach (var name in loadedPlugins)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    newLoaded.Add(name);
                }
            }
        }

        var nowMs = Environment.TickCount64;
        var globalEnabled = this.configuration?.GlobalEnabled ?? true;

        lock (this.lifecycleLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                return;
            }

            if (this.lastGlobalEnabled && !globalEnabled)
            {
                if (!this.snapshots.IsEmpty)
                {
                    this.globalDisableExpiryMs = nowMs + GlobalDisableGracePeriodMs;
                }
            }
            else if (!this.lastGlobalEnabled && globalEnabled)
            {
                this.globalDisableExpiryMs = 0;
            }

            this.lastGlobalEnabled = globalEnabled;

            foreach (var prev in this.loadedPluginNames)
            {
                if (!newLoaded.Contains(prev))
                {
                    if (this.snapshots.ContainsKey(prev) || this.inFlightBuildGenerations.ContainsKey(prev))
                    {
                        this.pendingUnloadExpiryMs[prev] = nowMs + PluginUnloadGracePeriodMs;
                    }
                }
            }

            foreach (var curr in newLoaded)
            {
                this.pendingUnloadExpiryMs.Remove(curr);
            }

            this.loadedPluginNames = newLoaded;

            // Immediately release manually disabled plugins (no grace period)
            if (this.configuration is not null)
            {
                foreach (var snapshotKey in this.snapshots.Keys)
                {
                    if (this.configuration.DisabledPlugins.Contains(snapshotKey))
                    {
                        this.IncrementGenerationLocked(snapshotKey);
                        this.pendingUnloadExpiryMs.Remove(snapshotKey);
                        if (this.snapshots.TryRemove(snapshotKey, out var disabledSnapshot))
                        {
                            this.EnqueueDeferredDisposal(disabledSnapshot);
                        }
                    }
                }

                if (this.inFlightBuildGenerations.Count > 0)
                {
                    List<string>? disabledInFlight = null;
                    foreach (var inFlightKey in this.inFlightBuildGenerations.Keys)
                    {
                        if (this.configuration.DisabledPlugins.Contains(inFlightKey))
                        {
                            disabledInFlight ??= new List<string>();
                            disabledInFlight.Add(inFlightKey);
                        }
                    }

                    if (disabledInFlight is not null)
                    {
                        for (var i = 0; i < disabledInFlight.Count; i++)
                        {
                            var key = disabledInFlight[i];
                            this.IncrementGenerationLocked(key);
                            this.pendingUnloadExpiryMs.Remove(key);
                            this.inFlightBuildGenerations.Remove(key);
                        }
                    }
                }
            }

            this.ProcessGracePeriodExpirationsLocked(nowMs, globalEnabled);

            if (globalEnabled)
            {
                foreach (var loadedName in this.loadedPluginNames)
                {
                    if (this.configuration is not null && this.configuration.DisabledPlugins.Contains(loadedName))
                    {
                        continue;
                    }

                    if (!this.pluginInfos.TryGetValue(loadedName, out var info) || info.TranslatedEntries <= 0)
                    {
                        continue;
                    }

                    var canonicalName = info.InternalName;
                    if (this.configuration is not null && this.configuration.DisabledPlugins.Contains(canonicalName))
                    {
                        continue;
                    }

                    if (this.snapshots.ContainsKey(canonicalName))
                    {
                        continue;
                    }

                    this.ScheduleAsyncSnapshotBuildLocked(canonicalName);
                }
            }

            this.UpdatePendingGraceFlagLocked();
        }
    }

    public void CheckGracePeriodExpirations()
    {
        if (Volatile.Read(ref this.hasPendingGraceExpirations) == 0 ||
            Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        var nowMs = Environment.TickCount64;
        var globalEnabled = this.configuration?.GlobalEnabled ?? true;

        lock (this.lifecycleLock)
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                return;
            }

            this.ProcessGracePeriodExpirationsLocked(nowMs, globalEnabled);
            this.UpdatePendingGraceFlagLocked();
        }
    }

    private void ProcessGracePeriodExpirationsLocked(long nowMs, bool globalEnabled)
    {
        if (!globalEnabled && this.globalDisableExpiryMs > 0 && nowMs >= this.globalDisableExpiryMs)
        {
            this.globalDisableExpiryMs = 0;
            this.pendingUnloadExpiryMs.Clear();

            foreach (var key in this.snapshots.Keys)
            {
                this.IncrementGenerationLocked(key);
                if (this.snapshots.TryRemove(key, out var snap))
                {
                    this.EnqueueDeferredDisposal(snap);
                }
            }

            return;
        }

        if (this.pendingUnloadExpiryMs.Count == 0)
        {
            return;
        }

        List<string>? expiredKeys = null;
        foreach (var (key, expiryMs) in this.pendingUnloadExpiryMs)
        {
            if (nowMs >= expiryMs)
            {
                expiredKeys ??= new List<string>();
                expiredKeys.Add(key);
            }
        }

        if (expiredKeys is null)
        {
            return;
        }

        for (var i = 0; i < expiredKeys.Count; i++)
        {
            var key = expiredKeys[i];
            this.pendingUnloadExpiryMs.Remove(key);
            if (!this.loadedPluginNames.Contains(key))
            {
                this.IncrementGenerationLocked(key);
                if (this.snapshots.TryRemove(key, out var snap))
                {
                    this.EnqueueDeferredDisposal(snap);
                }
            }
        }
    }

    private void UpdatePendingGraceFlagLocked()
    {
        var hasPending = this.globalDisableExpiryMs > 0 || this.pendingUnloadExpiryMs.Count > 0;
        Volatile.Write(ref this.hasPendingGraceExpirations, hasPending ? 1 : 0);
    }

    private bool ShouldBuildSnapshotLocked(string canonicalName)
    {
        var globalEnabled = this.configuration?.GlobalEnabled ?? true;
        if (!globalEnabled)
        {
            return false;
        }

        if (this.configuration is not null && this.configuration.DisabledPlugins.Contains(canonicalName))
        {
            return false;
        }

        if (!this.pluginInfos.TryGetValue(canonicalName, out var info) || info.TranslatedEntries <= 0)
        {
            return false;
        }

        return this.loadedPluginNames.Contains(canonicalName);
    }

    private long GetGenerationLocked(string canonicalName)
    {
        return this.pluginGenerations.TryGetValue(canonicalName, out var gen) ? gen : 0;
    }

    private long IncrementGenerationLocked(string canonicalName)
    {
        var next = this.GetGenerationLocked(canonicalName) + 1;
        this.pluginGenerations[canonicalName] = next;
        return next;
    }

    private void ScheduleAsyncSnapshotBuildLocked(string canonicalName)
    {
        var expectedGen = this.GetGenerationLocked(canonicalName);
        if (this.inFlightBuildGenerations.TryGetValue(canonicalName, out var inFlightGen) && inFlightGen == expectedGen)
        {
            return;
        }

        this.inFlightBuildGenerations[canonicalName] = expectedGen;
        _ = Task.Run(() => this.BuildAndCommitSnapshotAsync(canonicalName, expectedGen));
    }

    private void BuildAndCommitSnapshotAsync(string canonicalName, long expectedGen)
    {
        try
        {
            if (Volatile.Read(ref this.disposed) != 0)
            {
                return;
            }

            var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, canonicalName);
            var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, canonicalName);
            var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
            var userFile = userPath != null ? TryLoadJsonWithRetry(userPath) : null;

            if (bundledFile == null && userFile == null)
            {
                return;
            }

            var priorityMode = this.GetPriorityMode(canonicalName);
            TranslationSource source;
            Dictionary<string, TranslationEntry> mergedEntries;
            List<PatternTranslationEntry> mergedPatterns;

            if (priorityMode == TranslationPriorityMode.BundledOnly)
            {
                source = bundledFile != null ? TranslationSource.Bundled : TranslationSource.None;
                mergedEntries = MergeEntries(bundledFile, null, TranslationPriorityMode.BundledOnly);
                mergedPatterns = MergePatterns(bundledFile, null, TranslationPriorityMode.BundledOnly);
            }
            else
            {
                source = (bundledFile != null, userFile != null) switch
                {
                    (true, true) => TranslationSource.Merged,
                    (true, false) => TranslationSource.Bundled,
                    (false, true) => TranslationSource.UserOverride,
                    _ => TranslationSource.None,
                };
                mergedEntries = MergeEntries(bundledFile, userFile, priorityMode);
                mergedPatterns = MergePatterns(bundledFile, userFile, priorityMode);
            }

            lock (this.lifecycleLock)
            {
                if (Volatile.Read(ref this.disposed) != 0 ||
                    this.GetGenerationLocked(canonicalName) != expectedGen ||
                    !this.ShouldBuildSnapshotLocked(canonicalName) ||
                    !this.pluginInfos.ContainsKey(canonicalName))
                {
                    return;
                }
            }

            var newSnapshot = new TranslationSnapshot(
                canonicalName,
                source,
                mergedEntries,
                mergedPatterns,
                this.EnqueueDeferredNativeFree,
                this.logWarning);

            var committed = false;
            lock (this.lifecycleLock)
            {
                if (Volatile.Read(ref this.disposed) == 0 &&
                    this.GetGenerationLocked(canonicalName) == expectedGen &&
                    this.ShouldBuildSnapshotLocked(canonicalName) &&
                    this.pluginInfos.ContainsKey(canonicalName))
                {
                    if (this.snapshots.TryGetValue(canonicalName, out var oldSnapshot))
                    {
                        this.snapshots[canonicalName] = newSnapshot;
                        this.EnqueueDeferredDisposal(oldSnapshot);
                    }
                    else
                    {
                        this.snapshots[canonicalName] = newSnapshot;
                    }

                    committed = true;
                }
            }

            if (!committed)
            {
                newSnapshot.Dispose();
            }
        }
        catch (Exception ex)
        {
            this.logWarning?.Invoke($"[MogDub] 异步构建 {canonicalName} 翻译快照失败：{ex.Message}");
        }
        finally
        {
            lock (this.lifecycleLock)
            {
                if (this.inFlightBuildGenerations.TryGetValue(canonicalName, out var currentGen) &&
                    currentGen == expectedGen)
                {
                    this.inFlightBuildGenerations.Remove(canonicalName);
                }
            }
        }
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
                if (!IsReservedMetadataFileName(name))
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
                if (!IsReservedMetadataFileName(name))
                {
                    discoveredNames.Add(name);
                }
            }
        }

        var existingNames = new HashSet<string>(this.pluginInfos.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var snapKey in this.snapshots.Keys)
        {
            existingNames.Add(snapKey);
        }

        foreach (var existing in existingNames)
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

        var priorityMode = this.GetPriorityMode(internalName);

        var canonicalName = priorityMode == TranslationPriorityMode.BundledOnly
            ? !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : !string.IsNullOrWhiteSpace(userFile?.InternalName)
                    ? userFile.InternalName
                    : internalName
            : !string.IsNullOrWhiteSpace(userFile?.InternalName)
                ? userFile.InternalName
                : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                    ? bundledFile.InternalName
                    : internalName;

        // Re-check with canonical name in case casing differed
        priorityMode = this.GetPriorityMode(canonicalName);

        var bundledContentHash = bundledPath != null ? ComputeFileSha256Hex(bundledPath) : null;
        var hasBundledUpdate = false;
        if (bundledFile != null && userFile != null && !string.IsNullOrEmpty(bundledContentHash))
        {
            var acknowledgedHash = this.configuration?.GetAcknowledgedBundledHash(canonicalName);
            hasBundledUpdate = !string.Equals(acknowledgedHash, bundledContentHash, StringComparison.OrdinalIgnoreCase);
        }

        var pluginVersion = ResolvePluginVersion(bundledFile?.PluginVersion, userFile?.PluginVersion, priorityMode);

        TranslationSource source;
        Dictionary<string, TranslationEntry> mergedEntries;
        List<PatternTranslationEntry> mergedPatterns;

        if (priorityMode == TranslationPriorityMode.BundledOnly)
        {
            source = bundledFile != null ? TranslationSource.Bundled : TranslationSource.None;
            mergedEntries = MergeEntries(bundledFile, null, TranslationPriorityMode.BundledOnly);
            mergedPatterns = MergePatterns(bundledFile, null, TranslationPriorityMode.BundledOnly);
        }
        else
        {
            source = (bundledFile != null, userFile != null) switch
            {
                (true, true) => TranslationSource.Merged,
                (true, false) => TranslationSource.Bundled,
                (false, true) => TranslationSource.UserOverride,
                _ => TranslationSource.None,
            };
            mergedEntries = MergeEntries(bundledFile, userFile, priorityMode);
            mergedPatterns = MergePatterns(bundledFile, userFile, priorityMode);
        }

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
            TranslatedPatterns: translatedPatternCount,
            PriorityMode: priorityMode,
            BundledContentHash: bundledContentHash,
            HasBundledUpdate: hasBundledUpdate,
            BundledPluginVersion: bundledFile?.PluginVersion,
            UserPluginVersion: userFile?.PluginVersion);

        bool shouldBuild;
        long expectedGen;
        lock (this.lifecycleLock)
        {
            expectedGen = this.IncrementGenerationLocked(canonicalName);
            if (!string.Equals(canonicalName, internalName, StringComparison.OrdinalIgnoreCase))
            {
                this.IncrementGenerationLocked(internalName);
            }

            shouldBuild = Volatile.Read(ref this.disposed) == 0 && this.ShouldBuildSnapshotLocked(canonicalName);
            if (!shouldBuild)
            {
                if (this.snapshots.TryRemove(canonicalName, out var oldSnapshot))
                {
                    this.EnqueueDeferredDisposal(oldSnapshot);
                }

                this.pendingUnloadExpiryMs.Remove(canonicalName);
                this.UpdatePendingGraceFlagLocked();
                return;
            }
        }

        var newSnapshot = new TranslationSnapshot(
            canonicalName,
            source,
            mergedEntries,
            mergedPatterns,
            this.EnqueueDeferredNativeFree,
            this.logWarning);

        var committed = false;
        lock (this.lifecycleLock)
        {
            if (Volatile.Read(ref this.disposed) == 0 &&
                this.GetGenerationLocked(canonicalName) == expectedGen &&
                this.ShouldBuildSnapshotLocked(canonicalName) &&
                this.pluginInfos.ContainsKey(canonicalName))
            {
                if (this.snapshots.TryGetValue(canonicalName, out var oldSnapshot))
                {
                    this.snapshots[canonicalName] = newSnapshot;
                    this.EnqueueDeferredDisposal(oldSnapshot);
                }
                else
                {
                    this.snapshots[canonicalName] = newSnapshot;
                }

                committed = true;
            }
        }

        if (!committed)
        {
            newSnapshot.Dispose();
        }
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

        var canonicalName = !string.IsNullOrWhiteSpace(existingUserFile?.InternalName)
            ? existingUserFile.InternalName
            : !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
                ? bundledFile.InternalName
                : internalName;

        var userEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        if (existingUserFile?.Entries != null)
        {
            foreach (var (key, entry) in existingUserFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                userEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                };
            }
        }

        var bundledPatternMap = BuildPatternMap(bundledFile?.Patterns);
        var userPatternMap = BuildPatternMap(existingUserFile?.Patterns);

        // Merge bundled + user patterns for dynamic-rule coverage checks without copying bundled into user file
        var mergedPatterns = MergePatterns(bundledFile, existingUserFile, this.GetPriorityMode(canonicalName));
        var allPatternRegexes = CompilePatternRegexes(mergedPatterns, translatedOnly: false);

        // Append newly captured entries only when not already translated in bundled or covered by patterns
        foreach (var (visibleText, kind) in capturedKindByVisibleText)
        {
            if (string.IsNullOrEmpty(visibleText) || MatchesAnyRegex(visibleText, allPatternRegexes))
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

        // Append newly captured patterns only when not already translated in bundled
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

        var deltaEntries = FilterDeltaEntries(userEntries, bundledFile);
        var deltaPatterns = FilterDeltaPatterns(userPatternMap.Values, bundledFile);

        if (bundledFile != null && deltaEntries.Count == 0 && deltaPatterns.Count == 0)
        {
            if (existingUserPath != null && File.Exists(existingUserPath))
            {
                try
                {
                    _ = this.BackupUserOverrideToArchive(canonicalName, existingUserPath);
                    File.Delete(existingUserPath);
                }
                catch
                {
                    // Keep existing file if archive/delete fails
                }
            }

            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
            this.ReloadPlugin(canonicalName);
            return targetPath;
        }

        var resultFile = new TranslationFile
        {
            SchemaVersion = 1,
            InternalName = canonicalName,
            PluginVersion = !string.IsNullOrWhiteSpace(pluginVersion)
                ? pluginVersion
                : existingUserFile?.PluginVersion ?? bundledFile?.PluginVersion ?? string.Empty,
            Entries = SortEntriesByKey(deltaEntries),
            Patterns = deltaPatterns.Count > 0 ? SortPatternsByKey(deltaPatterns) : null,
        };

        var json = JsonSerializer.Serialize(resultFile, JsonOptions);
        File.WriteAllText(targetPath, json, Utf8NoBom);

        if (existingUserPath is null && bundledPath != null)
        {
            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
        }

        this.ReloadPlugin(canonicalName);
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

        var priorityMode = this.GetPriorityMode(canonicalName);
        var mergedPatterns = MergePatterns(bundledFile, existingUserFile, priorityMode);
        var existingTranslatedRegexPatterns = CompileTranslatedRegexPatternsOnly(mergedPatterns);

        var bundledPatternMap = BuildPatternMap(bundledFile?.Patterns);
        var userPatternMap = BuildPatternMap(existingUserFile?.Patterns);
        var staleArchive = this.TryLoadStaleArchive(canonicalName);
        var staleArchivePatternMap = BuildStaleArchivePatternMap(staleArchive);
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
                if (string.IsNullOrWhiteSpace(existingPattern.Kind) && !string.IsNullOrWhiteSpace(scanned.Kind))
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
                IsTemplateCoveredByTranslatedPatterns(scanned.Template!, existingTranslatedRegexPatterns))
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

        var finalCoverageRules = CompileStaticCoverageRules(effectivePatterns);

        var userEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        if (existingUserFile?.Entries != null)
        {
            foreach (var (key, entry) in existingUserFile.Entries)
            {
                if (string.IsNullOrEmpty(key) || entry is null)
                {
                    continue;
                }

                userEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = entry.Translation ?? string.Empty,
                };
            }
        }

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

            if (IsCoveredByStaticCoverageRules(visibleText, finalCoverageRules, translatedEntryKeys))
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

        var deltaEntries = FilterDeltaEntries(userEntries, bundledFile);
        var deltaPatterns = FilterDeltaPatterns(userPatternMap.Values, bundledFile);

        if (bundledFile != null && deltaEntries.Count == 0 && deltaPatterns.Count == 0)
        {
            if (existingUserPath != null && File.Exists(existingUserPath))
            {
                try
                {
                    _ = this.BackupUserOverrideToArchive(canonicalName, existingUserPath);
                    File.Delete(existingUserPath);
                }
                catch
                {
                    // Keep existing file if archive/delete fails
                }
            }

            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
            this.ReloadPlugin(canonicalName);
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
            Entries = SortEntriesByKey(deltaEntries),
            Patterns = deltaPatterns.Count > 0 ? SortPatternsByKey(deltaPatterns) : null,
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
                deltaEntries.Count,
                deltaPatterns.Count,
                $"静态扫描保存失败：{ex.Message}");
        }

        if (existingUserPath is null && bundledPath != null)
        {
            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
        }

        this.ReloadPlugin(canonicalName);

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

        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new CleanupResult(false, 0, 0, null, $"{internalName} 当前没有可清理的用户词典文件。");
        }

        string backupPath;
        try
        {
            backupPath = this.BackupUserOverrideToArchive(internalName, userPath);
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
        var allMergedPatterns = MergePatterns(bundledFile, userFile, this.GetPriorityMode(internalName));
        var translatedPatternRules = CompileTranslatedPatternRules(allMergedPatterns);
        var translatedTemplateRules = CompileTranslatedTemplateRules(allMergedPatterns);
        var allPatternRegexes = CompilePatternRegexes(allMergedPatterns, translatedOnly: false);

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

                if (!p.IsTemplate && IsRegexPatternRedundantUnderTemplates(p, translatedTemplateRules))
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

        var mergedEntries = MergeEntries(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
        var releaseEntries = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var filteredInvalid = 0;
        var filteredUntranslated = 0;
        var filteredRedundantByPattern = 0;

        var mergedPatterns = MergePatterns(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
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

    private readonly struct StaticCoverageRule
    {
        public readonly Regex Regex;
        public readonly string[] NonNumericGroupNames;

        public StaticCoverageRule(Regex regex, string[] nonNumericGroupNames)
        {
            this.Regex = regex;
            this.NonNumericGroupNames = nonNumericGroupNames;
        }
    }

    private static StaticCoverageRule[] CompileStaticCoverageRules(IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return Array.Empty<StaticCoverageRule>();
        }

        var list = new List<StaticCoverageRule>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null || !entry.IsTemplate || string.IsNullOrWhiteSpace(entry.Template))
            {
                continue;
            }

            var isNumericOnly = TranslationSnapshot.IsNumericOnlyTemplate(entry.Template);
            if (!isNumericOnly && !entry.HasTranslation)
            {
                continue;
            }

            if (TranslationSnapshot.TryCompileTemplate(
                    entry.Template,
                    entry.Translation ?? string.Empty,
                    out var regex,
                    out _,
                    out _) &&
                regex is not null)
            {
                var nonNumericGroups = isNumericOnly
                    ? Array.Empty<string>()
                    : TranslationSnapshot.GetNonNumericTemplateGroupNames(entry.Template);
                list.Add(new StaticCoverageRule(regex, nonNumericGroups));
            }
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<StaticCoverageRule>();
    }

    private static bool IsCoveredByStaticCoverageRules(
        string visibleText,
        StaticCoverageRule[] rules,
        IReadOnlySet<string> translatedEntryKeys)
    {
        if (string.IsNullOrEmpty(visibleText) || rules.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            try
            {
                var match = rule.Regex.Match(visibleText);
                if (!match.Success)
                {
                    continue;
                }

                if (rule.NonNumericGroupNames.Length == 0)
                {
                    return true;
                }

                var allSlotsTranslated = true;
                for (var g = 0; g < rule.NonNumericGroupNames.Length; g++)
                {
                    var group = match.Groups[rule.NonNumericGroupNames[g]];
                    if (!group.Success || group.Length == 0 || !translatedEntryKeys.Contains(group.Value))
                    {
                        allSlotsTranslated = false;
                        break;
                    }
                }

                if (allSlotsTranslated)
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

    internal static Regex[] CompilePatternRegexes(
        IReadOnlyList<PatternTranslationEntry>? patterns,
        bool translatedOnly,
        bool numericTemplatesOnly = false)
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
                if (numericTemplatesOnly && !TranslationSnapshot.IsNumericOnlyTemplate(entry.Template))
                {
                    continue;
                }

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

            if (numericTemplatesOnly || string.IsNullOrWhiteSpace(entry.Pattern))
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

        var priorityMode = this.GetPriorityMode(internalName);
        var mergedEntries = MergeEntries(bundledFile, userFile, priorityMode);
        var mergedPatterns = MergePatterns(bundledFile, userFile, priorityMode);
        var allPatternRegexes = CompilePatternRegexes(mergedPatterns, translatedOnly: false);
        var staticCoverageRules = CompileStaticCoverageRules(mergedPatterns);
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

        // Include existing untranslated entries from merged dictionary
        foreach (var (key, entry) in mergedEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Translation) && !IsCoveredByStaticCoverageRules(key, staticCoverageRules, translatedEntryKeys))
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

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, canonicalName);
        var bundledFile = bundledPath != null ? TryLoadJsonWithRetry(bundledPath) : null;
        var finalUserEntries = FilterDeltaEntries(mergedUserEntries, bundledFile);
        var finalUserPatterns = FilterDeltaPatterns(mergedUserPatterns.Values, bundledFile);

        if (bundledFile != null && finalUserEntries.Count == 0 && finalUserPatterns.Count == 0)
        {
            if (existingUserPath != null && File.Exists(existingUserPath))
            {
                try
                {
                    _ = this.BackupUserOverrideToArchive(canonicalName, existingUserPath);
                    File.Delete(existingUserPath);
                }
                catch
                {
                    // Keep existing file if archive/delete fails
                }
            }

            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
            this.ReloadPlugin(canonicalName);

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
            Entries = SortEntriesByKey(finalUserEntries),
            Patterns = finalUserPatterns.Count > 0 ? SortPatternsByKey(finalUserPatterns) : null,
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

        if (existingUserPath is null && bundledPath != null)
        {
            this.AcknowledgeCurrentBundledHashIfUnset(canonicalName, bundledPath);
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

        var mergedEntries = MergeEntries(bundledFile, userFile, TranslationPriorityMode.LocalFirst);
        var mergedPatterns = MergePatterns(bundledFile, userFile, TranslationPriorityMode.LocalFirst);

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

    public UserOverrideActionResult AdoptBundledAndArchiveUserOverride(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new UserOverrideActionResult(false, "切回在线词库失败：插件名不能为空。");
        }

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库，无法切回。");
        }

        var bundledFile = TryLoadJsonWithRetry(bundledPath);
        var canonicalName = !string.IsNullOrWhiteSpace(bundledFile?.InternalName)
            ? bundledFile.InternalName
            : internalName;

        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        string? backupPath = null;
        if (userPath != null && File.Exists(userPath))
        {
            try
            {
                backupPath = this.BackupUserOverrideToArchive(canonicalName, userPath);
                File.Delete(userPath);
            }
            catch (Exception ex)
            {
                return new UserOverrideActionResult(false, $"切回在线词库失败：归档本地覆盖文件失败（{ex.Message}）。", backupPath);
            }
        }

        var bundledHash = ComputeFileSha256Hex(bundledPath);
        if (this.configuration != null)
        {
            this.configuration.SetPriorityMode(canonicalName, TranslationPriorityMode.BundledFirst);
            if (!string.IsNullOrEmpty(bundledHash))
            {
                this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            }

            this.configuration.Save();
        }

        this.ReloadPlugin(canonicalName);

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

        var userPath = this.GetUserOverrideFilePath(internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有本地覆盖文件。");
        }

        var userFile = TryLoadJsonWithRetry(userPath);
        var canonicalName = !string.IsNullOrWhiteSpace(userFile?.InternalName)
            ? userFile.InternalName
            : internalName;

        string? backupPath = null;
        try
        {
            backupPath = this.BackupUserOverrideToArchive(canonicalName, userPath);
            File.Delete(userPath);
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"归档本地覆盖文件失败（{ex.Message}）。", backupPath);
        }

        this.ReloadPlugin(canonicalName);
        if (!string.Equals(canonicalName, internalName, StringComparison.OrdinalIgnoreCase))
        {
            this.ReloadPlugin(internalName);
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

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库，无法对比清洗。");
        }

        var userPath = this.FindJsonFileCaseInsensitive(this.userOverrideDir, internalName);
        if (userPath is null || !File.Exists(userPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有本地覆盖文件。");
        }

        var bundledFile = TryLoadJsonWithRetry(bundledPath);
        var userFile = TryLoadJsonWithRetry(userPath);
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
            backupPath = this.BackupUserOverrideToArchive(canonicalName, userPath);
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"清洗失败：备份本地文件失败（{ex.Message}）。");
        }

        var bundledPatternMap = BuildPatternMap(bundledFile.Patterns);
        var bundledTranslatedRules = CompileTranslatedPatternRules(bundledFile.Patterns);
        var mergedPatternsForTemplates = MergePatterns(bundledFile, userFile, TranslationPriorityMode.BundledFirst);
        var translatedTemplateRules = CompileTranslatedTemplateRules(mergedPatternsForTemplates);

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
                        AreTranslationsEquivalent(translation, bundledEntry.Translation))
                    {
                        removedCount++;
                        continue;
                    }
                }

                if (IsRedundantUnderTranslatedPatterns(key, translation, bundledTranslatedRules))
                {
                    removedCount++;
                    continue;
                }

                keptEntries[key] = new TranslationEntry
                {
                    Kind = entry.Kind ?? string.Empty,
                    Translation = translation,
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
                        AreTranslationsEquivalent(p.EffectiveTranslation, bundledPattern.EffectiveTranslation))
                    {
                        removedCount++;
                        continue;
                    }
                }

                if (!p.IsTemplate && IsRegexPatternRedundantUnderTemplates(p, translatedTemplateRules))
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
                    Entries = SortEntriesByKey(keptEntries),
                    Patterns = keptPatterns.Count > 0 ? SortPatternsByKey(keptPatterns) : null,
                };

                var json = JsonSerializer.Serialize(cleanedFile, JsonOptions);
                File.WriteAllText(userPath, json, Utf8NoBom);
            }
        }
        catch (Exception ex)
        {
            return new UserOverrideActionResult(false, $"清洗失败：更新本地覆盖文件失败（{ex.Message}）。", backupPath);
        }

        var bundledHash = ComputeFileSha256Hex(bundledPath);
        if (this.configuration != null)
        {
            if (!string.IsNullOrEmpty(bundledHash))
            {
                this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            }

            this.configuration.Save();
        }

        this.ReloadPlugin(canonicalName);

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

        var bundledPath = this.FindJsonFileCaseInsensitive(this.bundledDir, internalName);
        if (bundledPath is null || !File.Exists(bundledPath))
        {
            return new UserOverrideActionResult(false, $"{internalName} 当前没有已下载的在线词库文件。");
        }

        var bundledHash = ComputeFileSha256Hex(bundledPath);
        if (string.IsNullOrEmpty(bundledHash))
        {
            return new UserOverrideActionResult(false, $"无法读取 {internalName} 在线词库校验值。");
        }

        if (this.configuration != null)
        {
            this.configuration.SetAcknowledgedBundledHash(internalName, bundledHash);
            this.configuration.Save();
        }

        this.ReloadPlugin(internalName);
        return new UserOverrideActionResult(true, $"已忽略 {internalName} 本次在线词库更新提示。");
    }

    private TranslationPriorityMode GetPriorityMode(string internalName)
    {
        return this.configuration?.GetPriorityMode(internalName) ?? TranslationPriorityMode.BundledFirst;
    }

    private void AcknowledgeCurrentBundledHashIfUnset(string canonicalName, string? bundledPath)
    {
        if (this.configuration is null || string.IsNullOrWhiteSpace(bundledPath))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(this.configuration.GetAcknowledgedBundledHash(canonicalName)))
        {
            return;
        }

        var bundledHash = ComputeFileSha256Hex(bundledPath);
        if (!string.IsNullOrEmpty(bundledHash))
        {
            this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            this.configuration.Save();
        }
    }

    private string BackupUserOverrideToArchive(string internalName, string userPath)
    {
        Directory.CreateDirectory(this.backupDir);
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var baseName = $"{internalName}_{timestamp}";
        var backupPath = Path.Combine(this.backupDir, $"{baseName}.json");
        var suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = Path.Combine(this.backupDir, $"{baseName}_{suffix}.json");
            suffix++;
        }

        File.Copy(userPath, backupPath, overwrite: false);
        return backupPath;
    }

    private static string? ComputeFileSha256Hex(string filePath)
    {
        for (var attempt = 0; attempt < FileReadMaxAttempts; attempt++)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return null;
                }

                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var hashBytes = SHA256.HashData(stream);
                return Convert.ToHexString(hashBytes).ToLowerInvariant();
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

    private static string ResolvePluginVersion(
        string? bundledVersion,
        string? userVersion,
        TranslationPriorityMode mode)
    {
        var bVer = bundledVersion?.Trim() ?? string.Empty;
        var uVer = userVersion?.Trim() ?? string.Empty;

        if (mode == TranslationPriorityMode.BundledOnly)
        {
            return bVer;
        }

        if (string.IsNullOrEmpty(bVer))
        {
            return uVer;
        }

        if (string.IsNullOrEmpty(uVer))
        {
            return bVer;
        }

        if (TryParseNormalizedVersion(bVer, out var parsedB) &&
            TryParseNormalizedVersion(uVer, out var parsedU))
        {
            var cmp = CompareNormalizedVersions(parsedB, parsedU);
            if (cmp > 0)
            {
                return bVer;
            }

            if (cmp < 0)
            {
                return uVer;
            }
        }

        return mode == TranslationPriorityMode.LocalFirst ? uVer : bVer;
    }

    private static bool TryParseNormalizedVersion(string raw, out Version version)
    {
        var trimmed = raw.Trim().Trim('v', 'V');
        if (Version.TryParse(trimmed, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }

        version = new Version(0, 0);
        return false;
    }

    private static int CompareNormalizedVersions(Version a, Version b)
    {
        var majorCmp = a.Major.CompareTo(b.Major);
        if (majorCmp != 0)
        {
            return majorCmp;
        }

        var minorCmp = a.Minor.CompareTo(b.Minor);
        if (minorCmp != 0)
        {
            return minorCmp;
        }

        var buildCmp = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
        if (buildCmp != 0)
        {
            return buildCmp;
        }

        return Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
    }

    private static Dictionary<string, PatternTranslationEntry> BuildPatternMap(
        IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        var map = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        if (patterns is null)
        {
            return map;
        }

        for (var i = 0; i < patterns.Count; i++)
        {
            var p = patterns[i];
            var key = p?.EffectiveKey ?? string.Empty;
            if (p is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            map[key] = p.Clone();
        }

        return map;
    }

    private static Dictionary<string, TranslationEntry> FilterDeltaEntries(
        Dictionary<string, TranslationEntry> userEntries,
        TranslationFile? bundledFile)
    {
        if (bundledFile?.Entries is null || bundledFile.Entries.Count == 0)
        {
            return userEntries;
        }

        var delta = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        foreach (var (key, entry) in userEntries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (bundledFile.Entries.TryGetValue(key, out var bundledEntry) &&
                bundledEntry != null &&
                !string.IsNullOrWhiteSpace(bundledEntry.Translation))
            {
                if (string.IsNullOrWhiteSpace(entry.Translation) ||
                    AreTranslationsEquivalent(entry.Translation, bundledEntry.Translation))
                {
                    continue;
                }
            }

            delta[key] = entry;
        }

        return delta;
    }

    private static List<PatternTranslationEntry> FilterDeltaPatterns(
        IEnumerable<PatternTranslationEntry> userPatterns,
        TranslationFile? bundledFile)
    {
        var bundledMap = BuildPatternMap(bundledFile?.Patterns);
        var delta = new List<PatternTranslationEntry>();
        foreach (var p in userPatterns)
        {
            var key = p?.EffectiveKey ?? string.Empty;
            if (p is null || string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (bundledMap.TryGetValue(key, out var bundledPattern) && bundledPattern.HasTranslation)
            {
                if (!p.HasTranslation ||
                    AreTranslationsEquivalent(p.EffectiveTranslation, bundledPattern.EffectiveTranslation))
                {
                    continue;
                }
            }

            delta.Add(p);
        }

        return delta;
    }

    private static Regex[] CompileTranslatedRegexPatternsOnly(IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return Array.Empty<Regex>();
        }

        var list = new List<Regex>();
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null || entry.IsTemplate || !entry.HasTranslation || string.IsNullOrWhiteSpace(entry.Pattern))
            {
                continue;
            }

            try
            {
                list.Add(new Regex(
                    entry.Pattern,
                    RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    PatternValidationTimeout));
            }
            catch
            {
                // Skip invalid regex safely
            }
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<Regex>();
    }

    private static CompiledTranslatedRule[] CompileTranslatedTemplateRules(IReadOnlyList<PatternTranslationEntry>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return Array.Empty<CompiledTranslatedRule>();
        }

        var list = new List<CompiledTranslatedRule>();
        for (var i = 0; i < patterns.Count; i++)
        {
            var entry = patterns[i];
            if (entry is null || !entry.IsTemplate || !entry.HasTranslation)
            {
                continue;
            }

            if (TranslationSnapshot.TryCompileTemplate(
                    entry.Template!,
                    entry.Translation!,
                    out var templateRegex,
                    out var templateReplace,
                    out _) &&
                templateRegex is not null)
            {
                list.Add(new CompiledTranslatedRule(templateRegex, templateReplace));
            }
        }

        return list.Count > 0 ? list.ToArray() : Array.Empty<CompiledTranslatedRule>();
    }

    private static bool IsTemplateCoveredByTranslatedPatterns(string template, IReadOnlyList<Regex> translatedRegexPatterns)
    {
        if (translatedRegexPatterns.Count == 0 ||
            !TranslationSnapshot.TryBuildTemplateProbes(template, out var numericProbe, out var wordProbe))
        {
            return false;
        }

        for (var i = 0; i < translatedRegexPatterns.Count; i++)
        {
            var regex = translatedRegexPatterns[i];
            try
            {
                if (regex.IsMatch(numericProbe) && regex.IsMatch(wordProbe))
                {
                    return true;
                }
            }
            catch
            {
                // Skip timed-out or failing regex safely
            }
        }

        return false;
    }

    private static readonly Regex ProbeNumericGroupRegex = new(
        @"(?<!\\)\(\?(?:<[^>]+>|:)?-?\\d\+(?:[^)]*)\)|(?<!\\)-?\\d\+(?:\(\?:[.,]\\d\+\)\?)?|(?<!\\)\[0-9\]\+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProbeCaptureGroupRegex = new(
        @"(?<!\\)\(\?(?:<[^>]+>|:)?[^)]+\)|(?<!\\)\([^)]+\)|(?<!\\)\[[^\]]+\][+*]|(?<!\\)\.\+\??|(?<!\\)\.\*\??",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProbeUnescapeRegex = new(
        @"\\([.*+?^${}()|\[\]\\ ])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool TryBuildProbesForRegexPattern(
        Regex compiledPattern,
        string patternText,
        out string numericProbe,
        out string wordProbe)
    {
        numericProbe = string.Empty;
        wordProbe = string.Empty;

        if (string.IsNullOrWhiteSpace(patternText))
        {
            return false;
        }

        var body = patternText;
        if (body.StartsWith('^'))
        {
            body = body[1..];
        }

        if (body.EndsWith('$') && !IsEscapedBackslashOdd(body, body.Length - 1))
        {
            body = body[..^1];
        }

        var numCandidate = ProbeNumericGroupRegex.Replace(body, "12345");
        numCandidate = ProbeCaptureGroupRegex.Replace(numCandidate, "12345");
        numCandidate = ProbeUnescapeRegex.Replace(numCandidate, "$1");

        var wordCandidate = ProbeNumericGroupRegex.Replace(body, "12345");
        wordCandidate = ProbeCaptureGroupRegex.Replace(wordCandidate, "MogProbeWord");
        wordCandidate = ProbeUnescapeRegex.Replace(wordCandidate, "$1");

        try
        {
            if (!compiledPattern.IsMatch(numCandidate) || !compiledPattern.IsMatch(wordCandidate))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        numericProbe = numCandidate;
        wordProbe = wordCandidate;
        return true;
    }

    private static bool IsEscapedBackslashOdd(string text, int index)
    {
        var count = 0;
        for (var i = index - 1; i >= 0 && text[i] == '\\'; i--)
        {
            count++;
        }

        return (count & 1) == 1;
    }

    private static bool IsRegexPatternRedundantUnderTemplates(
        PatternTranslationEntry regexEntry,
        IReadOnlyList<CompiledTranslatedRule> translatedTemplates)
    {
        if (regexEntry is null ||
            regexEntry.IsTemplate ||
            string.IsNullOrWhiteSpace(regexEntry.Pattern) ||
            translatedTemplates.Count == 0)
        {
            return false;
        }

        Regex patternRegex;
        try
        {
            patternRegex = new Regex(
                regexEntry.Pattern,
                RegexOptions.Compiled | RegexOptions.CultureInvariant,
                PatternValidationTimeout);
        }
        catch
        {
            return false;
        }

        if (!TryBuildProbesForRegexPattern(patternRegex, regexEntry.Pattern, out var numericProbe, out var wordProbe))
        {
            return false;
        }

        for (var i = 0; i < translatedTemplates.Count; i++)
        {
            var templateRule = translatedTemplates[i];
            try
            {
                if (!templateRule.Regex.IsMatch(numericProbe) || !templateRule.Regex.IsMatch(wordProbe))
                {
                    continue;
                }

                if (!regexEntry.HasTranslation)
                {
                    return true;
                }

                var patternNumOut = patternRegex.Replace(numericProbe, regexEntry.Replace!);
                var templateNumOut = templateRule.Regex.Replace(numericProbe, templateRule.Replace);
                var patternWordOut = patternRegex.Replace(wordProbe, regexEntry.Replace!);
                var templateWordOut = templateRule.Regex.Replace(wordProbe, templateRule.Replace);

                if (!string.IsNullOrWhiteSpace(patternNumOut) &&
                    !string.IsNullOrWhiteSpace(templateNumOut) &&
                    !string.IsNullOrWhiteSpace(patternWordOut) &&
                    !string.IsNullOrWhiteSpace(templateWordOut) &&
                    AreTranslationsEquivalent(patternNumOut, templateNumOut) &&
                    AreTranslationsEquivalent(patternWordOut, templateWordOut))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore matching/replacement errors safely
            }
        }

        return false;
    }

    private static Dictionary<string, TranslationEntry> MergeEntries(
        TranslationFile? bundledFile,
        TranslationFile? userFile,
        TranslationPriorityMode priorityMode = TranslationPriorityMode.BundledFirst)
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

        if (priorityMode == TranslationPriorityMode.BundledOnly || userFile?.Entries is null)
        {
            return merged;
        }

        var bundledFirst = priorityMode == TranslationPriorityMode.BundledFirst;
        foreach (var (key, entry) in userFile.Entries)
        {
            if (string.IsNullOrEmpty(key) || entry is null)
            {
                continue;
            }

            if (merged.TryGetValue(key, out var existing))
            {
                if (bundledFirst)
                {
                    if (string.IsNullOrWhiteSpace(existing.Translation) && !string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        existing.Translation = entry.Translation;
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(entry.Translation))
                    {
                        existing.Translation = entry.Translation;
                    }
                }

                if (string.IsNullOrWhiteSpace(existing.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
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

        return merged;
    }

    private static List<PatternTranslationEntry> MergePatterns(
        TranslationFile? bundledFile,
        TranslationFile? userFile,
        TranslationPriorityMode priorityMode = TranslationPriorityMode.BundledFirst)
    {
        var merged = new Dictionary<string, PatternTranslationEntry>(StringComparer.Ordinal);
        var hasBundled = bundledFile?.Patterns != null && bundledFile.Patterns.Count > 0;
        var hasUser = priorityMode != TranslationPriorityMode.BundledOnly &&
                      userFile?.Patterns != null &&
                      userFile.Patterns.Count > 0;

        var bundledTier = (hasBundled && hasUser && priorityMode == TranslationPriorityMode.LocalFirst) ? 1 : 0;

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

                var cloned = entry.Clone();
                cloned.PriorityTier = bundledTier;
                merged[key] = cloned;
            }
        }

        if (priorityMode == TranslationPriorityMode.BundledOnly || userFile?.Patterns is null)
        {
            return merged.Count > 0 ? SortPatternsByKey(merged.Values) : new List<PatternTranslationEntry>();
        }

        var bundledFirst = priorityMode == TranslationPriorityMode.BundledFirst;
        var userOnlyTier = (hasBundled && hasUser && bundledFirst) ? 1 : 0;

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
                if (bundledFirst)
                {
                    if (!existing.HasTranslation && entry.HasTranslation)
                    {
                        if (existing.IsTemplate)
                        {
                            existing.Translation = entry.EffectiveTranslation;
                        }
                        else
                        {
                            existing.Replace = entry.EffectiveTranslation;
                        }

                        existing.PriorityTier = userOnlyTier;
                    }
                }
                else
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

                        existing.PriorityTier = 0;
                    }
                }

                if (string.IsNullOrWhiteSpace(existing.Kind) && !string.IsNullOrWhiteSpace(entry.Kind))
                {
                    existing.Kind = entry.Kind;
                }
            }
            else
            {
                var cloned = entry.Clone();
                cloned.PriorityTier = userOnlyTier;
                merged[key] = cloned;
            }
        }

        return merged.Count > 0 ? SortPatternsByKey(merged.Values) : new List<PatternTranslationEntry>();
    }

    private void RemovePluginInternal(string internalName)
    {
        this.pluginInfos.TryRemove(internalName, out _);
        lock (this.lifecycleLock)
        {
            this.IncrementGenerationLocked(internalName);
            this.pendingUnloadExpiryMs.Remove(internalName);
            this.inFlightBuildGenerations.Remove(internalName);
            if (this.snapshots.TryRemove(internalName, out var removed))
            {
                this.EnqueueDeferredDisposal(removed);
            }

            this.UpdatePendingGraceFlagLocked();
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

    private static bool IsReservedMetadataFileName(string? nameWithoutExtension)
    {
        return string.IsNullOrWhiteSpace(nameWithoutExtension) ||
               nameWithoutExtension.StartsWith('_');
    }

    private string? FindJsonFileCaseInsensitive(string directory, string internalName)
    {
        if (!Directory.Exists(directory) || IsReservedMetadataFileName(internalName))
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
            if (!IsReservedMetadataFileName(stem) &&
                string.Equals(stem, internalName, StringComparison.OrdinalIgnoreCase))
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

        lock (this.lifecycleLock)
        {
            this.globalDisableExpiryMs = 0;
            this.pendingUnloadExpiryMs.Clear();
            this.inFlightBuildGenerations.Clear();
            this.UpdatePendingGraceFlagLocked();

            foreach (var (_, snapshot) in this.snapshots)
            {
                snapshot.Dispose();
            }

            this.snapshots.Clear();
            this.pluginInfos.Clear();
        }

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
