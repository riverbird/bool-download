using System;

namespace BoolDownload.Services;

/// <summary>字节数与速度的显示格式化（界面与下载日志共用）。</summary>
public static class ByteFormatter
{
    public static string FormatBytes(ulong bytes)
    {
        if (bytes == 0) return "0 B";
        const ulong kb = 1024, mb = kb * 1024, gb = mb * 1024, tb = gb * 1024;
        return bytes switch
        {
            >= tb => $"{(double)bytes / tb:0.#} TB",
            >= gb => $"{(double)bytes / gb:0.#} GB",
            >= mb => $"{(double)bytes / mb:0.#} MB",
            >= kb => $"{(double)bytes / kb:0.#} KB",
            _ => $"{bytes} B",
        };
    }

    public static string FormatSpeed(ulong bytesPerSecond)
    {
        if (bytesPerSecond == 0) return "0 B/s";
        const ulong kb = 1024, mb = kb * 1024, gb = mb * 1024, tb = gb * 1024;
        return bytesPerSecond switch
        {
            >= tb => $"{(double)bytesPerSecond / tb:0.#} TB/s",
            >= gb => $"{(double)bytesPerSecond / gb:0.#} GB/s",
            >= mb => $"{(double)bytesPerSecond / mb:0.#} MB/s",
            >= kb => $"{(double)bytesPerSecond / kb:0.#} KB/s",
            _ => $"{bytesPerSecond} B/s",
        };
    }
}
