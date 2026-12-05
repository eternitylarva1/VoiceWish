using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;

namespace VoiceWish.Wish;

/// <summary>
/// 「随机变一张牌」——原版走 CardFactory.CreateRandomCardForTransform，
/// 从“这张卡原本能变出来的卡”里随机取一张。补丁把取到的那张换成愿望卡，
/// 但前提是愿望卡本来就在这个候选集里（绝不做无中生有）。
/// </summary>
[HarmonyPatch(typeof(CardFactory), nameof(CardFactory.CreateRandomCardForTransform),
    new[] { typeof(CardModel), typeof(bool), typeof(Rng) })]
internal static class TransformPatch
{
    [HarmonyPostfix]
    private static void Postfix(CardModel original, bool isInCombat, ref CardModel __result)
    {
        try
        {
            __result = WishService.ApplyToTransform(original, isInCombat, __result);
        }
        catch (Exception ex)
        {
            Log.Error($"变形补丁异常：{ex}");
        }
    }
}

/// <summary>
/// 「从一堆牌里随机获得一张」——发现、攻击药水这类走 CardFactory.GetForCombat /
/// GetDistinctForCombat，从传入的池子里随机取。补丁替换其中一张为愿望卡，
/// 同样要求愿望卡本来就在这个池子里。
/// </summary>
[HarmonyPatch(typeof(CardFactory), nameof(CardFactory.GetForCombat),
    new[] { typeof(Player), typeof(IEnumerable<CardModel>), typeof(int), typeof(Rng) })]
internal static class CombatGenerationPatch
{
    [HarmonyPostfix]
    private static void Postfix(Player player, IEnumerable<CardModel> cards, ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = WishService.ApplyToCombatGeneration(player, cards, __result);
        }
        catch (Exception ex)
        {
            Log.Error($"随机获得补丁异常：{ex}");
        }
    }
}

[HarmonyPatch(typeof(CardFactory), nameof(CardFactory.GetDistinctForCombat),
    new[] { typeof(Player), typeof(IEnumerable<CardModel>), typeof(int), typeof(Rng) })]
internal static class DistinctCombatGenerationPatch
{
    [HarmonyPostfix]
    private static void Postfix(Player player, IEnumerable<CardModel> cards, ref IEnumerable<CardModel> __result)
    {
        try
        {
            __result = WishService.ApplyToCombatGeneration(player, cards, __result);
        }
        catch (Exception ex)
        {
            Log.Error($"随机获得补丁异常：{ex}");
        }
    }
}
