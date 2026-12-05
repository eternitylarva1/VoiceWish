using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 商店「进门之后才说话」的兜底。
///
/// 商店货架在 <c>MerchantRoom.EnterInternal</c> 里一次性生成，进店之后再念，正常链路已经定死了。
/// 用户的实际用法就是站在商人面前念，所以这里补一手：念出愿望后，如果当前就在商店，
/// 立刻找一个「本来就可能出现它」的货位（类型/稀有度/卡池都要对得上），换成愿望卡，
/// 重算价格，再刷新那张卡的显示。找不到合适的货位就不动。
/// </summary>
[HarmonyPatch]
internal static class ShopLivePatch
{
    private static readonly FieldInfo? PoolField = AccessTools.Field(typeof(MerchantCardEntry), "_cardPool");
    private static readonly FieldInfo? TypeField = AccessTools.Field(typeof(MerchantCardEntry), "_cardType");
    private static readonly FieldInfo? RarityField = AccessTools.Field(typeof(MerchantCardEntry), "_cardRarity");
    private static readonly PropertyInfo? CreationProp =
        AccessTools.Property(typeof(MerchantCardEntry), nameof(MerchantCardEntry.CreationResult));
    private static readonly FieldInfo? CardEntryField = AccessTools.Field(typeof(NMerchantCard), "_cardEntry");

    private static MerchantInventory? _current;

    /// <summary>刚生成的那份商店库存；不在商店时为 null。</summary>
    internal static MerchantInventory? CurrentInventory => _current;

    internal static Player? CurrentPlayer => _current?.Player;

    [HarmonyPatch(typeof(MerchantInventory), nameof(MerchantInventory.CreateForNormalMerchant))]
    [HarmonyPostfix]
    private static void OnInventoryCreated(MerchantInventory __result)
    {
        _current = __result;
    }

    internal static void Clear() => _current = null;

    /// <summary>当前是否在商店房间里，且这一轮的货架还记着。</summary>
    internal static bool Available
    {
        get
        {
            if (_current == null) return false;
            try
            {
                return RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom is MerchantRoom;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>把愿望卡塞进一个合适的货位。返回是否成功。</summary>
    internal static bool TrySwapNow(CardModel wish, out string reason)
    {
        reason = "";
        var inventory = _current;
        if (inventory == null)
        {
            reason = "货架记录不存在（不是这一轮商店）";
            return false;
        }

        if (!Available)
        {
            reason = "当前不在商店房间";
            return false;
        }

        try
        {
            var player = inventory.Player;
            var entries = inventory.CharacterCardEntries.Concat(inventory.ColorlessCardEntries).ToList();

            MerchantCardEntry? typeBlocked = null;
            MerchantCardEntry? rarityBlocked = null;

            foreach (var entry in entries)
            {
                if (entry.CreationResult == null) continue;                  // 已卖掉/空位
                if (entry.CreationResult.Card.Id.Equals(wish.Id)) continue;  // 已经是它

                var pool = PoolField?.GetValue(entry) as IEnumerable<CardModel>;
                if (pool != null && !pool.Any(c => c.CanonicalInstance.Id.Equals(wish.Id)))
                {
                    rarityBlocked ??= entry;
                    continue;
                }

                var type = (CardType?)TypeField?.GetValue(entry);
                if (type.HasValue && wish.Type != type.Value)
                {
                    typeBlocked ??= entry;
                    continue;
                }

                var rarity = (CardRarity?)RarityField?.GetValue(entry);
                if (rarity.HasValue && wish.Rarity != rarity.Value) { rarityBlocked ??= entry; continue; }
                if (!rarity.HasValue && wish.Rarity == CardRarity.Basic) { rarityBlocked ??= entry; continue; }
                if (wish.Rarity == CardRarity.Basic) { rarityBlocked ??= entry; continue; }

                Swap(entry, player, wish);
                return true;
            }

            reason = typeBlocked != null
                ? "有货位，但类型对不上（货位是 " + TypeField?.GetValue(typeBlocked) + "，愿望是 " + wish.Type + "）"
                : rarityBlocked != null
                    ? "有货位，但稀有度/卡池对不上（愿望 " + wish.Rarity + "）"
                    : "这家店没有可换的卡位";
            return false;
        }
        catch (Exception ex)
        {
            reason = "替换异常：" + ex.Message;
            Log.Error($"商店当场替换失败：{ex}");
            return false;
        }
    }

    private static void Swap(MerchantCardEntry entry, Player player, CardModel wish)
    {
        var created = player.RunState.CreateCard(wish, player);
        CreationProp?.SetValue(entry, new CardCreationResult(created));

        try
        {
            entry.CalcCost();   // 价格照原版规则按稀有度重算
        }
        catch (Exception ex)
        {
            Log.Error($"重算商店价格失败：{ex}");
        }

        RefreshNode(entry);
        Log.Info($"商店当场替换：{CardIndex.NameOf(wish)}（{wish.Type}/{wish.Rarity}，价 {entry.Cost}）");
    }

    /// <summary>让已经在屏幕上的那张卡跟着换图换价（直接调 protected 的 UpdateVisual，避免重复订阅事件）。</summary>
    private static void RefreshNode(MerchantCardEntry entry)
    {
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return;

            var nodes = new List<Node>();
            Collect(tree.Root, nodes);

            foreach (var node in nodes)
            {
                if (node is not NMerchantCard card) continue;
                if (CardEntryField?.GetValue(card) != entry) continue;

                var updateVisual = AccessTools.Method(card.GetType(), "UpdateVisual");
                updateVisual?.Invoke(card, null);
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"刷新商店卡片显示失败：{ex}");
        }
    }

    private static void Collect(Node node, List<Node> into)
    {
        if (node == null) return;
        into.Add(node);
        foreach (var child in node.GetChildren())
        {
            if (child is Node n) Collect(n, into);
        }
    }
}
