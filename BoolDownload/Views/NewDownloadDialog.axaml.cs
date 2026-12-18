using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using BoolDownload.Services;
using BoolDownload.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BoolDownload.Views;

public partial class NewDownloadDialog : Window
{
    public NewDownloadDialog()
    {
        InitializeComponent();

        // 下拉列表项创建后按引擎可用性禁用（thunder:// 链接下仅迅雷可用），
        // 保留 Fluent 主题的默认容器样式，只叠加“禁用”状态。
        EngineCombo.ContainerPrepared += OnEngineContainerPrepared;
        DataContextChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, EventArgs e)
    {
        if (DataContext is NewDownloadViewModel vm)
            vm.EngineAvailabilityChanged += OnEngineAvailabilityChanged;
    }

    /// <summary>链接切换为/退出 thunder:// 时，立即刷新所有下拉项的可点击状态。</summary>
    private void OnEngineAvailabilityChanged(object? sender, EventArgs e)
    {
        if (EngineCombo.GetVisualDescendants().OfType<ComboBoxItem>() is IEnumerable<ComboBoxItem> items)
        {
            foreach (var item in items)
                SyncItemEnabled(item);
        }
    }

    private void OnEngineContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ComboBoxItem item) return;

        // 容器复用时 DataContext 会随后设置，这里两种时机都覆盖。
        item.DataContextChanged += (_, _) => SyncItemEnabled(item);
        SyncItemEnabled(item);
    }

    private static void SyncItemEnabled(ComboBoxItem item)
    {
        if (item.DataContext is DownloadEngineOption option)
            item.IsEnabled = option.IsAvailable;
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NewDownloadViewModel vm)
        {
            Close(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(vm.Url))
            return;

        // 将 thunder:// 迅雷专用链接解析还原为普通 http/https 直链后，
        // 再把解析后的 URL 传给下载任务。解析失败则保持对话框打开。
        var url = vm.Url.Trim();
        if (ThunderUrlParser.IsThunderUrl(url))
        {
            if (!ThunderUrlParser.TryParse(url, out var parsed))
                return;
            url = parsed;
            vm.Url = url;
        }

        if (string.IsNullOrWhiteSpace(vm.FileName))
        {
            var name = TryGetFileNameFromUrl(url);
            if (string.IsNullOrWhiteSpace(name)) return;
            vm.FileName = name;
        }

        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private async void OnBrowseFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NewDownloadViewModel vm)
            return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
            return;

        IReadOnlyList<IStorageFolder> folders;
        try
        {
            folders = await topLevel.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = Localization.T("Loc_Tip_ChooseSavePath"),
                    AllowMultiple = false,
                });
        }
        catch (Exception)
        {
            return;
        }

        var picked = folders.FirstOrDefault();
        if (picked?.Path is not { } uri)
            return;

        var path = uri.IsFile ? uri.LocalPath : uri.OriginalString;
        if (string.IsNullOrWhiteSpace(path))
            return;

        // 将选中的目录加入下拉列表并设为当前选项（自动持久化到本地 JSON）。
        vm.AddFolder(path);
    }

    private static string? TryGetFileNameFromUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var name = Path.GetFileName(uri.LocalPath);
                if (!string.IsNullOrWhiteSpace(name))
                    return Uri.UnescapeDataString(name);
            }
        }
        catch (Exception)
        {
            return null;
        }
        return null;
    }
}
