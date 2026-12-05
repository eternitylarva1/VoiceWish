using System;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish;

/// <summary>
/// 「真正在爬塔里」的判定：主菜单、选角色、选先古、读档确认这些界面都不算。
/// 只有当前 RunState 已经进了某个房间（地图/战斗/商店/事件…）才算，麦克风与许愿才启动。
/// </summary>
internal static class RunGate
{
    public static bool Active
    {
        get
        {
            try
            {
                var manager = RunManager.Instance;
                if (manager == null || !manager.IsInProgress) return false;

                // State 是私有属性，但 DebugOnlyGetState() 是公开的直读入口。
                var state = manager.DebugOnlyGetState();
                return state?.CurrentRoom != null;
            }
            catch
            {
                return false;
            }
        }
    }
}
