using System;
using Serilog;
using Serilog.Events;

namespace BoolDownload.Services;

/// <summary>
/// 单个下载任务的日志写入入口。所有下载引擎统一通过它写入 Serilog，
/// 日志自动带上任务标识与引擎类型，供下载日志组件按任务归类展示。
/// 文案以 Localization 键 + 参数记录，界面可按当前语言渲染。
/// </summary>
public sealed class DownloadTaskLogger
{
    private const int MaxFailureChars = 4000;

    private readonly ILogger _logger;

    public DownloadTaskLogger(string taskKey, DownloadLogSource source)
    {
        TaskKey = taskKey;
        Source = source;
        _logger = DownloadLog.ForTask(taskKey, source);
    }

    public string TaskKey { get; }

    public DownloadLogSource Source { get; }

    /// <summary>记录一条日志。<paramref name="templateKey"/> 为 Localization 文案键。</summary>
    public void Write(
        DownloadLogLevel level,
        string eventKey,
        string templateKey,
        params object?[] args)
    {
        var logger = _logger
            .ForContext("DlEvent", eventKey)
            .ForContext("DlTemplate", templateKey);

        if (args.Length > 0)
            logger = logger.ForContext("DlArgs", args);

        logger.Write(ToEventLevel(level), "{DlLog}", templateKey);
    }

    /// <summary>
    /// 记录失败日志：异常堆栈完整保留，另外把异常摘要追加为文案的最后一个参数，
    /// 因此失败文案需在末尾预留一个 {0} 占位符（如“下载失败: {0}”）。
    /// </summary>
    public void Failure(string eventKey, Exception exception, string templateKey, params object?[] args)
    {
        var all = new object?[args.Length + 1];
        Array.Copy(args, all, args.Length);
        all[^1] = Truncate(exception.Message);

        _logger
            .ForContext("DlEvent", eventKey)
            .ForContext("DlTemplate", templateKey)
            .ForContext("DlArgs", all)
            .Error(exception, "{DlLog}", templateKey);
    }

    public void Info(string eventKey, string templateKey, params object?[] args) =>
        Write(DownloadLogLevel.Info, eventKey, templateKey, args);

    public void Warning(string eventKey, string templateKey, params object?[] args) =>
        Write(DownloadLogLevel.Warning, eventKey, templateKey, args);

    private static LogEventLevel ToEventLevel(DownloadLogLevel level) => level switch
    {
        DownloadLogLevel.Error => LogEventLevel.Error,
        DownloadLogLevel.Warning => LogEventLevel.Warning,
        DownloadLogLevel.Debug => LogEventLevel.Debug,
        _ => LogEventLevel.Information,
    };

    private static string Truncate(string text) =>
        text.Length <= MaxFailureChars ? text : text[..MaxFailureChars];
}
