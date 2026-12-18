using System;

namespace BoolDownload.Services;

/// <summary>
/// 进度日志节流：按“最小时间间隔 + 进度百分比变化”筛选，
/// 使长时间下载只在日志里留下少量关键节点，而不是每条进度都写一行。
/// </summary>
internal sealed class DownloadProgressLog
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);
    private const double MinPercentDelta = 5;

    private readonly DownloadTaskLogger? _logger;
    private readonly object _sync = new();
    private DateTime _lastUtc = DateTime.MinValue;
    private double _lastPercent = -1;

    public DownloadProgressLog(DownloadTaskLogger? logger) => _logger = logger;

    /// <summary>下载过程中的周期进度。</summary>
    public void Report(long downloaded, long total, long speed)
    {
        if (_logger is null || total <= 0) return;

        var percent = downloaded * 100.0 / total;
        var now = DateTime.UtcNow;
        lock (_sync)
        {
            if (_lastPercent >= 0 && now - _lastUtc < MinInterval && percent - _lastPercent < MinPercentDelta)
                return;
            _lastUtc = now;
            _lastPercent = percent;
        }

        _logger.Info(
            "Progress",
            "Loc_Log_Progress",
            ByteFormatter.FormatBytes((ulong)Math.Max(0, downloaded)),
            ByteFormatter.FormatBytes((ulong)total),
            percent.ToString("0.0"),
            ByteFormatter.FormatSpeed((ulong)Math.Max(0, speed)));
    }

    /// <summary>开始/续传前重置节流状态。</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _lastPercent = -1;
            _lastUtc = DateTime.MinValue;
        }
    }
}
