using System;
using System.Collections.Generic;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>补丁：卡牌奖励生成后，用愿望替换其中一张。</summary>
[HarmonyPatch(typeof(CardFactory), nameof(CardFactory.CreateForReward), new[]
{
    typeof(Player), typeof(int), typeof(CardCreationOptions)
})]
internal static class CardRewardPatch
{
    [HarmonyPostfix]
    private static void Postfix(
        Player player,
        CardCreationOptions options,
        ref IEnumerable<CardCreationResult> __result)
    {
        try
        {
            if (__result == null) return;
            __result = WishService.Apply(player, options, __result);
        }
        catch (Exception ex)
        {
            Log.Error($"奖励补丁异常：{ex}");
        }
    }
}
