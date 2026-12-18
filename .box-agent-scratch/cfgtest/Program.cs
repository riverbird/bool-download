using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Downloader;

// 用法: CfgTest <port> <mode: current|optimized> <workers> <outDir>
var port = args[0];
var mode = args[1];
var workers = int.Parse(args[2]);
var dir = args[3];
Directory.CreateDirectory(dir);

var url = $"http://127.0.0.1:{port}/big.bin";
var name = $"file-{mode}-{workers}-{Guid.NewGuid():N}.bin";

var config = new DownloadConfiguration
{
    ChunkCount = workers,
    ParallelDownload = true,
    RangeDownload = false,
    EnableAutoResumeDownload = true,
    MaxTryAgainOnFailure = 3,
    BufferBlockSize = 81920,
    BlockTimeout = 60000,
    CheckDiskSizeBeforeDownload = false,
};

if (mode == "chunks")
{
    config.ParallelCount = 1;
    config.MinimumChunkSize = 0;
    config.MinimumSizeOfChunking = 1;
    config.BufferBlockSize = 256 * 1024;
}

if (mode == "optimized")
{
    config.ParallelCount = workers;          // 并行块数量
    // ActiveChunks 只读（由库内部管理）
    config.MaximumMemoryBufferBytes = 64 * 1024 * 1024;
    config.MinimumChunkSize = 1024 * 1024;   // 太小的块反而降低吞吐
    config.BufferBlockSize = 256 * 1024;
    config.ReserveStorageSpaceBeforeStartingDownload = true;
}

var download = new DownloadBuilder()
    .WithUrl(url).WithDirectory(dir).WithFileName(name)
    .WithConfiguration(config).Build();

var sw = Stopwatch.StartNew();
await download.StartAsync();
sw.Stop();

var file = Path.Combine(dir, name);
var size = new FileInfo(file).Length;
Console.WriteLine($"RESULT mode={mode} workers={workers} elapsed={sw.Elapsed.TotalSeconds:0.00}s size={size} speed={size / sw.Elapsed.TotalSeconds / 1024 / 1024:0.0}MB/s");
