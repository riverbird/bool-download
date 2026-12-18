using System;
using System.Linq;
using System.Reflection;
using Downloader;

var asm = typeof(DownloadConfiguration).Assembly;
foreach (var t in asm.GetTypes().Where(t => t.IsPublic))
foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
{
    if (new[]{"ParallelCount","ChunkCount","ActiveChunks","MinimumChunkSize","MaximumMemoryBufferBytes","ParallelDownload","MinSizeOfChunking","MinimumSizeOfChunking"}.Contains(p.Name))
        Console.WriteLine($"{t.Name}.{p.Name} : {p.PropertyType.Name}");
}
