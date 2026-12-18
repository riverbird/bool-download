using Avalonia.Controls;
using Avalonia.Interactivity;
using BoolDownload.Services;
using Downloader;
using MonoTorrent.Client;
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunlei.XlDl;

namespace BoolDownload.Views;

public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = version is not null ? version.ToString(3) : "1.1.0";

        VersionText.Text = $"{Localization.T("Loc_About_Version")} {versionText}";
        SoftwareVersionText.Text = versionText;
        CopyrightText.Text = $"Copyright © {DateTime.Now.Year}";
        LicenseText.Text = "LGPL-3.0 license";
        EngineText.Text = "Xunlei Open Download SDK";

        OsText.Text = GetOsDescription();
        RuntimeText.Text = RuntimeInformation.FrameworkDescription;
        ArchitectureText.Text = $"{RuntimeInformation.ProcessArchitecture} ({RuntimeInformation.OSArchitecture})";
        BaseDirectoryText.Text = AppContext.BaseDirectory;

        // 第三方库及版本（优先使用 AssemblyInformationalVersion 显示 NuGet 版本号）。
        AvaloniaVersionText.Text = GetPackageVersion(typeof(Avalonia.Controls.Window).Assembly);
        XunleiSdkVersionText.Text = GetPackageVersion(typeof(XLConstants).Assembly);
        DownloaderVersionText.Text = GetPackageVersion(typeof(DownloadBuilder).Assembly);
        MonoTorrentVersionText.Text = GetPackageVersion(typeof(ClientEngine).Assembly);

        // 更新日志来自 Assets/changelog.txt（英文界面为 changelog.en.txt），不再硬编码。
        ReleaseNoteText.Text = ChangelogProvider.Load();
    }

    /// <summary>
    /// 获取用于展示的操作系统名称。Windows 11 与 Windows 10 共享内核版本号 10.0，
    /// RuntimeInformation.OSDescription 会把 Windows 11 也显示成 Windows 10，
    /// 因此按内部版本号区分（Windows 11 从 22000 起）。
    /// </summary>
    private static string GetOsDescription()
    {
        if (OperatingSystem.IsWindows())
        {
            var v = Environment.OSVersion.Version;
            var name = v.Major == 10 && v.Build >= 22000 ? "Windows 11" : "Windows 10";
            return $"{name} ({v.Major}.{v.Minor}.{v.Build})";
        }

        return RuntimeInformation.OSDescription;
    }

    private static string GetPackageVersion(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            return plusIndex > 0 ? informational[..plusIndex] : informational;
        }

        var assemblyVersion = assembly.GetName().Version;
        return assemblyVersion?.ToString(3) ?? "?";
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
