using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using MogDub.Models;

namespace MogDub.Core;

public enum OnlineIndexStatus
{
    NotLoaded = 0,
    Loading = 1,
    Ready = 2,
    OfflineCache = 3,
    Error = 4,
}

public sealed class OnlineTranslationManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("releaseTag")]
    public string ReleaseTag { get; set; } = string.Empty;

    [JsonPropertyName("generatedAtUtc")]
    public string GeneratedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("packs")]
    public Dictionary<string, OnlineTranslationPackInfo>? Packs { get; set; }
}

public sealed class OnlineTranslationPackInfo
{
    [JsonPropertyName("internalName")]
    public string InternalName { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("pluginVersion")]
    public string PluginVersion { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("entryCount")]
    public int EntryCount { get; set; }

    [JsonPropertyName("patternCount")]
    public int PatternCount { get; set; }

    [JsonPropertyName("translatedCount")]
    public int TranslatedCount { get; set; }

    [JsonPropertyName("updatedAtUtc")]
    public string UpdatedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("commit")]
    public string Commit { get; set; } = string.Empty;
}

public enum OnlineDownloadPhase
{
    Connecting = 0,
    Downloading = 1,
    Verifying = 2,
    Applying = 3,
}

public sealed record OnlineDownloadProgress(
    OnlineDownloadPhase Phase,
    bool IsUpdate,
    string SourceLabel,
    int SourceIndex,
    int SourceCount,
    long BytesReceived,
    long TotalBytes,
    DateTime StartedUtc,
    DateTime PhaseStartedUtc,
    string? PreviousSourceError = null)
{
    public double? Fraction => this.TotalBytes > 0
        ? Math.Clamp((double)this.BytesReceived / this.TotalBytes, 0d, 1d)
        : null;
}

public sealed record OnlinePluginState(
    bool HasOnlinePack,
    OnlineTranslationPackInfo? RemotePack,
    bool IsOfficialDownloaded,
    string? LocalOfficialSha256,
    bool HasRemoteUpdate,
    bool IsDownloading,
    string? LastError,
    OnlineDownloadProgress? DownloadProgress = null);

public sealed record OnlineIndexSnapshot(
    OnlineIndexStatus Status,
    bool IsRefreshing,
    int PackCount,
    DateTime? LastRefreshedUtc,
    string? ManifestGeneratedAtUtc,
    string LastSourceLabel,
    string? LastError,
    string ManifestCachePath);

public sealed record OnlineOperationResult(
    bool Success,
    string InternalName,
    string Message,
    bool WasUpdate = false);

public sealed class OnlineTranslationService : IDisposable
{
    public const string DefaultProxyBaseUrl =
        "https://meowrs.com/https://github.com/MeowZWR/MogDub/releases/download/translations-latest/";

    public const string DefaultDirectBaseUrl =
        "https://github.com/MeowZWR/MogDub/releases/download/translations-latest/";

    private const string ManifestFileName = "manifest.json";
    private const string ManifestCacheFileName = "_manifest.json";
    private const int MaxDownloadBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly IPluginLog log;
    private readonly Action onTranslationUpdated;
    private readonly string manifestCachePath;
    private readonly CancellationTokenSource disposeCts = new();
    private readonly ConcurrentDictionary<string, OnlineDownloadProgress> activeDownloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> pluginErrors = new(StringComparer.OrdinalIgnoreCase);

    private volatile IReadOnlyDictionary<string, OnlineTranslationPackInfo> packsByName =
        new Dictionary<string, OnlineTranslationPackInfo>(StringComparer.OrdinalIgnoreCase);

    private volatile OnlineIndexSnapshot indexSnapshot;
    private int refreshInProgress;
    private int disposed;

    public event Action<string>? StatusNoticeReceived;

    public OnlineTranslationService(
        Configuration configuration,
        TranslationRepository repository,
        IPluginLog log,
        Action onTranslationUpdated)
    {
        this.configuration = configuration;
        this.repository = repository;
        this.log = log;
        this.onTranslationUpdated = onTranslationUpdated;
        this.manifestCachePath = Path.Combine(this.repository.OfficialDirectory, ManifestCacheFileName);

        this.indexSnapshot = new OnlineIndexSnapshot(
            OnlineIndexStatus.NotLoaded,
            IsRefreshing: false,
            PackCount: 0,
            LastRefreshedUtc: null,
            ManifestGeneratedAtUtc: null,
            LastSourceLabel: "未加载",
            LastError: null,
            ManifestCachePath: this.manifestCachePath);

        this.TryLoadCachedManifest();
    }

    public OnlineIndexSnapshot GetIndexSnapshot() => this.indexSnapshot;

    public bool HasOnlineTranslation(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        return this.packsByName.ContainsKey(internalName);
    }

    public OnlineTranslationPackInfo? TryGetPack(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return null;
        }

        return this.packsByName.TryGetValue(internalName, out var pack) ? pack : null;
    }

    public OnlinePluginState GetPluginOnlineState(string internalName, PluginTranslationInfo? localInfo)
    {
        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new OnlinePluginState(false, null, false, null, false, false, null);
        }

        var hasOnlinePack = this.packsByName.TryGetValue(internalName, out var remotePack);
        var isDownloaded = localInfo?.BundledPath != null || this.repository.GetOfficialFilePath(internalName) != null;
        var localHash = localInfo?.BundledContentHash;
        if (isDownloaded && string.IsNullOrWhiteSpace(localHash))
        {
            localHash = this.repository.GetOfficialFileSha256(internalName);
        }

        var hasRemoteUpdate = hasOnlinePack &&
                              isDownloaded &&
                              remotePack is not null &&
                              !string.IsNullOrWhiteSpace(remotePack.Sha256) &&
                              !string.Equals(localHash, remotePack.Sha256, StringComparison.OrdinalIgnoreCase);

        var isDownloading = this.activeDownloads.TryGetValue(internalName, out var downloadProgress);
        this.pluginErrors.TryGetValue(internalName, out var lastError);

        return new OnlinePluginState(
            hasOnlinePack,
            remotePack,
            isDownloaded,
            localHash,
            hasRemoteUpdate,
            isDownloading,
            lastError,
            downloadProgress);
    }

    public bool StartRefreshManifest(bool runAutoUpdates = true, bool userInitiated = false)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref this.refreshInProgress, 1, 0) != 0)
        {
            return false;
        }

        var current = this.indexSnapshot;
        this.indexSnapshot = current with { IsRefreshing = true };

        if (userInitiated)
        {
            this.EmitNotice("正在刷新在线词库索引...");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await this.RefreshManifestCoreAsync(runAutoUpdates, userInitiated, this.disposeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Plugin shutting down
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 刷新在线词库索引异常: {ex.Message}");
                this.UpdateSnapshotOnRefreshFailure(ex.Message, userInitiated);
            }
            finally
            {
                Interlocked.Exchange(ref this.refreshInProgress, 0);
                var latest = this.indexSnapshot;
                if (latest.IsRefreshing)
                {
                    this.indexSnapshot = latest with { IsRefreshing = false };
                }
            }
        });

        return true;
    }

    public bool StartDownloadOrUpdate(string internalName, Action<OnlineOperationResult>? onCompleted = null)
    {
        if (Volatile.Read(ref this.disposed) != 0 || string.IsNullOrWhiteSpace(internalName))
        {
            return false;
        }

        var pack = this.TryGetPack(internalName);
        if (pack is null)
        {
            var fail = new OnlineOperationResult(false, internalName, $"{internalName} 暂无可用的在线词库。");
            this.pluginErrors[internalName] = fail.Message;
            onCompleted?.Invoke(fail);
            return false;
        }

        var canonicalName = pack.InternalName;
        var isUpdate = this.repository.GetOfficialFilePath(canonicalName) != null;
        var nowUtc = DateTime.UtcNow;
        var initialProgress = new OnlineDownloadProgress(
            OnlineDownloadPhase.Connecting,
            isUpdate,
            SourceLabel: "准备中",
            SourceIndex: 0,
            SourceCount: 0,
            BytesReceived: 0,
            TotalBytes: pack.SizeBytes > 0 ? pack.SizeBytes : 0,
            StartedUtc: nowUtc,
            PhaseStartedUtc: nowUtc);

        if (!this.activeDownloads.TryAdd(canonicalName, initialProgress))
        {
            return false;
        }

        this.pluginErrors.TryRemove(canonicalName, out _);

        _ = Task.Run(async () =>
        {
            OnlineOperationResult result;
            try
            {
                result = await this.DownloadPackCoreAsync(pack, isAutoUpdate: false, this.disposeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = new OnlineOperationResult(false, canonicalName, $"已取消下载 {canonicalName}。");
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 下载 {canonicalName} 在线词库异常: {ex.Message}");
                result = new OnlineOperationResult(false, canonicalName, $"下载 {canonicalName} 失败：{ex.Message}");
                this.pluginErrors[canonicalName] = result.Message;
            }
            finally
            {
                this.activeDownloads.TryRemove(canonicalName, out _);
            }

            onCompleted?.Invoke(result);
        });

        return true;
    }

    public void ClearPluginError(string internalName)
    {
        if (!string.IsNullOrWhiteSpace(internalName))
        {
            this.pluginErrors.TryRemove(internalName, out _);
        }
    }

    private async Task RefreshManifestCoreAsync(
        bool runAutoUpdates,
        bool userInitiated,
        CancellationToken cancellationToken)
    {
        var sources = this.GetCandidateSources();
        var errors = new List<string>(sources.Count);

        for (var i = 0; i < sources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (sourceLabel, baseUrl) = sources[i];
            var requestUrl = $"{baseUrl}{ManifestFileName}";

            try
            {
                var rawBytes = await DownloadBytesAsync(requestUrl, cancellationToken).ConfigureAwait(false);
                if (!TryParseManifest(rawBytes, out var parsedManifest, out var normalizedPacks, out var parseError) ||
                    parsedManifest is null ||
                    normalizedPacks is null)
                {
                    var reason = $"{sourceLabel} 返回无效索引（{parseError}）";
                    errors.Add(reason);
                    this.log.Warning($"[MogDub] 拉取在线索引失败 ({requestUrl}): {reason}");
                    continue;
                }

                this.packsByName = normalizedPacks;
                this.TryWriteManifestCacheAtomically(rawBytes);

                this.indexSnapshot = new OnlineIndexSnapshot(
                    OnlineIndexStatus.Ready,
                    IsRefreshing: false,
                    PackCount: normalizedPacks.Count,
                    LastRefreshedUtc: DateTime.UtcNow,
                    ManifestGeneratedAtUtc: parsedManifest.GeneratedAtUtc,
                    LastSourceLabel: sourceLabel,
                    LastError: null,
                    ManifestCachePath: this.manifestCachePath);

                this.log.Information(
                    $"[MogDub] 在线词库索引已刷新: Source={sourceLabel}, Packs={normalizedPacks.Count}, Generated={parsedManifest.GeneratedAtUtc}");

                if (userInitiated)
                {
                    this.EmitNotice($"已刷新在线词库索引（共 {normalizedPacks.Count} 个词库，来源：{sourceLabel}）。");
                }

                if (runAutoUpdates)
                {
                    await this.RunAutoUpdatesAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var reason = $"{sourceLabel} 请求失败（{FormatExceptionBrief(ex)}）";
                errors.Add(reason);
                this.log.Warning($"[MogDub] 拉取在线索引失败 ({requestUrl}): {ex.Message}");
            }
        }

        var combinedError = errors.Count > 0 ? string.Join("；", errors) : "所有下载源均不可用";
        this.UpdateSnapshotOnRefreshFailure(combinedError, userInitiated);
    }

    private async Task RunAutoUpdatesAsync(CancellationToken cancellationToken)
    {
        var autoUpdatePlugins = this.configuration.GetAutoUpdatePluginsSnapshot();
        if (autoUpdatePlugins.Count == 0)
        {
            return;
        }

        var updatedNames = new List<string>();
        var failedNames = new List<string>();

        for (var i = 0; i < autoUpdatePlugins.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref this.disposed) != 0)
            {
                break;
            }

            var pluginName = autoUpdatePlugins[i];
            if (!this.packsByName.TryGetValue(pluginName, out var remotePack))
            {
                continue;
            }

            var localPath = this.repository.GetOfficialFilePath(remotePack.InternalName);
            if (localPath is null)
            {
                continue;
            }

            var localHash = this.repository.GetOfficialFileSha256(remotePack.InternalName);
            if (string.Equals(localHash, remotePack.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var autoNowUtc = DateTime.UtcNow;
            var autoInitialProgress = new OnlineDownloadProgress(
                OnlineDownloadPhase.Connecting,
                IsUpdate: true,
                SourceLabel: "准备中",
                SourceIndex: 0,
                SourceCount: 0,
                BytesReceived: 0,
                TotalBytes: remotePack.SizeBytes > 0 ? remotePack.SizeBytes : 0,
                StartedUtc: autoNowUtc,
                PhaseStartedUtc: autoNowUtc);

            if (!this.activeDownloads.TryAdd(remotePack.InternalName, autoInitialProgress))
            {
                continue;
            }

            try
            {
                this.pluginErrors.TryRemove(remotePack.InternalName, out _);
                var result = await this.DownloadPackCoreAsync(remotePack, isAutoUpdate: true, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Success)
                {
                    updatedNames.Add(remotePack.InternalName);
                }
                else
                {
                    failedNames.Add(remotePack.InternalName);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 自动更新 {remotePack.InternalName} 在线词库异常: {ex.Message}");
                this.pluginErrors[remotePack.InternalName] = $"自动更新失败（已保留本地旧包）：{FormatExceptionBrief(ex)}";
                failedNames.Add(remotePack.InternalName);
            }
            finally
            {
                this.activeDownloads.TryRemove(remotePack.InternalName, out _);
            }
        }

        if (updatedNames.Count > 0 && failedNames.Count == 0)
        {
            this.EmitNotice($"已自动更新在线词库：{string.Join("、", updatedNames)}。");
        }
        else if (updatedNames.Count > 0 && failedNames.Count > 0)
        {
            this.EmitNotice(
                $"已自动更新：{string.Join("、", updatedNames)}；更新失败（保留旧包）：{string.Join("、", failedNames)}。");
        }
        else if (failedNames.Count > 0)
        {
            this.EmitNotice($"自动更新失败（已保留本地旧词库）：{string.Join("、", failedNames)}。");
        }
    }

    private async Task<OnlineOperationResult> DownloadPackCoreAsync(
        OnlineTranslationPackInfo pack,
        bool isAutoUpdate,
        CancellationToken cancellationToken)
    {
        if (!ValidatePackMetadata(pack, out var metaError))
        {
            var msg = $"{pack.InternalName} 索引元数据无效：{metaError}";
            this.pluginErrors[pack.InternalName] = msg;
            return new OnlineOperationResult(false, pack.InternalName, msg);
        }

        Directory.CreateDirectory(this.repository.OfficialDirectory);

        var existingOfficialPath = this.repository.GetOfficialFilePath(pack.InternalName);
        var isUpdate = existingOfficialPath != null && File.Exists(existingOfficialPath);
        var targetPath = existingOfficialPath ?? Path.Combine(this.repository.OfficialDirectory, $"{pack.InternalName}.json");
        var tmpPath = Path.Combine(this.repository.OfficialDirectory, $"{pack.InternalName}.json.tmp");
        var fileName = string.IsNullOrWhiteSpace(pack.FileName) ? $"{pack.InternalName}.json" : pack.FileName;

        var sources = this.GetCandidateSources();
        var errors = new List<string>(sources.Count);
        var downloadStartedUtc = this.activeDownloads.TryGetValue(pack.InternalName, out var existingProgress)
            ? existingProgress.StartedUtc
            : DateTime.UtcNow;
        var expectedBytes = pack.SizeBytes > 0 ? pack.SizeBytes : 0;
        string? previousSourceError = null;

        try
        {
            for (var i = 0; i < sources.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (sourceLabel, baseUrl) = sources[i];
                var sourceIndex = i + 1;
                var requestUrl = $"{baseUrl}{Uri.EscapeDataString(fileName)}";

                this.UpdateDownloadProgress(
                    pack.InternalName,
                    new OnlineDownloadProgress(
                        OnlineDownloadPhase.Connecting,
                        isUpdate,
                        sourceLabel,
                        sourceIndex,
                        sources.Count,
                        BytesReceived: 0,
                        TotalBytes: expectedBytes,
                        StartedUtc: downloadStartedUtc,
                        PhaseStartedUtc: DateTime.UtcNow,
                        PreviousSourceError: previousSourceError));

                TryDeleteFileQuietly(tmpPath);

                try
                {
                    DateTime? downloadingStartedUtc = null;
                    var bytes = await DownloadBytesAsync(
                        requestUrl,
                        cancellationToken,
                        (received, contentTotal) =>
                        {
                            var phaseStart = downloadingStartedUtc ??= DateTime.UtcNow;
                            var effectiveTotal = contentTotal > 0 ? contentTotal : expectedBytes;
                            this.UpdateDownloadProgress(
                                pack.InternalName,
                                new OnlineDownloadProgress(
                                    OnlineDownloadPhase.Downloading,
                                    isUpdate,
                                    sourceLabel,
                                    sourceIndex,
                                    sources.Count,
                                    BytesReceived: received,
                                    TotalBytes: effectiveTotal,
                                    StartedUtc: downloadStartedUtc,
                                    PhaseStartedUtc: phaseStart,
                                    PreviousSourceError: previousSourceError));
                        }).ConfigureAwait(false);

                    this.UpdateDownloadProgress(
                        pack.InternalName,
                        new OnlineDownloadProgress(
                            OnlineDownloadPhase.Verifying,
                            isUpdate,
                            sourceLabel,
                            sourceIndex,
                            sources.Count,
                            BytesReceived: bytes.Length,
                            TotalBytes: bytes.Length,
                            StartedUtc: downloadStartedUtc,
                            PhaseStartedUtc: DateTime.UtcNow,
                            PreviousSourceError: previousSourceError));

                    await File.WriteAllBytesAsync(tmpPath, bytes, cancellationToken).ConfigureAwait(false);

                    // 1. Strict SHA-256 verification against manifest
                    var actualSha256 = ComputeFileSha256Hex(tmpPath);
                    if (!string.Equals(actualSha256, pack.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        var reason = $"{sourceLabel} SHA-256 校验不一致";
                        previousSourceError = reason;
                        errors.Add(reason);
                        this.log.Warning(
                            $"[MogDub] {pack.InternalName} 下载校验失败 ({requestUrl}): Expected={pack.Sha256}, Actual={actualSha256}");
                        TryDeleteFileQuietly(tmpPath);
                        continue;
                    }

                    // 2. Strict TranslationFile JSON schema validation
                    if (!TranslationRepository.TryValidateTranslationFile(
                            tmpPath,
                            pack.InternalName,
                            out _,
                            out var validationError))
                    {
                        var reason = $"{sourceLabel} JSON 校验失败（{validationError}）";
                        previousSourceError = reason;
                        errors.Add(reason);
                        this.log.Warning($"[MogDub] {pack.InternalName} JSON 校验失败 ({requestUrl}): {validationError}");
                        TryDeleteFileQuietly(tmpPath);
                        continue;
                    }

                    if (Volatile.Read(ref this.disposed) != 0)
                    {
                        TryDeleteFileQuietly(tmpPath);
                        return new OnlineOperationResult(false, pack.InternalName, "插件已卸载，取消写入。", isUpdate);
                    }

                    this.UpdateDownloadProgress(
                        pack.InternalName,
                        new OnlineDownloadProgress(
                            OnlineDownloadPhase.Applying,
                            isUpdate,
                            sourceLabel,
                            sourceIndex,
                            sources.Count,
                            BytesReceived: bytes.Length,
                            TotalBytes: bytes.Length,
                            StartedUtc: downloadStartedUtc,
                            PhaseStartedUtc: DateTime.UtcNow,
                            PreviousSourceError: previousSourceError));

                    // 3. Atomic replace only after all checks pass
                    File.Move(tmpPath, targetPath, overwrite: true);

                    this.repository.ReloadPlugin(pack.InternalName);
                    this.onTranslationUpdated();
                    this.pluginErrors.TryRemove(pack.InternalName, out _);

                    var verb = isUpdate
                        ? (isAutoUpdate ? "已自动更新" : "已更新")
                        : "已下载";
                    var verSuffix = string.IsNullOrWhiteSpace(pack.PluginVersion) ? string.Empty : $" (v{pack.PluginVersion})";
                    var successMsg = $"{verb} {pack.InternalName} 在线词库{verSuffix}（来源：{sourceLabel}）。";
                    this.log.Information($"[MogDub] {successMsg}");
                    return new OnlineOperationResult(true, pack.InternalName, successMsg, isUpdate);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TryDeleteFileQuietly(tmpPath);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteFileQuietly(tmpPath);
                    var reason = $"{sourceLabel} 失败（{FormatExceptionBrief(ex)}）";
                    previousSourceError = reason;
                    errors.Add(reason);
                    this.log.Warning($"[MogDub] 下载 {pack.InternalName} 失败 ({requestUrl}): {ex.Message}");
                }
            }
        }
        finally
        {
            // Never leave stray .tmp behind; never touch existing targetPath on failure.
            TryDeleteFileQuietly(tmpPath);
        }

        var failureDetail = errors.Count > 0 ? string.Join("；", errors) : "所有下载源均失败";
        var failMsg = isUpdate
            ? $"更新 {pack.InternalName} 失败（已保留本地旧词库）：{failureDetail}"
            : $"下载 {pack.InternalName} 失败：{failureDetail}";
        this.pluginErrors[pack.InternalName] = failMsg;
        return new OnlineOperationResult(false, pack.InternalName, failMsg, isUpdate);
    }

    private void TryLoadCachedManifest()
    {
        try
        {
            if (!File.Exists(this.manifestCachePath))
            {
                return;
            }

            var rawBytes = File.ReadAllBytes(this.manifestCachePath);
            if (!TryParseManifest(rawBytes, out var manifest, out var normalizedPacks, out var error) ||
                manifest is null ||
                normalizedPacks is null)
            {
                this.log.Warning($"[MogDub] 本地在线词库索引缓存无效（{error}），等待在线拉取。");
                return;
            }

            this.packsByName = normalizedPacks;
            var cachedWriteTimeUtc = File.GetLastWriteTimeUtc(this.manifestCachePath);
            this.indexSnapshot = new OnlineIndexSnapshot(
                OnlineIndexStatus.OfflineCache,
                IsRefreshing: false,
                PackCount: normalizedPacks.Count,
                LastRefreshedUtc: cachedWriteTimeUtc,
                ManifestGeneratedAtUtc: manifest.GeneratedAtUtc,
                LastSourceLabel: "本地缓存",
                LastError: null,
                ManifestCachePath: this.manifestCachePath);
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 读取本地在线词库索引缓存失败: {ex.Message}");
        }
    }

    private void TryWriteManifestCacheAtomically(byte[] rawBytes)
    {
        var tmpPath = $"{this.manifestCachePath}.tmp";
        try
        {
            Directory.CreateDirectory(this.repository.OfficialDirectory);
            File.WriteAllBytes(tmpPath, rawBytes);
            File.Move(tmpPath, this.manifestCachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 写入在线词库索引缓存失败: {ex.Message}");
            TryDeleteFileQuietly(tmpPath);
        }
    }

    private void UpdateSnapshotOnRefreshFailure(string errorMessage, bool userInitiated)
    {
        var hasCachedPacks = this.packsByName.Count > 0;
        var prev = this.indexSnapshot;
        this.indexSnapshot = new OnlineIndexSnapshot(
            hasCachedPacks ? OnlineIndexStatus.OfflineCache : OnlineIndexStatus.Error,
            IsRefreshing: false,
            PackCount: this.packsByName.Count,
            LastRefreshedUtc: prev.LastRefreshedUtc,
            ManifestGeneratedAtUtc: prev.ManifestGeneratedAtUtc,
            LastSourceLabel: hasCachedPacks ? "本地缓存" : "拉取失败",
            LastError: errorMessage,
            ManifestCachePath: this.manifestCachePath);

        if (userInitiated)
        {
            this.EmitNotice(hasCachedPacks
                ? $"刷新在线索引失败，继续使用本地缓存（{errorMessage}）。"
                : $"刷新在线索引失败：{errorMessage}");
        }
    }

    private IReadOnlyList<(string Label, string BaseUrl)> GetCandidateSources()
    {
        var custom = this.configuration.CustomTranslationBaseUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(custom) &&
            (custom.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             custom.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            if (!custom.EndsWith('/'))
            {
                custom += "/";
            }

            return new[] { ("自定义源", custom) };
        }

        return new[]
        {
            ("代理源", DefaultProxyBaseUrl),
            ("GitHub 直连", DefaultDirectBaseUrl),
        };
    }

    private void EmitNotice(string message)
    {
        try
        {
            this.StatusNoticeReceived?.Invoke(message);
        }
        catch
        {
            // Never let UI listener errors break background worker
        }
    }

    private void UpdateDownloadProgress(string internalName, OnlineDownloadProgress progress)
    {
        if (this.activeDownloads.ContainsKey(internalName))
        {
            this.activeDownloads[internalName] = progress;
        }
    }

    private static async Task<byte[]> DownloadBytesAsync(
        string url,
        CancellationToken cancellationToken,
        Action<long, long>? onProgress = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        using var response = await SharedHttpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxDownloadBytes)
        {
            throw new InvalidDataException($"响应体积超过限制（{contentLength} 字节）");
        }

        var expectedLength = contentLength.GetValueOrDefault(0);
        onProgress?.Invoke(0, expectedLength);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = expectedLength > 0 && expectedLength <= MaxDownloadBytes
            ? new MemoryStream((int)expectedLength)
            : new MemoryStream();
        var buffer = new byte[16 * 1024];
        var totalRead = 0L;
        var lastReportedBytes = 0L;
        var lastReportTick = Environment.TickCount64;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > MaxDownloadBytes)
            {
                throw new InvalidDataException("响应体积超过安全上限（32 MiB）");
            }

            ms.Write(buffer, 0, read);

            if (onProgress is not null)
            {
                var nowTick = Environment.TickCount64;
                if (totalRead - lastReportedBytes >= 16 * 1024 || nowTick - lastReportTick >= 80)
                {
                    onProgress(totalRead, expectedLength);
                    lastReportedBytes = totalRead;
                    lastReportTick = nowTick;
                }
            }
        }

        if (onProgress is not null && totalRead != lastReportedBytes)
        {
            onProgress(totalRead, expectedLength > 0 ? expectedLength : totalRead);
        }

        return ms.ToArray();
    }

    private static bool TryParseManifest(
        byte[] rawBytes,
        out OnlineTranslationManifest? manifest,
        out IReadOnlyDictionary<string, OnlineTranslationPackInfo>? normalizedPacks,
        out string? errorMessage)
    {
        manifest = null;
        normalizedPacks = null;
        errorMessage = null;

        try
        {
            var parsed = JsonSerializer.Deserialize<OnlineTranslationManifest>(rawBytes, JsonOptions);
            if (parsed is null)
            {
                errorMessage = "manifest 内容为空";
                return false;
            }

            if (parsed.SchemaVersion != 1)
            {
                errorMessage = $"不支持的 manifest schemaVersion：{parsed.SchemaVersion}";
                return false;
            }

            if (parsed.Packs is null)
            {
                errorMessage = "manifest 缺少 packs 字段";
                return false;
            }

            var dict = new Dictionary<string, OnlineTranslationPackInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, pack) in parsed.Packs)
            {
                if (pack is null)
                {
                    continue;
                }

                var canonicalName = !string.IsNullOrWhiteSpace(pack.InternalName) ? pack.InternalName.Trim() : key.Trim();
                if (string.IsNullOrWhiteSpace(canonicalName) || canonicalName.StartsWith('_'))
                {
                    continue;
                }

                pack.InternalName = canonicalName;
                if (string.IsNullOrWhiteSpace(pack.FileName))
                {
                    pack.FileName = $"{canonicalName}.json";
                }

                if (!ValidatePackMetadata(pack, out _))
                {
                    continue;
                }

                dict[canonicalName] = pack;
            }

            manifest = parsed;
            normalizedPacks = dict;
            return true;
        }
        catch (JsonException ex)
        {
            errorMessage = $"JSON 解析失败：{ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static bool ValidatePackMetadata(OnlineTranslationPackInfo pack, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pack.InternalName) ||
            pack.InternalName.StartsWith('_') ||
            !string.Equals(Path.GetFileName(pack.InternalName), pack.InternalName, StringComparison.Ordinal) ||
            pack.InternalName.Contains("..", StringComparison.Ordinal))
        {
            error = "非法的 internalName";
            return false;
        }

        var fileName = string.IsNullOrWhiteSpace(pack.FileName) ? $"{pack.InternalName}.json" : pack.FileName;
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) ||
            !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("..", StringComparison.Ordinal))
        {
            error = "非法的 fileName";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pack.Sha256) || pack.Sha256.Length != 64)
        {
            error = "缺少有效的 SHA-256 校验值";
            return false;
        }

        for (var i = 0; i < pack.Sha256.Length; i++)
        {
            var c = pack.Sha256[i];
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                error = "SHA-256 格式非法";
                return false;
            }
        }

        return true;
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var hashBytes = SHA256.HashData(stream);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static void TryDeleteFileQuietly(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Ignore temp cleanup failures
        }
    }

    private static string FormatExceptionBrief(Exception ex)
    {
        if (ex is TaskCanceledException)
        {
            return "请求超时";
        }

        if (ex is HttpRequestException httpEx && httpEx.StatusCode.HasValue)
        {
            return $"HTTP {(int)httpEx.StatusCode.Value}";
        }

        return ex.Message;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = RequestTimeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MogDub/1.0 (+https://github.com/MeowZWR/MogDub)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        try
        {
            this.disposeCts.Cancel();
        }
        catch
        {
            // Ignore cancellation errors on teardown
        }

        this.disposeCts.Dispose();
    }
}
