using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace VoiceWish;

/// <summary>模组入口。初始化日志、依赖解析、Harmony 补丁，并把运行节点挂到场景树。</summary>
[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public const string Id = "VoiceWish";

    public static string ModDirectory { get; private set; } = AppContext.BaseDirectory;

    public static void Initialize()
    {
        Log.Init();
        Log.Info("VoiceWish 初始化…");

        ModDirectory = ResolveModDirectory();
        Log.Info($"模组目录：{ModDirectory}");

        Wish.WishConfig.Load();
            Hotkeys.Load();
        Config.WishModConfigBootstrap.TryRegister();

        try
        {
            var harmony = new Harmony(Id);
            harmony.PatchAll();
            Log.Info("Harmony 补丁完成");
        }
        catch (Exception ex)
        {
            Log.Error($"Harmony 补丁失败：{ex}");
        }

        try
        {
            System.AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Log.Error("未处理异常：" + e.ExceptionObject);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
                Log.Error("未观察的任务异常：" + e.Exception);
        }
        catch { }

        Godot.Callable.From(Boot.Attach).CallDeferred();
    }

    private static string ResolveModDirectory()
    {
        var assemblyDir = Path.GetDirectoryName(typeof(ModEntry).Assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir) && Directory.Exists(assemblyDir)) return assemblyDir;

        var processDir = Path.GetDirectoryName(System.Environment.ProcessPath);
        if (!string.IsNullOrEmpty(processDir))
        {
            var candidate = Path.Combine(processDir, "mods", Id);
            if (Directory.Exists(candidate)) return candidate;
        }
        return AppContext.BaseDirectory;
    }
}
