using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using MonoTorrent;
using Avalonia.Threading;
using BoolDownload.Services;
using BoolDownload.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentIcons.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunlei.XlDl;

namespace BoolDownload.ViewModels;

/// <summary>侧栏状态分类项。</summary>
public partial class StatusItem : ViewModelBase
{
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial Icon Icon { get; set; }
    [ObservableProperty] public partial int Count { get; set; }
    public Func<DownloadItem, bool>? Matches { get; init; }

    /// <summary>分类的界面显示名，随语言切换刷新。</summary>
    public string DisplayName => Localization.StatusText(Name);

    public void RefreshDisplayName() => OnPropertyChanged(nameof(DisplayName));
}

public partial class DownloadItem : ViewModelBase
{
    [ObservableProperty] public partial string Status { get; set; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Done { get; set; }
    [ObservableProperty] public partial string Size { get; set; }
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string Speed { get; set; } = "0 B/s";
    [ObservableProperty] public partial DateTime AddedTime { get; set; }
    [ObservableProperty] public partial string Url { get; set; } = string.Empty;
    [ObservableProperty] public partial string SavePath { get; set; } = string.Empty;
    public ulong TaskId { get; set; }
    public int MaxConnections { get; set; }
    public DownloadEngine Engine { get; set; }

    /// <summary>状态的界面显示名；Status 保持内部中文状态值不变。</summary>
    public string StatusLabel => Localization.StatusText(Status);

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(StatusLabel));

    public void RefreshStatusLabel() => OnPropertyChanged(nameof(StatusLabel));
}

public partial class DownloadViewModel : ViewModelBase
{
    private readonly XunleiService _service = new();
    private readonly Dictionary<ulong, DownloadItem> _activeTasks = new();
    private readonly Dictionary<DownloadItem, NativeDownload> _nativeDownloads = new();
    private readonly Dictionary<DownloadItem, DownloaderDownload> _downloaderDownloads = new();
    private readonly Dictionary<DownloadItem, MagnetLinkDownload> _magnetDownloads = new();
    private readonly Dictionary<DownloadItem, TorrentDownload> _torrentDownloads = new();
    private DispatcherTimer? _timer;

    public ObservableCollection<StatusItem> StatusItems { get; } = new()
    {
        new() { Name = "下载中", Icon = Icon.ArrowDownload, Matches = i => i.Status != "已完成" && i.Status != "已删除" },
        new() { Name = "已完成", Icon = Icon.CheckmarkCircle, Matches = i => i.Status == "已完成" },
        new() { Name = "回收站", Icon = Icon.Recycle, Matches = i => i.Status == "已删除" },
    };

    public ObservableCollection<DownloadItem> Items { get; } = new();

    public ObservableCollection<DownloadItem> FilteredItems { get; } = new();

    [ObservableProperty] public partial StatusItem? SelectedStatus { get; set; }

    [ObservableProperty] public partial DownloadItem? SelectedItem { get; set; }

    /// <summary>当前选中的是否为“已完成”列表（用于切换右击菜单布局）。</summary>
    [ObservableProperty] public partial bool IsCompletedList { get; set; }

    [ObservableProperty] public partial string UploadSpeed { get; set; } = FormatSpeed(0);

    [ObservableProperty] public partial string DownloadSpeed { get; set; } = FormatSpeed(0);

    private DateTime _lastSaveUtc = DateTime.UtcNow;

    public DownloadViewModel()
    {
        SelectedStatus = StatusItems[0];
        Localization.LanguageChanged += (_, _) => RefreshLocalizedTexts();
        // 不使用 ConfigureAwait(false)：确保恢复流程的后续操作回到 UI 线程，
        // 满足 Avalonia 的 UI 线程规则。
        _ = LoadSavedTasksAsync();
    }

    /// <summary>语言切换后刷新所有由状态值派生的显示文本。</summary>
    private void RefreshLocalizedTexts()
    {
        foreach (var status in StatusItems)
            status.RefreshDisplayName();
        foreach (var item in Items)
            item.RefreshStatusLabel();
    }

    partial void OnSelectedStatusChanged(StatusItem? value)
    {
        IsCompletedList = value?.Name == "已完成";
        Refresh();
    }

    partial void OnSelectedItemChanged(DownloadItem? value) => RefreshCommandStates();

    private void OnDownloadItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadItem.Status))
        {
            Refresh();
            Save();
        }
    }

    private async Task LoadSavedTasksAsync()
    {
        try
        {
            var saved = DownloadTaskStore.Load();
            if (saved.Count == 0) return;

            foreach (var s in saved)
            {
                var item = new DownloadItem
                {
                    Status = s.Status,
                    Name = s.Name,
                    Done = s.Done,
                    Size = s.Size,
                    Progress = Math.Clamp(s.Progress, 0, 100),
                    AddedTime = s.AddedTime,
                    Url = s.Url,
                    SavePath = s.SavePath,
                    TaskId = s.TaskId,
                    MaxConnections = s.MaxConnections,
                    Engine = s.Engine,
                };
                item.PropertyChanged += OnDownloadItemChanged;
                Items.Add(item);
            }

            Refresh();

            var pending = Items.Where(i => i.Status is not "已完成" and not "已删除").ToList();
            if (pending.Count == 0) return;

            // 仅当存在迅雷引擎任务时才需要登录，原生引擎任务无需登录。
            var loggedIn = !pending.Any(i => i.Engine == DownloadEngine.Xunlei);
            if (!loggedIn)
                loggedIn = await _service.EnsureLoggedInAsync();

            foreach (var item in pending)
            {
                if (item.Engine == DownloadEngine.Native)
                {
                    ResumeNativeDownload(item);
                    continue;
                }

                if (item.Engine == DownloadEngine.Downloader)
                {
                    ResumeDownloaderDownload(item);
                    continue;
                }

                if (item.Engine == DownloadEngine.Magnet)
                {
                    ResumeMagnetDownload(item);
                    continue;
                }

                if (item.Engine == DownloadEngine.Torrent)
                {
                    ResumeTorrentDownload(item);
                    continue;
                }

                if (!loggedIn)
                {
                    item.Status = "登录失败";
                    continue;
                }

                var (result, taskId) = _service.CreateTask(item.Url, item.SavePath, item.Name);
                if (result != XLConstants.ErrorSuccess || taskId == 0)
                {
                    item.Status = "恢复失败";
                    continue;
                }

                item.TaskId = taskId;
                _activeTasks[taskId] = item;
                item.Status = _service.StartTask(taskId) == XLConstants.ErrorSuccess
                    ? "启动中"
                    : "启动失败";
                EnsureTimerRunning();
            }

            Save();
        }
        catch (Exception)
        {
            // Ignore loading failures.
        }
    }

    public void Save()
    {
        _lastSaveUtc = DateTime.UtcNow;
        DownloadTaskStore.Save(Items.Select(i => new SavedDownloadTask
        {
            Status = i.Status,
            Name = i.Name,
            Done = i.Done,
            Size = i.Size,
            Progress = i.Progress,
            AddedTime = i.AddedTime,
            Url = i.Url,
            SavePath = i.SavePath,
            TaskId = i.TaskId,
            MaxConnections = i.MaxConnections,
            Engine = i.Engine,
        }).ToList());
    }

    private void TrySaveProgress()
    {
        if ((DateTime.UtcNow - _lastSaveUtc).TotalSeconds < 2) return;
        Save();
    }

    public void Refresh()
    {
        UpdateCounts();

        var selected = SelectedStatus;
        FilteredItems.Clear();
        if (selected is null) return;

        IEnumerable<DownloadItem> matching = Items
            .Where(i => selected.Matches?.Invoke(i) ?? true);

        // “已完成”列表按添加时间降序排列。
        if (selected.Name == "已完成")
            matching = matching.OrderByDescending(i => i.AddedTime);

        foreach (var item in matching)
            FilteredItems.Add(item);
    }

    private void UpdateCounts()
    {
        foreach (var status in StatusItems)
        {
            var count = 0;
            if (status.Matches is not null)
            {
                foreach (var item in Items)
                    if (status.Matches(item)) count++;
            }
            status.Count = count;
        }
    }

    [RelayCommand]
    private async Task NewDownload()
    {
        var owner = GetMainWindow();
        if (owner is null) return;

        var dialogVm = new NewDownloadViewModel();

        // 读取剪切板内容，若为以 http/https/ftp/ftps/thunder 开头的下载链接则预填。
        if (owner.Clipboard is not null)
        {
            try
            {
                var clip = await owner.Clipboard.TryGetTextAsync();
                if (!string.IsNullOrWhiteSpace(clip) && IsDownloadLink(clip))
                    dialogVm.Url = clip!.Trim();
            }
            catch
            {
                // 读取剪切板失败时忽略，对话框保持空白。
            }
        }

        var dialog = new NewDownloadDialog { DataContext = dialogVm };
        var ok = await dialog.ShowDialog<bool>(owner);
        if (!ok) return;

        if (string.IsNullOrWhiteSpace(dialogVm.SelectedFolder)) return;

        await CreateDownloadAsync(dialogVm);
    }

    /// <summary>
    /// 根据“创建新下载”对话框的视图模型创建并启动一个下载任务。
    /// 解析迅雷专用链、补全文件名后加入列表，并按所选引擎开始下载。
    /// </summary>
    public async Task CreateDownloadAsync(NewDownloadViewModel vm)
    {
        if (vm is null) return;

        var url = vm.Url.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;

        // 将 thunder:// 迅雷专用链接解析还原为普通 http/https 直链。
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

        if (string.IsNullOrWhiteSpace(vm.SelectedFolder)) return;

        var item = new DownloadItem
        {
            Status = "创建中",
            Name = vm.FileName,
            Url = vm.Url,
            SavePath = vm.SelectedFolder,
            Done = "0 B",
            Size = "",
            Progress = 0,
            AddedTime = DateTime.Now,
            MaxConnections = (int)vm.MaxConnections,
            Engine = vm.Engine,
        };
        item.PropertyChanged += OnDownloadItemChanged;
        Items.Add(item);
        Refresh();
        Save();

        // 原生下载引擎（HttpClient / Downloader）：直接分段下载，无需迅雷 SDK。
        if (vm.Engine == DownloadEngine.Native)
        {
            StartNativeDownload(item, vm.SelectedFolder, vm.FileName, (int)vm.MaxConnections);
            return;
        }

        if (vm.Engine == DownloadEngine.Downloader)
        {
            StartDownloaderDownload(item, vm.SelectedFolder, vm.FileName, (int)vm.MaxConnections);
            return;
        }

        try
        {
            var loggedIn = await _service.EnsureLoggedInAsync();
            if (!loggedIn)
            {
                item.Status = "登录失败";
                return;
            }

            var (result, taskId) = _service.CreateTask(
                vm.Url,
                vm.SelectedFolder,
                vm.FileName);
            if (result != XLConstants.ErrorSuccess || taskId == 0)
            {
                item.Status = "创建失败";
                return;
            }

            item.TaskId = taskId;
            _activeTasks[taskId] = item;
            item.Status = "启动中";

            if (_service.StartTask(taskId) != XLConstants.ErrorSuccess)
                item.Status = "启动失败";

            EnsureTimerRunning();
        }
        catch (Exception)
        {
            item.Status = "下载失败";
        }
    }

    /// <summary>判断给定文本是否为下载链接（以 http/https/ftp/ftps/thunder 开头，大小写不敏感）。</summary>
    private static bool IsDownloadLink(string text)
    {
        var t = text.Trim();
        return t.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("ftp", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("thunder", StringComparison.OrdinalIgnoreCase);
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

/// <summary>弹出“创建磁力链接下载”对话框，确认后创建并开始磁力链接下载任务。</summary>
    [RelayCommand]
    private async Task NewMagnetLink()
    {
        var owner = GetMainWindow();
        if (owner is null) return;

        var dialogVm = new NewMagnetLinkViewModel();

        // 读取剪切板内容，若为 magnet 磁力链接则预填。
        if (owner.Clipboard is not null)
        {
            try
            {
                var clip = await owner.Clipboard.TryGetTextAsync();
                if (!string.IsNullOrWhiteSpace(clip)
                    && clip.TrimStart().StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                    dialogVm.MagnetUrl = clip.Trim();
            }
            catch
            {
                // 读取剪切板失败时忽略，对话框保持空白。
            }
        }

        var dialog = new NewMagnetLinkDialog { DataContext = dialogVm };
        var ok = await dialog.ShowDialog<bool>(owner);
        if (!ok) return;

        if (string.IsNullOrWhiteSpace(dialogVm.SelectedFolder)) return;

        var item = new DownloadItem
        {
            Status = "创建中",
            Name = string.IsNullOrWhiteSpace(dialogVm.FileName) ? Localization.T("Loc_Msg_MagnetTaskName") : dialogVm.FileName,
            Url = dialogVm.MagnetUrl.Trim(),
            SavePath = dialogVm.SelectedFolder,
            Done = "0 B",
            Size = "",
            Progress = 0,
            AddedTime = DateTime.Now,
            MaxConnections = (int)dialogVm.MaxConnections,
        };
        item.PropertyChanged += OnDownloadItemChanged;
        Items.Add(item);
        Refresh();
        Save();

        // 磁力链接引擎（MonoTorrent）：名称留空时由种子元数据决定。
        StartMagnetDownload(item, dialogVm.SelectedFolder,
            string.IsNullOrWhiteSpace(dialogVm.FileName) ? null : dialogVm.FileName,
            (int)dialogVm.MaxConnections);

// 等待磁力元数据就绪，弹出文件列表确认对话框
        try
        {
            var magnet = _magnetDownloads[item];
            await magnet.MetadataReadyTask;
            // 元数据就绪，显示文件信息对话框
            await ShowMagnetInfoDialog(item, magnet, owner);
        }
        catch (Exception)
        {
            // 超时或错误：直接继续下载，不弹出对话框
            if (item.Status is "创建中" or "等待" or "获取元数据中")
                item.Status = "下载中";
        }
    }

    /// <summary>
    /// 显示磁力链接文件信息确认对话框。
    /// </summary>
    private async Task ShowMagnetInfoDialog(DownloadItem item, MagnetLinkDownload download, Window owner)
    {
        // 获取已就绪的元数据
        string? name = download.Name;
        long totalBytes = download.TotalBytes;
        string? containingDirectory = download.ContainingDirectory;

        // 如果metadata尚未就绪，则等待片刻后再显示
        if (string.IsNullOrEmpty(name) || totalBytes < 0)
        {
            // 等待最多5秒让metadata就绪
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await download.MetadataReadyTask.WaitAsync(cts.Token);
                name = download.Name;
                totalBytes = download.TotalBytes;
            }
            catch
            {
                // 超时，使用可用信息
            }
        }

        var infoVm = new MagnetInfoViewModel
        {
            TorrentName = name ?? Localization.T("Loc_Msg_MagnetTaskName"),
            MagnetUrl = item.Url,
            SelectedFolder = item.SavePath,
            MaxConnections = (decimal)item.MaxConnections,
        };

        // 如果有文件信息，从磁力管理器提取文件列表
        if (totalBytes > 0 && download.Manager is { } manager)
        {
            try
            {
                var torrent = manager.Torrent;
                if (torrent is not null)
                {
                    foreach (var f in torrent.Files)
                    {
                        infoVm.Files.Add(new MagnetFileEntry
                        {
                            Path = f.Path,
                            Length = f.Length,
                        });
                    }
                    // 如果有父目录，预先添加目录条目
                    if (!string.IsNullOrEmpty(containingDirectory))
                    {
                        var dirName = Path.GetDirectoryName(containingDirectory);
                        if (!string.IsNullOrEmpty(dirName))
                        {
                            infoVm.Files.Insert(0, new MagnetFileEntry { Path = dirName, Length = 0 });
                        }
                    }
                }
            }
            catch { /* 忽略，使用空文件列表 */ }
        }

        var dlg = new MagnetInfoDialog { DataContext = infoVm };
        var confirm = await dlg.ShowDialog<bool>(owner);
        if (!confirm) return;

        // 用户确认后，确保状态正确更新
        if (item.Status is "创建中" or "等待" or "获取元数据中")
            item.Status = "下载中";
    }

    /// <summary>
    /// 弹出“打开BT种子”流程：先选择 .torrent 文件，解析后展示种子内文件列表，
    /// 用户确认后将 BT 下载任务加入列表并开始下载。
    /// </summary>
    [RelayCommand]
    private async Task NewTorrent()
    {
        var owner = GetMainWindow();
        if (owner is null) return;

        // 1. 选择 .torrent 文件
        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Localization.T("Loc_Picker_TorrentTitle"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Localization.T("Loc_Picker_TorrentFilter")) { Patterns = new[] { "*.torrent" } },
                },
            });
        }
        catch (Exception)
        {
            return;
        }

        var file = files.FirstOrDefault();
        if (file?.Path is not { } uri)
            return;
        var torrentPath = uri.IsFile ? uri.LocalPath : uri.OriginalString;

        // 2. 解析种子，列出文件（含文件夹层级）
        Torrent? torrent;
        try
        {
            torrent = await Task.Run(() => Torrent.TryLoad(torrentPath, out var t) ? t : null);
        }
        catch (Exception)
        {
            return;
        }
        if (torrent is null)
            return;

        var infoVm = new TorrentInfoViewModel
        {
            TorrentName = torrent.Name,
            FilePath = torrentPath,
        };
        foreach (var f in torrent.Files)
            infoVm.Files.Add(new TorrentFileEntry { Path = f.Path, Length = f.Length });

        // 3. 弹出确认对话框
        var dialog = new OpenTorrentDialog { DataContext = infoVm };
        var ok = await dialog.ShowDialog<bool>(owner);
        if (!ok) return;
        if (string.IsNullOrWhiteSpace(infoVm.SelectedFolder))
            return;

        var name = torrent.Name;
        var item = new DownloadItem
        {
            Status = "创建中",
            Name = name,
            Url = torrentPath,
            SavePath = infoVm.SelectedFolder,
            Done = "0 B",
            Size = "",
            Progress = 0,
            AddedTime = DateTime.Now,
            MaxConnections = (int)infoVm.MaxConnections,
            Engine = DownloadEngine.Torrent,
        };
        item.PropertyChanged += OnDownloadItemChanged;
        Items.Add(item);
        Refresh();
        Save();

        StartTorrentDownload(item, infoVm.SelectedFolder, name, (int)infoVm.MaxConnections);
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (SelectedItem is not { } item) return;

        if (item.Engine == DownloadEngine.Native)
        {
            if (_nativeDownloads.TryGetValue(item, out var download))
            {
                download.Start();
                item.Status = "下载中";
            }
            return;
        }

        if (item.Engine == DownloadEngine.Downloader)
        {
            if (_downloaderDownloads.TryGetValue(item, out var downloader))
            {
                if (downloader.State == NativeDownloadState.Paused)
                    downloader.Resume();
                else
                    downloader.Start();
                item.Status = "下载中";
            }
            return;
        }

        if (item.Engine == DownloadEngine.Magnet)
        {
            if (_magnetDownloads.TryGetValue(item, out var magnet))
            {
                if (magnet.State == NativeDownloadState.Paused)
                    magnet.Resume();
                else
                    magnet.Start();
                item.Status = "下载中";
            }
            return;
        }

        if (item.Engine == DownloadEngine.Torrent)
        {
            if (_torrentDownloads.TryGetValue(item, out var torrent))
            {
                if (torrent.State == NativeDownloadState.Paused)
                    torrent.Resume();
                else
                    torrent.Start();
                item.Status = "下载中";
            }
            return;
        }

        if (item.TaskId > 0)
            _service.StartTask(item.TaskId);
    }

    private bool CanStart()
    {
        if (SelectedItem is not { } item) return false;
        if (item.Engine == DownloadEngine.Native)
            return _nativeDownloads.TryGetValue(item, out var download) &&
                   download.State == NativeDownloadState.Paused;
        if (item.Engine == DownloadEngine.Downloader)
            return _downloaderDownloads.TryGetValue(item, out var downloader) &&
                   downloader.State == NativeDownloadState.Paused;
        if (item.Engine == DownloadEngine.Magnet)
            return _magnetDownloads.TryGetValue(item, out var magnet) &&
                   magnet.State == NativeDownloadState.Paused;
        if (item.Engine == DownloadEngine.Torrent)
            return _torrentDownloads.TryGetValue(item, out var torrent) &&
                   torrent.State == NativeDownloadState.Paused;
        return IsPaused(item);
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause()
    {
        if (SelectedItem is not { } item) return;

        if (item.Engine == DownloadEngine.Native)
        {
            if (_nativeDownloads.TryGetValue(item, out var download))
                download.Pause();
            return;
        }

        if (item.Engine == DownloadEngine.Downloader)
        {
            if (_downloaderDownloads.TryGetValue(item, out var downloader))
                downloader.Pause();
            return;
        }

        if (item.Engine == DownloadEngine.Magnet)
        {
            if (_magnetDownloads.TryGetValue(item, out var magnet))
                magnet.Pause();
            return;
        }

        if (item.Engine == DownloadEngine.Torrent)
        {
            if (_torrentDownloads.TryGetValue(item, out var torrent))
                torrent.Pause();
            return;
        }

        if (item.TaskId > 0)
            _service.StopTask(item.TaskId);
    }

    /// <summary>
    /// 右键菜单“重新下载”：无论当前任务是下载中、已完成还是下载失败，
    /// 均停止现有任务并清理残留文件，重置状态后按原引擎从头重新下载。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRedownload))]
    private void Redownload()
    {
        if (SelectedItem is not { } item) return;
        if (item.Status == "已删除") return;

        // 停止当前正在进行的下载（如有）。
        StopAndDispose(item);

        // 清理已存在的分片与最终文件，确保从头重新下载。
        switch (item.Engine)
        {
            case DownloadEngine.Native:
                DeleteNativeFiles(item, deleteFinal: true);
                break;
            case DownloadEngine.Downloader:
                DeleteDownloaderFiles(item, deleteFinal: true);
                break;
        }

        // 重置任务状态。
        item.Progress = 0;
        item.Done = "0 B";
        item.Size = "";
        item.Speed = "0 B/s";
        item.AddedTime = DateTime.Now;
        item.Status = "创建中";

        // 按原引擎重新创建并启动下载。
        switch (item.Engine)
        {
            case DownloadEngine.Native:
                StartNativeDownload(item, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
                break;
            case DownloadEngine.Downloader:
                StartDownloaderDownload(item, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
                break;
            case DownloadEngine.Magnet:
                StartMagnetDownload(item, item.SavePath, item.Name, item.MaxConnections);
                break;
            case DownloadEngine.Torrent:
                StartTorrentDownload(item, item.SavePath, item.Name, item.MaxConnections);
                break;
            default:
                // 迅雷引擎：重新创建任务并启动。
                var (result, taskId) = _service.CreateTask(item.Url, item.SavePath, item.Name);
                if (result != XLConstants.ErrorSuccess || taskId == 0)
                {
                    item.Status = "创建失败";
                    break;
                }

                item.TaskId = taskId;
                _activeTasks[taskId] = item;
                item.Status = _service.StartTask(taskId) == XLConstants.ErrorSuccess
                    ? "启动中"
                    : "启动失败";
                EnsureTimerRunning();
                break;
        }

        Refresh();
        RefreshCommandStates();
        Save();
    }

    private bool CanRedownload()
    {
        if (SelectedItem is not { } item) return false;
        return item.Status != "已删除";
    }

    /// <summary>停止并释放指定任务的下载对象（不移除列表条目）。</summary>
    private void StopAndDispose(DownloadItem item)
    {
        if (item.Engine == DownloadEngine.Native)
        {
            if (_nativeDownloads.TryGetValue(item, out var download))
            {
                download.Pause();
                _nativeDownloads.Remove(item);
                download.Dispose();
            }
        }
        else if (item.Engine == DownloadEngine.Downloader)
        {
            if (_downloaderDownloads.TryGetValue(item, out var downloader))
            {
                downloader.Pause();
                _downloaderDownloads.Remove(item);
                downloader.Dispose();
            }
        }
        else if (item.Engine == DownloadEngine.Magnet)
        {
            if (_magnetDownloads.TryGetValue(item, out var magnet))
            {
                magnet.Pause();
                _magnetDownloads.Remove(item);
                magnet.Dispose();
            }
        }
        else if (item.Engine == DownloadEngine.Torrent)
        {
            if (_torrentDownloads.TryGetValue(item, out var torrent))
            {
                torrent.Pause();
                _torrentDownloads.Remove(item);
                torrent.Dispose();
            }
        }
        else if (item.TaskId > 0)
        {
            _service.StopTask(item.TaskId);
            _activeTasks.Remove(item.TaskId);
        }
    }

    private bool CanPause()
    {
        if (SelectedItem is not { } item) return false;
        if (item.Engine == DownloadEngine.Native)
            return _nativeDownloads.TryGetValue(item, out var download) &&
                   download.State == NativeDownloadState.Downloading;
        if (item.Engine == DownloadEngine.Downloader)
            return _downloaderDownloads.TryGetValue(item, out var downloader) &&
                   downloader.State == NativeDownloadState.Downloading;
        if (item.Engine == DownloadEngine.Magnet)
            return _magnetDownloads.TryGetValue(item, out var magnet) &&
                   magnet.State == NativeDownloadState.Downloading;
        if (item.Engine == DownloadEngine.Torrent)
            return _torrentDownloads.TryGetValue(item, out var torrent) &&
                   torrent.State == NativeDownloadState.Downloading;
        return IsDownloading(item);
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (SelectedItem is not { } item) return;

        var owner = GetMainWindow();
        if (owner is null) return;

        var confirm = new DeleteConfirmDialog();
        var ok = await confirm.ShowDialog<bool>(owner);
        if (!ok) return;

        if (item.Engine == DownloadEngine.Native)
        {
            if (_nativeDownloads.TryGetValue(item, out var download))
            {
                _nativeDownloads.Remove(item);
                await download.DeleteAsync(deleteFile: true);
                download.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteNativeFiles(item, deleteFinal: true);
            }

            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        if (item.Engine == DownloadEngine.Downloader)
        {
            if (_downloaderDownloads.TryGetValue(item, out var downloader))
            {
                _downloaderDownloads.Remove(item);
                await downloader.DeleteAsync(deleteFile: true);
                downloader.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteDownloaderFiles(item, deleteFinal: true);
            }

            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        if (item.Engine == DownloadEngine.Magnet)
        {
            if (_magnetDownloads.TryGetValue(item, out var magnet))
            {
                _magnetDownloads.Remove(item);
                try { await magnet.DeleteAsync(deleteFile: true); } catch { /* 忽略 */ }
                try { magnet.Dispose(); } catch { /* 忽略 */ }
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteMagnetFiles(item, deleteFinal: true);
            }

            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        if (item.Engine == DownloadEngine.Torrent)
        {
            if (_torrentDownloads.TryGetValue(item, out var torrent))
            {
                _torrentDownloads.Remove(item);
                await torrent.DeleteAsync(deleteFile: true);
                torrent.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteTorrentFiles(item, deleteFinal: true);
            }

            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        _service.DeleteTask(item.TaskId, deleteFile: true);
        _activeTasks.Remove(item.TaskId);
        item.PropertyChanged -= OnDownloadItemChanged;
        Items.Remove(item);
        Refresh();
        RefreshCommandStates();
        Save();
    }

    /// <summary>
    /// 右键菜单“删除”：下载中/已完成的任务移入回收站（状态标记为“已删除”），
    /// 已处于回收站的任务则直接删除条目。
    /// </summary>
    [RelayCommand]
    private void MoveToTrash()
    {
        if (SelectedItem is not { } item) return;

        // 已处于回收站（状态为“已删除”）：直接删除该条目。
        if (item.Status == "已删除")
        {
            if (item.Engine == DownloadEngine.Native)
            {
                if (_nativeDownloads.TryGetValue(item, out var download))
                {
                    _nativeDownloads.Remove(item);
                    download.Pause();
                    download.Dispose();
                }
            }
            else if (item.Engine == DownloadEngine.Downloader)
            {
                if (_downloaderDownloads.TryGetValue(item, out var downloader))
                {
                    _downloaderDownloads.Remove(item);
                    downloader.Pause();
                    downloader.Dispose();
                }
            }
            else if (item.Engine == DownloadEngine.Magnet)
            {
                if (_magnetDownloads.TryGetValue(item, out var magnet))
                {
                    _magnetDownloads.Remove(item);
                    magnet.Pause();
                    magnet.Dispose();
                }
            }
            else if (item.Engine == DownloadEngine.Torrent)
            {
                if (_torrentDownloads.TryGetValue(item, out var torrent))
                {
                    _torrentDownloads.Remove(item);
                    torrent.Pause();
                    torrent.Dispose();
                }
            }
            else
            {
                _activeTasks.Remove(item.TaskId);
            }

            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        // 正在下载的任务先停止下载（原生引擎暂停并保留分片，迅雷引擎停止任务）。
        if (IsActiveDownload(item))
        {
            if (item.Engine == DownloadEngine.Native)
            {
                if (_nativeDownloads.TryGetValue(item, out var download))
                {
                    download.Pause();
                    _nativeDownloads.Remove(item);
                }
            }
            else if (item.Engine == DownloadEngine.Downloader)
            {
                if (_downloaderDownloads.TryGetValue(item, out var downloader))
                {
                    downloader.Pause();
                    _downloaderDownloads.Remove(item);
                }
            }
            else if (item.Engine == DownloadEngine.Magnet)
            {
                if (_magnetDownloads.TryGetValue(item, out var magnet))
                {
                    magnet.Pause();
                    _magnetDownloads.Remove(item);
                }
            }
            else if (item.Engine == DownloadEngine.Torrent)
            {
                if (_torrentDownloads.TryGetValue(item, out var torrent))
                {
                    torrent.Pause();
                    _torrentDownloads.Remove(item);
                }
            }
            else if (item.TaskId > 0)
            {
                _service.StopTask(item.TaskId);
                // 停止轮询，避免轮询结果覆盖“已删除”状态。
                _activeTasks.Remove(item.TaskId);
            }
        }

        // 移入回收站。
        item.Status = "已删除";
        Refresh();
        RefreshCommandStates();
        Save();
    }

    /// <summary>使用原生下载引擎创建并开始一个下载任务。</summary>
    private void StartNativeDownload(DownloadItem item, string directory, string fileName, int segmentCount)
    {
        try
        {
            var download = new NativeDownload(item.Url, directory, fileName, segmentCount);
            _nativeDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnNativeProgress(download, item, p);
            download.Completed += (_, _) => OnNativeCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception)
        {
            item.Status = "下载失败";
        }
    }

    /// <summary>应用启动时恢复原生下载任务（断点续传）。</summary>
    private void ResumeNativeDownload(DownloadItem item)
    {
        try
        {
            var download = new NativeDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
            _nativeDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnNativeProgress(download, item, p);
            download.Completed += (_, _) => OnNativeCompleted(download, item);
            item.Status = "等待";
            download.Start();
        }
        catch (Exception)
        {
            item.Status = "恢复失败";
        }
    }

    /// <summary>原生下载进度上报（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnNativeProgress(NativeDownload download, DownloadItem item, NativeDownloadProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;
            // 任务已被移入回收站：不再更新其进度。
            if (item.Status == "已删除") return;

            item.Size = FormatBytes((ulong)Math.Max(0, progress.TotalBytes));
            item.Done = FormatBytes((ulong)Math.Max(0, progress.DownloadedBytes));
            if (progress.TotalBytes > 0)
                item.Progress = (double)progress.DownloadedBytes / progress.TotalBytes * 100;
            if (item.Status is "创建中" or "等待")
                item.Status = "下载中";

            item.Speed = FormatSpeed((ulong)Math.Max(0, progress.Speed));
            DownloadSpeed = item.Speed;
            TrySaveProgress();
        });
    }

    /// <summary>原生下载结束（完成/暂停/失败）处理（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnNativeCompleted(NativeDownload download, DownloadItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;

            switch (download.State)
            {
                case NativeDownloadState.Completed:
                    item.Size = FormatBytes((ulong)Math.Max(0, download.TotalBytes));
                    item.Done = item.Size;
                    item.Progress = 100;
                    item.Status = "已完成";
                    _nativeDownloads.Remove(item);
                    download.Dispose();
                    break;
                case NativeDownloadState.Paused:
                    item.Status = "已暂停";
                    break;
                default:
                    item.Status = "下载失败";
                    break;
            }

            item.Speed = "0 B/s";

            Refresh();
            RefreshCommandStates();
            Save();
        });
    }

    /// <summary>清理原生下载任务的残留分片与最终文件。</summary>
    private static void DeleteNativeFiles(DownloadItem item, bool deleteFinal)
    {
        try
        {
            if (Directory.Exists(item.SavePath))
            {
                foreach (var file in Directory.EnumerateFiles(item.SavePath, item.Name + ".part*"))
                    File.Delete(file);
            }

            if (deleteFinal)
            {
                var final = Path.Combine(item.SavePath, item.Name);
                if (File.Exists(final)) File.Delete(final);
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    /// <summary>使用 Downloader 下载引擎创建并开始一个下载任务。</summary>
    private void StartDownloaderDownload(DownloadItem item, string directory, string fileName, int segmentCount)
    {
        try
        {
            var download = new DownloaderDownload(item.Url, directory, fileName, segmentCount);
            _downloaderDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnDownloaderProgress(item, p);
            download.Completed += (_, _) => OnDownloaderCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception)
        {
            item.Status = "下载失败";
        }
    }

    /// <summary>应用启动时恢复 Downloader 下载任务（断点续传）。</summary>
    private void ResumeDownloaderDownload(DownloadItem item)
    {
        try
        {
            var download = new DownloaderDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
            _downloaderDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnDownloaderProgress(item, p);
            download.Completed += (_, _) => OnDownloaderCompleted(download, item);
            item.Status = "等待";
            download.Start();
        }
        catch (Exception)
        {
            item.Status = "恢复失败";
        }
    }

    /// <summary>Downloader 下载进度上报（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnDownloaderProgress(DownloadItem item, NativeDownloadProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;
            // 任务已被移入回收站：不再更新其进度。
            if (item.Status == "已删除") return;

            item.Size = FormatBytes((ulong)Math.Max(0, progress.TotalBytes));
            item.Done = FormatBytes((ulong)Math.Max(0, progress.DownloadedBytes));
            if (progress.TotalBytes > 0)
                item.Progress = (double)progress.DownloadedBytes / progress.TotalBytes * 100;
            if (item.Status is "创建中" or "等待")
                item.Status = "下载中";

            item.Speed = FormatSpeed((ulong)Math.Max(0, progress.Speed));
            DownloadSpeed = item.Speed;
            TrySaveProgress();
        });
    }

    /// <summary>Downloader 下载结束（完成/暂停/失败）处理（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnDownloaderCompleted(DownloaderDownload download, DownloadItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;

            // 任务已被移入回收站：不覆盖其状态，仅释放下载对象。
            if (item.Status == "已删除")
            {
                _downloaderDownloads.Remove(item);
                download.Dispose();
                return;
            }

            switch (download.State)
            {
                case NativeDownloadState.Completed:
                    item.Size = FormatBytes((ulong)Math.Max(0, download.TotalBytes));
                    item.Done = item.Size;
                    item.Progress = 100;
                    item.Status = "已完成";
                    _downloaderDownloads.Remove(item);
                    download.Dispose();
                    break;
                case NativeDownloadState.Paused:
                    item.Status = "已暂停";
                    break;
                default:
                    item.Status = "下载失败";
                    break;
            }

            item.Speed = "0 B/s";

            // 所有任务均不在下载时，下载速度置 0。
            if (!Items.Any(IsActiveDownload))
                DownloadSpeed = "0 B/s";

            Refresh();
            RefreshCommandStates();
            Save();
        });
    }

    /// <summary>清理 Downloader 下载任务的残留包文件与最终文件。</summary>
    private static void DeleteDownloaderFiles(DownloadItem item, bool deleteFinal)
    {
        try
        {
            var final = Path.Combine(item.SavePath, item.Name);
            var package = final + ".download";
            if (File.Exists(package)) File.Delete(package);

            if (deleteFinal && File.Exists(final)) File.Delete(final);
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    /// <summary>使用 BT 种子下载引擎（MonoTorrent）创建并开始一个下载任务。</summary>
    private void StartTorrentDownload(DownloadItem item, string directory, string? preferredName, int maxConnections)
    {
        try
        {
            var download = new TorrentDownload(item.Url, directory, preferredName, maxConnections);
            _torrentDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnTorrentProgress(item, p);
            download.Completed += (_, _) => OnTorrentCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception)
        {
            item.Status = "下载失败";
        }
    }

    /// <summary>应用启动时恢复 BT 种子下载任务（断点续传，已下载数据自动复用）。</summary>
    private void ResumeTorrentDownload(DownloadItem item)
    {
        try
        {
            var download = new TorrentDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
            _torrentDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnTorrentProgress(item, p);
            download.Completed += (_, _) => OnTorrentCompleted(download, item);
            item.Status = "等待";
            download.Start();
        }
        catch (Exception)
        {
            item.Status = "恢复失败";
        }
    }

    /// <summary>BT 种子下载进度上报（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnTorrentProgress(DownloadItem item, NativeDownloadProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;
            // 任务已被移入回收站：不再更新其进度。
            if (item.Status == "已删除") return;

            item.Size = FormatBytes((ulong)Math.Max(0, progress.TotalBytes));
            item.Done = FormatBytes((ulong)Math.Max(0, progress.DownloadedBytes));
            if (progress.TotalBytes > 0)
                item.Progress = (double)progress.DownloadedBytes / progress.TotalBytes * 100;
            if (item.Status is "创建中" or "等待")
                item.Status = "下载中";

            item.Speed = FormatSpeed((ulong)Math.Max(0, progress.Speed));
            DownloadSpeed = item.Speed;
            TrySaveProgress();
        });
    }

    /// <summary>BT 种子下载结束（完成/暂停/失败）处理（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnTorrentCompleted(TorrentDownload download, DownloadItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;

            // 任务已被移入回收站：不覆盖其状态，仅释放下载对象。
            if (item.Status == "已删除")
            {
                _torrentDownloads.Remove(item);
                download.Dispose();
                return;
            }

            switch (download.State)
            {
                case NativeDownloadState.Completed:
                    item.Size = FormatBytes((ulong)Math.Max(0, download.TotalBytes));
                    item.Done = item.Size;
                    item.Progress = 100;
                    item.Status = "已完成";
                    // 种子任务名以种子元数据中的真实名称为准。
                    if (!string.IsNullOrWhiteSpace(download.Name))
                        item.Name = download.Name;
                    _torrentDownloads.Remove(item);
                    download.Dispose();
                    break;
                case NativeDownloadState.Paused:
                    item.Status = "已暂停";
                    break;
                default:
                    item.Status = "下载失败";
                    break;
            }

            item.Speed = "0 B/s";

            // 所有任务均不在下载时，下载速度置 0。
            if (!Items.Any(IsActiveDownload))
                DownloadSpeed = "0 B/s";

            Refresh();
            RefreshCommandStates();
            Save();
        });
    }

    /// <summary>清理 BT 种子下载的残留文件与最终文件（种子名目录或单文件）。</summary>
    private static void DeleteTorrentFiles(DownloadItem item, bool deleteFinal)
    {
        try
        {
            // MonoTorrent 下载内容位于 保存目录/种子名 目录（多文件）或文件（单文件）。
            var target = Path.Combine(item.SavePath, item.Name);
            if (deleteFinal)
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                else if (File.Exists(target))
                    File.Delete(target);
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    /// <summary>使用磁力链接引擎（MonoTorrent）创建并开始一个下载任务。</summary>
    private void StartMagnetDownload(DownloadItem item, string directory, string? preferredName, int maxConnections)
    {
        try
        {
            var download = new MagnetLinkDownload(item.Url, directory, preferredName, maxConnections);
            _magnetDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnMagnetProgress(item, p);
            download.Completed += (_, _) => OnMagnetCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception)
        {
            item.Status = "下载失败";
        }
    }

    /// <summary>应用启动时恢复磁力链接下载任务（断点续传，metadata 与已下载数据自动复用）。</summary>
    private void ResumeMagnetDownload(DownloadItem item)
    {
        try
        {
            var download = new MagnetLinkDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections));
            _magnetDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnMagnetProgress(item, p);
            download.Completed += (_, _) => OnMagnetCompleted(download, item);
            item.Status = "等待";
            download.Start();
        }
        catch (Exception)
        {
            item.Status = "恢复失败";
        }
    }

    /// <summary>磁力链接下载进度上报（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnMagnetProgress(DownloadItem item, NativeDownloadProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;
            // 任务已被移入回收站：不再更新其进度。
            if (item.Status == "已删除") return;

            // 使用底层监控的已接收字节数作为下载大小（metadata未就绪时总大小未知）
            if (progress.TotalBytes <= 0)
            {
                // metadata未就绪：显示已接收字节，但进度百分比暂 unavailable
                item.Size = FormatBytes((ulong)Math.Max(0, progress.DownloadedBytes));
                if (progress.DownloadedBytes > 0)
                    item.Done = FormatBytes((ulong)progress.DownloadedBytes);
                else
                    item.Done = FormatBytes((ulong)Math.Max(0, progress.TotalBytes));
                item.Progress = 0;
            }
            else
            {
                item.Size = FormatBytes((ulong)Math.Max(0, progress.TotalBytes));
                item.Done = FormatBytes((ulong)Math.Max(0, progress.DownloadedBytes));
                if (progress.TotalBytes > 0)
                    item.Progress = (double)progress.DownloadedBytes / progress.TotalBytes * 100;
            }

            // metadata 下载中显示"获取元数据中"，避免"下载中"无进度的错觉。
            if (progress.IsMetadataWaiting)
            {
                if (item.Status is "创建中" or "等待" or "下载中")
                    item.Status = "获取元数据中";
            }
            else if (item.Status is "创建中" or "等待" or "获取元数据中")
            {
                item.Status = "下载中";
            }

            item.Speed = FormatSpeed((ulong)Math.Max(0, progress.Speed));
            DownloadSpeed = item.Speed;
            TrySaveProgress();
        });
    }

    /// <summary>磁力链接下载结束（完成/暂停/失败）处理（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnMagnetCompleted(MagnetLinkDownload download, DownloadItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;

            // 任务已被移入回收站：不覆盖其状态，仅释放下载对象。
            if (item.Status == "已删除")
            {
                _magnetDownloads.Remove(item);
                download.Dispose();
                return;
            }

            switch (download.State)
            {
                case NativeDownloadState.Completed:
                    item.Size = FormatBytes((ulong)Math.Max(0, download.TotalBytes));
                    item.Done = item.Size;
                    item.Progress = 100;
                    item.Status = "已完成";
                    // 磁力链接任务名以种子元数据中的真实名称为准。
                    if (!string.IsNullOrWhiteSpace(download.Name))
                        item.Name = download.Name;
                    _magnetDownloads.Remove(item);
                    download.Dispose();
                    break;
                case NativeDownloadState.Paused:
                    item.Status = "已暂停";
                    break;
                default:
                    item.Status = "下载失败";
                    break;
            }

            item.Speed = "0 B/s";

            // 所有任务均不在下载时，下载速度置 0。
            if (!Items.Any(IsActiveDownload))
                DownloadSpeed = "0 B/s";

            Refresh();
            RefreshCommandStates();
            Save();
        });
    }

    /// <summary>清理磁力链接下载的残留文件与最终文件（种子名目录或单文件）。</summary>
    private static void DeleteMagnetFiles(DownloadItem item, bool deleteFinal)
    {
        try
        {
            // MonoTorrent 下载内容位于 保存目录/种子名 目录（多文件）或文件（单文件）。
            var target = Path.Combine(item.SavePath, item.Name);
            if (deleteFinal)
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                else if (File.Exists(target))
                    File.Delete(target);
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    [RelayCommand]
    private async Task CopyLink()
    {
        if (SelectedItem is not { } item) return;

        var window = GetMainWindow();
        if (window is null) return;

        if (window.Clipboard is not null)
            await window.Clipboard.SetTextAsync(item.Url);
    }

    [RelayCommand]
    private async Task Properties()
    {
        if (SelectedItem is not { } item) return;

        var owner = GetMainWindow();
        if (owner is null) return;

        var dialog = new PropertiesDialog { DataContext = new PropertiesViewModel(item) };
        await dialog.ShowDialog(owner);
    }

    /// <summary>右键菜单“打开文件”：任务已完成时用系统默认方式打开下载好的文件。</summary>
    [RelayCommand(CanExecute = nameof(CanOpenFile))]
    private void OpenFile()
    {
        if (SelectedItem is not { } item) return;
        if (item.Status != "已完成") return;

        var filePath = Path.Combine(item.SavePath, item.Name);
        // 磁力链接任务下载完成的内容可能是单文件或多文件目录，两者均可系统默认方式打开。
        if (!File.Exists(filePath) && !Directory.Exists(filePath)) return;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open") { UseShellExecute = true, ArgumentList = { filePath } });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = true, ArgumentList = { filePath } });
            }
        }
        catch (Exception)
        {
            // 打开文件失败时忽略。
        }
    }

    private bool CanOpenFile()
    {
        if (SelectedItem is not { } item) return false;
        return item.Status == "已完成";
    }

    [RelayCommand]
    private void OpenSaveFolder()
    {
        if (SelectedItem is not { } item) return;

        var directory = item.SavePath;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;

        var filePath = Path.Combine(directory, item.Name);
        var selectFile = File.Exists(filePath) || Directory.Exists(filePath);
        if (!selectFile)
        {
            var matched = Directory.EnumerateFiles(directory)
                .FirstOrDefault(f => Path.GetFileName(f).StartsWith(item.Name, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                filePath = matched;
                selectFile = true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
                Arguments = selectFile ? $"/select,\"{filePath}\"" : $"\"{directory}\"",
            });
        }
        else if (OperatingSystem.IsMacOS())
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "open",
                UseShellExecute = true,
                Arguments = selectFile ? $"-R \"{filePath}\"" : $"\"{directory}\"",
            });
        }
        else
        {
            var fileUri = (selectFile ? new Uri(filePath) : new Uri(directory)).AbsoluteUri;
            var directoryUri = new Uri(directory).AbsoluteUri;
            var psi = new ProcessStartInfo("bash") { UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(
                $"(dbus-send --session --dest=org.freedesktop.FileManager1 --type=method_call " +
                $"/org/freedesktop/FileManager1 org.freedesktop.FileManager1.ShowItems " +
                $"array:string:\"{fileUri}\" string:\"\" >/dev/null 2>&1) || " +
                $"xdg-open \"{directoryUri}\" >/dev/null 2>&1 &");
            Process.Start(psi);
        }
    }

    private static bool IsDownloading(DownloadItem item) =>
        item.Status is "等待" or "获取元数据中" or "下载中";

    /// <summary>判断任务是否处于活跃下载状态（用于速度归零与移入回收站前的停止判断）。</summary>
    private static bool IsActiveDownload(DownloadItem item) =>
        item.Status is "创建中" or "等待" or "获取元数据中" or "启动中" or "下载中";

    private static bool IsPaused(DownloadItem item) =>
        item.Status is "暂停中" or "已暂停";

    private void RefreshCommandStates()
    {
        StartCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        RedownloadCommand.NotifyCanExecuteChanged();
        OpenFileCommand.NotifyCanExecuteChanged();
    }

    private void EnsureTimerRunning()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += OnPollTick;
        }
        if (!_timer.IsEnabled)
            _timer.Start();
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        ulong totalDownloadSpeed = 0;
        var anyXunleiActive = false;

        foreach (var (taskId, item) in _activeTasks)
        {
            var state = _service.GetTaskState(taskId);
            if (state is null) continue;

            ApplyTaskState(item, state.Value);
            if (IsDownloading(item))
            {
                totalDownloadSpeed += state.Value.Speed;
                anyXunleiActive = true;
            }
        }

        if (anyXunleiActive)
        {
            DownloadSpeed = FormatSpeed(totalDownloadSpeed);
        }
        else if (!Items.Any(IsActiveDownload))
        {
            // 所有任务均已完成（或暂停/失败），下载速度置 0。
            DownloadSpeed = "0 B/s";
        }

        RefreshCommandStates();
        TrySaveProgress();
    }

    private static void ApplyTaskState(DownloadItem item, TaskState state)
    {
        item.Size = FormatBytes(state.TotalSize);
        item.Done = FormatBytes(state.DownloadedSize);

        if (state.TotalSize > 0)
            item.Progress = (double)state.DownloadedSize / state.TotalSize * 100;

        item.Speed = FormatSpeed(state.Speed);

        item.Status = state.StateCode switch
        {
            XLConstants.TaskStatusStartWaiting or XLConstants.TaskStatusStartPending => "等待",
            XLConstants.TaskStatusStarted => "下载中",
            XLConstants.TaskStatusStopPending => "暂停中",
            XLConstants.TaskStatusStopped => "已暂停",
            XLConstants.TaskStatusSucceeded => "已完成",
            XLConstants.TaskStatusFailed => "失败",
            _ => item.Status,
        };

        if (item.Progress >= 100)
            item.Progress = 100;
    }

    private static string FormatBytes(ulong bytes)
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

    private static string FormatSpeed(ulong bytesPerSecond)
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

    private static Window? GetMainWindow() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: not null } desktop
            ? desktop.MainWindow
            : null;
}