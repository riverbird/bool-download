using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace BoolDownload.Services;

/// <summary>
/// 单个下载任务的日志视图。日志由后台采集线程产生、由界面线程读取，
/// 因此追加操作统一切到 UI 线程执行。
/// </summary>
public sealed class DownloadTaskLog
{
    /// <summary>日志列表，最新条目在末尾（界面自动滚动到底部）。</summary>
    public ObservableCollection<DownloadLogEntry> Entries { get; } = new();

    /// <summary>在 UI 线程清空日志列表（任务被删除时调用）。</summary>
    internal void Clear() => Dispatcher.UIThread.Post(Entries.Clear);

    /// <summary>在 UI 线程追加一批日志（后台线程调用时自动切换线程）。</summary>
    internal void Append(IReadOnlyList<DownloadLogEntry> entries)
    {
        if (entries.Count == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var entry in entries)
                Entries.Add(entry);
        });
    }
}
