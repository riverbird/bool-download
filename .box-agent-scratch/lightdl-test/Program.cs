using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using BoolDownload.Services;

// 用法: LightDlTest <port> <phase> <outputDir> <expectedSha256>
var port = args[0];
var phase = args[1];
var dir = args[2];
var url = $"http://127.0.0.1:{port}/file.bin";
var name = "file.bin";
var final = Path.Combine(dir, name);

if (phase == "delete")
{
    LightDlDownload.DeleteResidualFiles(dir, name, deleteFinal: true);
    Console.WriteLine("RESULT deleted;finalExists=" + File.Exists(final)
        + ";tempExists=" + File.Exists(final + ".lightdl")
        + ";metaExists=" + File.Exists(final + ".lightdl.meta"));
    return;
}


if (phase == "deleting")
{
    var d2 = new LightDlDownload(url, dir, name, 8);
    string? fired = null;
    d2.Completed += (_, _) => fired = d2.State.ToString();
    d2.Start();
    System.Threading.Thread.Sleep(1500);
    var beforeDelete = d2.State.ToString();
    await d2.DeleteAsync(deleteFile: true);
    d2.Dispose();
    Console.WriteLine($"DELETING before={beforeDelete} startedFired={fired}");
    Console.WriteLine($"RESULT final={File.Exists(final)} temp={File.Exists(final + ".lightdl")} meta={File.Exists(final + ".lightdl.meta")}");
    return;
}

var download = new LightDlDownload(url, dir, name, 8);
var completed = new System.Threading.ManualResetEventSlim();
var shown = 0;
download.ProgressChanged += (_, p) =>
{
    var n = System.Threading.Interlocked.Increment(ref shown);
    if (n % 5 == 0 || p.DownloadedBytes >= p.TotalBytes)
        Console.WriteLine($"PROGRESS {p.DownloadedBytes}/{p.TotalBytes} speed={p.Speed}");
};
download.Completed += (_, _) => completed.Set();
download.Start();

switch (phase)
{
    case "full":
        completed.Wait(TimeSpan.FromSeconds(120));
        break;
    case "pause":
        // 下到约 30% 时暂停
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 60)
        {
            if (download.DownloadedBytes > 0 && download.DownloadedBytes >= download.TotalBytes / 3)
                break;
            System.Threading.Thread.Sleep(50);
        }
        download.Pause();
        completed.Wait(TimeSpan.FromSeconds(30));
        Console.WriteLine($"PAUSED at {download.DownloadedBytes} state={download.State}");
        break;
    case "resume":
        // 应用重启场景：不调用 Pause，直接用同一请求续传
        completed.Wait(TimeSpan.FromSeconds(120));
        break;
}

if (phase != "pause")
    completed.Wait(TimeSpan.FromSeconds(120));

Console.WriteLine($"STATE {download.State}");
if (File.Exists(final))
{
    var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(final))).ToLowerInvariant();
    Console.WriteLine($"HASH {hash}");
    Console.WriteLine($"SIZE {new FileInfo(final).Length}");
}
Console.WriteLine("RESULT done");

