using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Wish;

/// <summary>
/// 商店货架兑现。
/// 商店库存在“进店那一刻”一次性生成，走 CardFactory.CreateForMerchant（和战斗奖励的
/// CreateForReward 完全不是一条链）。所以这里单独打点：
/// 只把愿望卡塞进“本来就可能出现它”的货位——类型/稀有度必须对得上，放不下就作废。
/// 生成之后价格由原版 CalcCost 按稀有度算，商店卡照旧不升级。
/// </summary>
internal static class MerchantPatch
{
    [HarmonyPatch(typeof(CardFactory), nameof(CardFactory.CreateForMerchant),
        new[] { typeof(Player), typeof(IEnumerable<CardModel>), typeof(IEnumerable<CardModel>), typeof(CardType) })]
    private static class ByType
    {
        [HarmonyPostfix]
        private static void Postfix(Player player, IEnumerable<CardModel> options, IEnumerable<CardModel> blacklist,
            CardType type, ref CardCreationResult __result)
        {
            try
            {
                // 货位原本摇出的稀有度就是这张卡的类型，用它当约束，保证只换“本来就可能出现在这”的卡。
                var slotRarity = __result?.Card?.Rarity;
                if (!slotRarity.HasValue) return;

                if (WishService.TryApplyToMerchant(player, options, blacklist, type, slotRarity, out var wish) &&
                    wish != null)
                {
                    __result = new CardCreationResult(player.RunState.CreateCard(wish, player));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"商店货位（类型）兑现异常：{ex}");
            }
        }
    }

    [HarmonyPatch(typeof(CardFactory), nameof(CardFactory.CreateForMerchant),
        new[] { typeof(Player), typeof(IEnumerable<CardModel>), typeof(IEnumerable<CardModel>), typeof(CardRarity) })]
    private static class ByRarity
    {
        [HarmonyPostfix]
        private static void Postfix(Player player, IEnumerable<CardModel> options, IEnumerable<CardModel> blacklist,
            CardRarity rarity, ref CardCreationResult __result)
        {
            try
            {
                // Hook 可能改过稀有度，以最终生成的这张为准。
                var slotRarity = __result?.Card?.Rarity ?? rarity;

                if (WishService.TryApplyToMerchant(player, options, blacklist, null, slotRarity, out var wish) &&
                    wish != null)
                {
                    __result = new CardCreationResult(player.RunState.CreateCard(wish, player));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"商店货位（稀有度）兑现异常：{ex}");
            }
        }
    }
}
