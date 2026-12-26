using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using MogDub.Core;
using MogDub.Models;

namespace MogDub.UI;

public sealed partial class MainWindow
{
    private void StartOnlineDownload(string canonicalName, bool isUpdate)
    {
        var started = this.onlineService.StartDownloadOrUpdate(
            canonicalName,
            result =>
            {
                this.PostNotice(
                    result.Message,
                    result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
            });

        if (started)
        {
            this.PostNotice(
                isUpdate
                    ? $"正在后台更新 {canonicalName} 在线词库..."
                    : $"正在后台下载 {canonicalName} 在线词库...",
                StatusNoticeLevel.Info);
        }
    }

    private void OpenRemoveConfirmModal(string canonicalName)
    {
        this.pendingRemovePlugin = canonicalName;
        this.focusRemoveConfirmWindow = true;
        this.positionRemoveConfirmWindow = true;
        this.removeConfirmAnchorPos = ImGui.GetMousePos();
        this.removeAlsoDeleteOfficialFile = this.repository.GetOfficialFilePath(canonicalName) != null;
        this.removeAlsoArchiveUserOverride = this.repository.GetUserOverrideFilePath(canonicalName) != null;
    }

    private void DrawRemoveConfirmModal(UiTheme theme)
    {
        if (string.IsNullOrWhiteSpace(this.pendingRemovePlugin))
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        if (this.positionRemoveConfirmWindow)
        {
            var viewport = ImGui.GetMainViewport();
            var margin = 16f * scale;
            var pos = new Vector2(
                Math.Clamp(this.removeConfirmAnchorPos.X + (12f * scale), viewport.WorkPos.X + margin, viewport.WorkPos.X + viewport.WorkSize.X - margin),
                Math.Clamp(this.removeConfirmAnchorPos.Y + (12f * scale), viewport.WorkPos.Y + margin, viewport.WorkPos.Y + viewport.WorkSize.Y - margin));
            ImGui.SetNextWindowPos(pos, ImGuiCond.Always, new Vector2(0.5f, 0.2f));
            this.positionRemoveConfirmWindow = false;
        }

        if (this.focusRemoveConfirmWindow)
        {
            ImGui.SetNextWindowFocus();
            this.focusRemoveConfirmWindow = false;
        }

        var open = true;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        var windowVisible = ImGui.Begin(
            "确认移除插件###ConfirmRemovePluginWindow",
            ref open,
            ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoDocking |
            ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleVar();

        if (windowVisible)
        {
            var target = this.pendingRemovePlugin;
            var hasOfficialFile = this.repository.GetOfficialFilePath(target) != null;
            var hasUserOverride = this.repository.GetUserOverrideFilePath(target) != null;

            ImGui.TextColored(theme.TextPrimary, $"确定将 \"{target}\" 从管理列表中移除吗？");
            if (hasOfficialFile)
            {
                ImGui.Spacing();
                UiControls.DrawStyledCheckbox("同时删除已下载的在线词库文件###RemoveAlsoDeleteOfficial", ref this.removeAlsoDeleteOfficialFile, theme);
            }

            if (hasUserOverride)
            {
                ImGui.Spacing();
                UiControls.DrawStyledCheckbox("同时将本地覆盖词库归档至 _backup###RemoveAlsoArchiveUserOverride", ref this.removeAlsoArchiveUserOverride, theme);
            }

            var willDeleteOfficial = hasOfficialFile && this.removeAlsoDeleteOfficialFile;
            var willKeepOfficial = hasOfficialFile && !this.removeAlsoDeleteOfficialFile;
            var willArchiveUserOverride = hasUserOverride && this.removeAlsoArchiveUserOverride;
            var willKeepUserOverride = hasUserOverride && !this.removeAlsoArchiveUserOverride;

            var removeHintText = willArchiveUserOverride
                ? willKeepOfficial
                    ? "本地覆盖文件将备份至 Translations/_backup，不会永久丢失；但未删除在线词库，卡片仍会显示。"
                    : "本地覆盖文件将备份至 Translations/_backup，不会永久丢失；移除后卡片将不再显示。"
                : willKeepUserOverride && willKeepOfficial
                    ? "本地覆盖文件（Translations）与在线词库文件均会被保留，卡片仍会继续显示。"
                    : willKeepUserOverride
                        ? "未勾选归档时，Translations 目录中的本地覆盖文件会被保留，卡片仍会继续显示。"
                        : willKeepOfficial
                            ? "未勾选删除在线词库时，OfficialTranslations 目录中的文件会被保留，卡片仍会继续显示。"
                            : willDeleteOfficial
                                ? "移除后将删除已下载的在线词库文件，卡片将不再显示。"
                                : "移除后该插件将从管理列表中移除，卡片将不再显示。";

            ImGui.Spacing();
            ImGui.TextColored(theme.TextSecondary, removeHintText);
            ImGui.Spacing();

            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
            ImGui.PushStyleColor(ImGuiCol.Button, theme.DangerSolidBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.DangerSolidHover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.DangerSolidActive);
            ImGui.PushStyleColor(ImGuiCol.Text, theme.DangerSolidText);
            var confirmClicked = ImGui.Button("确认移除###ConfirmRemoveBtn", new Vector2(110f * scale, 0f));
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar(2);

            if (confirmClicked)
            {
                this.configuration.ManagedPlugins.Remove(target);
                if (string.Equals(this.expandedPluginName, target, StringComparison.OrdinalIgnoreCase))
                {
                    this.expandedPluginName = null;
                }

                this.configuration.SetAutoUpdateEnabled(target, false);
                if (this.configuration.RecordingEnabled &&
                    string.Equals(this.configuration.RecordingTargetPlugin, target, StringComparison.OrdinalIgnoreCase))
                {
                    this.configuration.RecordingEnabled = false;
                    this.configuration.RecordingTargetPlugin = null;
                }

                this.recorder.SetLiteralPoolFilter(target, null);

                this.onlineService.ClearPluginError(target);

                var needsSync = false;
                var completedActions = new List<string>(2);
                var failedActions = new List<string>(2);

                if (willDeleteOfficial)
                {
                    if (this.repository.DeleteOfficialTranslation(target, out var deleteError))
                    {
                        needsSync = true;
                        completedActions.Add("已删除在线词库");
                    }
                    else
                    {
                        failedActions.Add(string.IsNullOrWhiteSpace(deleteError)
                            ? "删除在线词库失败"
                            : $"删除在线词库失败：{deleteError}");
                    }
                }

                if (willArchiveUserOverride)
                {
                    var archiveResult = this.repository.ArchiveUserOverride(target);
                    if (archiveResult.Success)
                    {
                        needsSync = true;
                        var backupFileName = !string.IsNullOrWhiteSpace(archiveResult.BackupPath)
                            ? Path.GetFileName(archiveResult.BackupPath)
                            : null;
                        completedActions.Add(backupFileName != null
                            ? $"本地覆盖已归档至 _backup/{backupFileName}"
                            : "本地覆盖已归档至 _backup");
                    }
                    else
                    {
                        failedActions.Add(archiveResult.Message);
                    }
                }

                if (needsSync)
                {
                    this.contextTracker.SyncPlugins();
                    this.repository.SyncActivePlugins(this.contextTracker.GetDiscoveredPlugins());
                }

                if (completedActions.Count > 0 && failedActions.Count == 0)
                {
                    this.PostNotice($"已移除 {target}（{string.Join("，", completedActions)}）。", StatusNoticeLevel.Success);
                }
                else if (completedActions.Count > 0 && failedActions.Count > 0)
                {
                    this.PostNotice($"已移出 {target}（{string.Join("，", completedActions)}），但部分操作失败：{string.Join("；", failedActions)}", StatusNoticeLevel.Error);
                }
                else if (failedActions.Count > 0)
                {
                    this.PostNotice($"已移出 {target}，但{string.Join("；", failedActions)}", StatusNoticeLevel.Error);
                }
                else if (hasOfficialFile || hasUserOverride)
                {
                    this.PostNotice($"已将 {target} 移出管理列表（磁盘文件已保留）。", StatusNoticeLevel.Info);
                }
                else
                {
                    this.PostNotice($"已将 {target} 移出管理列表。", StatusNoticeLevel.Success);
                }

                this.configuration.Save();
                this.pendingRemovePlugin = null;
                open = false;
            }

            ImGui.SameLine();
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
            ImGui.PushStyleColor(ImGuiCol.Button, theme.ControlSurfaceBg);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ControlSurfaceHover);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ControlSurfaceActive);
            ImGui.PushStyleColor(ImGuiCol.Border, theme.ControlBorder);
            ImGui.PushStyleColor(ImGuiCol.Text, theme.TextPrimary);
            var cancelClicked = ImGui.Button("取消###CancelRemoveBtn", new Vector2(90f * scale, 0f));
            ImGui.PopStyleColor(5);
            ImGui.PopStyleVar(2);

            if (cancelClicked || (ImGui.IsWindowFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape)))
            {
                this.pendingRemovePlugin = null;
                open = false;
            }
        }

        ImGui.End();

        if (!open)
        {
            this.pendingRemovePlugin = null;
        }
    }

    private void ExportUntranslatedToDesktopAndSelect(string internalName, string pluginVersion)
    {
        try
        {
            var captured = this.recorder.GetCapturedEntries(internalName);
            var capturedPatterns = this.recorder.GetCapturedPatterns(internalName);
            var outputPath = this.repository.ExportUntranslatedToDesktop(
                internalName,
                pluginVersion,
                captured,
                out var exportedCount,
                capturedPatterns);

            if (exportedCount == 0 || string.IsNullOrWhiteSpace(outputPath))
            {
                this.PostNotice($"{internalName} 当前没有未翻译词条，未生成文件。", StatusNoticeLevel.Warning);
                return;
            }

            this.PostNotice($"已导出 {exportedCount} 条未翻译词条到桌面：{Path.GetFileName(outputPath)}", StatusNoticeLevel.Success);
            SelectFileInExplorerOrOpenDesktop(outputPath);
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 导出 {internalName} 未翻译词条失败: {ex.Message}");
            this.PostNotice($"导出未翻译词条失败：{ex.Message}", StatusNoticeLevel.Error);
        }
    }

    private void ExportReleaseAndOpenFolder(string internalName, string pluginVersion)
    {
        try
        {
            var result = this.repository.ExportForRelease(internalName, pluginVersion, includeUntranslated: false);
            this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
            if (result.Success)
            {
                OpenFolderInExplorer(this.repository.ReleaseExportDirectory);
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 发版导出 {internalName} 失败: {ex.Message}");
            this.PostNotice($"发版导出失败：{ex.Message}", StatusNoticeLevel.Error);
        }
    }

    private void StartPublishTranslationToRepo(string internalName, string pluginVersion)
    {
        if (Interlocked.CompareExchange(ref this.isPublishingTranslation, 1, 0) != 0)
        {
            return;
        }

        this.PostNotice($"正在发布 {internalName} 词库到仓库 translations 分支...", StatusNoticeLevel.Info);

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await MaintainerGitPublisher
                    .PublishPluginTranslationAsync(this.repository, internalName, pluginVersion)
                    .ConfigureAwait(false);

                this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
                if (result.Success)
                {
                    this.log.Information($"[MogDub] {result.Message}");
                }
                else
                {
                    this.log.Warning($"[MogDub] 发布词库 {internalName} 失败: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 发布词库 {internalName} 异常: {ex.Message}");
                this.PostNotice($"发布词库异常：{ex.Message}", StatusNoticeLevel.Error);
            }
            finally
            {
                Volatile.Write(ref this.isPublishingTranslation, 0);
            }
        });
    }

    private void StartCaptureForPlugin(string internalName, bool fullCapture)
    {
        if (fullCapture)
        {
            this.recorder.SetLiteralPoolFilter(internalName, null);
            this.configuration.RecordingEnabled = true;
            this.configuration.RecordingTargetPlugin = internalName;
            this.configuration.Save();
            this.namePlateTranslator.RequestRedraw();
            this.PostNotice($"已开始全量捕获 {internalName}（录制界面上所有未译文本）。", StatusNoticeLevel.Warning);
            return;
        }

        this.PostNotice($"正在加载 {internalName} 的程序集字面量池以启动过滤捕获...", StatusNoticeLevel.Info);

        _ = Task.Run(() =>
        {
            try
            {
                IReadOnlySet<string>? literalPool = null;
                if (this.contextTracker.TryGetPluginAssemblyPath(internalName, out var dllPath) &&
                    !string.IsNullOrWhiteSpace(dllPath))
                {
                    literalPool = StaticIlScanner.CollectPluginLiteralPool(internalName, dllPath, msg => this.log.Warning(msg));
                }

                if (literalPool is { Count: > 0 })
                {
                    this.recorder.SetLiteralPoolFilter(internalName, literalPool);
                    this.configuration.RecordingEnabled = true;
                    this.configuration.RecordingTargetPlugin = internalName;
                    this.configuration.Save();
                    this.namePlateTranslator.RequestRedraw();
                    this.PostNotice(
                        $"已开始过滤捕获 {internalName}（仅录制程序集字面量池中的 {literalPool.Count} 条内置文本，自动过滤外部数据）。",
                        StatusNoticeLevel.Success);
                }
                else
                {
                    this.recorder.SetLiteralPoolFilter(internalName, null);
                    this.configuration.RecordingEnabled = true;
                    this.configuration.RecordingTargetPlugin = internalName;
                    this.configuration.Save();
                    this.namePlateTranslator.RequestRedraw();
                    this.PostNotice(
                        $"未能读取 {internalName} 的程序集字面量池，已自动降级为全量捕获。",
                        StatusNoticeLevel.Warning);
                }
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 启动过滤捕获 {internalName} 异常: {ex.Message}");
                this.recorder.SetLiteralPoolFilter(internalName, null);
                this.configuration.RecordingEnabled = true;
                this.configuration.RecordingTargetPlugin = internalName;
                this.configuration.Save();
                this.namePlateTranslator.RequestRedraw();
                this.PostNotice($"加载字面量池异常，已降级为全量捕获 {internalName}。", StatusNoticeLevel.Warning);
            }
        });
    }

    private void StopCaptureForPlugin(string internalName, string effectiveVersion)
    {
        this.configuration.RecordingEnabled = false;
        this.configuration.RecordingTargetPlugin = null;
        this.recorder.SetLiteralPoolFilter(internalName, null);
        this.FlushObservedCaptureForPlugin(internalName, effectiveVersion);
        this.configuration.Save();
        this.PostNotice($"已停止捕获 {internalName}。", StatusNoticeLevel.Info);
    }

    private void StartStaticScanForPlugin(string internalName, string effectiveVersion)
    {
        if (!this.activeStaticScans.TryAdd(internalName, 0))
        {
            return;
        }

        this.PostNotice($"正在静态扫描 {internalName} 的插件程序集...", StatusNoticeLevel.Info);

        _ = Task.Run(() =>
        {
            try
            {
                if (!this.contextTracker.TryGetPluginAssemblyPath(internalName, out var dllPath) ||
                    string.IsNullOrWhiteSpace(dllPath))
                {
                    this.PostNotice($"静态扫描失败：未能定位 {internalName} 的已加载 DLL（请确认目标插件已启用加载）。", StatusNoticeLevel.Error);
                    return;
                }

                var scanResult = StaticIlScanner.ScanPlugin(internalName, dllPath, msg => this.log.Warning(msg));
                if (!scanResult.Success)
                {
                    this.PostNotice(scanResult.Message, StatusNoticeLevel.Error);
                    return;
                }

                var mergedEntries = scanResult.Entries;
                var commandHelpMessages = this.commandService.GetCommandHelpMessagesForScan(internalName);
                if (commandHelpMessages.Count > 0)
                {
                    var combined = new Dictionary<string, string>(scanResult.Entries, StringComparer.Ordinal);
                    for (var i = 0; i < commandHelpMessages.Count; i++)
                    {
                        var helpMessage = commandHelpMessages[i];
                        if (!string.IsNullOrWhiteSpace(helpMessage) && !combined.ContainsKey(helpMessage))
                        {
                            combined[helpMessage] = "CommandHelp";
                        }
                    }

                    mergedEntries = combined;
                }

                var mergeResult = this.repository.MergeStaticScanToUserOverride(
                    internalName,
                    effectiveVersion,
                    mergedEntries,
                    scanResult.Patterns);

                if (mergeResult.Success)
                {
                    this.contextTracker.SyncPlugins();
                    this.log.Information(
                        $"[MogDub] 静态扫描 {internalName} 完成: Assemblies={scanResult.ScannedAssemblyCount}, " +
                        $"Methods={scanResult.ScannedMethodCount}, FoundEntries={mergedEntries.Count}, " +
                        $"FoundPatterns={scanResult.Patterns.Count}, AddedEntries={mergeResult.AddedEntries}, " +
                        $"AddedPatterns={mergeResult.AddedPatterns}");
                }

                this.PostNotice(mergeResult.Message, mergeResult.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 静态扫描 {internalName} 异常: {ex.Message}");
                this.PostNotice($"静态扫描异常：{ex.Message}", StatusNoticeLevel.Error);
            }
            finally
            {
                this.activeStaticScans.TryRemove(internalName, out _);
            }
        });
    }

    private void StartImportJsonForPlugin(string internalName)
    {
        if (Interlocked.CompareExchange(ref this.importDialogActive, 1, 0) != 0)
        {
            return;
        }

        this.PostNotice($"正在为 {internalName} 打开文件选择框...", StatusNoticeLevel.Info);

        _ = Task.Run(async () =>
        {
            try
            {
                var initialDir = TranslationRepository.GetDefaultExportDirectory();
                var selectedPath = await NativeFileDialog
                    .PickJsonFileAsync($"选择 {internalName} 的翻译 JSON 文件", initialDir)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(selectedPath))
                {
                    this.PostNotice($"已取消 {internalName} 的 JSON 导入。", StatusNoticeLevel.Warning);
                    return;
                }

                var result = this.repository.ImportAndMergeJson(internalName, selectedPath);
                if (result.Success)
                {
                    if (result.ImportedTranslatedKeys is { Count: > 0 })
                    {
                        this.recorder.RemoveEntries(internalName, result.ImportedTranslatedKeys);
                    }

                    this.contextTracker.SyncPlugins();
                }

                this.PostNotice(result.Message, result.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 导入 {internalName} JSON 失败: {ex.Message}");
                this.PostNotice($"导入异常：{ex.Message}", StatusNoticeLevel.Error);
            }
            finally
            {
                Volatile.Write(ref this.importDialogActive, 0);
            }
        });
    }

    private string AppendTopLevelCommandsTooltip(string tooltip, string internalName)
    {
        var commands = this.commandService.GetPluginCommands(internalName);
        if (commands.Count == 0)
        {
            return tooltip;
        }

        var uniqueCommands = new List<string>(commands.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i].Command;
            if (!string.IsNullOrWhiteSpace(cmd) && seen.Add(cmd))
            {
                uniqueCommands.Add(cmd);
            }
        }

        if (uniqueCommands.Count == 0)
        {
            return tooltip;
        }

        return $"{tooltip}\n指令: {string.Join(", ", uniqueCommands)}";
    }

    private static void SelectFileInExplorerOrOpenDesktop(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true,
                });
                return;
            }
        }
        catch
        {
            // Fall back to opening the desktop directory
        }

        OpenFolderInExplorer(Path.GetDirectoryName(filePath) ?? TranslationRepository.GetDefaultExportDirectory());
    }

    private static void OpenFolderInExplorer(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = directoryPath,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Ignore shell open failure
        }
    }

    private static string FormatPriorityModeLabel(TranslationPriorityMode mode)
        => mode switch
        {
            TranslationPriorityMode.LocalFirst => "本地优先",
            TranslationPriorityMode.BundledOnly => "仅用在线",
            _ => "在线优先",
        };

    private static string FormatSourceLabel(TranslationSource source)
        => source switch
        {
            TranslationSource.Bundled => "在线",
            TranslationSource.UserOverride => "本地",
            TranslationSource.Merged => "双源",
            _ => "未加载",
        };

    private static string FormatRemoteVersion(string? version)
        => string.IsNullOrWhiteSpace(version) ? "未记录" : FormatVersionDisplay(version);

    private static string FormatDownloadButtonLabel(OnlineDownloadProgress? progress, bool isUpdate)
    {
        var baseVerb = isUpdate ? "更新中" : "下载中";
        if (progress is null)
        {
            return $"{baseVerb}...";
        }

        return progress.Phase switch
        {
            OnlineDownloadPhase.Downloading when progress.Fraction is { } frac =>
                $"{baseVerb} {(int)Math.Round(frac * 100d)}%",
            OnlineDownloadPhase.Verifying => "校验中...",
            OnlineDownloadPhase.Applying => "应用中...",
            _ => $"{baseVerb}...",
        };
    }

    private static string FormatDownloadStatusLine(OnlineDownloadProgress progress)
    {
        var phaseElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.PhaseStartedUtc).TotalSeconds);
        var sourceStep = progress.SourceCount > 1
            ? $" ({progress.SourceIndex}/{progress.SourceCount})"
            : string.Empty;

        return progress.Phase switch
        {
            OnlineDownloadPhase.Connecting when !string.IsNullOrWhiteSpace(progress.PreviousSourceError) =>
                $"切 {progress.SourceLabel}{sourceStep} · {phaseElapsedSec}s",
            OnlineDownloadPhase.Connecting when progress.SourceIndex > 0 =>
                $"连接{progress.SourceLabel}{sourceStep} · {phaseElapsedSec}s",
            OnlineDownloadPhase.Connecting =>
                $"准备下载 · {phaseElapsedSec}s",
            OnlineDownloadPhase.Downloading when progress.TotalBytes > 0 =>
                $"{progress.SourceLabel} · {FormatByteSize(progress.BytesReceived)} / {FormatByteSize(progress.TotalBytes)}",
            OnlineDownloadPhase.Downloading =>
                $"{progress.SourceLabel} · {FormatByteSize(progress.BytesReceived)} ({phaseElapsedSec}s)",
            OnlineDownloadPhase.Verifying =>
                "校验完整性...",
            OnlineDownloadPhase.Applying =>
                "正在应用词库...",
            _ => "正在处理词库...",
        };
    }

    private static string BuildDownloadProgressTooltip(
        OnlineDownloadProgress progress,
        OnlineTranslationPackInfo? remotePack)
    {
        var phaseName = progress.Phase switch
        {
            OnlineDownloadPhase.Connecting => "连接服务器",
            OnlineDownloadPhase.Downloading => "传输数据",
            OnlineDownloadPhase.Verifying => "校验完整性与 JSON 格式",
            OnlineDownloadPhase.Applying => "写入并重载词库",
            _ => "处理中",
        };

        var totalElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.StartedUtc).TotalSeconds);
        var phaseElapsedSec = Math.Max(0, (int)(DateTime.UtcNow - progress.PhaseStartedUtc).TotalSeconds);
        var sourceLine = progress.SourceCount > 1
            ? $"{progress.SourceLabel}（第 {progress.SourceIndex}/{progress.SourceCount} 线路）"
            : progress.SourceLabel;

        var lines = new List<string>
        {
            $"当前阶段：{phaseName}（当前阶段 {phaseElapsedSec}s / 总耗时 {totalElapsedSec}s）",
            $"当前线路：{sourceLine}",
        };

        if (progress.TotalBytes > 0)
        {
            var pct = (int)Math.Round((progress.Fraction ?? 0d) * 100d);
            lines.Add($"传输进度：{FormatByteSize(progress.BytesReceived)} / {FormatByteSize(progress.TotalBytes)} ({pct}%)");
        }
        else if (progress.BytesReceived > 0)
        {
            lines.Add($"已接收：{FormatByteSize(progress.BytesReceived)}");
        }
        else if (remotePack is { SizeBytes: > 0 })
        {
            lines.Add($"预计大小：{FormatByteSize(remotePack.SizeBytes)}");
        }

        if (!string.IsNullOrWhiteSpace(progress.PreviousSourceError))
        {
            lines.Add($"回退原因：{progress.PreviousSourceError}");
        }

        if (progress.Phase == OnlineDownloadPhase.Connecting && progress.SourceCount > 1 && progress.SourceIndex < progress.SourceCount)
        {
            lines.Add("若当前线路超时（15s），将自动切换下一备用线路。");
        }

        return string.Join('\n', lines);
    }

    private static string FormatByteSize(long sizeBytes)
    {
        if (sizeBytes < 1024)
        {
            return $"{sizeBytes} B";
        }

        if (sizeBytes < 1024 * 1024)
        {
            return $"{sizeBytes / 1024.0:F1} KiB";
        }

        return $"{sizeBytes / (1024.0 * 1024.0):F2} MiB";
    }

    private static string FormatUtcToLocalDisplay(string? isoUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc))
        {
            return "未知";
        }

        return DateTimeOffset.TryParse(isoUtc, out var dto)
            ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : isoUtc;
    }

    private static string FormatVersionDisplay(string version)
    {
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : $"v{trimmed}";
    }

    private static bool AreVersionsEquivalent(string versionA, string versionB)
    {
        var a = versionA.Trim().TrimStart('v', 'V');
        var b = versionB.Trim().TrimStart('v', 'V');

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Version.TryParse(a, out var parsedA) && Version.TryParse(b, out var parsedB))
        {
            return parsedA.Major == parsedB.Major &&
                   parsedA.Minor == parsedB.Minor &&
                   Math.Max(0, parsedA.Build) == Math.Max(0, parsedB.Build) &&
                   Math.Max(0, parsedA.Revision) == Math.Max(0, parsedB.Revision);
        }

        return false;
    }

    private static string BuildSourceBadgeTooltip(PluginTranslationInfo? info, OnlinePluginState onlineState)
    {
        if (info is null)
        {
            return onlineState.HasOnlinePack
                ? "尚未下载在线词库，点击右侧下载图标或展开卡片下载"
                : "尚未加载词库文件";
        }

        if (info.PriorityMode == TranslationPriorityMode.BundledOnly && info.BundledPath != null)
        {
            return "词库来源：仅用在线（仅加载在线词库，当前忽略本地覆盖文件）";
        }

        return info.Source switch
        {
            TranslationSource.Bundled => "词库来源：在线词库（OfficialTranslations）",
            TranslationSource.UserOverride => "词库来源：本地覆盖词库（Translations）",
            TranslationSource.Merged => info.PriorityMode == TranslationPriorityMode.LocalFirst
                ? "词库来源：双源合并（本地优先，在线词库补充缺失词条）"
                : "词库来源：双源合并（在线优先，本地覆盖补充缺失词条）",
            _ => "尚未加载词库文件",
        };
    }

    private void FlushObservedCaptureForPlugin(string internalName, string pluginVersion)
    {
        try
        {
            var observedTexts = this.recorder.GetObservedTexts(internalName);
            var observedSamples = this.recorder.GetObservedPatternSamples(internalName);
            if (observedTexts.Count > 0 || observedSamples.Count > 0)
            {
                this.repository.MergeObservedCaptureCache(
                    internalName,
                    pluginVersion,
                    observedTexts,
                    observedSamples);
            }
        }
        catch (Exception ex)
        {
            this.log.Warning($"[MogDub] 保存 {internalName} 捕获打卡记录失败: {ex.Message}");
        }
    }

    private void StartStaleAuditForPlugin(string internalName, string effectiveVersion, Vector2 anchorPos)
    {
        if (!this.activeStaleAudits.TryAdd(internalName, 0))
        {
            return;
        }

        this.PostNotice($"正在扫描 {internalName} 的过期词条（静态分析 + 字符串池 + 捕获打卡）...", StatusNoticeLevel.Info);

        _ = Task.Run(() =>
        {
            try
            {
                if (!this.contextTracker.TryGetPluginAssemblyPath(internalName, out var dllPath) ||
                    string.IsNullOrWhiteSpace(dllPath))
                {
                    this.PostNotice($"过期词条扫描失败：未能定位 {internalName} 的已加载 DLL（请确认目标插件已启用加载）。", StatusNoticeLevel.Error);
                    return;
                }

                var scanResult = StaticIlScanner.ScanPlugin(
                    internalName,
                    dllPath,
                    msg => this.log.Warning(msg),
                    collectLiteralPool: true);

                if (!scanResult.Success)
                {
                    this.PostNotice(scanResult.Message, StatusNoticeLevel.Error);
                    return;
                }

                var commandHelpMessages = this.commandService.GetCommandHelpMessagesForScan(internalName);
                var liveObservedTexts = this.recorder.GetObservedTexts(internalName);
                var liveObservedSamples = this.recorder.GetObservedPatternSamples(internalName);

                var report = this.repository.AuditStaleEntries(
                    internalName,
                    effectiveVersion,
                    scanResult,
                    commandHelpMessages,
                    liveObservedTexts,
                    liveObservedSamples);

                if (!report.Success)
                {
                    this.PostNotice(report.Message, StatusNoticeLevel.Error);
                    return;
                }

                this.stalePruneAnchorPos = anchorPos;
                this.stalePruneUserOverride = report.HasAnyUserStale;
                this.stalePruneOfficial = report.HasAnyOfficialStale && this.configuration.IsAuthorMode;
                this.stalePruneIncludePatterns = true;
                this.positionStalePruneWindow = true;
                this.focusStalePruneWindow = true;
                Volatile.Write(ref this.pendingStaleAuditReport, report);

                this.PostNotice(report.Message, report.HasAnyStale ? StatusNoticeLevel.Info : StatusNoticeLevel.Success);
            }
            catch (Exception ex)
            {
                this.log.Warning($"[MogDub] 过期词条扫描 {internalName} 异常: {ex.Message}");
                this.PostNotice($"过期词条扫描异常：{ex.Message}", StatusNoticeLevel.Error);
            }
            finally
            {
                this.activeStaleAudits.TryRemove(internalName, out _);
            }
        });
    }

    private void DrawStalePruneModal(UiTheme theme)
    {
        var report = Volatile.Read(ref this.pendingStaleAuditReport);
        if (report is null)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var modalWidth = 490f * scale;
        ImGui.SetNextWindowSizeConstraints(new Vector2(modalWidth, 0f), new Vector2(modalWidth, 620f * scale));

        if (this.positionStalePruneWindow)
        {
            var viewport = ImGui.GetMainViewport();
            var margin = 16f * scale;
            var pos = new Vector2(
                Math.Clamp(this.stalePruneAnchorPos.X, viewport.WorkPos.X + margin, viewport.WorkPos.X + viewport.WorkSize.X - margin),
                Math.Clamp(this.stalePruneAnchorPos.Y, viewport.WorkPos.Y + margin, viewport.WorkPos.Y + viewport.WorkSize.Y - margin));
            ImGui.SetNextWindowPos(pos, ImGuiCond.Always, new Vector2(0.5f, 0.25f));
            this.positionStalePruneWindow = false;
        }

        if (this.focusStalePruneWindow)
        {
            ImGui.SetNextWindowFocus();
            this.focusStalePruneWindow = false;
        }

        var open = true;
        var versionLabel = string.IsNullOrWhiteSpace(report.PluginVersion) ? string.Empty : $" v{report.PluginVersion}";
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
        var windowVisible = ImGui.Begin(
            $"过期词条扫描与归档 - {report.InternalName}{versionLabel}###StalePruneModalWindow",
            ref open,
            ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoDocking |
            ImGuiWindowFlags.NoSavedSettings);
        ImGui.PopStyleVar();

        if (windowVisible)
        {
            ImGui.TextColored(
                theme.TextPrimary,
                report.KeptByPinnedCount > 0
                    ? $"保活统计：静态扫描 {report.KeptByStaticScanCount} 条 / 字符串池 {report.KeptByLiteralPoolCount} 条 / 捕获打卡 {report.KeptByCaptureCount} 条 / 手动锁定 {report.KeptByPinnedCount} 条 / 动态规则 {report.KeptPatternsCount} 条"
                    : $"保活统计：静态扫描 {report.KeptByStaticScanCount} 条 / 字符串池 {report.KeptByLiteralPoolCount} 条 / 捕获打卡 {report.KeptByCaptureCount} 条 / 动态规则 {report.KeptPatternsCount} 条");

            ImGui.TextColored(
                theme.TextSecondary,
                $"扫描程序集 {report.ScannedAssemblyCount} 个、方法 {report.ScannedMethodCount} 个、字面量池 {report.LiteralPoolCount} 条、本版本捕获打卡 {report.CaptureObservedCount} 条。");

            if (report.CaptureObservedCount == 0 && report.HasAnyStale)
            {
                ImGui.Spacing();
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + modalWidth - (24f * scale));
                ImGui.TextColored(
                    theme.WarningText,
                    "提示：当前版本暂无捕获模式打卡记录。如需更稳妥地保留运行时动态拼接词条，可先开启捕获模式浏览插件各页面后再扫描。");
                ImGui.PopTextWrapPos();
            }

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            if (!report.HasAnyStale)
            {
                ImGui.TextColored(theme.AccentText, "当前词典与新版 DLL 完全对齐，未发现需要归档的过期词条。");
                ImGui.Spacing();
                if (UiControls.DrawCompactActionButton("关闭###CloseStalePruneNoOp", theme))
                {
                    Volatile.Write(ref this.pendingStaleAuditReport, null);
                }
            }
            else
            {
                if (report.HasAnyUserStale)
                {
                    UiControls.DrawStyledCheckbox(
                        $"清理本地覆盖词典 (Translations)：{report.StaleUserEntryKeys.Count} 条词条（{report.StaleUserTranslatedEntryCount} 已译）、{report.StaleUserPatternKeys.Count} 条规则###StalePruneUserCheck",
                        ref this.stalePruneUserOverride,
                        theme);
                }
                else
                {
                    ImGui.TextColored(theme.TextSecondary, "本地覆盖词典 (Translations)：无过期词条");
                }

                if (report.HasAnyOfficialStale)
                {
                    ImGui.Spacing();
                    UiControls.DrawStyledCheckbox(
                        $"同时清理在线词库副本 (OfficialTranslations)：{report.StaleOfficialEntryKeys.Count} 条词条（{report.StaleOfficialTranslatedEntryCount} 已译）、{report.StaleOfficialPatternKeys.Count} 条规则###StalePruneOfficialCheck",
                        ref this.stalePruneOfficial,
                        theme);
                    UiControls.SetItemTooltip("维护者发版瘦身用：清理后再导出发版 JSON 或发布到仓库即可去除历史废弃词条；普通用户建议取消勾选。");
                }

                var hasAnyStalePatterns = report.StaleUserPatternKeys.Count > 0 || report.StaleOfficialPatternKeys.Count > 0;
                if (hasAnyStalePatterns)
                {
                    ImGui.Spacing();
                    UiControls.DrawStyledCheckbox(
                        "同时归档未命中的动态规则 (patterns)###StalePrunePatternsCheck",
                        ref this.stalePruneIncludePatterns,
                        theme);
                }

                if (report.PreviewItems.Count > 0)
                {
                    ImGui.Spacing();
                    ImGui.TextColored(theme.TextSecondary, $"待归档词条抽样预览（前 {report.PreviewItems.Count} 条，优先展示已译词条）：");

                    var childHeight = Math.Min(210f * scale, (report.PreviewItems.Count * 22f * scale) + (16f * scale));
                    if (ImGui.BeginChild("###StalePreviewList", new Vector2(-1f, childHeight), true))
                    {
                        for (var i = 0; i < report.PreviewItems.Count; i++)
                        {
                            var item = report.PreviewItems[i];
                            var tag = item.IsPattern ? "[规则]" : "[词条]";
                            var sourceTag = item.FromUserOverride && item.FromOfficial
                                ? "[双端]"
                                : item.FromOfficial
                                    ? "[在线]"
                                    : "[本地]";
                            var keyDisplay = FormatSingleLinePreview(item.Key);
                            ImGui.TextColored(theme.TextPrimary, $"{tag}{sourceTag} {keyDisplay}");
                            if (!string.IsNullOrWhiteSpace(item.Translation))
                            {
                                ImGui.TextColored(theme.TextSecondary, $"    → {FormatSingleLinePreview(item.Translation)}");
                            }
                        }
                    }

                    ImGui.EndChild();
                }

                ImGui.Spacing();
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + modalWidth - (24f * scale));
                ImGui.TextColored(
                    theme.TextSecondary,
                    $"归档前将自动备份至 Translations/_backup，移出的词条会保存在 Translations/_archive/{report.InternalName}.stale.json；日后再次扫描到相同词条会自动恢复译文。");
                ImGui.PopTextWrapPos();
                ImGui.Spacing();

                var canConfirm = (report.HasAnyUserStale && this.stalePruneUserOverride) ||
                                 (report.HasAnyOfficialStale && this.stalePruneOfficial);

                ImGui.BeginDisabled(!canConfirm);
                var confirmClicked = UiControls.DrawCompactActionButton("确认归档清理###ConfirmStalePruneBtn", theme, accent: true);
                ImGui.EndDisabled();

                if (confirmClicked)
                {
                    var pruneResult = this.repository.ApplyStalePrune(
                        report,
                        pruneUserOverride: report.HasAnyUserStale && this.stalePruneUserOverride,
                        pruneOfficial: report.HasAnyOfficialStale && this.stalePruneOfficial,
                        includePatterns: this.stalePruneIncludePatterns);

                    if (pruneResult.Success)
                    {
                        this.contextTracker.SyncPlugins();
                        this.cachedBackupCounts[report.InternalName] = this.repository.GetUserOverrideBackupCount(report.InternalName);
                    }

                    this.PostNotice(pruneResult.Message, pruneResult.Success ? StatusNoticeLevel.Success : StatusNoticeLevel.Error);
                    Volatile.Write(ref this.pendingStaleAuditReport, null);
                }

                ImGui.SameLine(0f, 8f * scale);
                if (UiControls.DrawCompactActionButton("取消###CancelStalePruneBtn", theme))
                {
                    Volatile.Write(ref this.pendingStaleAuditReport, null);
                }
            }
        }

        ImGui.End();

        if (!open)
        {
            Volatile.Write(ref this.pendingStaleAuditReport, null);
        }
    }

    private static string FormatSingleLinePreview(string text, int maxLength = 72)
    {
        var singleLine = text.Replace("\r", string.Empty).Replace("\n", "\\n");
        return singleLine.Length > maxLength ? singleLine[..maxLength] + "..." : singleLine;
    }
}
