using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using BoolDownload.ViewModels;

namespace BoolDownload.Views;

public partial class AcceleratorDialog : Window
{
    private readonly DownloadViewModel? _downloadViewModel;

    public AcceleratorDialog()
    {
        InitializeComponent();
        DataContext = new AcceleratorViewModel();
    }

    public AcceleratorDialog(DownloadViewModel? downloadViewModel) : this()
    {
        _downloadViewModel = downloadViewModel;
    }

    private async void OnDownloadNow(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccelNode node })
            return;
        if (string.IsNullOrEmpty(node.Link))
            return;

        // 先关闭文件加速对话框，再以其所有者窗口为宿主弹出“创建新下载”对话框。
        Window? owner = Owner as Window
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        Close();

        if (owner is null) return;

        // SelectedEngineIndex = 1 对应“原生下载引擎(HttpClient)”。
        var dialogVm = new NewDownloadViewModel
        {
            Url = node.Link,
            SelectedEngineIndex = 1,
        };
        var dialog = new NewDownloadDialog { DataContext = dialogVm };
        var ok = await dialog.ShowDialog<bool>(owner);
        if (ok && _downloadViewModel is not null)
            await _downloadViewModel.CreateDownloadAsync(dialogVm);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
