using System;
using System.IO;
using Avalonia.Platform;

namespace BoolDownload.Services;

/// <summary>
/// 读取“关于”对话框中的更新日志。
/// 内容来自随程序发布的 Assets/changelog.txt（英文界面为 changelog.en.txt），
/// 以 Avalonia 资源（avares://）访问；修改更新日志无需重新编译代码。
/// </summary>
public static class ChangelogProvider
{
    /// <summary>中文更新日志资源路径。</summary>
    internal const string ChineseResourceUri = "avares://BoolDownload/Assets/changelog.txt";

    /// <summary>英文更新日志资源路径。</summary>
    internal const string EnglishResourceUri = "avares://BoolDownload/Assets/changelog.en.txt";

    /// <summary>按当前界面语言对应的资源路径。</summary>
    public static string ResourceUri => Localization.IsEnglish ? EnglishResourceUri : ChineseResourceUri;

    /// <summary>
    /// 读取更新日志文本。文件缺失或读取失败时返回可读的提示信息而不是抛出异常，
    /// 避免整个“关于”对话框因此无法打开。
    /// </summary>
    public static string Load() => Load(ResourceUri);

    /// <summary>读取指定资源路径的更新日志。</summary>
    internal static string Load(string resourceUri)
    {
        try
        {
            var uri = new Uri(resourceUri);
            if (!AssetLoader.Exists(uri))
                return Localization.T("Loc_Msg_ChangelogMissing");

            using var stream = AssetLoader.Open(uri);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();

            // Windows 记事本保存的 UTF-8 文件可能带 BOM，显示时会成为多余字符。
            return text.TrimStart('\uFEFF');
        }
        catch (Exception)
        {
            return Localization.T("Loc_Msg_ChangelogMissing");
        }
    }
}
