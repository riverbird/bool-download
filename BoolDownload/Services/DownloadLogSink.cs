using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia.Threading;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace BoolDownload.Services;

/// <summary>日志所属下载引擎（写入日志时作为标签）。</summary>
public enum DownloadLogSource
{
    App,
    Xunlei,
    Native,
    Downloader,
    LightDl,
    Torrent,
    Magnet,
}

/// <summary>
/// 日志事件中与界面展示相关的字段（任务标识、引擎、事件、文案键与参数）。
/// 保存文案键而非成品文本，使界面语言切换后日志可以按新语言重建。
/// </summary>
internal readonly struct DownloadLogFields
{
    public DateTimeOffset Timestamp { get; init; }
    public DownloadLogLevel Level { get; init; }
    public string? TaskKey { get; init; }
    public string SourceKey { get; init; }
    public string EventKey { get; init; }
    public string TemplateKey { get; init; }
    public object?[] Args { get; init; }
    public string? Exception { get; init; }
}

/// <summary>
/// Serilog 的界面日志 Sink：接收所有下载引擎写入的日志，按任务标识分组缓存。
/// 已订阅的任务把新日志合并后推送到 UI 线程；未订阅的任务只保留历史，
/// 待界面首次需要时一次性回放。每个任务只保留最近 <see cref="MaxEntriesPerTask"/> 条。
/// </summary>
public sealed class DownloadLogSink : ILogEventSink
{
    public const int MaxEntriesPerTask = 2000;

    private readonly ConcurrentDictionary<string, TaskBuffer> _buffers = new(StringComparer.Ordinal);

    /// <summary>取任务日志视图（界面绑定用）：会回放界面尚未展示的历史。</summary>
    public DownloadTaskLog GetTaskLog(string taskKey) => GetBuffer(taskKey).Subscribe();

    /// <summary>取（或创建）任务日志视图，但不回放历史。</summary>
    public DownloadTaskLog GetOrCreate(string taskKey) => GetBuffer(taskKey).Log;

    /// <summary>重置展示游标，使下次订阅时全量回放（语言切换后重绘）。</summary>
    public void ResetReplay(string taskKey)
    {
        if (_buffers.TryGetValue(taskKey, out var buffer))
            buffer.ResetReplay();
    }

    /// <summary>
    /// 删除任务的日志（任务“删除条目及文件”时调用）：
    /// 先从索引移除，阻止后续写入；再在 UI 线程清空已绑定的日志列表，避免界面上残留旧记录。
    /// </summary>
    public void RemoveTask(string taskKey)
    {
        if (!_buffers.TryRemove(taskKey, out var buffer)) return;
        buffer.Release();
    }

    public void Emit(LogEvent logEvent)
    {
        if (!DownloadLogReader.TryRead(logEvent, out var fields))
            return;
        if (fields.TaskKey is not { } taskKey)
            return;

        GetBuffer(taskKey).Append(fields);
    }

    private TaskBuffer GetBuffer(string taskKey) => _buffers.GetOrAdd(taskKey, static _ => new TaskBuffer());

    /// <summary>单个任务的历史日志、界面订阅状态与待推送批次。</summary>
    private sealed class TaskBuffer
    {
        private readonly object _sync = new();
        private readonly List<DownloadLogFields> _history = new();
        private readonly List<DownloadLogEntry> _pending = new();
        private DownloadTaskLog? _log;
        private int _lastReplayed = -1;
        private bool _flushScheduled;

        public DownloadTaskLog Log
        {
            get
            {
                lock (_sync)
                    return _log ??= new DownloadTaskLog();
            }
        }

        /// <summary>重置展示游标，使下次订阅时全量回放（语言切换后重绘）。</summary>
        public void ResetReplay()
        {
            lock (_sync) _lastReplayed = -1;
        }

        /// <summary>清空历史与待推送批次，并在 UI 线程清空界面列表。</summary>
        public void Release()
        {
            DownloadTaskLog? bound;
            lock (_sync)
            {
                _history.Clear();
                _pending.Clear();
                _lastReplayed = -1;
                _flushScheduled = false;
                bound = _log;
                _log = null;
            }

            bound?.Clear();
        }

        /// <summary>回放界面尚未展示的历史日志（在 UI 线程执行）。</summary>
        public DownloadTaskLog Subscribe()
        {
            var log = Log;
            Dispatcher.UIThread.Post(() =>
            {
                DownloadLogEntry[] pending;
                // 回放须持锁：保证“读取历史 + 推进游标”与并发追加不交叉。
                lock (_sync)
                {
                    if (_lastReplayed < 0) _lastReplayed = 0;
                    if (_lastReplayed == _history.Count) return;
                    pending = _history.Skip(_lastReplayed)
                        .Select(f => DownloadLogEntry.From(f))
                        .ToArray();
                    _lastReplayed = _history.Count;
                }
                log.Append(pending);
            });
            return log;
        }

        /// <summary>记录一条日志；任务已订阅时排入待推送批次。</summary>
        public void Append(in DownloadLogFields fields)
        {
            lock (_sync)
            {
                _history.Add(fields);
                if (_history.Count > MaxEntriesPerTask)
                {
                    // 裁剪最早的一批，回放游标同步前移，避免历史与界面重复。
                    var drop = _history.Count - MaxEntriesPerTask;
                    _history.RemoveRange(0, drop);
                    if (_lastReplayed >= 0)
                        _lastReplayed = Math.Max(0, _lastReplayed - drop);
                }

                // 未订阅：只保留历史，等界面需要时回放。
                if (_log is null) return;

                _lastReplayed = Math.Max(_lastReplayed, 0) + 1;
                _pending.Add(DownloadLogEntry.From(fields));

                // 同一批日志只安排一次推送，进度日志再密也不会堆满 UI 队列。
                if (_flushScheduled) return;
                _flushScheduled = true;
            }

            Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
        }

        /// <summary>把待推送批次一次性交给界面。</summary>
        private void Flush()
        {
            DownloadLogEntry[] batch;
            DownloadTaskLog? log;
            lock (_sync)
            {
                batch = _pending.ToArray();
                _pending.Clear();
                _flushScheduled = false;
                // 任务可能已被删除（Release 已置空 _log），这批日志直接丢弃。
                log = _log;
            }

            log?.Append(batch);
        }
    }
}

/// <summary>
/// Serilog 日志入口与全局任务日志仓库。
/// 各下载引擎通过 <see cref="ForTask"/> 取得带任务上下文的 ILogger，
/// 写入的日志由 <see cref="DownloadLogSink"/> 汇入对应任务的日志视图。
/// </summary>
public static class DownloadLog
{
    internal const string TaskKeyProperty = "TaskKey";
    internal const string SourceProperty = "DlSource";

    private static DownloadLogSink? _sink;

    /// <summary>安装全局 Serilog 管道与界面 Sink（幂等，可在任意线程调用）。</summary>
    public static void Initialize()
    {
        if (_sink is not null) return;

        var sink = new DownloadLogSink();

        // 先占用 Sink 槽位：只有抢到槽位的线程才安装全局 Logger，
        // 避免多个调用各自安装 Sink 导致日志被分流到无人读取的管道。
        if (Interlocked.CompareExchange(ref _sink, sink, null) is not null)
            return;

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();
    }

    /// <summary>取任务的日志视图（仅用于界面绑定）；界面尚未就绪时不回放历史。</summary>
    public static DownloadTaskLog GetTaskLog(string taskKey)
    {
        Get(taskKey);
        return _sink!.GetTaskLog(taskKey);
    }

    /// <summary>取任务日志视图（不触发历史回放），供启动阶段恢复任务时预先建立缓存。</summary>
    public static DownloadTaskLog Get(string taskKey)
    {
        Initialize();
        return _sink!.GetOrCreate(taskKey);
    }

    /// <summary>任务从列表删除后释放其日志缓存。</summary>
    public static void RemoveTask(string taskKey) => _sink?.RemoveTask(taskKey);

    /// <summary>重置任务的回放游标，使再次取用该任务日志时全量重绘。</summary>
    public static void ResetReplay(string taskKey) => _sink?.ResetReplay(taskKey);

    /// <summary>取带任务上下文的日志器。</summary>
    public static ILogger ForTask(string taskKey, DownloadLogSource source) =>
        Log.ForContext(TaskKeyProperty, taskKey)
           .ForContext(SourceProperty, source.ToString());
}

/// <summary>把 Serilog 日志事件解析为界面字段（按约定的属性键读取）。</summary>
internal static class DownloadLogReader
{
    private const string SourceProperty = DownloadLog.SourceProperty;
    private const string EventProperty = "DlEvent";
    private const string TemplateProperty = "DlTemplate";
    private const string ArgsProperty = "DlArgs";

    public static bool TryRead(LogEvent logEvent, out DownloadLogFields fields)
    {
        fields = default;
        try
        {
            if (!TryReadString(logEvent, TemplateProperty, out var templateKey))
                return false;

            fields = new DownloadLogFields
            {
                Timestamp = logEvent.Timestamp,
                Level = logEvent.Level switch
                {
                    LogEventLevel.Error or LogEventLevel.Fatal => DownloadLogLevel.Error,
                    LogEventLevel.Warning => DownloadLogLevel.Warning,
                    LogEventLevel.Debug or LogEventLevel.Verbose => DownloadLogLevel.Debug,
                    _ => DownloadLogLevel.Info,
                },
                TaskKey = TryReadString(logEvent, DownloadLog.TaskKeyProperty, out var taskKey) ? taskKey : null,
                SourceKey = $"Loc_LogSrc_{(TryReadString(logEvent, SourceProperty, out var source) ? source : "App")}",
                EventKey = $"Loc_LogEv_{(TryReadString(logEvent, EventProperty, out var evt) ? evt : "Info")}",
                TemplateKey = templateKey,
                Args = logEvent.Properties.TryGetValue(ArgsProperty, out var args) && args is SequenceValue sequence
                    ? sequence.Elements.Select(Render).ToArray()
                    : Array.Empty<object?>(),
                Exception = logEvent.Exception?.ToString(),
            };
            return true;
        }
        catch
        {
            // 日志解析失败不能影响下载流程。
            return false;
        }
    }

    private static bool TryReadString(LogEvent logEvent, string property, out string value)
    {
        if (logEvent.Properties.TryGetValue(property, out var v) && v is ScalarValue { Value: string s })
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static string Render(LogEventPropertyValue value) => value switch
    {
        ScalarValue { Value: string s } => s,
        ScalarValue { Value: IFormattable f } => f.ToString(null, CultureInfo.CurrentCulture),
        ScalarValue { Value: { } v } => v.ToString() ?? string.Empty,
        _ => value.ToString(),
    };
}
