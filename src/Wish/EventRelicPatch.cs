using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Wish;

/// <summary>
/// 事件里给的遗物：默认不许（选项文案与代价是写死的，换了会名不副实），
/// 在设置里打开「事件里的遗物」之后，选中的那件会在真正入包前换成愿望遗物。
/// 打点是 RelicCmd.Obtain 的 Prefix —— 不改界面显示什么，只改最后发什么。
/// 多人不碰：各端算出来的不一样。
/// </summary>
[HarmonyPatch]
internal static class EventRelicPatch
{
    [HarmonyPatch(typeof(RelicCmd), nameof(RelicCmd.Obtain), new[] { typeof(RelicModel), typeof(Player), typeof(int) })]
    [HarmonyPrefix]
    private static void BeforeObtain(ref RelicModel relic)
    {
        try
        {
            if (!WishConfig.AllowEventRelic) return;

            var wish = WishService.TakeRelicForEvent();
            if (wish == null) return;
            if (wish.Id.Equals(relic.Id)) return;

            Log.Info($"事件遗物兑现：{RelicIndex.DisplayName(relic)} → {RelicIndex.DisplayName(wish)}");
            relic = wish.ToMutable();
            WishService.AnnounceRelicDone(wish);
        }
        catch (Exception ex)
        {
            Log.Info($"事件遗物替换失败：{ex.GetType().Name} {ex.Message}");
        }
    }
}
