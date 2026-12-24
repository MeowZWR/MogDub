using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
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

public sealed class TranslationRepository : IDisposable
{
    private const int DeferredDisposeFrames = 4;
    private const int DeferredNativeFreeFrames = 3;
    private const int DebounceMilliseconds = 400;
    private const long SelfWriteWatcherSuppressMs = 1_200L;
    private const long PluginUnloadGracePeriodMs = 4_000L;
    private const long GlobalDisableGracePeriodMs = 30_000L;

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

    private readonly TranslationFileStore fileStore;
    private readonly StaleArchiveService staleArchiveService;
    private readonly TranslationImportExportService importExportService;
    private readonly TranslationMaintenanceService maintenanceService;
    private readonly Configuration? configuration;
    private readonly Action<string>? logWarning;

    private readonly ConcurrentDictionary<string, TranslationSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PluginTranslationInfo> pluginInfos = new(StringComparer.OrdinalIgnoreCase);
    private volatile PluginTranslationInfo[]? cachedSortedPluginInfos;
    private readonly ConcurrentQueue<DeferredDisposalEntry> deferredQueue = new();
    private readonly ConcurrentQueue<DeferredNativeFreeEntry> deferredNativeFreeQueue = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> debounceTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> suppressedWatcherUntilMs = new(StringComparer.OrdinalIgnoreCase);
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

    public string OfficialDirectory => this.fileStore.OfficialDirectory;

    public string BundledDirectory => this.fileStore.OfficialDirectory;

    public string UserOverrideDirectory => this.fileStore.UserOverrideDirectory;

    public string BackupDirectory => this.fileStore.BackupDirectory;

    public string ArchiveDirectory => this.fileStore.ArchiveDirectory;

    public string ReleaseExportDirectory => this.fileStore.ReleaseExportDirectory;

    public TranslationRepository(
        string configDir,
        Configuration? configuration = null,
        Action<string>? logWarning = null)
    {
        this.fileStore = new TranslationFileStore(configDir);
        this.configuration = configuration;
        this.logWarning = logWarning;
        this.lastGlobalEnabled = configuration?.GlobalEnabled ?? true;

        this.staleArchiveService = new StaleArchiveService(
            this.fileStore,
            this.SuppressWatcherForPlugin,
            this.ReloadPlugin,
            this.logWarning);

        this.importExportService = new TranslationImportExportService(
            this.fileStore,
            this.GetPriorityMode,
            this.AcknowledgeCurrentBundledHashIfUnset,
            this.SuppressWatcherForPlugin,
            this.ReloadPlugin);

        this.maintenanceService = new TranslationMaintenanceService(
            this.fileStore,
            this.staleArchiveService,
            this.importExportService,
            this.configuration,
            this.GetPriorityMode,
            this.AcknowledgeCurrentBundledHashIfUnset,
            this.SuppressWatcherForPlugin,
            this.ReloadPlugin);

        this.watcher = new FileSystemWatcher(this.fileStore.UserOverrideDirectory, "*.json")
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
        var cached = this.cachedSortedPluginInfos;
        if (cached is not null)
        {
            return cached;
        }

        var list = new List<PluginTranslationInfo>(this.pluginInfos.Count);
        foreach (var kv in this.pluginInfos)
        {
            list.Add(kv.Value);
        }

        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.InternalName, b.InternalName));
        var sorted = list.Count > 0 ? list.ToArray() : Array.Empty<PluginTranslationInfo>();
        this.cachedSortedPluginInfos = sorted;
        return sorted;
    }

    public PluginTranslationInfo? GetPluginInfo(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return null;
        }

        return this.pluginInfos.TryGetValue(internalName, out var info) ? info : null;
    }

    public ResidentMetrics GetResidentMetrics()
    {
        var activeCount = 0;
        var residentEntries = 0;
        long totalBytes = 0;

        foreach (var kv in this.snapshots)
        {
            var snapshot = kv.Value;
            activeCount++;
            residentEntries += snapshot.EntryCount + snapshot.PatternCount;
            totalBytes += snapshot.EstimatedMemoryBytes;
        }

        return new ResidentMetrics(activeCount, residentEntries, totalBytes);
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

    // --- File & Validation Facade ---

    public string? GetOfficialFilePath(string internalName)
        => this.fileStore.GetOfficialFilePath(internalName);

    public string? GetUserOverrideFilePath(string internalName)
        => this.fileStore.GetUserOverrideFilePath(internalName);

    public string? GetOfficialFileSha256(string internalName)
        => this.fileStore.GetOfficialFileSha256(internalName);

    public int GetUserOverrideBackupCount(string internalName)
        => this.fileStore.GetUserOverrideBackupCount(internalName);

    public UserOverrideActionResult ClearUserOverrideBackups(string internalName)
        => this.fileStore.ClearUserOverrideBackups(internalName);

    public static bool TryValidateTranslationFile(
        string filePath,
        string expectedInternalName,
        out TranslationFile? parsed,
        out string? errorMessage)
        => TranslationFileStore.TryValidateTranslationFile(filePath, expectedInternalName, out parsed, out errorMessage);

    public static string GetDefaultExportDirectory()
        => TranslationFileStore.GetDefaultExportDirectory();

    // --- Import / Export Facade ---

    public string ExportIncrementalToUserOverride(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
        => this.importExportService.ExportIncrementalToUserOverride(internalName, pluginVersion, capturedKindByVisibleText, capturedPatterns);

    public string ExportUntranslatedToDesktop(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        out int exportedCount,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
        => this.importExportService.ExportUntranslatedToDesktop(internalName, pluginVersion, capturedKindByVisibleText, out exportedCount, capturedPatterns);

    public string ExportUntranslatedToDirectory(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> capturedKindByVisibleText,
        string outputDir,
        out int exportedCount,
        IReadOnlyList<PatternTranslationEntry>? capturedPatterns = null)
        => this.importExportService.ExportUntranslatedToDirectory(internalName, pluginVersion, capturedKindByVisibleText, outputDir, out exportedCount, capturedPatterns);

    public ImportResult ImportAndMergeJson(string expectedInternalName, string jsonFilePath)
        => this.importExportService.ImportAndMergeJson(expectedInternalName, jsonFilePath);

    public ReleaseExportResult ExportForRelease(
        string internalName,
        string currentPluginVersion,
        bool includeUntranslated = false)
        => this.importExportService.ExportForRelease(internalName, currentPluginVersion, includeUntranslated);

    public string ExportForAuthorRelease(string internalName, string targetDir)
        => this.importExportService.ExportForAuthorRelease(internalName, targetDir);

    // --- Maintenance & User-Override Facade ---

    public bool DeleteOfficialTranslation(string internalName, out string? errorMessage)
        => this.maintenanceService.DeleteOfficialTranslation(internalName, out errorMessage);

    public StaticScanMergeResult MergeStaticScanToUserOverride(
        string internalName,
        string pluginVersion,
        IReadOnlyDictionary<string, string> scannedEntries,
        IReadOnlyList<PatternTranslationEntry> scannedPatterns)
        => this.maintenanceService.MergeStaticScanToUserOverride(internalName, pluginVersion, scannedEntries, scannedPatterns);

    public CleanupResult CleanInvalidEntries(string internalName)
        => this.maintenanceService.CleanInvalidEntries(internalName);

    public UserOverrideActionResult AdoptBundledAndArchiveUserOverride(string internalName)
        => this.maintenanceService.AdoptBundledAndArchiveUserOverride(internalName);

    public UserOverrideActionResult ArchiveUserOverride(string internalName)
        => this.maintenanceService.ArchiveUserOverride(internalName);

    public UserOverrideActionResult CleanUserOverrideAgainstBundled(string internalName)
        => this.maintenanceService.CleanUserOverrideAgainstBundled(internalName);

    public UserOverrideActionResult AcknowledgeBundledUpdate(string internalName)
        => this.maintenanceService.AcknowledgeBundledUpdate(internalName);

    // --- Stale Archive & Observation Cache Facade ---

    public string GetStaleArchiveFilePath(string internalName)
        => this.staleArchiveService.GetStaleArchiveFilePath(internalName);

    public string GetObservedCaptureCacheFilePath(string internalName)
        => this.staleArchiveService.GetObservedCaptureCacheFilePath(internalName);

    public StaleArchiveFile? TryLoadStaleArchive(string internalName)
        => this.staleArchiveService.TryLoadStaleArchive(internalName);

    public ObservedCaptureCacheFile? LoadObservedCaptureCache(string internalName, string expectedPluginVersion)
        => this.staleArchiveService.LoadObservedCaptureCache(internalName, expectedPluginVersion);

    public void MergeObservedCaptureCache(
        string internalName,
        string pluginVersion,
        IReadOnlyCollection<string>? observedTexts,
        IReadOnlyCollection<string>? observedPatternSamples)
        => _ = this.staleArchiveService.MergeObservedCaptureCache(internalName, pluginVersion, observedTexts, observedPatternSamples);

    public StaleAuditReport AuditStaleEntries(
        string internalName,
        string pluginVersion,
        StaticScanResult scanResult,
        IReadOnlyCollection<string>? commandHelpMessages,
        IReadOnlyCollection<string>? liveObservedTexts,
        IReadOnlyCollection<string>? liveObservedPatternSamples)
        => this.staleArchiveService.AuditStaleEntries(
            internalName,
            pluginVersion,
            scanResult,
            commandHelpMessages,
            liveObservedTexts,
            liveObservedPatternSamples);

    public StalePruneResult ApplyStalePrune(
        StaleAuditReport report,
        bool pruneUserOverride,
        bool pruneOfficial,
        bool includePatterns)
        => this.staleArchiveService.ApplyStalePrune(report, pruneUserOverride, pruneOfficial, includePatterns);

    // --- Snapshot Residency Lifecycle ---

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
                if (!newLoaded.Contains(prev) &&
                    (this.snapshots.ContainsKey(prev) || this.inFlightBuildGenerations.ContainsKey(prev)))
                {
                    this.pendingUnloadExpiryMs[prev] = nowMs + PluginUnloadGracePeriodMs;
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
                List<string>? disabledSnapshots = null;
                foreach (var kv in this.snapshots)
                {
                    if (this.configuration.DisabledPlugins.Contains(kv.Key))
                    {
                        (disabledSnapshots ??= new List<string>()).Add(kv.Key);
                    }
                }

                if (disabledSnapshots is not null)
                {
                    for (var i = 0; i < disabledSnapshots.Count; i++)
                    {
                        var snapshotKey = disabledSnapshots[i];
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
                            (disabledInFlight ??= new List<string>()).Add(inFlightKey);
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

    public void ReloadAll()
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return;
        }

        var discoveredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(this.fileStore.OfficialDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(this.fileStore.OfficialDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!TranslationFileStore.IsReservedMetadataFileName(name))
                {
                    discoveredNames.Add(name);
                }
            }
        }

        if (Directory.Exists(this.fileStore.UserOverrideDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(this.fileStore.UserOverrideDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!TranslationFileStore.IsReservedMetadataFileName(name))
                {
                    discoveredNames.Add(name);
                }
            }
        }

        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in this.pluginInfos)
        {
            existingNames.Add(kv.Key);
        }

        foreach (var kv in this.snapshots)
        {
            existingNames.Add(kv.Key);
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

        var bundledPath = this.fileStore.GetOfficialFilePath(internalName);
        var userPath = this.fileStore.GetUserOverrideFilePath(internalName);

        var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
        var userFile = userPath != null ? TranslationFileStore.TryLoadTranslationFile(userPath) : null;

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

        priorityMode = this.GetPriorityMode(canonicalName);

        var bundledContentHash = bundledPath != null ? TranslationFileStore.ComputeFileSha256Hex(bundledPath) : null;
        var hasBundledUpdate = false;
        if (bundledFile != null && userFile != null && !string.IsNullOrEmpty(bundledContentHash))
        {
            var acknowledgedHash = this.configuration?.GetAcknowledgedBundledHash(canonicalName);
            hasBundledUpdate = !string.Equals(acknowledgedHash, bundledContentHash, StringComparison.OrdinalIgnoreCase);
        }

        var pluginVersion = TranslationMergeEngine.ResolvePluginVersion(bundledFile?.PluginVersion, userFile?.PluginVersion, priorityMode);
        var merged = TranslationMergeEngine.ResolveMergedSnapshotInputs(bundledFile, userFile, priorityMode);

        var translatedEntryCount = 0;
        foreach (var entry in merged.Entries.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.Translation))
            {
                translatedEntryCount++;
            }
        }

        var translatedPatternCount = 0;
        for (var i = 0; i < merged.Patterns.Count; i++)
        {
            if (merged.Patterns[i].HasTranslation)
            {
                translatedPatternCount++;
            }
        }

        this.pluginInfos[canonicalName] = new PluginTranslationInfo(
            InternalName: canonicalName,
            PluginVersion: pluginVersion,
            Source: merged.Source,
            TotalEntries: merged.Entries.Count + merged.Patterns.Count,
            TranslatedEntries: translatedEntryCount + translatedPatternCount,
            BundledPath: bundledPath,
            UserOverridePath: userPath,
            LastLoadedUtc: DateTime.UtcNow,
            TotalPatterns: merged.Patterns.Count,
            TranslatedPatterns: translatedPatternCount,
            PriorityMode: priorityMode,
            BundledContentHash: bundledContentHash,
            HasBundledUpdate: hasBundledUpdate,
            BundledPluginVersion: bundledFile?.PluginVersion,
            UserPluginVersion: userFile?.PluginVersion);
        this.InvalidatePluginInfosCache();

        long expectedGen;
        lock (this.lifecycleLock)
        {
            expectedGen = this.IncrementGenerationLocked(canonicalName);
            if (!string.Equals(canonicalName, internalName, StringComparison.OrdinalIgnoreCase))
            {
                this.IncrementGenerationLocked(internalName);
            }

            if (Volatile.Read(ref this.disposed) != 0 || !this.ShouldBuildSnapshotLocked(canonicalName))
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

        this.BuildAndCommitSnapshotCore(canonicalName, expectedGen, merged);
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
            this.InvalidatePluginInfosCache();
            this.suppressedWatcherUntilMs.Clear();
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

    private void InvalidatePluginInfosCache()
        => this.cachedSortedPluginInfos = null;

    private TranslationPriorityMode GetPriorityMode(string internalName)
        => this.configuration?.GetPriorityMode(internalName) ?? TranslationPriorityMode.BundledFirst;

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

        var bundledHash = TranslationFileStore.ComputeFileSha256Hex(bundledPath);
        if (!string.IsNullOrEmpty(bundledHash))
        {
            this.configuration.SetAcknowledgedBundledHash(canonicalName, bundledHash);
            this.configuration.Save();
        }
    }

    private void ProcessGracePeriodExpirationsLocked(long nowMs, bool globalEnabled)
    {
        if (!globalEnabled && this.globalDisableExpiryMs > 0 && nowMs >= this.globalDisableExpiryMs)
        {
            this.globalDisableExpiryMs = 0;
            this.pendingUnloadExpiryMs.Clear();

            List<string>? snapshotKeys = null;
            foreach (var kv in this.snapshots)
            {
                (snapshotKeys ??= new List<string>()).Add(kv.Key);
            }

            if (snapshotKeys is not null)
            {
                for (var i = 0; i < snapshotKeys.Count; i++)
                {
                    var key = snapshotKeys[i];
                    this.IncrementGenerationLocked(key);
                    if (this.snapshots.TryRemove(key, out var snap))
                    {
                        this.EnqueueDeferredDisposal(snap);
                    }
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
                (expiredKeys ??= new List<string>()).Add(key);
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
        => this.pluginGenerations.TryGetValue(canonicalName, out var gen) ? gen : 0;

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

            var bundledPath = this.fileStore.GetOfficialFilePath(canonicalName);
            var userPath = this.fileStore.GetUserOverrideFilePath(canonicalName);
            var bundledFile = bundledPath != null ? TranslationFileStore.TryLoadTranslationFile(bundledPath) : null;
            var userFile = userPath != null ? TranslationFileStore.TryLoadTranslationFile(userPath) : null;

            if (bundledFile == null && userFile == null)
            {
                return;
            }

            var priorityMode = this.GetPriorityMode(canonicalName);
            var merged = TranslationMergeEngine.ResolveMergedSnapshotInputs(bundledFile, userFile, priorityMode);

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

            this.BuildAndCommitSnapshotCore(canonicalName, expectedGen, merged);
        }
        catch (Exception ex)
        {
            this.logWarning?.Invoke($"[MogDub] 异步构建 {canonicalName} 翻译快照失败：{ex.Message}");
        }
        finally
        {
            lock (this.lifecycleLock)
            {
                if (this.inFlightBuildGenerations.TryGetValue(canonicalName, out var current) && current == expectedGen)
                {
                    this.inFlightBuildGenerations.Remove(canonicalName);
                }
            }
        }
    }

    private void BuildAndCommitSnapshotCore(
        string canonicalName,
        long expectedGen,
        in MergedTranslationSnapshotInputs merged)
    {
        var newSnapshot = new TranslationSnapshot(
            canonicalName,
            merged.Source,
            merged.Entries,
            merged.Patterns,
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

    private void RemovePluginInternal(string internalName)
    {
        if (this.pluginInfos.TryRemove(internalName, out _))
        {
            this.InvalidatePluginInfosCache();
        }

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

    private void SuppressWatcherForPlugin(string canonicalName, string? filePath = null)
    {
        var untilMs = Environment.TickCount64 + SelfWriteWatcherSuppressMs;
        if (!string.IsNullOrWhiteSpace(canonicalName))
        {
            this.suppressedWatcherUntilMs[canonicalName] = untilMs;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var stem = Path.GetFileNameWithoutExtension(filePath);
            if (!string.IsNullOrWhiteSpace(stem) && !TranslationFileStore.IsReservedMetadataFileName(stem))
            {
                this.suppressedWatcherUntilMs[stem] = untilMs;
            }
        }
    }

    private bool IsWatcherSuppressed(string internalName)
    {
        if (this.suppressedWatcherUntilMs.TryGetValue(internalName, out var untilMs))
        {
            if (Environment.TickCount64 < untilMs)
            {
                return true;
            }

            this.suppressedWatcherUntilMs.TryRemove(internalName, out _);
        }

        return false;
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.FullPath) && e.FullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var internalName = Path.GetFileNameWithoutExtension(e.FullPath);
            if (!TranslationFileStore.IsReservedMetadataFileName(internalName) && !this.IsWatcherSuppressed(internalName!))
            {
                this.ScheduleDebouncedReload(internalName!);
            }
        }
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.OldFullPath) && e.OldFullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var oldName = Path.GetFileNameWithoutExtension(e.OldFullPath);
            if (!TranslationFileStore.IsReservedMetadataFileName(oldName) && !this.IsWatcherSuppressed(oldName!))
            {
                this.ScheduleDebouncedReload(oldName!);
            }
        }

        if (!string.IsNullOrEmpty(e.FullPath) && e.FullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            var newName = Path.GetFileNameWithoutExtension(e.FullPath);
            if (!TranslationFileStore.IsReservedMetadataFileName(newName) && !this.IsWatcherSuppressed(newName!))
            {
                this.ScheduleDebouncedReload(newName!);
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
}
