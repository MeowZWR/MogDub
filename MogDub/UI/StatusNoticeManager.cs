using System;
using System.Collections.Generic;
using System.Threading;

namespace MogDub.UI;

internal enum StatusNoticeLevel
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
}

internal readonly record struct StatusNoticeEntry(
    DateTime TimestampLocal,
    string Message,
    StatusNoticeLevel Level)
{
    public string FormattedTime => this.TimestampLocal.ToString("HH:mm:ss");
}

internal sealed class StatusNoticeManager
{
    private const int MaxHistoryCount = 8;
    private const long TransientDurationMs = 4000;

    private readonly Lock sync = new();
    private readonly List<StatusNoticeEntry> history = new(MaxHistoryCount);
    private StatusNoticeEntry? activeEntry;
    private long activeExpiresAtTickMs;
    private bool activeIsPinnedError;
    private StatusNoticeEntry[] cachedHistorySnapshot = Array.Empty<StatusNoticeEntry>();

    public void Post(string? message, StatusNoticeLevel? levelOverride = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var trimmed = message.Trim();
        var level = levelOverride ?? InferLevel(trimmed);
        var entry = new StatusNoticeEntry(DateTime.Now, trimmed, level);
        var nowTickMs = Environment.TickCount64;

        lock (this.sync)
        {
            this.activeEntry = entry;
            this.activeIsPinnedError = level == StatusNoticeLevel.Error;
            this.activeExpiresAtTickMs = this.activeIsPinnedError ? long.MaxValue : nowTickMs + TransientDurationMs;

            this.history.Insert(0, entry);
            if (this.history.Count > MaxHistoryCount)
            {
                this.history.RemoveRange(MaxHistoryCount, this.history.Count - MaxHistoryCount);
            }

            this.cachedHistorySnapshot = this.history.ToArray();
        }
    }

    public void DismissActive()
    {
        lock (this.sync)
        {
            this.activeEntry = null;
            this.activeIsPinnedError = false;
            this.activeExpiresAtTickMs = 0;
        }
    }

    public bool TryGetActive(long nowTickMs, out StatusNoticeEntry entry, out bool isPinnedError)
    {
        lock (this.sync)
        {
            if (this.activeEntry is { } current)
            {
                if (this.activeIsPinnedError || nowTickMs < this.activeExpiresAtTickMs)
                {
                    entry = current;
                    isPinnedError = this.activeIsPinnedError;
                    return true;
                }

                this.activeEntry = null;
                this.activeIsPinnedError = false;
                this.activeExpiresAtTickMs = 0;
            }

            entry = default;
            isPinnedError = false;
            return false;
        }
    }

    public IReadOnlyList<StatusNoticeEntry> GetHistorySnapshot()
    {
        lock (this.sync)
        {
            return this.cachedHistorySnapshot;
        }
    }

    private static StatusNoticeLevel InferLevel(string message)
    {
        if (message.Contains("失败", StringComparison.Ordinal) ||
            message.Contains("异常", StringComparison.Ordinal) ||
            message.Contains("错误", StringComparison.Ordinal) ||
            message.Contains("无效", StringComparison.Ordinal) ||
            message.Contains("熔断", StringComparison.Ordinal))
        {
            return StatusNoticeLevel.Error;
        }

        if (message.Contains("警告", StringComparison.Ordinal) ||
            message.Contains("取消", StringComparison.Ordinal) ||
            message.Contains("暂无", StringComparison.Ordinal) ||
            message.Contains("没有未翻译", StringComparison.Ordinal) ||
            message.Contains("已关闭", StringComparison.Ordinal))
        {
            return StatusNoticeLevel.Warning;
        }

        if (message.Contains("已更新", StringComparison.Ordinal) ||
            message.Contains("已自动更新", StringComparison.Ordinal) ||
            message.Contains("已下载", StringComparison.Ordinal) ||
            message.Contains("已开启", StringComparison.Ordinal) ||
            message.Contains("已切换", StringComparison.Ordinal) ||
            message.Contains("已刷新", StringComparison.Ordinal) ||
            message.Contains("已重载", StringComparison.Ordinal) ||
            message.Contains("已导出", StringComparison.Ordinal) ||
            message.Contains("已导入", StringComparison.Ordinal) ||
            message.Contains("已添加", StringComparison.Ordinal) ||
            message.Contains("已移除", StringComparison.Ordinal) ||
            message.Contains("已采用", StringComparison.Ordinal) ||
            message.Contains("已清理", StringComparison.Ordinal) ||
            message.Contains("已发布", StringComparison.Ordinal))
        {
            return StatusNoticeLevel.Success;
        }

        return StatusNoticeLevel.Info;
    }
}
