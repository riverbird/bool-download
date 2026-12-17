using Avalonia.Controls;
using Avalonia.Controls.Templates;
using BoolDownload.ViewModels;
using BoolDownload.Views;

namespace BoolDownload;

/// <summary>
/// 将视图模型映射到对应视图。使用显式映射而非反射，保证 NativeAOT 裁剪后仍可正常工作。
/// </summary>
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        MainViewModel => new MainView(),
        HomeViewModel => new HomeView(),
        DownloadViewModel => new DownloadView(),
        SettingsViewModel => new SettingsView(),
        _ => new TextBlock { Text = "Not Found: " + param?.GetType().FullName },
    };

    public bool Match(object? data) => data is ViewModelBase;
}
