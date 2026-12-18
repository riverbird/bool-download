using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AppBuilder.Configure<CheckApp>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        Dispatcher.UIThread.Invoke(Probe);
    }

    private static void Probe()
    {
        var dll = Path.GetFullPath(@"D:\project\bool-download\BoolDownload\bin\Debug\net11.0\BoolDownload.dll");
        Console.WriteLine("[dll] " + dll + " exists=" + File.Exists(dll));

        // 1) 用 Avalonia 自带的 ResourceInclude 读取产品程序集中的资源字典
        try
        {
            var include = new ResourceInclude(new Uri("avares://BoolDownload/"))
            {
                Source = new Uri("avares://BoolDownload/Assets/changelog.txt"),
            };
            Console.WriteLine("[include] source=" + include.Source);
            var dic = include.Loaded;
            Console.WriteLine($"[include] loaded keys={dic?.Count}");
            if (dic is not null)
            {
                foreach (var key in dic.Keys.Take(5))
                    Console.WriteLine($"   key={key} value={dic[key]}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[include] ERROR " + ex.GetType().Name + ": " + ex.Message);
        }

        // 2) 检查 Uri 是否能映射到文件
        try
        {
            var uri = new Uri("avares://BoolDownload/Assets/changelog.txt");
            Console.WriteLine($"[uri] scheme={uri.Scheme} host={uri.Host} path={uri.AbsolutePath} isFile={uri.IsFile}");
        }
        catch (Exception ex) { Console.WriteLine("[uri] " + ex.Message); }

        Console.WriteLine("OK");
    }
}

internal sealed class CheckApp : Application
{
}
