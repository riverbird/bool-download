using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoolDownload;
using BoolDownload.Services;
using BoolDownload.Views;
using BoolDownload.ViewModels;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AppBuilder.Configure<App>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        Dispatcher.UIThread.Invoke(() =>
        {
            Localization.Apply(AppLanguage.Chinese);

            var about = new AboutDialog();
            about.Show();
            Console.WriteLine($"[About] CanMinimize={about.CanMinimize} CanMaximize={about.CanMaximize} CanResize={about.CanResize} Title='{about.Title}' isVisible={about.IsVisible}");
            about.Close();

            var options = new OptionsDialog();
            options.Show();
            Console.WriteLine($"[Options] CanMinimize={options.CanMinimize} CanMaximize={options.CanMaximize} CanResize={options.CanResize} Title='{options.Title}' isVisible={options.IsVisible}");
            options.Close();

            // 对照：新建下载对话框原有行为
            var nd = new NewDownloadDialog { DataContext = new NewDownloadViewModel() };
            Console.WriteLine($"[NewDownload] CanMinimize={nd.CanMinimize} CanMaximize={nd.CanMaximize}");
            Console.WriteLine("OK");
        });
    }
}
