using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using MogDub.Models;

namespace MogDub.Core;

internal sealed class TranslationFileStore
{
    private const int FileReadMaxAttempts = 5;
    private const int FileReadRetryDelayMs = 80;

    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string OfficialDirectory { get; }

    public string UserOverrideDirectory { get; }

    public string BackupDirectory { get; }

    public string ArchiveDirectory { get; }

    public string ReleaseExportDirectory { get; }

    public TranslationFileStore(string configDir)
    {
        this.OfficialDirectory = Path.Combine(configDir, "OfficialTranslations");
        this.UserOverrideDirectory = Path.Combine(configDir, "Translations");
        this.BackupDirectory = Path.Combine(this.UserOverrideDirectory, "_backup");
        this.ArchiveDirectory = Path.Combine(this.UserOverrideDirectory, "_archive");
        this.ReleaseExportDirectory = Path.Combine(configDir, "ReleaseExport");

        Directory.CreateDirectory(this.OfficialDirectory);
        Directory.CreateDirectory(this.UserOverrideDirectory);
    }

    public static bool IsReservedMetadataFileName(string? nameWithoutExtension)
        => string.IsNullOrWhiteSpace(nameWithoutExtension) || nameWithoutExtension.StartsWith('_');

    public string? GetOfficialFilePath(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || IsReservedMetadataFileName(internalName))
        {
            return null;
        }

        return FindJsonFileCaseInsensitive(this.OfficialDirectory, internalName);
    }

    public string? GetUserOverrideFilePath(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || IsReservedMetadataFileName(internalName))
        {
            return null;
        }

        return FindJsonFileCaseInsensitive(this.UserOverrideDirectory, internalName);
    }

    public string? GetOfficialFileSha256(string internalName)
    {
        var path = this.GetOfficialFilePath(internalName);
        return path != null ? ComputeFileSha256Hex(path) : null;
    }

    public string GetStaleArchiveFilePath(string internalName)
        => Path.Combine(this.ArchiveDirectory, $"{internalName}.stale.json");

    public string GetObservedCaptureCacheFilePath(string internalName)
        => Path.Combine(this.ArchiveDirectory, $"{internalName}.seen.json");

    public static string? FindJsonFileCaseInsensitive(string directory, string internalName)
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

        // Windows filesystems are case-insensitive by default; avoid full directory scans on misses.
        if (OperatingSystem.IsWindows())
        {
            return null;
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

    public static TranslationFile? TryLoadTranslationFile(string path)
        => TryLoadJsonWithRetry<TranslationFile>(path);

    public static T? TryLoadJsonWithRetry<T>(string path) where T : class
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
                return JsonSerializer.Deserialize<T>(stream, JsonOptions);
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
                !string.Equals(candidate.InternalName.Trim(), expectedInternalName.Trim(), StringComparison.OrdinalIgnoreCase))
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

    public static string SerializeJson<T>(T value)
        => JsonSerializer.Serialize(value, JsonOptions);

    public static void WriteJsonAtomic(string targetPath, string json)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = $"{targetPath}.tmp.{Environment.ProcessId}.{Guid.NewGuid().ToString("N")[..8]}";
        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup errors
            }

            throw;
        }
    }

    public static string? ComputeFileSha256Hex(string filePath)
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

    public string BackupUserOverrideToArchive(string internalName, string userPath)
    {
        Directory.CreateDirectory(this.BackupDirectory);
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var baseName = $"{internalName}_{timestamp}";
        var backupPath = Path.Combine(this.BackupDirectory, $"{baseName}.json");
        var suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = Path.Combine(this.BackupDirectory, $"{baseName}_{suffix}.json");
            suffix++;
        }

        File.Copy(userPath, backupPath, overwrite: false);
        return backupPath;
    }

    public int GetUserOverrideBackupCount(string internalName)
    {
        if (string.IsNullOrWhiteSpace(internalName) || !Directory.Exists(this.BackupDirectory))
        {
            return 0;
        }

        try
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(this.BackupDirectory, "*.json", SearchOption.TopDirectoryOnly))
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

        if (!Directory.Exists(this.BackupDirectory))
        {
            return new UserOverrideActionResult(true, $"{internalName} 当前没有本地覆盖备份文件。", RemovedCount: 0);
        }

        var deletedCount = 0;
        var failedCount = 0;
        try
        {
            var matchedFiles = new List<string>();
            foreach (var file in Directory.EnumerateFiles(this.BackupDirectory, "*.json", SearchOption.TopDirectoryOnly))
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
        if (fileName.Length <= prefixLen + 1 + 5)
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
}
