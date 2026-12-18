using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Resources;

var dll = @"D:\project\bool-download\BoolDownload\bin\Debug\net11.0\BoolDownload.dll";
var asm = Assembly.LoadFrom(dll);
Console.WriteLine("[asm] " + asm.GetName().Name);
Console.WriteLine("[manifest] " + string.Join(", ", asm.GetManifestResourceNames()));

foreach (var name in asm.GetManifestResourceNames())
{
    using var s = asm.GetManifestResourceStream(name)!;
    Console.WriteLine($"[stream] {name} len={s.Length}");
    if (name.EndsWith(".resources"))
    {
        try
        {
            using var rr = new ResourceReader(s);
            foreach (DictionaryEntry e in rr)
                Console.WriteLine($"   key={e.Key} type={e.Value?.GetType().Name}");
        }
        catch (Exception ex) { Console.WriteLine("   read err " + ex.Message); }
    }
}
