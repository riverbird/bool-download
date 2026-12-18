using BoolDownload.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

namespace BoolDownload.ViewModels;

/// <summary>下载引擎下拉项：名称与可用性（thunder:// 链接下仅迅雷可用）。</summary>
public partial class DownloadEngineOption : ObservableObject
{
    public DownloadEngineOption(DownloadEngine engine, string displayName)
    {
        Engine = engine;
        DisplayName = displayName;
    }

    public DownloadEngine Engine { get; }

    public string DisplayName { get; }

    /// <summary>不可用时在下拉列表中置灰且无法选中。</summary>
    [ObservableProperty] public partial bool IsAvailable { get; set; } = true;
}

public partial class NewDownloadViewModel : ViewModelBase
{
    /// <summary>保存位置下拉列表，本地 JSON 配置持久化。</summary>
    public ObservableCollection<string> Folders { get; } = new();

    [ObservableProperty] public partial string Url { get; set; } = string.Empty;

    [ObservableProperty] public partial string FileName { get; set; } = string.Empty;

    [ObservableProperty] public partial string? SelectedFolder { get; set; }

    [ObservableProperty] public partial decimal MaxConnections { get; set; } = 4;

    /// <summary>下载引擎在创建新下载对话框中展示的顺序（默认为第 1 项“迅雷开放下载引擎”）。</summary>
    private static readonly DownloadEngine[] EngineOrder =
    {
        DownloadEngine.Xunlei,
        DownloadEngine.Native,
        DownloadEngine.Downloader,
        DownloadEngine.LightDl,
    };

    /// <summary>
    /// 下载引擎下拉选项。thunder:// 专用链接只允许使用迅雷开放下载引擎，
    /// 其余引擎在列表中置灰不可选。
    /// </summary>
    public ObservableCollection<DownloadEngineOption> EngineOptions { get; } =
        new(EngineOrder.Select(engine => new DownloadEngineOption(engine, EngineDisplayName(engine))));

    [ObservableProperty] public partial int SelectedEngineIndex { get; set; }

    /// <summary>
    /// 当前链接是否为 thunder:// 迅雷专用链接。是则只允许迅雷开放下载引擎。
    /// </summary>
    public bool IsThunderLink => ThunderUrlParser.IsThunderUrl(Url);

    /// <summary>当前选中的下载引擎。</summary>
    public DownloadEngine Engine =>
        IsThunderLink
            ? DownloadEngine.Xunlei
            : SelectedEngineIndex >= 0 && SelectedEngineIndex < EngineOrder.Length
                ? EngineOrder[SelectedEngineIndex]
                : DownloadEngine.Xunlei;

    /// <summary>引擎可用性变化（界面据此更新下拉项是否可点击）。</summary>
    public event EventHandler? EngineAvailabilityChanged;

    /// <summary>链接内容变化：重新计算各引擎可用性。</summary>
    partial void OnUrlChanged(string value) => ApplyThunderLinkRestriction();

    /// <summary>用户选择引擎：thunder:// 链接下强制为迅雷。</summary>
    partial void OnSelectedEngineIndexChanged(int value) => ApplyThunderLinkRestriction();

    /// <summary>
    /// 根据链接类型刷新引擎可选项：
    /// thunder:// 链接时只有迅雷开放下载引擎可用，并把选择切回迅雷。
    /// </summary>
    private void ApplyThunderLinkRestriction()
    {
        var thunder = IsThunderLink;
        foreach (var option in EngineOptions)
        {
            var available = !thunder || option.Engine == DownloadEngine.Xunlei;
            if (option.IsAvailable != available)
            {
                option.IsAvailable = available;
                // 通知界面重新同步该下拉项是否可点击。
                EngineAvailabilityChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        if (thunder && SelectedEngineIndex != 0)
            SelectedEngineIndex = 0;

        OnPropertyChanged(nameof(IsThunderLink));
        OnPropertyChanged(nameof(Engine));
    }

    /// <summary>引擎在界面上的显示名称。</summary>
    private static string EngineDisplayName(DownloadEngine engine) =>
        Localization.T(engine switch
        {
            DownloadEngine.Native => "Loc_Engine_Native",
            DownloadEngine.Downloader => "Loc_Engine_Downloader",
            DownloadEngine.LightDl => "Loc_Engine_LightDl",
            _ => "Loc_Engine_Xunlei",
        });

    public NewDownloadViewModel()
    {
        foreach (var folder in LoadFolders())
            Folders.Add(folder);
        SelectedFolder = Folders.Count > 0 ? Folders[0] : null;
    }

    /// <summary>
    /// 将用户通过目录选择对话框选中的目录加入下拉列表，
    /// 并设为当前选项，同时持久化到本地 JSON 配置文件。
    /// </summary>
    public void AddFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return;

        if (!Folders.Contains(folder))
        {
            Folders.Add(folder);
            FolderStore.Save(Folders.ToList());
        }
        SelectedFolder = folder;
    }

    private static List<string> LoadFolders()
    {
        var list = new List<string>();
        foreach (var folder in FolderStore.Load())
        {
            if (!string.IsNullOrWhiteSpace(folder) && !list.Contains(folder))
                list.Add(folder);
        }
        foreach (var folder in BuildDefaultFolders())
        {
            if (!string.IsNullOrWhiteSpace(folder) && !list.Contains(folder))
                list.Add(folder);
        }
        return list;
    }

    private static string[] BuildDefaultFolders()
    {
        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        var desktop = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "Downloads");
        return new[]
        {
            downloads,
            desktop,
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        };
    }
}
