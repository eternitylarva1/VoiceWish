using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace VoiceWish;

/// <summary>模块级初始化：在入口方法被 JIT 之前就挂好依赖解析，避免 typeof(Vosk) 触发 FileNotFound。</summary>
internal static class Native
{
    public static string Directory { get; private set; } = AppContext.BaseDirectory;

    [ModuleInitializer]
    internal static void Init()
    {
        try
        {
            var dir = Path.GetDirectoryName(typeof(Native).Assembly.Location);
            if (string.IsNullOrEmpty(dir)) return;
            Directory = dir;

            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                try
                {
                    var name = new AssemblyName(args.Name).Name;
                    if (string.IsNullOrEmpty(name)) return null;
                    var path = Path.Combine(Directory, name + ".dll");
                    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
                }
                catch
                {
                    return null;
                }
            };

            // 先把 MinGW 运行库按绝对路径载入，libvosk 的依赖才能被解析
            foreach (var dep in new[] { "libwinpthread-1.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll" })
            {
                var depPath = Path.Combine(Directory, dep);
                if (File.Exists(depPath)) NativeLibrary.TryLoad(depPath, out _);
            }

            var voskPath = Path.Combine(Directory, "Vosk.dll");
            if (File.Exists(voskPath))
            {
                var vosk = Assembly.LoadFrom(voskPath);
                NativeLibrary.SetDllImportResolver(vosk, Resolve);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("原生依赖初始化失败：" + ex.Message);
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var fileName = name.Contains('.') ? name : name + ".dll";
        foreach (var candidate in new[] { fileName, "libvosk.dll" })
        {
            var file = Path.Combine(Directory, candidate);
            if (File.Exists(file) && NativeLibrary.TryLoad(file, out var handle)) return handle;
        }
        return IntPtr.Zero;
    }
}
