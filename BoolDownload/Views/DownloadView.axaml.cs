using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BoolDownload.Models;
using BoolDownload.Services;
using BoolDownload.ViewModels;

namespace BoolDownload.Views;

public partial class DownloadView : ContentPage
{
    private DownloadViewModel? _viewModel;
    private DataGridColumn? _speedColumn;
    private DownloadTaskLog? _boundLog;

    /// <summary>“速度”列在 DownloadGrid.Columns 中的下标。</summary>
    private const int SpeedColumnIndex = 5;

    public DownloadView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // 以表格的实际选中为准同步视图模型：列表重建后 DataGrid 会重置选中，
        // 若不回写，日志面板会停留在旧任务或空白。
        DownloadGrid.SelectionChanged += OnGridSelectionChanged;
        ContentGrid.SizeChanged += OnContentGridSizeChanged;
    }

    private void OnGridSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // 用户点选：以表格为准同步视图模型（切换到该任务的日志）。
        var selected = DownloadGrid.SelectedItem as DownloadItem;
        if (selected is not null && _viewModel is not null && !ReferenceEquals(_viewModel.SelectedItem, selected))
            _viewModel.SelectedItem = selected;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as DownloadViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

            UpdateSplitterVisibility();
        }

        UpdateSpeedColumnVisibility();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadViewModel.SelectedStatus))
            UpdateSpeedColumnVisibility();
        else if (e.PropertyName == nameof(DownloadViewModel.SelectedItem) ||
                 e.PropertyName == nameof(DownloadViewModel.FilteredItems))
            SyncGridSelection();
        else if (e.PropertyName == nameof(DownloadViewModel.IsLogExpanded))
            UpdateSplitterVisibility();
        else if (e.PropertyName == nameof(DownloadViewModel.SelectedTaskLog))
            BindLogList();
    }

    /// <summary>窗口尺寸变化时按记录的比例重算日志高度，保持列表与日志的相对大小。</summary>
    private void OnContentGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_viewModel?.IsLogExpanded == true && _viewModel.LogPanelRatio > 0)
            ApplyLogPanelHeight();
    }

    /// <summary>拖放条仅在日志展开时显示；展开后恢复上次拖动的比例。</summary>
    private void UpdateSplitterVisibility()
    {
        var expanded = _viewModel?.IsLogExpanded == true;
        LogSplitter.IsVisible = expanded;

        if (expanded)
            ApplyLogPanelHeight();
        else
            LogPanel.ClearValue(Layoutable.HeightProperty);
    }

    /// <summary>按记录的比例设置日志面板高度（0 表示交给默认布局）。</summary>
    private void ApplyLogPanelHeight()
    {
        var ratio = _viewModel?.LogPanelRatio ?? 0;
        var available = ContentGrid.Bounds.Height;
        if (ratio <= 0 || available <= 0)
        {
            LogPanel.ClearValue(Layoutable.HeightProperty);
            return;
        }

        LogPanel.Height = Math.Clamp(available * ratio, MinLogPanelHeight, Math.Max(MinLogPanelHeight, available - MinGridHeight));
    }

    /// <summary>最小日志面板高度，保证标题栏与至少几行日志可见。</summary>
    private const double MinLogPanelHeight = 120;

    /// <summary>任务列表最少保留的高度，避免被拖到不可见。</summary>
    private const double MinGridHeight = 96;

    private bool _splitterDragging;
    private double _dragStartY;
    private double _dragStartHeight;

    private void OnSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (_viewModel?.IsLogExpanded != true) return;

        _splitterDragging = true;
        _dragStartY = e.GetPosition(this).Y;
        _dragStartHeight = LogPanel.Bounds.Height > 0 ? LogPanel.Bounds.Height : MinLogPanelHeight;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_splitterDragging) return;

        // 向上拖动（Y 变小）→ 日志更高；向下拖动 → 日志更矮。
        var delta = _dragStartY - e.GetPosition(this).Y;
        var available = ContentGrid.Bounds.Height;
        if (available <= 0) return;

        var maxHeight = Math.Max(MinLogPanelHeight, available - MinGridHeight);
        var height = Math.Clamp(_dragStartHeight + delta, MinLogPanelHeight, maxHeight);

        LogPanel.Height = height;
        _viewModel?.SetLogPanelRatio(height / available);
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object? sender, PointerReleasedEventArgs e) => EndSplitterDrag(e.Pointer);

    private void OnSplitterCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndSplitterDrag(null);

    private void EndSplitterDrag(IPointer? pointer)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        pointer?.Capture(null);
        _viewModel?.Save();
    }

    /// <summary>让表格选中与视图模型保持一致（列表重建后表格会丢失选中）。</summary>
    private void SyncGridSelection()
    {
        if (_viewModel?.SelectedItem is not { } target) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel.FilteredItems.Contains(target) && !ReferenceEquals(DownloadGrid.SelectedItem, target))
                DownloadGrid.SelectedItem = target;
        }, DispatcherPriority.Background);
    }

    /// <summary>任务切换后重新挂接日志列表（新日志到达时自动滚动到底部）。</summary>
    private void BindLogList()
    {
        if (_boundLog is not null)
            _boundLog.Entries.CollectionChanged -= OnLogEntriesChanged;

        _boundLog = _viewModel?.SelectedTaskLog;
        if (_boundLog is not null)
            _boundLog.Entries.CollectionChanged += OnLogEntriesChanged;

        ScrollLogToEnd();
    }

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScrollLogToEnd();

    /// <summary>日志始终显示最新的条目。</summary>
    private void ScrollLogToEnd()
    {
        // 等列表完成本轮的布局更新后再滚动，避免滚到旧的末尾。
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var count = LogList.ItemCount;
            if (count > 0)
                LogList.ScrollIntoView(count - 1);
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>“速度”列仅在“下载中”列表显示，已完成列表不显示。</summary>
    private void UpdateSpeedColumnVisibility()
    {
        if (_speedColumn is null && DownloadGrid.Columns.Count > SpeedColumnIndex)
            _speedColumn = DownloadGrid.Columns[SpeedColumnIndex];

        if (_speedColumn is not null)
            _speedColumn.IsVisible = _viewModel?.SelectedStatus?.Name == "下载中";
    }

    private void OnCellsPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (e.PointerPressedEventArgs.GetCurrentPoint(this).Properties.IsRightButtonPressed
            && e.Row.DataContext is DownloadItem item
            && DataContext is DownloadViewModel vm)
        {
            vm.SelectedItem = item;
        }
    }

    private void OnExit(object? sender, RoutedEventArgs e)
    {
        if (DataContext is DownloadViewModel vm) vm.Save();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void OnAbout(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            new AboutDialog().ShowDialog(owner);
    }

    private void OnOptions(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            new OptionsDialog().ShowDialog(owner);
    }

    private void OnAccelerator(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            var vm = DataContext as DownloadViewModel;
            new AcceleratorDialog(vm).ShowDialog(owner);
        }
    }

    private async void OnCheckUpdate(object? sender, RoutedEventArgs e)
    {
        UpdateInfo? updateInfo;
        try
        {
            updateInfo = await FetchUpdateInfoAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageDialog(Localization.T("Loc_Menu_CheckUpdate"), Localization.T("Loc_Msg_CheckUpdateFailed") + ex.Message);
            return;
        }

        if (updateInfo == null)
        {
            await ShowMessageDialog(Localization.T("Loc_Menu_CheckUpdate"), Localization.T("Loc_Msg_UpdateParseFailed"));
            return;
        }

        var downloadKey = GetPlatformDownloadKey();
        if (downloadKey == null)
        {
            await ShowMessageDialog(Localization.T("Loc_Menu_CheckUpdate"), Localization.T("Loc_Msg_UnsupportedOs"));
            return;
        }

        var platformInfo = updateInfo.GetPlatformInfo(downloadKey);
        if (platformInfo == null)
        {
            await ShowMessageDialog(Localization.T("Loc_Menu_CheckUpdate"), Localization.T("Loc_Msg_NoPlatformUpdate"));
            return;
        }

        var localVersionCode = AppVersion.VersionCode;
        if (localVersionCode >= platformInfo.VersionCode)
        {
            await ShowMessageDialog(Localization.T("Loc_Menu_CheckUpdate"), Localization.T("Loc_Msg_UpdateLatest"));
            return;
        }

        await ShowUpdateDialog(updateInfo, downloadKey, platformInfo);
    }

    /// <summary>更新信息地址：官方 HTTP 地址优先，Gitee 仓库的 HTTPS 副本作为回退。</summary>
    private static readonly string[] UpdateInfoUrls =
    {
        "http://download.10qu.com.cn/bool-download/update.json",
        "https://gitee.com/riverbird/bool-download/raw/master/scripts/update.json",
    };

    /// <summary>
    /// 获取更新信息：依次尝试各地址，并分别尝试“使用系统代理”与“直连”两种方式，
    /// 任一组合成功即返回。全部失败时抛出汇总异常，便于定位具体的网络故障点。
    /// </summary>
    private static async Task<UpdateInfo?> FetchUpdateInfoAsync()
    {
        var failures = new List<string>();

        foreach (var url in UpdateInfoUrls)
        {
            foreach (var useProxy in new[] { true, false })
            {
                try
                {
                    using var handler = new HttpClientHandler { UseProxy = useProxy };
                    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
                    var json = await http.GetStringAsync(url);
                    // 服务器返回的内容带 BOM，GetStringAsync 在部分环境下会保留，显式去除。
                    var info = JsonSerializer.Deserialize<UpdateInfo>(json.TrimStart('\uFEFF'), BoolDownload.Services.AppJsonContext.Default.UpdateInfo);
                    return info;
                }
                catch (Exception ex)
                {
                    var detail = ex is HttpRequestException && ex.InnerException is not null
                        ? ex.InnerException.Message
                        : ex.Message;
                    failures.Add($"{(useProxy ? "代理" : "直连")} {url} => {detail}");
                }
            }
        }

        throw new InvalidOperationException(string.Join(" | ", failures));
    }

    private static string? GetPlatformDownloadKey()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && RuntimeInformation.OSArchitecture == Architecture.X64)
            return "windows_x64";

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return null;

        var arch = RuntimeInformation.OSArchitecture;
        var isDebian = IsDebianBased();
        var isRpm = IsRpmBased();

        if (isDebian && arch == Architecture.X64) return "deb_x64";
        if (isDebian && arch == Architecture.Arm64) return "deb_arm64";
        if (isRpm && arch == Architecture.X64) return "rpm_x64";
        if (isRpm && arch == Architecture.Arm64) return "rpm_arm64";

        return null;
    }

    private static bool IsDebianBased()
    {
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                var lines = File.ReadAllLines("/etc/os-release");
                foreach (var line in lines)
                {
                    if (line.StartsWith("ID=", StringComparison.Ordinal))
                    {
                        var id = line.Substring(3).Trim('"', ' ');
                        return id is "debian" or "ubuntu" or "linuxmint" or "pop" or "kali" or "elementary" or "zorin" or "raspbian";
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool IsRpmBased()
    {
        try
        {
            if (File.Exists("/etc/os-release"))
            {
                var lines = File.ReadAllLines("/etc/os-release");
                foreach (var line in lines)
                {
                    if (line.StartsWith("ID=", StringComparison.Ordinal))
                    {
                        var id = line.Substring(3).Trim('"', ' ');
                        return id is "fedora" or "rhel" or "centos" or "rocky" or "alma" or "ol" or "opensuse" or "sles";
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private IBrush? ThemeBrush(string key) => this.FindResource(key) as IBrush;

    private async Task ShowMessageDialog(string title, string message)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new Window
        {
            Title = title,
            Width = 420,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = ThemeBrush("DialogBackgroundBrush")
        };

        var okButton = new Button
        {
            Content = Localization.T("Loc_Btn_Ok"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 24, 20),
            MinWidth = 88,
            Height = 32
        };
        okButton.Classes.Add("accent");
        okButton.Click += (_, _) => dialog.Close();
        var panel = new DockPanel();
        DockPanel.SetDock(okButton, Dock.Bottom);
        panel.Children.Add(okButton);
        panel.Children.Add(new TextBlock
        {
            Text = message,
            Margin = new Thickness(24, 20, 24, 0),
            TextWrapping = TextWrapping.Wrap
        });
        dialog.Content = panel;
        dialog.KeyDown += (_, k) => { if (k.Key == Key.Escape) dialog.Close(); };

        await dialog.ShowDialog(owner);
    }

    private async Task ShowUpdateDialog(UpdateInfo info, string downloadKey, PlatformInfo platformInfo)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        var titleText = new TextBlock
        {
            Text = info.UpdatePrompt?.Title ?? Localization.T("Loc_Msg_NewVersionAvailable"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(24, 20, 24, 8),
            TextWrapping = TextWrapping.Wrap
        };

        var messageText = new TextBlock
        {
            Text = info.UpdatePrompt?.Message ?? "",
            Margin = new Thickness(24, 0, 24, 12),
            TextWrapping = TextWrapping.Wrap
        };

        var changelogText = string.Join(Environment.NewLine, info.Changelog?.Select(c => "• " + c) ?? []);
        var changelogBox = new TextBox
        {
            Text = changelogText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24, 0, 24, 12),
            Height = 150
        };

        var line1 = new Border
        {
            Height = 1,
            Background = ThemeBrush("DividerBrush"),
            Margin = new Thickness(24, 0, 24, 8)
        };

        var notesText = new TextBlock
        {
            Text = info.Notes ?? "",
            Margin = new Thickness(24, 0, 24, 8),
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("MutedTextBrush")
        };

        var line2 = new Border
        {
            Height = 1,
            Background = ThemeBrush("DividerBrush"),
            Margin = new Thickness(24, 0, 24, 12)
        };

        var upgradeButton = new Button
        {
            Content = Localization.T("Loc_Btn_Upgrade"),
            MinWidth = 88,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(24, 0, 8, 20)
        };
        upgradeButton.Classes.Add("accent");

        var cancelButton = new Button
        {
            Content = Localization.T("Loc_Btn_Cancel"),
            MinWidth = 88,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 24, 20)
        };
        cancelButton.Classes.Add("secondary");

        var dialog = new Window
        {
            Title = Localization.T("Loc_Menu_CheckUpdate"),
            Width = 500,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = ThemeBrush("DialogBackgroundBrush")
        };

        upgradeButton.Click += async (_, _) =>
        {
            var url = platformInfo.Download?.Url;
            if (!string.IsNullOrEmpty(url))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch { }
            }
            dialog.Close();
        };

        cancelButton.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, k) => { if (k.Key == Key.Escape) dialog.Close(); };

        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(titleText);
        stack.Children.Add(messageText);
        stack.Children.Add(changelogBox);
        stack.Children.Add(line1);
        stack.Children.Add(notesText);
        stack.Children.Add(line2);

        var buttonPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttonPanel.Children.Add(upgradeButton);
        buttonPanel.Children.Add(cancelButton);
        var buttonHost = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(buttonPanel, Dock.Bottom);
        buttonHost.Children.Add(buttonPanel);

        var root = new DockPanel();
        DockPanel.SetDock(buttonHost, Dock.Bottom);
        root.Children.Add(buttonHost);
        root.Children.Add(stack);

        dialog.Content = root;

        await dialog.ShowDialog(owner);
    }
}
