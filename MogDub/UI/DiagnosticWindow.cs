using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using MogDub.Core;

namespace MogDub.UI;

public sealed class DiagnosticWindow : Window, IDisposable
{
    private const long PluginSummaryRefreshIntervalMs = 500;
    private const long MetricsRefreshIntervalMs = 250;

    private sealed class HookRowCache
    {
        public long InterceptCallCount = -1;
        public long TranslationHitCount = -1;
        public long PassthroughCount = -1;
        public string InterceptText = "0";
        public string TranslationHitText = "0";
        public string PassthroughText = "0";
        public string? LastErrorMessage;
        public string ErrorText = string.Empty;
    }

    private readonly Configuration configuration;
    private readonly TranslationRepository repository;
    private readonly OnlineTranslationService onlineService;
    private readonly PluginContextTracker contextTracker;
    private readonly ImGuiHookManager hookManager;
    private readonly DtrBarTranslator dtrBarTranslator;
    private readonly ContextMenuTranslator contextMenuTranslator;
    private readonly NamePlateTranslator namePlateTranslator;

    private UiThemeScope activeThemeScope;
    private UiThemeStyle activeFrameStyle = UiThemeStyle.Dalamud;

    private long lastPluginSummaryRefreshTickMs;
    private int cachedLoadedPluginCount = -1;
    private int cachedEnabledTranslationCount = -1;
    private string cachedRecordingText = string.Empty;
    private string cachedPluginSummaryText = string.Empty;

    private string? cachedContextErrorMessage;
    private string cachedContextErrorText = string.Empty;

    private long lastMetricsRefreshTickMs;
    private long cachedTotalIntercept = -1;
    private long cachedTotalHits = -1;
    private long cachedTotalPassthrough = -1;
    private string cachedTotalInterceptText = "全局拦截调用：0";
    private string cachedTotalHitsText = "译文替换命中次数：0";
    private string cachedTotalPassthroughText = "未启用插件直通放行次数：0";
    private string cachedRateText = "近 1 秒替换速率：0 次/秒  (近 0.25 秒新增 +0，拦截速率 0 次/秒)";

    private long lastRateSampleTickMs;
    private long lastRateSampleHits;
    private long lastRateSampleIntercepts;
    private double hitsPerSecond;
    private double interceptsPerSecond;
    private long lastMetricsSampleHits;
    private long sampleHitDelta;
    private long lastFormattedHitsPerSecond = -1;
    private long lastFormattedInterceptsPerSecond = -1;
    private long lastFormattedSampleHitDelta = -1;

    private HookRowCache[] rowCaches = Array.Empty<HookRowCache>();

    public DiagnosticWindow(
        Configuration configuration,
        TranslationRepository repository,
        OnlineTranslationService onlineService,
        PluginContextTracker contextTracker,
        ImGuiHookManager hookManager,
        DtrBarTranslator dtrBarTranslator,
        ContextMenuTranslator contextMenuTranslator,
        NamePlateTranslator namePlateTranslator)
        : base("MogDub 莫古同传 - Hook 与诊断###MogDubDiagnosticWindow")
    {
        this.configuration = configuration;
        this.repository = repository;
        this.onlineService = onlineService;
        this.contextTracker = contextTracker;
        this.hookManager = hookManager;
        this.dtrBarTranslator = dtrBarTranslator;
        this.contextMenuTranslator = contextMenuTranslator;
        this.namePlateTranslator = namePlateTranslator;

        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 360),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        this.Size = new Vector2(840, 520);
        this.SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PreDraw()
    {
        this.activeFrameStyle = this.configuration.ThemeStyle.Normalize();
        this.activeThemeScope = UiThemeScope.Push(this.activeFrameStyle);
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        this.activeThemeScope.Pop();
    }

    public override void Draw()
    {
        var theme = UiTheme.Resolve(this.activeFrameStyle);
        var nowMs = Environment.TickCount64;
        var statuses = this.hookManager.GetHookStatuses();
        this.RefreshPluginSummaryIfNeeded(nowMs);
        this.RefreshMetricsIfNeeded(nowMs, statuses, force: false);

        // Line 1: Context tracker health + Reset counters button on the right
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("上下文追踪器状态：");
        ImGui.SameLine(0f, 4f);
        if (this.contextTracker.IsHealthy)
        {
            ImGui.TextColored(theme.AccentText, "正常");
        }
        else
        {
            var statusMessage = this.contextTracker.StatusMessage;
            if (!string.Equals(this.cachedContextErrorMessage, statusMessage, StringComparison.Ordinal))
            {
                this.cachedContextErrorMessage = statusMessage;
                this.cachedContextErrorText = $"熔断降级 ({statusMessage})";
            }

            ImGui.TextColored(theme.DangerText, this.cachedContextErrorText);
        }

        ImGui.SameLine(0f, 10f);
        ImGui.TextColored(theme.TextSecondary, "(已排除 MogDub 自身窗口)");

        const float resetBtnWidth = 86f;
        var resetTargetX = ImGui.GetWindowContentRegionMax().X - resetBtnWidth;
        if (resetTargetX > ImGui.GetCursorPosX() + 12f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(resetTargetX);
        }
        else
        {
            ImGui.SameLine(0f, 12f);
        }

        if (ImGui.Button("清零计数###ResetHookCounters", new Vector2(resetBtnWidth, 0f)))
        {
            this.hookManager.ResetCounters();
            this.dtrBarTranslator.ResetCounters();
            this.contextMenuTranslator.ResetCounters();
            this.namePlateTranslator.ResetCounters();
            this.ResetRateSampling(nowMs);
            this.RefreshMetricsIfNeeded(nowMs, statuses, force: true);
        }

        // Line 2: Clear plugin counts split (throttled)
        ImGui.TextUnformatted(this.cachedPluginSummaryText);

        // Line 3: Aggregate hook counters split + 1-second rolling rate (throttled)
        ImGui.TextUnformatted(this.cachedTotalInterceptText);
        ImGui.SameLine(0f, 16f);
        ImGui.TextColored(theme.AccentText, this.cachedTotalHitsText);
        ImGui.SameLine(0f, 16f);
        ImGui.TextColored(theme.TextSecondary, this.cachedTotalPassthroughText);

        var rateColor = this.hitsPerSecond > 0.01 ? theme.AccentText : theme.TextSecondary;
        ImGui.TextColored(rateColor, this.cachedRateText);

        // DTR native bar translation status & fine-grained global toggles
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("DTR 原生信息栏汉化：");
        ImGui.SameLine(0f, 4f);
        if (this.dtrBarTranslator.IsHealthy)
        {
            ImGui.TextColored(theme.AccentText, "正常");
        }
        else
        {
            ImGui.TextColored(theme.DangerText, $"熔断降级 ({this.dtrBarTranslator.StatusMessage})");
        }

        ImGui.SameLine(0f, 12f);
        ImGui.TextUnformatted(
            $"已检测条目：{this.dtrBarTranslator.DetectedEntryCount}  |  已汉化条目：{this.dtrBarTranslator.ActiveTranslatedEntryCount}  |  Tooltip 命中：{this.dtrBarTranslator.TooltipTranslationHitCount}  |  Text 命中：{this.dtrBarTranslator.TextTranslationHitCount}");

        var enableDtrTooltip = this.configuration.EnableDtrTooltipTranslation;
        if (ImGui.Checkbox("启用 DTR 悬浮提示汉化 (Tooltip)###EnableDtrTooltipTranslation", ref enableDtrTooltip))
        {
            this.configuration.EnableDtrTooltipTranslation = enableDtrTooltip;
            this.configuration.Save();
        }

        ImGui.SameLine(0f, 16f);
        var enableDtrText = this.configuration.EnableDtrTextTranslation;
        if (ImGui.Checkbox("启用 DTR 状态文本汉化 (Text)###EnableDtrTextTranslation", ref enableDtrText))
        {
            this.configuration.EnableDtrTextTranslation = enableDtrText;
            this.configuration.Save();
        }

        // ContextMenu native right-click menu translation status & global toggle
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("右键菜单汉化：");
        ImGui.SameLine(0f, 4f);
        if (this.contextMenuTranslator.IsHealthy)
        {
            ImGui.TextColored(theme.AccentText, "正常");
        }
        else
        {
            ImGui.TextColored(theme.DangerText, $"熔断降级 ({this.contextMenuTranslator.StatusMessage})");
        }

        ImGui.SameLine(0f, 12f);
        ImGui.TextUnformatted(
            $"已检测插件：{this.contextMenuTranslator.DetectedPluginCount}  |  常驻菜单项：{this.contextMenuTranslator.PersistentItemCount}  |  汉化命中：{this.contextMenuTranslator.TranslationHitCount}");

        var enableContextMenu = this.configuration.EnableContextMenuTranslation;
        if (ImGui.Checkbox("启用游戏原生右键菜单汉化 (ContextMenu)###EnableContextMenuTranslation", ref enableContextMenu))
        {
            this.configuration.EnableContextMenuTranslation = enableContextMenu;
            this.configuration.Save();
            this.contextMenuTranslator.Sync();
        }

        // NamePlate native nameplate translation status & global toggle
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("名牌汉化：");
        ImGui.SameLine(0f, 4f);
        if (this.namePlateTranslator.IsHealthy)
        {
            ImGui.TextColored(theme.AccentText, "正常");
        }
        else
        {
            ImGui.TextColored(theme.DangerText, $"熔断降级 ({this.namePlateTranslator.StatusMessage})");
        }

        ImGui.SameLine(0f, 12f);
        ImGui.TextUnformatted(
            $"已检测插件：{this.namePlateTranslator.DetectedPluginCount}  |  汉化命中：{this.namePlateTranslator.TranslationHitCount}");

        var enableNamePlate = this.configuration.EnableNamePlateTranslation;
        if (ImGui.Checkbox("启用游戏原生名牌汉化 (NamePlate)###EnableNamePlateTranslation", ref enableNamePlate))
        {
            this.configuration.EnableNamePlateTranslation = enableNamePlate;
            this.configuration.Save();
            this.namePlateTranslator.Sync();
            this.namePlateTranslator.RequestRedraw();
        }

        // Line 4: Official online translations directory + user override directory + online index status
        ImGui.Separator();
        ImGui.TextUnformatted("在线词库目录：");
        ImGui.SameLine(0f, 4f);
        ImGui.TextColored(theme.TextSecondary, this.repository.OfficialDirectory);

        ImGui.TextUnformatted("用户覆盖词库目录：");
        ImGui.SameLine(0f, 4f);
        ImGui.TextColored(theme.TextSecondary, this.repository.UserOverrideDirectory);

        var indexSnap = this.onlineService.GetIndexSnapshot();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("在线词库索引状态：");
        ImGui.SameLine(0f, 4f);

        var (indexStatusText, indexStatusColor) = FormatIndexStatus(indexSnap, theme);
        ImGui.TextColored(indexStatusColor, indexStatusText);

        if (indexSnap.LastRefreshedUtc.HasValue)
        {
            ImGui.SameLine(0f, 10f);
            ImGui.TextColored(
                theme.TextSecondary,
                $"上次刷新：{indexSnap.LastRefreshedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        }

        const float refreshBtnWidth = 96f;
        var refreshTargetX = ImGui.GetWindowContentRegionMax().X - refreshBtnWidth;
        if (refreshTargetX > ImGui.GetCursorPosX() + 12f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(refreshTargetX);
        }
        else
        {
            ImGui.SameLine(0f, 12f);
        }

        ImGui.BeginDisabled(indexSnap.IsRefreshing);
        if (ImGui.Button("刷新在线索引###DiagRefreshOnlineIndex", new Vector2(refreshBtnWidth, 0f)))
        {
            this.onlineService.StartRefreshManifest(runAutoUpdates: true, userInitiated: true);
        }

        ImGui.EndDisabled();

        if (!string.IsNullOrWhiteSpace(indexSnap.LastError))
        {
            ImGui.TextColored(theme.DangerText, $"最近索引错误：{indexSnap.LastError}");
        }

        ImGui.Separator();

        if (ImGui.BeginTable(
            "###HookDiagnosticsTable",
            7,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY,
            new Vector2(0, -1f)))
        {
            ImGui.TableSetupColumn("控件分组", ImGuiTableColumnFlags.WidthFixed, 125f);
            ImGui.TableSetupColumn("导出符号", ImGuiTableColumnFlags.WidthStretch, 0.32f);
            ImGui.TableSetupColumn("状态", ImGuiTableColumnFlags.WidthFixed, 105f);
            ImGui.TableSetupColumn("全局拦截调用", ImGuiTableColumnFlags.WidthFixed, 105f);
            ImGui.TableSetupColumn("实际译文替换", ImGuiTableColumnFlags.WidthFixed, 105f);
            ImGui.TableSetupColumn("直通放行", ImGuiTableColumnFlags.WidthFixed, 95f);
            ImGui.TableSetupColumn("启用", ImGuiTableColumnFlags.WidthFixed, 48f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < statuses.Count; i++)
            {
                var status = statuses[i];
                var rowCache = this.rowCaches[i];
                ImGui.TableNextRow();
                ImGui.PushID(status.ExportName);

                ImGui.TableSetColumnIndex(0);
                ImGui.TextUnformatted(status.GroupName);

                ImGui.TableSetColumnIndex(1);
                ImGui.TextUnformatted(status.ExportName);

                ImGui.TableSetColumnIndex(2);
                if (status.IsHealthy)
                {
                    if (status.IsEnabled)
                    {
                        ImGui.TextColored(theme.AccentText, "运行中");
                    }
                    else
                    {
                        ImGui.TextColored(theme.TextSecondary, "已停用");
                    }
                }
                else
                {
                    ImGui.TextColored(theme.WarningText, rowCache.ErrorText);
                }

                ImGui.TableSetColumnIndex(3);
                ImGui.TextUnformatted(rowCache.InterceptText);

                ImGui.TableSetColumnIndex(4);
                if (rowCache.TranslationHitCount > 0)
                {
                    ImGui.TextColored(theme.AccentText, rowCache.TranslationHitText);
                }
                else
                {
                    ImGui.TextColored(theme.TextSecondary, "0");
                }

                ImGui.TableSetColumnIndex(5);
                ImGui.TextColored(theme.TextSecondary, rowCache.PassthroughText);

                ImGui.TableSetColumnIndex(6);
                var groupEnabled = this.hookManager.IsGroupEnabled(status.GroupName);
                if (ImGui.Checkbox("###HookGroupEnable", ref groupEnabled))
                {
                    this.hookManager.SetGroupEnabled(status.GroupName, groupEnabled);
                    this.RefreshMetricsIfNeeded(nowMs, statuses, force: true);
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }
    }

    private void RefreshPluginSummaryIfNeeded(long nowMs)
    {
        if (this.lastPluginSummaryRefreshTickMs != 0 &&
            nowMs - this.lastPluginSummaryRefreshTickMs < PluginSummaryRefreshIntervalMs)
        {
            return;
        }

        this.lastPluginSummaryRefreshTickMs = nowMs;

        var loadedCount = this.contextTracker.GetLoadedPluginCount();
        var enabledTranslationCount = this.CountEnabledTranslationPlugins();
        var recordingText = this.configuration.RecordingEnabled && !string.IsNullOrWhiteSpace(this.configuration.RecordingTargetPlugin)
            ? this.configuration.RecordingTargetPlugin
            : "无";

        if (loadedCount != this.cachedLoadedPluginCount ||
            enabledTranslationCount != this.cachedEnabledTranslationCount ||
            !string.Equals(recordingText, this.cachedRecordingText, StringComparison.Ordinal))
        {
            this.cachedLoadedPluginCount = loadedCount;
            this.cachedEnabledTranslationCount = enabledTranslationCount;
            this.cachedRecordingText = recordingText;
            this.cachedPluginSummaryText =
                $"游戏已加载第三方插件总数：{loadedCount}  ｜  当前启用汉化插件数：{enabledTranslationCount}  ｜  当前录制中插件：{recordingText}";
        }
    }

    private void RefreshMetricsIfNeeded(long nowMs, IReadOnlyList<HookEntryStatus> statuses, bool force)
    {
        this.EnsureRowCaches(statuses.Count);

        if (!force &&
            this.lastMetricsRefreshTickMs != 0 &&
            nowMs - this.lastMetricsRefreshTickMs < MetricsRefreshIntervalMs)
        {
            return;
        }

        this.lastMetricsRefreshTickMs = nowMs;

        long totalIntercept = 0;
        long totalHits = 0;
        long totalPassthrough = 0;

        for (var i = 0; i < statuses.Count; i++)
        {
            var status = statuses[i];
            var rowCache = this.rowCaches[i];

            var intercept = status.InterceptCallCount;
            var translationHit = status.TranslationHitCount;
            var passthrough = status.PassthroughCount;

            totalIntercept += intercept;
            totalHits += translationHit;
            totalPassthrough += passthrough;

            if (rowCache.InterceptCallCount != intercept)
            {
                rowCache.InterceptCallCount = intercept;
                rowCache.InterceptText = intercept.ToString("N0");
            }

            if (rowCache.TranslationHitCount != translationHit)
            {
                rowCache.TranslationHitCount = translationHit;
                rowCache.TranslationHitText = translationHit > 0 ? translationHit.ToString("N0") : "0";
            }

            if (rowCache.PassthroughCount != passthrough)
            {
                rowCache.PassthroughCount = passthrough;
                rowCache.PassthroughText = passthrough.ToString("N0");
            }

            if (!status.IsHealthy && !string.Equals(rowCache.LastErrorMessage, status.ErrorMessage, StringComparison.Ordinal))
            {
                rowCache.LastErrorMessage = status.ErrorMessage;
                rowCache.ErrorText = $"异常: {status.ErrorMessage}";
            }
        }

        if (this.cachedTotalIntercept != totalIntercept)
        {
            this.cachedTotalIntercept = totalIntercept;
            this.cachedTotalInterceptText = $"全局拦截调用：{totalIntercept:N0}";
        }

        if (this.cachedTotalHits != totalHits)
        {
            this.cachedTotalHits = totalHits;
            this.cachedTotalHitsText = $"译文替换命中次数：{totalHits:N0}";
        }

        if (this.cachedTotalPassthrough != totalPassthrough)
        {
            this.cachedTotalPassthrough = totalPassthrough;
            this.cachedTotalPassthroughText = $"未启用插件直通放行次数：{totalPassthrough:N0}";
        }

        this.UpdateRateSampling(nowMs, totalHits, totalIntercept);

        var roundedHitsPerSec = (long)Math.Round(this.hitsPerSecond);
        var roundedInterceptsPerSec = (long)Math.Round(this.interceptsPerSecond);
        if (roundedHitsPerSec != this.lastFormattedHitsPerSecond ||
            roundedInterceptsPerSec != this.lastFormattedInterceptsPerSecond ||
            this.sampleHitDelta != this.lastFormattedSampleHitDelta)
        {
            this.lastFormattedHitsPerSecond = roundedHitsPerSec;
            this.lastFormattedInterceptsPerSecond = roundedInterceptsPerSec;
            this.lastFormattedSampleHitDelta = this.sampleHitDelta;
            this.cachedRateText =
                $"近 1 秒替换速率：{roundedHitsPerSec:N0} 次/秒  (近 0.25 秒新增 +{this.sampleHitDelta:N0}，拦截速率 {roundedInterceptsPerSec:N0} 次/秒)";
        }
    }

    private void EnsureRowCaches(int count)
    {
        if (this.rowCaches.Length == count)
        {
            return;
        }

        var next = new HookRowCache[count];
        for (var i = 0; i < count; i++)
        {
            next[i] = i < this.rowCaches.Length ? this.rowCaches[i] : new HookRowCache();
        }

        this.rowCaches = next;
    }

    private int CountEnabledTranslationPlugins()
    {
        if (!this.configuration.GlobalEnabled)
        {
            return 0;
        }

        return this.repository.CountEnabledTranslationPlugins(this.configuration.DisabledPlugins);
    }

    private void ResetRateSampling(long nowMs)
    {
        this.lastRateSampleTickMs = nowMs;
        this.lastRateSampleHits = 0;
        this.lastRateSampleIntercepts = 0;
        this.lastMetricsSampleHits = 0;
        this.sampleHitDelta = 0;
        this.hitsPerSecond = 0;
        this.interceptsPerSecond = 0;
    }

    private void UpdateRateSampling(long nowMs, long currentHits, long currentIntercepts)
    {
        if (this.lastRateSampleTickMs == 0 || currentHits < this.lastRateSampleHits || currentIntercepts < this.lastRateSampleIntercepts)
        {
            this.lastRateSampleTickMs = nowMs;
            this.lastRateSampleHits = currentHits;
            this.lastRateSampleIntercepts = currentIntercepts;
            this.lastMetricsSampleHits = currentHits;
            this.sampleHitDelta = 0;
            this.hitsPerSecond = 0;
            this.interceptsPerSecond = 0;
            return;
        }

        this.sampleHitDelta = Math.Max(0, currentHits - this.lastMetricsSampleHits);
        this.lastMetricsSampleHits = currentHits;

        var elapsedMs = nowMs - this.lastRateSampleTickMs;
        if (elapsedMs >= 1000)
        {
            var hitDelta = currentHits - this.lastRateSampleHits;
            var interceptDelta = currentIntercepts - this.lastRateSampleIntercepts;
            this.hitsPerSecond = hitDelta * 1000.0 / elapsedMs;
            this.interceptsPerSecond = interceptDelta * 1000.0 / elapsedMs;
            this.lastRateSampleTickMs = nowMs;
            this.lastRateSampleHits = currentHits;
            this.lastRateSampleIntercepts = currentIntercepts;
        }
    }

    private static (string Text, Vector4 Color) FormatIndexStatus(OnlineIndexSnapshot snap, UiTheme theme)
    {
        if (snap.IsRefreshing)
        {
            return ($"刷新中...（当前缓存 {snap.PackCount} 个词库）", theme.WarningText);
        }

        return snap.Status switch
        {
            OnlineIndexStatus.Ready => ($"就绪（{snap.PackCount} 个词库，来源：{snap.LastSourceLabel}）", theme.AccentText),
            OnlineIndexStatus.OfflineCache => ($"离线缓存（{snap.PackCount} 个词库）", theme.WarningText),
            OnlineIndexStatus.Error => ("拉取失败（无可用缓存）", theme.DangerText),
            _ => ("未加载", theme.TextSecondary),
        };
    }

    public void Dispose()
    {
    }
}
