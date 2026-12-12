using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MogDub.Core;

public sealed record TranslationPublishResult(
    bool Success,
    bool HasChanges,
    string Message,
    string? OutputPath = null,
    string? CommitHash = null);

public static class MaintainerGitPublisher
{
    public const string RepoDirEnvVarName = "MOGDUB_TRANSLATIONS_REPO_DIR";

    private const string TargetBranch = "translations";
    private const string RemoteName = "origin";
    private const long ConfigCacheDurationMs = 5_000;
    private static readonly TimeSpan DefaultGitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NetworkGitTimeout = TimeSpan.FromSeconds(60);

    private static readonly SemaphoreSlim PublishSemaphore = new(1, 1);
    private static readonly object ConfigCacheLock = new();

    private static bool hasCachedConfig;
    private static long lastConfigCheckTicks;
    private static bool cachedIsConfigured;
    private static string cachedRepoDir = string.Empty;

    private sealed record GitCommandResult(
        bool Success,
        int ExitCode,
        string StdOut,
        string StdErr,
        bool TimedOut = false,
        bool Cancelled = false,
        string? LaunchError = null);

    public static bool IsConfigured => TryGetConfiguredRepoDir(out _);

    public static bool TryGetConfiguredRepoDir(out string repoDir)
    {
        return TryResolveConfiguredRepoDir(bypassCache: false, out repoDir);
    }

    public static async Task<TranslationPublishResult> PublishPluginTranslationAsync(
        TranslationRepository repository,
        string internalName,
        string currentPluginVersion,
        CancellationToken cancellationToken = default)
    {
        if (repository is null)
        {
            return new TranslationPublishResult(false, false, "发布失败：词库仓储实例无效。");
        }

        if (string.IsNullOrWhiteSpace(internalName))
        {
            return new TranslationPublishResult(false, false, "发布失败：目标插件名不能为空。");
        }

        if (!TryResolveConfiguredRepoDir(bypassCache: true, out var repoDir))
        {
            return new TranslationPublishResult(
                false,
                false,
                $"发布失败：未配置有效的词库仓库目录（请设置环境变量 {RepoDirEnvVarName} 指向有效的 Git 仓库）。");
        }

        await PublishSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryResolveConfiguredRepoDir(bypassCache: true, out repoDir))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：环境变量 {RepoDirEnvVarName} 指向的 Git 仓库目录当前不可用。");
            }

            var exportResult = repository.ExportForRelease(
                internalName,
                currentPluginVersion,
                includeUntranslated: false);
            if (!exportResult.Success || string.IsNullOrWhiteSpace(exportResult.OutputPath))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    string.IsNullOrWhiteSpace(exportResult.Message)
                        ? $"发布失败：{internalName} 导出发版 JSON 失败。"
                        : exportResult.Message);
            }

            if (!TranslationRepository.TryValidateTranslationFile(
                    exportResult.OutputPath,
                    internalName,
                    out var parsed,
                    out var validationError) ||
                parsed is null)
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布校验失败：{validationError ?? "导出的词库 JSON 未通过校验。"}");
            }

            var canonicalName = parsed.InternalName;
            var exportedFileName = Path.GetFileName(exportResult.OutputPath);
            var exportedStem = Path.GetFileNameWithoutExtension(exportResult.OutputPath);
            if (!IsValidTargetFileStem(canonicalName, out var stemError))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布校验失败：{stemError}");
            }

            if (!string.Equals(Path.GetExtension(exportedFileName), ".json", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(canonicalName, exportedStem, StringComparison.Ordinal))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布校验失败：JSON 中的 internalName ({canonicalName}) 与导出文件名 ({exportedStem}) 必须精确一致。");
            }

            // 1) Verify current branch is `translations`
            var branchResult = await RunGitAsync(
                repoDir,
                DefaultGitTimeout,
                cancellationToken,
                "rev-parse",
                "--abbrev-ref",
                "HEAD").ConfigureAwait(false);
            if (!branchResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：检查当前分支失败（{FormatGitError(branchResult)}）。");
            }

            var currentBranch = branchResult.StdOut.Trim();
            if (!string.Equals(currentBranch, TargetBranch, StringComparison.Ordinal))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布已拒绝：词库仓库当前分支为「{currentBranch}」，必须位于「{TargetBranch}」分支才能推送。");
            }

            // 2) Fetch and rebase latest remote commits
            var fetchResult = await RunGitAsync(
                repoDir,
                NetworkGitTimeout,
                cancellationToken,
                "fetch",
                RemoteName,
                TargetBranch).ConfigureAwait(false);
            if (!fetchResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：拉取远端 {RemoteName}/{TargetBranch} 失败（{FormatGitError(fetchResult)}）。");
            }

            var pullResult = await RunGitAsync(
                repoDir,
                NetworkGitTimeout,
                cancellationToken,
                "pull",
                "--rebase",
                "--autostash",
                RemoteName,
                TargetBranch).ConfigureAwait(false);
            if (!pullResult.Success)
            {
                var abortResult = await RunGitAsync(
                    repoDir,
                    DefaultGitTimeout,
                    CancellationToken.None,
                    "rebase",
                    "--abort").ConfigureAwait(false);
                var abortNote = abortResult.Success
                    ? "已自动执行 git rebase --abort 恢复现场"
                    : "自动执行 git rebase --abort 未成功，请手动检查仓库状态";
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：同步远端 {TargetBranch} 分支失败（{FormatGitError(pullResult)}；{abortNote}）。");
            }

            // 3) Copy exported JSON into <repoDir>/MogDub/Translations/<canonicalName>.json
            var targetDir = Path.GetFullPath(Path.Combine(repoDir, "MogDub", "Translations"));
            var targetRelativePath = $"MogDub/Translations/{canonicalName}.json";
            var targetFullPath = Path.GetFullPath(Path.Combine(targetDir, $"{canonicalName}.json"));
            var targetDirPrefix = targetDir.EndsWith(Path.DirectorySeparatorChar)
                ? targetDir
                : targetDir + Path.DirectorySeparatorChar;
            if (!targetFullPath.StartsWith(targetDirPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布校验失败：目标路径越界（{canonicalName}）。");
            }

            try
            {
                Directory.CreateDirectory(targetDir);
                File.Copy(exportResult.OutputPath, targetFullPath, overwrite: true);
            }
            catch (Exception ex)
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：复制词库文件到仓库失败（{ex.Message}）。");
            }

            // 4) Check whether the file actually changed
            var statusResult = await RunGitAsync(
                repoDir,
                DefaultGitTimeout,
                cancellationToken,
                "status",
                "--porcelain",
                "--",
                targetRelativePath).ConfigureAwait(false);
            if (!statusResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    false,
                    $"发布失败：检查文件变更状态失败（{FormatGitError(statusResult)}）。",
                    targetFullPath);
            }

            if (string.IsNullOrWhiteSpace(statusResult.StdOut))
            {
                return new TranslationPublishResult(
                    true,
                    false,
                    $"词库 {canonicalName}.json 与仓库 {TargetBranch} 分支内容无变化，无需提交推送。",
                    targetFullPath);
            }

            // 5) Stage target file
            var addResult = await RunGitAsync(
                repoDir,
                DefaultGitTimeout,
                cancellationToken,
                "add",
                "--",
                targetRelativePath).ConfigureAwait(false);
            if (!addResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    true,
                    $"发布失败：暂存文件失败（{FormatGitError(addResult)}）。",
                    targetFullPath);
            }

            // 6) Commit only target file
            var resolvedVersion = !string.IsNullOrWhiteSpace(parsed.PluginVersion)
                ? parsed.PluginVersion.Trim()
                : currentPluginVersion?.Trim() ?? string.Empty;
            resolvedVersion = resolvedVersion
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal);

            var commitMessage = string.IsNullOrWhiteSpace(resolvedVersion)
                ? $"chore(translations): update {canonicalName}"
                : $"chore(translations): update {canonicalName} ({resolvedVersion})";

            var commitResult = await RunGitAsync(
                repoDir,
                DefaultGitTimeout,
                cancellationToken,
                "commit",
                "--only",
                "-m",
                commitMessage,
                "--",
                targetRelativePath).ConfigureAwait(false);
            if (!commitResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    true,
                    $"发布失败：创建 Git 提交失败（{FormatGitError(commitResult)}）。",
                    targetFullPath);
            }

            // 7) Read short commit hash
            var revParseResult = await RunGitAsync(
                repoDir,
                DefaultGitTimeout,
                cancellationToken,
                "rev-parse",
                "--short",
                "HEAD").ConfigureAwait(false);
            if (!revParseResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    true,
                    $"发布失败：提交已创建，但读取提交哈希失败（{FormatGitError(revParseResult)}）。",
                    targetFullPath);
            }

            var commitHash = revParseResult.StdOut.Trim();

            // 8) Push to origin translations
            var pushResult = await RunGitAsync(
                repoDir,
                NetworkGitTimeout,
                cancellationToken,
                "push",
                RemoteName,
                TargetBranch).ConfigureAwait(false);
            if (!pushResult.Success)
            {
                return new TranslationPublishResult(
                    false,
                    true,
                    $"发布失败：本地已提交 {commitHash}，但推送到 {RemoteName}/{TargetBranch} 失败（{FormatGitError(pushResult)}）。",
                    targetFullPath,
                    commitHash);
            }

            // 9) Return concise Chinese summary
            var summary = $"已发布词库 {canonicalName}.json 至 {TargetBranch} 分支（提交 {commitHash}，导出 {exportResult.ExportedCount} 条词条）。";
            return new TranslationPublishResult(true, true, summary, targetFullPath, commitHash);
        }
        finally
        {
            PublishSemaphore.Release();
        }
    }

    private static bool TryResolveConfiguredRepoDir(bool bypassCache, out string repoDir)
    {
        lock (ConfigCacheLock)
        {
            var now = Environment.TickCount64;
            if (!bypassCache && hasCachedConfig && (now - lastConfigCheckTicks) < ConfigCacheDurationMs)
            {
                repoDir = cachedIsConfigured ? cachedRepoDir : string.Empty;
                return cachedIsConfigured;
            }

            var isValid = TryProbeConfiguredRepoDir(out var probedDir);
            hasCachedConfig = true;
            lastConfigCheckTicks = now;
            cachedIsConfigured = isValid;
            cachedRepoDir = isValid ? probedDir : string.Empty;
            repoDir = cachedRepoDir;
            return isValid;
        }
    }

    private static bool TryProbeConfiguredRepoDir(out string repoDir)
    {
        repoDir = string.Empty;

        var rawValue = Environment.GetEnvironmentVariable(RepoDirEnvVarName, EnvironmentVariableTarget.Process);
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            rawValue = Environment.GetEnvironmentVariable(RepoDirEnvVarName, EnvironmentVariableTarget.User);
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        var trimmed = rawValue.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(trimmed);
            if (!Directory.Exists(fullPath))
            {
                return false;
            }

            var gitMarkerPath = Path.Combine(fullPath, ".git");
            if (!Directory.Exists(gitMarkerPath) && !File.Exists(gitMarkerPath))
            {
                return false;
            }

            repoDir = fullPath;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidTargetFileStem(string? stem, out string errorMessage)
    {
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(stem))
        {
            errorMessage = "词库文件名不能为空。";
            return false;
        }

        if (!string.Equals(stem, stem.Trim(), StringComparison.Ordinal))
        {
            errorMessage = $"词库文件名（{stem}）不能包含首尾空白字符。";
            return false;
        }

        if (stem.StartsWith('_'))
        {
            errorMessage = $"词库文件名（{stem}）不能以 '_' 开头（保留给元数据文件）。";
            return false;
        }

        if (stem is "." or ".." ||
            stem.Contains('/') ||
            stem.Contains('\\') ||
            stem.Contains(':') ||
            stem.Contains("..", StringComparison.Ordinal) ||
            stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errorMessage = $"词库文件名（{stem}）包含非法路径分隔符或无效文件名字符。";
            return false;
        }

        return true;
    }

    private static async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        params string[] args)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        for (var i = 0; i < args.Length; i++)
        {
            startInfo.ArgumentList.Add(args[i]);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new GitCommandResult(false, -1, string.Empty, string.Empty, LaunchError: "无法启动 git 进程");
            }
        }
        catch (Win32Exception ex)
        {
            return new GitCommandResult(false, -1, string.Empty, string.Empty, LaunchError: $"未能启动 git（请确认已安装 Git 并加入 PATH）：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new GitCommandResult(false, -1, string.Empty, string.Empty, LaunchError: $"启动 git 异常：{ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return new GitCommandResult(process.ExitCode == 0, process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch
            {
                // Ignore stream cancellation/IO errors after killing timed-out process
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new GitCommandResult(false, -1, string.Empty, string.Empty, Cancelled: true);
            }

            return new GitCommandResult(
                false,
                -1,
                string.Empty,
                string.Empty,
                TimedOut: true,
                LaunchError: $"命令执行超时（超过 {(int)timeout.TotalSeconds} 秒）");
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            return new GitCommandResult(false, -1, string.Empty, string.Empty, LaunchError: $"执行 git 异常：{ex.Message}");
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore errors if process already exited
        }
    }

    private static string FormatGitError(GitCommandResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.LaunchError))
        {
            return result.LaunchError;
        }

        if (result.Cancelled)
        {
            return "操作已取消";
        }

        if (result.TimedOut)
        {
            return "命令执行超时";
        }

        var detail = !string.IsNullOrWhiteSpace(result.StdErr)
            ? result.StdErr
            : result.StdOut;
        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"git 退出码 {result.ExitCode}";
        }

        var normalized = detail
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        var compact = string.Join(" | ", normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (compact.Length > 280)
        {
            compact = compact[..277] + "...";
        }

        return compact;
    }
}
