using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// 解析 Avalonia 的 !AvaloniaResources 索引，确认资源名与数据偏移
var dll = @"D:\project\bool-download\.box-agent-scratch\avprobe\BoolDownload.dll";
var asmBytes = File.ReadAllBytes(dll);

// 在二进制中定位索引（以 BOM 前的版本号开头，后跟资源条目数）
var marker = Encoding.ASCII.GetBytes("/Assets/changelog.txt");
var idx = IndexOf(asmBytes, marker);
Console.WriteLine("[found] offset=" + idx);

// 尝试解析：向前找到资源名字段长度（varint），再读取后续长度与偏移
for (var back = 1; back <= 8 && idx >= back; back++)
{
    var p = idx - back;
    if (!TryReadVarint(asmBytes, ref p, out var nameLen)) continue;
    if (nameLen != marker.Length) continue;
    var after = idx + marker.Length;
    if (!TryReadVarint(asmBytes, ref after, out var dataLen)) continue;
    if (dataLen <= 0 || after + dataLen > asmBytes.Length) continue;
    var content = Encoding.UTF8.GetString(asmBytes, after, dataLen);
    if (!content.Contains("BoolDownload")) continue;
    Console.WriteLine($"[decoded] nameLen={nameLen} dataLen={dataLen}");
    Console.WriteLine("----- BEGIN -----");
    Console.WriteLine(content);
    Console.WriteLine("----- END -----");
    return;
}
Console.WriteLine("decode failed");

static int IndexOf(byte[] haystack, byte[] needle)
{
    for (var i = 0; i <= haystack.Length - needle.Length; i++)
    {
        var ok = true;
        for (var j = 0; j < needle.Length; j++)
            if (haystack[i + j] != needle[j]) { ok = false; break; }
        if (ok) return i;
    }
    return -1;
}

static bool TryReadVarint(byte[] b, ref int pos, out int value)
{
    value = 0;
    var shift = 0;
    while (pos < b.Length && shift < 35)
    {
        var current = b[pos++];
        value |= (current & 0x7F) << shift;
        if ((current & 0x80) == 0) return true;
        shift += 7;
    }
    return false;
}
