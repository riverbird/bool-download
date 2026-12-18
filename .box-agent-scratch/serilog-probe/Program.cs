using System;
using System.IO;
using System.Collections.Generic;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

var sink = new ProbeSink();
using (var log = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger())
{
    log.ForContext("TaskId", "abc").Information("开始下载 {Url} 到 {Dir}", "http://x", "D:/d");
    try { throw new InvalidOperationException("boom"); }
    catch (Exception ex) { log.ForContext("TaskId", "abc").Error(ex, "失败 {Code}", 3); }
}
foreach (var e in sink.Items) Console.WriteLine(e);

sealed class ProbeSink : ILogEventSink
{
    public List<string> Items { get; } = new();
    static readonly MessageTemplateTextFormatter F = new("[{Timestamp:HH:mm:ss}] [{Level:u3}] {Message:lj}{NewLine}{Exception}", null);
    public void Emit(LogEvent e)
    {
        using var sw = new StringWriter();
        F.Format(e, sw);
        var tid = e.Properties.TryGetValue("TaskId", out var v) ? v.ToString() : "-";
        Items.Add(tid + " | " + sw.ToString().TrimEnd());
    }
}
