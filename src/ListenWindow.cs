using VoiceWish.Wish;

namespace VoiceWish;

/// <summary>
/// 什么时候才「开着耳朵」。
///
/// 只有两个条件：进了对局（房间里），并且面板上的许愿开关是开的。
/// 战斗里、战斗结算、奖励界面、事件、商店、篝火、宝箱——一处都不再静音：
///   · 卡还没生成时说话 → 生成时替换（CardFactory 那条原路线）。
///   · 卡已经摆出来（奖励界面三选一）时说话 → 走「当场替换」路线（RewardScreenPatch）。
/// 愿望的生命周期见 WishService：离开房间即作废，但「战斗结束 → 奖励界面」这一段算同一个房间。
/// </summary>
internal static class ListenWindow
{
    public static bool Open
    {
        get
        {
            try
            {
                if (!RunGate.Active) return false;
                return WishConfig.ListenEnabled;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>给 HUD 用的一句话说明。</summary>
    public static string Reason(bool open)
    {
        if (open) return "在听";
        if (!RunGate.Active) return "不在对局里";
        return "已暂停";
    }
}
