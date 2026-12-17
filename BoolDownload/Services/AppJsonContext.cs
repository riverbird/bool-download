using System.Collections.Generic;
using System.Text.Json.Serialization;
using BoolDownload.Models;

namespace BoolDownload.Services;

/// <summary>
/// System.Text.Json 源生成上下文：为需要持久化的类型在编译期生成序列化元数据，
/// 避免 NativeAOT 下反射序列化被裁剪导致的功能失效与 IL2026/IL3050 警告。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<SavedDownloadTask>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(UpdateInfo))]
public partial class AppJsonContext : JsonSerializerContext
{
}
