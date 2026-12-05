using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace VoiceWish.Config;

/// <summary>
/// 往 BaseLib 的「模组配置」面板注册选项页。
/// BaseLib 是可选依赖：没装时整段跳过，config.ini 仍然可用。
/// </summary>
internal static class WishModConfigBootstrap
{
    public static void TryRegister()
    {
        try
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .Any(a => string.Equals(a.GetName().Name, "BaseLib", StringComparison.OrdinalIgnoreCase));
            if (!loaded)
            {
                Log.Info("没检测到 BaseLib，跳过模组配置面板注册（仍可用 config.ini）");
                return;
            }

            RegisterCore();
        }
        catch (Exception ex)
        {
            Log.Warn($"注册 BaseLib 配置面板失败（不影响许愿功能）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // 单独抽出来：BaseLib 不在时 JIT 会在这里抛 TypeLoadException，外面那层 try 能接住。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterCore()
    {
        BaseLib.Config.ModConfigRegistry.Register(ModEntry.Id, new WishModConfig());
        Log.Info("已在模组配置面板注册：语音许愿");
    }
}
