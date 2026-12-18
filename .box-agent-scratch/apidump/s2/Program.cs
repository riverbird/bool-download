using System;
using System.Linq;
using System.Reflection;
var asm = Assembly.LoadFrom(@"D:\project\bool-download\BoolDownload\bin\Debug\net11.0\Xunlei.Open.DlSdk.dll");
var t = asm.GetType("Xunlei.XlDl.TaskState");
foreach (var p in t.GetProperties()) Console.WriteLine(p.PropertyType.Name + " " + p.Name);
