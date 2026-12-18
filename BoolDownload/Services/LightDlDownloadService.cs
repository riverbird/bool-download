using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LightDl;

namespace BoolDownload.Services;

/// <summary>
/// 基于 LightDl 包（https://www.nuget.org/packages/LightDl）实现的轻量下载引擎任务。
/// 通过 LightDownloadConfig.ChunkCount 实现多线程（分段 Range）并行下载，
/// 服务端不支持 Range 时由库内部降级为单连接下载；
/// 通过 LightDownloadConfig.EnableResume（默认开启）实现断点续传：
/// 暂停后重新调用 DownloadAsync 会按已下载分片继续，应用重启后同样可续传。
/// 全程不接触 UI 线程，进度通过事件上报，由调用方负责切换到 UI 线程。
/// </summary>
public sealed class LightDlDownload : IDisposable
{
    /// <summary>LightDl 未完成数据使用的临时文件后缀；元数据文件为 最终文件名 + 临时后缀 + ".meta"。</summary>
    private const string TempExtension = ".lightdl";
    private const string MetadataExtension = ".lightdl.meta";

    private readonly object _sync = new();
    private readonly string _url;
    private readonly string _fileName;
    private readonly string _filePath;
    private readonly LightDownloader _downloader;
    private readonly DownloadTaskLogger? _log;
    private readonly DownloadProgressLog _progressLog;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private long _lastReportUtc;
    private long _totalBytes = -1;
    private bool _deleting;
    private bool _disposed;

    /// <summary>当前下载状态。</summary>
    public NativeDownloadState State { get; private set; } = NativeDownloadState.Pending;

    /// <summary>错误信息（失败时）。</summary>
    public string? Error { get; private set; }

    /// <summary>文件总大小（未知时为 -1）。</summary>
    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    /// <summary>已下载字节数。</summary>
    public long DownloadedBytes { get; private set; }

    /// <summary>进度事件（后台线程触发）。</summary>
    public event EventHandler<NativeDownloadProgress>? ProgressChanged;

    /// <summary>结束事件：完成 / 暂停 / 失败（后台线程触发）。</summary>
    public event EventHandler? Completed;

    /// <summary>该任务的日志入口（供界面在“完成后”补记日志）。</summary>
    public DownloadTaskLogger? TaskLog { get; }

    public LightDlDownload(string url, string directory, string fileName, int chunkCount, DownloadTaskLogger? taskLog = null)
    {
        TaskLog = taskLog;
        _log = taskLog;
        _progressLog = new DownloadProgressLog(taskLog);
        // LightDl 的默认文件冲突策略为“重命名”，这里显式指定目标文件名并要求覆盖，
        // 保证下载结果落在 目录/文件名，与其它引擎行为一致。
        _url = url;
        _fileName = fileName;
        _filePath = Path.Combine(directory, fileName);

        // 每个进行中的下载使用独立的 LightDownloader 实例（库不允许并发复用同一实例）。
        _downloader = new LightDownloader(new LightDownloadConfig
        {
            // 分片数即并发连接数；库默认最多 32 段，这里同样封顶。
            ChunkCount = Math.Clamp(chunkCount, 1, 32),
            EnableResume = true,
            FileConflictPolicy = LightDownloadFileConflictPolicy.Overwrite,
            // 重试策略：失败分段自动重试，提升弱网下的稳定性（库默认 20 次，保留）。
            MaxRetry = 20,
            // 单段最小 1 MB：过小的分段会让每个连接都走一次握手，反而更慢。
            MinSegmentSize = 1024 * 1024,
            // 动态分片与动态并发：慢连接自动让出范围，避免个别慢连接拖住整体进度。
            EnableDynamicSegmentSize = true,
            EnableDynamicConcurrency = true,
            // 服务端限速时自动退避，恢复后逐步提高并发。
            EnableThrottleBackoff = true,
            // 128 KB 读写缓冲 + 30 秒无响应判定，兼顾吞吐与不稳定网络。
            BufferSize = 128 * 1024,
            NoDataTimeout = TimeSpan.FromSeconds(30),
            // 支持 HTTP/3 时自动择优，不支持则回落到 HTTP/2。
            EnableHttp3 = true,
        });
    }

    /// <summary>开始（或从断点继续）下载。</summary>
    public void Start()
    {
        CancellationToken token;
        lock (_sync)
        {
            if (State == NativeDownloadState.Downloading) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            State = NativeDownloadState.Downloading;
        }

        _runTask = Task.Run(() => RunAsync(token));
    }

    /// <summary>暂停下载（保留临时分片与元数据，支持后续断点续传）。</summary>
    public void Pause()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (State is NativeDownloadState.Downloading or NativeDownloadState.Pending)
                State = NativeDownloadState.Paused;
            cts = _cts;
        }

        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>取消下载并删除相关文件（临时分片、元数据与最终文件）。</summary>
    /// <summary>停止下载并等待后台线程退出（保留临时分片与元数据，便于随后续传或重下）。</summary>
    public async Task StopAsync()
    {
        Pause();

        var task = _runTask;
        if (task is null) return;
        try { await task; } catch { }
    }

    public async Task DeleteAsync(bool deleteFile)
    {
        _deleting = true;
        await StopAsync();

        TryDeleteFile(_filePath + TempExtension);
        TryDeleteFile(_filePath + MetadataExtension);

        if (deleteFile)
            TryDeleteFile(_filePath);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _downloader.Dispose(); }
        catch
        {
            // Ignore dispose failures.
        }
    }

    /// <summary>清理该任务的残留文件（LightDl 临时分片、元数据，可选最终文件）。</summary>
    public static void DeleteResidualFiles(string directory, string fileName, bool deleteFinal)
    {
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            return;

        var final = Path.Combine(directory, fileName);
        TryDeleteFile(final + TempExtension);
        TryDeleteFile(final + MetadataExtension);

        if (deleteFinal)
            TryDeleteFile(final);
    }

    private async Task RunAsync(CancellationToken token)
    {
        NativeDownloadState state;
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var request = LightDownloadRequest.ToFile(new Uri(_url), _filePath);
            var progress = new SyncProgress<LightDownloadProgress>(OnProgress);
            var fileInfo = new SyncProgress<LightDownloadFileInfo>(info =>
            {
                if (info.Size > 0)
                    Interlocked.Exchange(ref _totalBytes, info.Size);
            });

            _log?.Info("Start", "Loc_Log_Start", _fileName);
            _progressLog.Reset();

            await _downloader.DownloadAsync(request, progress, fileInfo, token);
            state = NativeDownloadState.Completed;
        }
        catch (OperationCanceledException)
        {
            // 用户暂停：保留临时分片与元数据以便续传。
            state = NativeDownloadState.Paused;
            _log?.Info("Pause", "Loc_Log_Pause");
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            state = NativeDownloadState.Failed;
            _log?.Failure("Failed", ex, "Loc_Log_Failed");
        }

        // 删除过程中由 DeleteAsync 主动取消，无需再次上报结束与状态。
        if (_deleting) return;

        lock (_sync) State = state;

        if (state == NativeDownloadState.Completed)
        {
            _log?.Info("Complete", "Loc_Log_Completed",
                _filePath, ByteFormatter.FormatBytes((ulong)Math.Max(0, TotalBytes)));
        }

        Completed?.Invoke(this, EventArgs.Empty);
    }

    private void OnProgress(LightDownloadProgress p)
    {
        if (p.TotalBytes > 0)
            Interlocked.Exchange(ref _totalBytes, p.TotalBytes);
        DownloadedBytes = p.DownloadedBytes;

        // 进度节流（约 200ms），避免高频刷新 UI。
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastReportUtc);
        if (now - last < TimeSpan.FromMilliseconds(200).Ticks) return;
        if (Interlocked.CompareExchange(ref _lastReportUtc, now, last) != last) return;

        _progressLog.Report(DownloadedBytes, TotalBytes, (long)p.Speed);

        ProgressChanged?.Invoke(this, new NativeDownloadProgress(
            DownloadedBytes,
            TotalBytes,
            (long)p.Speed));
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    /// <summary>把回调进度适配为 IProgress，并保证不抛异常打断下载。</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value)
        {
            try { handler(value); } catch { }
        }
    }
}
