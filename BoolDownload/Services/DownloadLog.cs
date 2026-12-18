using System;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace BoolDownload.Services;

/// <summary>下载日志级别（仅用于日志窗口的着色与标识）。</summary>
public enum DownloadLogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// 一条下载日志（已按当前语言格式化好的文本）。
/// 日志由 Serilog 的 <see cref="DownloadLogSink"/> 采集后按其任务标识归入对应任务。
/// </summary>
public sealed class DownloadLogEntry
{
    /// <summary>日志时间（本地时间）。</summary>
    public string Time { get; init; } = string.Empty;

    public DownloadLogLevel Level { get; init; }

    /// <summary>级别短标识：DBG / INF / WRN / ERR。</summary>
    public string LevelTag => Level switch
    {
        DownloadLogLevel.Debug => "DBG",
        DownloadLogLevel.Info => "INF",
        DownloadLogLevel.Warning => "WRN",
        _ => "ERR",
    };

    /// <summary>下载引擎短名（迅雷 / HttpClient / Downloader / LightDl / BT / 磁力）。</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>事件名称（本次日志处于下载流程的哪个阶段）。</summary>
    public string Event { get; init; } = string.Empty;

    /// <summary>日志正文。</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>异常文本（失败时），普通日志为空。</summary>
    public string? Exception { get; init; }

    /// <summary>与日志级别配套的前景色画刷（创建后不再变化，避免列表滚动时反复分配）。</summary>
    public static readonly IBrush LevelErrorBrush = ResolveBrush("#C42B1C", "#FF99A4");

    public static readonly IBrush LevelWarningBrush = ResolveBrush("#9A6700", "#F0C674");

    public static readonly IBrush LevelDebugBrush = ResolveBrush("#8A8A8A", "#8A8A8A");


    /// <summary>整行前景色：按级别区分（错误/警告/调试），信息级使用透明色继承默认主题色。</summary>
    public IBrush Foreground => Level switch
    {
        DownloadLogLevel.Error => LevelErrorBrush,
        DownloadLogLevel.Warning => LevelWarningBrush,
        DownloadLogLevel.Debug => LevelDebugBrush,
        _ => DefaultTextBrush,
    };

    /// <summary>信息级使用主题前景色，随浅色/深色主题变化。</summary>
    private static IBrush DefaultTextBrush =>
        Application.Current?.TryGetResource("TextControlForeground", Application.Current.ActualThemeVariant, out var brush) == true
            && brush is IBrush b
            ? b
            : Brushes.Black;

    /// <summary>完整文本（含异常堆栈），用于选中条目后复制。</summary>
    public string FullText => BuildFullText();

    /// <summary>由日志字段按当前语言构造显示对象。</summary>
    internal static DownloadLogEntry From(in DownloadLogFields fields)
    {
        // 正文按当前语言重新组装：切换界面语言后重建日志即可得到对应语言。
        var message = string.Format(
            CultureInfo.CurrentCulture,
            Localization.T(fields.TemplateKey),
            fields.Args);

        return new DownloadLogEntry
        {
            Time = fields.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            Level = fields.Level,
            Source = Localization.T(fields.SourceKey),
            Event = Localization.T(fields.EventKey),
            Message = message,
            Exception = fields.Exception,
        };
    }

    private string BuildFullText()
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(Time).Append("] ");
        sb.Append('[').Append(LevelTag).Append("] ");
        if (!string.IsNullOrEmpty(Source))
            sb.Append('[').Append(Source).Append("] ");
        if (!string.IsNullOrEmpty(Event))
            sb.Append(Event).Append(": ");
        sb.Append(Message);
        if (!string.IsNullOrEmpty(Exception))
            sb.Append('\n').Append(Exception);
        return sb.ToString();
    }

    /// <summary>列表中的单行显示文本（异常只取首行）。</summary>
    public string DisplayText
    {
        get
        {
            var index = FullText.IndexOf('\n');
            return index < 0 ? FullText : FullText[..index];
        }
    }

    private static IBrush ResolveBrush(string light, string dark)
    {
        var isDark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        return new SolidColorBrush(Color.Parse(isDark ? dark : light));
    }
}

