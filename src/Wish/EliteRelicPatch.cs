using System;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;

namespace VoiceWish.Wish;

/// <summary>
/// 精英战斗掉的那件遗物。
/// 打点是奖励生成（<see cref="RelicReward.Populate"/> 之后），不是发放那一刻：
/// 奖励列表里那件遗物要先变成愿望遗物，玩家在奖励界面上看到的图标、名字、
/// 点下去拿到的东西才会是同一个——事后再换就变成「界面写 A、拿到 B」。
/// 只换「随机滚出来的」那种（精英/普通战斗奖励），预先指定的（事件、商店）不动。
/// 多人不碰：各端滚出来的不一样，硬换会让谁拿哪件对不上。
/// </summary>
[HarmonyPatch]
internal static class EliteRelicPatch
{
    private static readonly FieldInfo? RelicField =
        AccessTools.Field(typeof(RelicReward), "_relic");

    private static readonly FieldInfo? PredeterminedField =
        AccessTools.Field(typeof(RelicReward), "_predeterminedRelic");

    [HarmonyPatch(typeof(RelicReward), nameof(RelicReward.Populate))]
    [HarmonyPostfix]
    private static void AfterPopulate(RelicReward __instance)
    {
        try
        {
            if (!WishConfig.AllowEliteRelic) return;
            if (RelicField == null) return;

            // 预先指定的遗物（事件、商店、特定遗物给的）不掺和。
            if (PredeterminedField?.GetValue(__instance) != null) return;

            if (RelicField.GetValue(__instance) is not RelicModel current) return;

            var wish = WishService.TakeRelicForElite();
            if (wish == null) return;
            if (wish.Id.Equals(current.Id)) return;

            RelicField.SetValue(__instance, wish.ToMutable());
            Log.Info($"精英遗物兑现：{RelicIndex.DisplayName(current)} → {RelicIndex.DisplayName(wish)}");
            WishService.AnnounceRelicDone(wish);
        }
        catch (Exception ex)
        {
            Log.Info($"精英遗物替换失败：{ex.GetType().Name} {ex.Message}");
        }
    }
}
