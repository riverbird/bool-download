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
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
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

    /// <summary>任务唯一标识：下载日志按它归类，重启恢复任务时保持不变。</summary>
    public string LogKey { get; } = Guid.NewGuid().ToString("N");

    /// <summary>本任务最近一次使用的引擎日志入口（用于“完成后”补记打开等操作）。</summary>
    public DownloadTaskLogger? TaskLog { get; set; }

    /// <summary>是否已写入完成/失败日志（迅雷引擎由轮询得到状态，避免重复写入）。</summary>
    public bool CompletionLogged { get; set; }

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
    private readonly Dictionary<DownloadItem, LightDlDownload> _lightDlDownloads = new();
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

    /// <summary>日志面板是否展开（默认在任务列表下方收缩）。</summary>
    [ObservableProperty] public partial bool IsLogExpanded { get; set; }

    /// <summary>当前选中任务的日志视图；未选中任务时为 null。</summary>
    [ObservableProperty] public partial DownloadTaskLog? SelectedTaskLog { get; set; }

    /// <summary>日志面板标题栏显示的当前任务名。</summary>
    public string LogPanelTitle =>
        SelectedItem is { } item && SelectedTaskLog is not null
            ? $"{Localization.T("Loc_Log_PanelTitle")} · {item.Name}"
            : Localization.T("Loc_Log_PanelTitle");

    /// <summary>日志条数文本。</summary>
    public string LogCountText =>
        string.Format(Localization.CurrentCulture, Localization.T("Loc_Log_Count"),
            SelectedTaskLog?.Entries.Count ?? 0);

    /// <summary>是否已有任务被选中（用于显示空状态提示）。</summary>
    public bool HasSelectedTaskLog => SelectedTaskLog is not null;

    /// <summary>
    /// 日志面板占可用高度的比例（拖动分隔条后记录，持久化到本地配置）。
    /// 存比例而非像素：窗口或屏幕尺寸变化时布局依然合理。
    /// </summary>
    public double LogPanelRatio { get; private set; }

    /// <summary>拖动分隔条时更新日志面板比例（限制在 15%–60%，保证列表与日志都可见）。</summary>
    public void SetLogPanelRatio(double ratio)
    {
        if (double.IsNaN(ratio)) return;
        // 日志最高占 60%：保证任务列表始终是主体。
        ratio = Math.Clamp(ratio, 0.15, 0.6);
        if (Math.Abs(ratio - LogPanelRatio) < 0.005) return;
        LogPanelRatio = ratio;
        OptionRepository.Save(LogPanelHeightOption, ratio.ToString("0.###", CultureInfo.InvariantCulture));
    }

    [ObservableProperty] public partial string UploadSpeed { get; set; } = FormatSpeed(0);

    [ObservableProperty] public partial string DownloadSpeed { get; set; } = FormatSpeed(0);

    private const string LogPanelHeightOption = "log_panel_ratio";

    private DateTime _lastSaveUtc = DateTime.UtcNow;

    public DownloadViewModel()
    {
        SelectedStatus = StatusItems[0];
        LogPanelRatio = LoadLogPanelRatio();
        Localization.LanguageChanged += (_, _) => RefreshLocalizedTexts();
        // 不使用 ConfigureAwait(false)：确保恢复流程的后续操作回到 UI 线程，
        // 满足 Avalonia 的 UI 线程规则。
        _ = LoadSavedTasksAsync();
    }

    /// <summary>读取上次拖动的日志面板比例；无效值返回 0（使用默认布局）。</summary>
    private static double LoadLogPanelRatio()
    {
        var raw = OptionRepository.Get(LogPanelHeightOption);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
               && value is >= 0.1 and <= 0.6
            ? value
            : 0;
    }

    /// <summary>语言切换后刷新所有由状态值派生的显示文本。</summary>
    private void RefreshLocalizedTexts()
    {
        foreach (var status in StatusItems)
            status.RefreshDisplayName();
        foreach (var downloadItem in Items)
            downloadItem.RefreshStatusLabel();
        RefreshLogPanelTexts();

        // 日志条目保存的是文案键，按当前语言重新渲染并重置展示游标。
        if (SelectedItem is { } selected && SelectedTaskLog is not null)
        {
            SelectedTaskLog.Entries.Clear();
            DownloadLog.ResetReplay(selected.LogKey);
        }
    }

    partial void OnSelectedStatusChanged(StatusItem? value)
    {
        IsCompletedList = value?.Name == "已完成";
        Refresh();
    }

    partial void OnSelectedItemChanged(DownloadItem? value)
    {
        RefreshCommandStates();
        // 切换任务时同步显示该任务的下载日志。
        SelectedTaskLog = value is null ? null : DownloadLog.GetTaskLog(value.LogKey);
        if (SelectedTaskLog is { } log)
        {
            // 新条目到达时刷新标题栏的条数。
            log.Entries.CollectionChanged += OnLogEntriesChanged;
            // 切换语言时旧视图已不再显示，解除订阅避免重复挂载与泄漏。
            var previous = _previousLogView;
            if (previous is not null && !ReferenceEquals(previous, log))
                previous.Entries.CollectionChanged -= OnLogEntriesChanged;
            _previousLogView = log;
        }
        RefreshLogPanelTexts();
    }

    /// <summary>上一次订阅过条数变化的任务日志视图。</summary>
    private DownloadTaskLog? _previousLogView;

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(LogCountText));

    private void RefreshLogPanelTexts()
    {
        OnPropertyChanged(nameof(LogPanelTitle));
        OnPropertyChanged(nameof(LogCountText));
        OnPropertyChanged(nameof(HasSelectedTaskLog));
    }

    /// <summary>标题栏点击：展开状态下收起（点击列表区域只会展开，不会误收起）。</summary>
    [RelayCommand]
    private void CollapseLog() => IsLogExpanded = false;

    /// <summary>收缩状态点击后展开日志面板。</summary>
    [RelayCommand]
    private void ExpandLog() => IsLogExpanded = true;

    /// <summary>清空当前任务的日志（仅清空界面展示，不影响文件与任务状态）。</summary>
    [RelayCommand]
    private void ClearLog()
    {
        SelectedTaskLog?.Entries.Clear();
        OnPropertyChanged(nameof(LogCountText));
    }

    /// <summary>复制当前任务的全部日志文本。</summary>
    [RelayCommand]
    private async Task CopyLog()
    {
        if (SelectedTaskLog is not { } log || log.Entries.Count == 0) return;
        var text = string.Join(Environment.NewLine, log.Entries.Select(e => e.FullText));

        var clipboard = GetMainWindow()?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(text);
    }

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

                if (item.Engine == DownloadEngine.LightDl)
                {
                    ResumeLightDlDownload(item);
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

                var task = GetTaskLogger(item, DownloadLogSource.Xunlei);
                LogResumed(task, item);

                if (!loggedIn)
                {
                    item.Status = "登录失败";
                    task.Warning("Resume", "Loc_Log_LoginFailed");
                    continue;
                }

                var (result, taskId) = _service.CreateTask(item.Url, item.SavePath, item.Name);
                if (result != XLConstants.ErrorSuccess || taskId == 0)
                {
                    item.Status = "恢复失败";
                    task.Warning("Resume", "Loc_Log_ResumeFailed", result);
                    continue;
                }

                item.TaskId = taskId;
                _activeTasks[taskId] = item;
                item.Status = _service.StartTask(taskId) == XLConstants.ErrorSuccess
                    ? "启动中"
                    : "启动失败";
                if (item.Status == "启动失败")
                    task.Warning("Resume", "Loc_Log_StartFailed", item.TaskId);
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

        // 列表整体重建会让绑定表格丢失选中并回写 null，
        // 这里先记下选中项，重建完成后再恢复，保证日志面板始终对应同一任务。
        var keepSelection = SelectedItem;
        RebuildFilteredItems();
        RestoreSelection(keepSelection);
    }

    private void RestoreSelection(DownloadItem? keep)
    {
        if (keep is null || !Items.Contains(keep)) return;
        if (FilteredItems.Contains(keep) && !ReferenceEquals(SelectedItem, keep))
            SelectedItem = keep;
    }

    private void RebuildFilteredItems()
    {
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

        // thunder:// 专用链接只允许使用迅雷开放下载引擎（界面已限制，这里再兜底一次）。
        var isThunder = ThunderUrlParser.IsThunderUrl(url);

        // 将 thunder:// 迅雷专用链接解析还原为普通 http/https 直链。
        if (isThunder)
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
            // 迅雷专用链接固定使用迅雷引擎。
            Engine = isThunder ? DownloadEngine.Xunlei : vm.Engine,
        };
        item.CompletionLogged = false;
        item.PropertyChanged += OnDownloadItemChanged;
        Items.Add(item);
        Refresh();
        Save();

        // 原生下载引擎（HttpClient / Downloader / LightDl）：直接分段下载，无需迅雷 SDK。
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

        if (vm.Engine == DownloadEngine.LightDl)
        {
            StartLightDlDownload(item, vm.SelectedFolder, vm.FileName, (int)vm.MaxConnections);
            return;
        }

        var task = GetTaskLogger(item, DownloadLogSource.Xunlei);
        LogCreated(task, item, multiThread: false);

        try
        {
            var loggedIn = await _service.EnsureLoggedInAsync();
            if (!loggedIn)
            {
                item.Status = "登录失败";
                task.Warning("Create", "Loc_Log_LoginFailed");
                return;
            }

            var (result, taskId) = _service.CreateTask(
                vm.Url,
                vm.SelectedFolder,
                vm.FileName);
            if (result != XLConstants.ErrorSuccess || taskId == 0)
            {
                item.Status = "创建失败";
                task.Warning("Create", "Loc_Log_CreateFailed", result);
                return;
            }

            item.TaskId = taskId;
            _activeTasks[taskId] = item;
            item.Status = "启动中";

            if (_service.StartTask(taskId) != XLConstants.ErrorSuccess)
            {
                item.Status = "启动失败";
                task.Warning("Start", "Loc_Log_StartFailed", taskId);
            }

            EnsureTimerRunning();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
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

        if (item.Engine == DownloadEngine.LightDl)
        {
            if (_lightDlDownloads.TryGetValue(item, out var lightDl))
            {
                // LightDl 通过同一个请求重新调用 DownloadAsync 即可从断点继续。
                lightDl.Start();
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
        {
            _service.StartTask(item.TaskId);
            item.TaskLog?.Info("Start", "Loc_Log_Start", item.Name);
        }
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
        if (item.Engine == DownloadEngine.LightDl)
            return _lightDlDownloads.TryGetValue(item, out var lightDl) &&
                   lightDl.State == NativeDownloadState.Paused;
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

        if (item.Engine == DownloadEngine.LightDl)
        {
            if (_lightDlDownloads.TryGetValue(item, out var lightDl))
                lightDl.Pause();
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
        {
            _service.StopTask(item.TaskId);
            item.TaskLog?.Info("Pause", "Loc_Log_Pause");
        }
    }

    /// <summary>
    /// 右键菜单“重新下载”：无论当前任务是下载中、已完成还是下载失败，
    /// 均停止现有任务并清理残留文件，重置状态后按原引擎从头重新下载。
    /// 任务会立即从“已完成”移回“下载中”列表，避免点击后界面没有任何变化。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRedownload))]
    private async Task Redownload()
    {
        if (SelectedItem is not { } item) return;
        if (item.Status == "已删除") return;

        // 1. 停止旧下载并等待其后台线程退出（单文件引擎在退出前无法删除/覆盖文件）。
        await StopAndDisposeAsync(item);

        // 2. 清理已存在的分片与最终文件，确保从头重新下载。
        DeleteEngineResidualFiles(item);

        // 记录一次重新下载的边界，日志中可区分“上一轮”与“本轮”。
        item.TaskLog?.Info("Redownload", "Loc_Log_Redownload");

        // 3. 重置任务状态，并立即把该任务从“已完成”移回“下载中”列表。
        ResetForRestart(item);

        // 4. 按原引擎重新创建并启动下载。
        StartItemWithOwnEngine(item);

        Refresh();
        RefreshCommandStates();
        Save();
    }

    /// <summary>删除各引擎为该任务留下的分片、临时文件与最终文件。</summary>
    private static void DeleteEngineResidualFiles(DownloadItem item)
    {
        switch (item.Engine)
        {
            case DownloadEngine.Native:
                DeleteNativeFiles(item, deleteFinal: true);
                break;
            case DownloadEngine.Downloader:
                DeleteDownloaderFiles(item, deleteFinal: true);
                break;
            case DownloadEngine.LightDl:
                LightDlDownload.DeleteResidualFiles(item.SavePath, item.Name, deleteFinal: true);
                break;
            case DownloadEngine.Magnet:
                DeleteMagnetFiles(item, deleteFinal: true);
                break;
            case DownloadEngine.Torrent:
                DeleteTorrentFiles(item, deleteFinal: true);
                break;
        }
    }

    /// <summary>重置任务进度与状态为“创建中”，并让它出现在“下载中”列表。</summary>
    private void ResetForRestart(DownloadItem item)
    {
        item.Progress = 0;
        item.Done = "0 B";
        item.Size = "";
        item.Speed = "0 B/s";
        item.AddedTime = DateTime.Now;
        item.CompletionLogged = false;
        item.TaskId = 0;
        item.Status = "创建中";

        // 当前不在“下载中”列表（如“已完成”）时，点击后看不到任何变化，
        // 因此把视图切回“下载中”并选中该任务，让用户能看到重新开始的任务。
        if (SelectedStatus?.Name != "下载中")
            SelectedStatus = StatusItems.FirstOrDefault(s => s.Name == "下载中");

        SelectedItem = item;
    }

    /// <summary>按任务原有的引擎重新创建并启动下载。</summary>
    private void StartItemWithOwnEngine(DownloadItem item)
    {
        var connections = Math.Max(1, item.MaxConnections);
        switch (item.Engine)
        {
            case DownloadEngine.Native:
                StartNativeDownload(item, item.SavePath, item.Name, connections);
                break;
            case DownloadEngine.Downloader:
                StartDownloaderDownload(item, item.SavePath, item.Name, connections);
                break;
            case DownloadEngine.LightDl:
                StartLightDlDownload(item, item.SavePath, item.Name, connections);
                break;
            case DownloadEngine.Magnet:
                StartMagnetDownload(item, item.SavePath, item.Name, connections);
                break;
            case DownloadEngine.Torrent:
                StartTorrentDownload(item, item.SavePath, item.Name, connections);
                break;
            default:
                RestartXunlei(item);
                break;
        }
    }

    /// <summary>迅雷引擎：重新创建 SDK 任务并启动。</summary>
    private void RestartXunlei(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Xunlei);
        LogCreated(task, item, multiThread: false);

        var (result, taskId) = _service.CreateTask(item.Url, item.SavePath, item.Name);
        if (result != XLConstants.ErrorSuccess || taskId == 0)
        {
            item.Status = "创建失败";
            task.Warning("Create", "Loc_Log_CreateFailed", result);
            return;
        }

        item.TaskId = taskId;
        _activeTasks[taskId] = item;
        item.Status = _service.StartTask(taskId) == XLConstants.ErrorSuccess
            ? "启动中"
            : "启动失败";
        if (item.Status == "启动失败")
            task.Warning("Start", "Loc_Log_StartFailed", taskId);
        EnsureTimerRunning();
    }

    private bool CanRedownload()
    {
        if (SelectedItem is not { } item) return false;
        return item.Status != "已删除";
    }

    /// <summary>
    /// 停止并释放指定任务的下载对象（不移除列表条目）。
    /// 等待后台下载线程真正退出后再释放，避免随后删除/覆盖文件时被占用而失败。
    /// </summary>
    private async Task StopAndDisposeAsync(DownloadItem item)
    {
        if (item.Engine == DownloadEngine.Native
            && _nativeDownloads.Remove(item, out var native))
        {
            await native.StopAsync();
            native.Dispose();
        }
        else if (item.Engine == DownloadEngine.Downloader
                 && _downloaderDownloads.Remove(item, out var downloader))
        {
            await downloader.StopAsync();
            downloader.Dispose();
        }
        else if (item.Engine == DownloadEngine.LightDl
                 && _lightDlDownloads.Remove(item, out var lightDl))
        {
            await lightDl.StopAsync();
            lightDl.Dispose();
        }
        else if (item.Engine == DownloadEngine.Magnet
                 && _magnetDownloads.Remove(item, out var magnet))
        {
            magnet.Pause();
            magnet.Dispose();
        }
        else if (item.Engine == DownloadEngine.Torrent
                 && _torrentDownloads.Remove(item, out var torrent))
        {
            torrent.Pause();
            torrent.Dispose();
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
        if (item.Engine == DownloadEngine.LightDl)
            return _lightDlDownloads.TryGetValue(item, out var lightDl) &&
                   lightDl.State == NativeDownloadState.Downloading;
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

        await DeleteItemAsync(item, deleteFile: true);
    }

    /// <summary>
    /// 删除任务条目及文件（已确认后执行）：停止下载、删除引擎文件，并同步删除该任务的下载日志。
    /// </summary>
    internal async Task DeleteItemAsync(DownloadItem item, bool deleteFile)
    {
        if (item.Engine == DownloadEngine.Native)
        {
            if (_nativeDownloads.TryGetValue(item, out var download))
            {
                _nativeDownloads.Remove(item);
                await download.DeleteAsync(deleteFile: deleteFile);
                download.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteNativeFiles(item, deleteFinal: true);
            }

            RemoveTaskLog(item);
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
                await downloader.DeleteAsync(deleteFile: deleteFile);
                downloader.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteDownloaderFiles(item, deleteFinal: true);
            }

            RemoveTaskLog(item);
            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        if (item.Engine == DownloadEngine.LightDl)
        {
            if (_lightDlDownloads.TryGetValue(item, out var lightDl))
            {
                _lightDlDownloads.Remove(item);
                await lightDl.DeleteAsync(deleteFile: deleteFile);
                lightDl.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                LightDlDownload.DeleteResidualFiles(item.SavePath, item.Name, deleteFinal: true);
            }

            RemoveTaskLog(item);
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
                try { await magnet.DeleteAsync(deleteFile: deleteFile); } catch { /* 忽略 */ }
                try { magnet.Dispose(); } catch { /* 忽略 */ }
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteMagnetFiles(item, deleteFinal: true);
            }

            RemoveTaskLog(item);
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
                await torrent.DeleteAsync(deleteFile: deleteFile);
                torrent.Dispose();
            }
            else
            {
                // 任务已完成后对象被释放，直接清理残留文件。
                DeleteTorrentFiles(item, deleteFinal: true);
            }

            RemoveTaskLog(item);
            item.PropertyChanged -= OnDownloadItemChanged;
            Items.Remove(item);
            Refresh();
            RefreshCommandStates();
            Save();
            return;
        }

        _service.DeleteTask(item.TaskId, deleteFile: deleteFile);
        item.TaskLog?.Info("Delete", "Loc_Log_Delete");
        _activeTasks.Remove(item.TaskId);
        item.TaskLog?.Info("Delete", "Loc_Log_Delete");
        RemoveTaskLog(item);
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
            else if (item.Engine == DownloadEngine.LightDl)
            {
                if (_lightDlDownloads.TryGetValue(item, out var lightDl))
                {
                    _lightDlDownloads.Remove(item);
                    lightDl.Pause();
                    lightDl.Dispose();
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

            RemoveTaskLog(item);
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
            else if (item.Engine == DownloadEngine.LightDl)
            {
                if (_lightDlDownloads.TryGetValue(item, out var lightDl))
                {
                    lightDl.Pause();
                    _lightDlDownloads.Remove(item);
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
        item.TaskLog?.Info("Trash", "Loc_Log_Trash");
        item.Status = "已删除";
        Refresh();
        RefreshCommandStates();
        Save();
    }

    /// <summary>
    /// 删除任务时同步删除其下载日志：清空界面日志并释放缓存，
    /// 若被删任务正是当前日志面板对应的任务，面板回到“未选择”状态。
    /// </summary>
    private void RemoveTaskLog(DownloadItem item)
    {
        item.TaskLog?.Info("Delete", "Loc_Log_Delete");
        DownloadLog.RemoveTask(item.LogKey);

        // 被删任务正是日志面板当前对应的任务（或任务已被移出列表）时，
        // 解除绑定，面板回到“未选择”提示，而不是残留已删除任务的标题。
        if (!Items.Contains(item) || ReferenceEquals(SelectedItem, item) || SelectedItem is null)
        {
            SelectedTaskLog = null;
            _previousLogView = null;
        }

        RefreshLogPanelTexts();
    }

    /// <summary>
    /// 取（或新建）任务的日志入口，并记下任务与引擎信息。
    /// 同一任务重试/续传时复用同一个日志流，日志组件中可看到完整过程。
    /// </summary>
    private DownloadTaskLogger GetTaskLogger(DownloadItem item, DownloadLogSource source)
    {
        var task = new DownloadTaskLogger(item.LogKey, source);
        item.TaskLog = task;
        return task;
    }

    /// <summary>任务创建阶段写入日志（含引擎与链接）。</summary>
    private static void LogCreated(DownloadTaskLogger task, DownloadItem item, bool multiThread)
    {
        if (multiThread)
        {
            task.Info("Create", "Loc_Log_CreateTaskConnections",
                Localization.T(EngineNameKey(item.Engine)),
                Math.Max(1, item.MaxConnections),
                item.Url);
        }
        else
        {
            task.Info("Create", "Loc_Log_CreateTask",
                Localization.T(EngineNameKey(item.Engine)),
                item.Url,
                Path.Combine(item.SavePath, item.Name));
        }
    }

    /// <summary>任务在应用启动后恢复时的提示日志。</summary>
    private static void LogResumed(DownloadTaskLogger task, DownloadItem item) =>
        task.Info("Resume", "Loc_Log_ResumeTask", item.Name);

    private static string EngineNameKey(DownloadEngine engine) => engine switch
    {
        DownloadEngine.Native => "Loc_Engine_Native",
        DownloadEngine.Downloader => "Loc_Engine_Downloader",
        DownloadEngine.LightDl => "Loc_Engine_LightDl",
        DownloadEngine.Magnet => "Loc_LogSrc_Magnet",
        DownloadEngine.Torrent => "Loc_LogSrc_Torrent",
        _ => "Loc_Engine_Xunlei",
    };

    /// <summary>使用原生下载引擎创建并开始一个下载任务。</summary>
    private void StartNativeDownload(DownloadItem item, string directory, string fileName, int segmentCount)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Native);
        try
        {
            LogCreated(task, item, multiThread: true);
            var download = new NativeDownload(item.Url, directory, fileName, segmentCount, task);
            _nativeDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnNativeProgress(download, item, p);
            download.Completed += (_, _) => OnNativeCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
        }
    }

    /// <summary>应用启动时恢复原生下载任务（断点续传）。</summary>
    private void ResumeNativeDownload(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Native);
        try
        {
            LogResumed(task, item);
            var download = new NativeDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections), task);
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
        var task = GetTaskLogger(item, DownloadLogSource.Downloader);
        try
        {
            LogCreated(task, item, multiThread: true);
            var download = new DownloaderDownload(item.Url, directory, fileName, segmentCount, task);
            _downloaderDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnDownloaderProgress(item, p);
            download.Completed += (_, _) => OnDownloaderCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
        }
    }

    /// <summary>应用启动时恢复 Downloader 下载任务（断点续传）。</summary>
    private void ResumeDownloaderDownload(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Downloader);
        try
        {
            LogResumed(task, item);
            var download = new DownloaderDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections), task);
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

    /// <summary>使用轻量下载引擎（LightDl）创建并开始一个下载任务。</summary>
    private void StartLightDlDownload(DownloadItem item, string directory, string fileName, int chunkCount)
    {
        var task = GetTaskLogger(item, DownloadLogSource.LightDl);
        try
        {
            LogCreated(task, item, multiThread: true);
            var download = new LightDlDownload(item.Url, directory, fileName, chunkCount, task);
            _lightDlDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnLightDlProgress(item, p);
            download.Completed += (_, _) => OnLightDlCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
        }
    }

    /// <summary>应用启动时恢复 LightDl 下载任务（按临时分片与元数据断点续传）。</summary>
    private void ResumeLightDlDownload(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.LightDl);
        try
        {
            LogResumed(task, item);
            var download = new LightDlDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections), task);
            _lightDlDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnLightDlProgress(item, p);
            download.Completed += (_, _) => OnLightDlCompleted(download, item);
            item.Status = "等待";
            download.Start();
        }
        catch (Exception)
        {
            item.Status = "恢复失败";
        }
    }

    /// <summary>LightDl 下载进度上报（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnLightDlProgress(DownloadItem item, NativeDownloadProgress progress)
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

    /// <summary>LightDl 下载结束（完成/暂停/失败）处理（后台线程触发，统一切换到 UI 线程更新界面）。</summary>
    private void OnLightDlCompleted(LightDlDownload download, DownloadItem item)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!Items.Contains(item)) return;

            // 任务已被移入回收站：不覆盖其状态，仅释放下载对象。
            if (item.Status == "已删除")
            {
                _lightDlDownloads.Remove(item);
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
                    _lightDlDownloads.Remove(item);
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

    /// <summary>使用 BT 种子下载引擎（MonoTorrent）创建并开始一个下载任务。</summary>
    private void StartTorrentDownload(DownloadItem item, string directory, string? preferredName, int maxConnections)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Torrent);
        try
        {
            LogCreated(task, item, multiThread: true);
            var download = new TorrentDownload(item.Url, directory, preferredName, maxConnections, task);
            _torrentDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnTorrentProgress(item, p);
            download.Completed += (_, _) => OnTorrentCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
        }
    }

    /// <summary>应用启动时恢复 BT 种子下载任务（断点续传，已下载数据自动复用）。</summary>
    private void ResumeTorrentDownload(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Torrent);
        try
        {
            LogResumed(task, item);
            var download = new TorrentDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections), task);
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
        var task = GetTaskLogger(item, DownloadLogSource.Magnet);
        try
        {
            LogCreated(task, item, multiThread: true);
            var download = new MagnetLinkDownload(item.Url, directory, preferredName, maxConnections, task);
            _magnetDownloads[item] = download;
            download.ProgressChanged += (_, p) => OnMagnetProgress(item, p);
            download.Completed += (_, _) => OnMagnetCompleted(download, item);
            item.Status = "下载中";
            download.Start();
            Save();
        }
        catch (Exception ex)
        {
            item.Status = "下载失败";
            task.Failure("Failed", ex, "Loc_Log_Failed");
        }
    }

    /// <summary>应用启动时恢复磁力链接下载任务（断点续传，metadata 与已下载数据自动复用）。</summary>
    private void ResumeMagnetDownload(DownloadItem item)
    {
        var task = GetTaskLogger(item, DownloadLogSource.Magnet);
        try
        {
            LogResumed(task, item);
            var download = new MagnetLinkDownload(item.Url, item.SavePath, item.Name, Math.Max(1, item.MaxConnections), task);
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

        item.TaskLog?.Info("Open", "Loc_Log_Open", filePath);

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

        // 迅雷引擎的完成/失败由轮询得知，这里补写一条日志；回收站中的任务不写，且只写一次。
        if (!item.CompletionLogged)
        {
            if (item.Status == "已完成")
            {
                item.CompletionLogged = true;
                item.TaskLog?.Info("Complete", "Loc_Log_Completed", item.Name, item.Size);
            }
            else if (item.Status == "失败")
            {
                item.CompletionLogged = true;
                item.TaskLog?.Warning("Failed", "Loc_Log_Failed", item.Name);
            }
        }
    }

    private static string FormatBytes(ulong bytes) => ByteFormatter.FormatBytes(bytes);

    private static string FormatSpeed(ulong bytesPerSecond) => ByteFormatter.FormatSpeed(bytesPerSecond);

    private static Window? GetMainWindow() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: not null } desktop
            ? desktop.MainWindow
            : null;
}