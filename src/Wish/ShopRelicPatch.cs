using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;

namespace VoiceWish.Wish;

/// <summary>
/// 商店的遗物货位也能被"念出来的遗物愿望"替换。
///
/// 遗物货位由 <c>MerchantRelicEntry.FillSlot(RelicRarity, blacklist)</c> 生成（构造时与每次补货时都会走），
/// 里面用 <c>RelicFactory.PullNextRelicFromBack</c> 按稀有度抽一件、并带 <c>IsAllowedInShops</c> 过滤。
/// 所以这里的口径和卡一样：货位本来是什么稀有度，就只能换成同稀有度的愿望遗物；
/// 换上去之后价格照原版 <c>MerchantCost</c> 与 0.85~1.15 浮动重算，不做特例。
/// </summary>
[HarmonyPatch]
internal static class ShopRelicPatch
{
    private static readonly PropertyInfo? ModelProp =
        AccessTools.Property(typeof(MerchantRelicEntry), nameof(MerchantRelicEntry.Model));

    private static readonly FieldInfo? RelicEntryField =
        AccessTools.Field(typeof(NMerchantRelic), "_relicEntry");

    private static readonly MethodInfo? UpdateVisualMethod =
        AccessTools.Method(typeof(NMerchantRelic), "UpdateVisual");

    /// <summary>当前是否就在商店里（能当场换）。</summary>
    public static bool Available => ShopLivePatch.CurrentInventory != null;

    [HarmonyPatch]
    private static MethodBase? TargetMethod()
    {
        try
        {
            return AccessTools.Method(
                typeof(MerchantRelicEntry),
                "FillSlot",
                new[] { typeof(RelicRarity), typeof(IEnumerable<RelicModel>) });
        }
        catch (Exception ex)
        {
            Log.Warn($"找不到 MerchantRelicEntry.FillSlot：{ex.Message}");
            return null;
        }
    }

    [HarmonyPostfix]
    private static void AfterFillSlot(MerchantRelicEntry __instance)
    {
        try
        {
            if (!WishConfig.AllowShop) return;
            var current = __instance.Model;
            if (current == null) return;

            var wish = WishService.TakeRelicForShop(current.Rarity);
            if (wish == null) return;
            if (!wish.IsAllowedInShops) return;

            var before = RelicIndex.DisplayName(current);
            if (!SetModel(__instance, wish)) return;

            Log.Info($"商店遗物货位替换：{before} → {RelicIndex.DisplayName(wish)}" +
                     $"（{wish.Rarity}，价 {__instance.Cost}）");
            WishService.AnnounceRelicDone(wish);
        }
        catch (Exception ex)
        {
            Log.Error($"替换商店遗物失败：{ex}");
        }
    }

    /// <summary>进门之后才念的遗物愿望：当场找一个稀有度对得上的货位换掉。</summary>
    public static bool TrySwapNow(RelicModel wish, out string reason)
    {
        reason = "当前不在商店";
        var inventory = ShopLivePatch.CurrentInventory;
        if (inventory == null) return false;

        try
        {
            if (!wish.IsAllowedInShops)
            {
                reason = "这件遗物本来就不进商店";
                return false;
            }

            var entry = inventory.RelicEntries
                .FirstOrDefault(e => e.Model != null && e.Model.Rarity == wish.Rarity);
            if (entry == null)
            {
                reason = $"没有 {wish.Rarity} 的遗物货位";
                return false;
            }

            var before = RelicIndex.DisplayName(entry.Model!);
            if (!SetModel(entry, wish))
            {
                reason = "写入货位失败";
                return false;
            }

            Log.Info($"商店当场换上遗物：{before} → {RelicIndex.DisplayName(wish)}（价 {entry.Cost}）");
            reason = "已替换";
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            Log.Error($"商店当场替换遗物失败：{ex}");
            return false;
        }
    }

    private static bool SetModel(MerchantRelicEntry entry, RelicModel relic)
    {
        if (ModelProp == null) return false;

        RelicModel mutable;
        try
        {
            mutable = relic.ToMutable();
        }
        catch
        {
            mutable = relic;
        }

        ModelProp.SetValue(entry, mutable);
        entry.CalcCost();
        RefreshNode(entry);
        return true;
    }

    /// <summary>把 3D 商店里那件遗物的图标与价格刷新一遍。</summary>
    private static void RefreshNode(MerchantRelicEntry entry)
    {
        if (RelicEntryField == null || UpdateVisualMethod == null) return;
        if (Engine.GetMainLoop() is not SceneTree tree) return;

        foreach (var node in Collect(tree.Root))
        {
            if (node is not NMerchantRelic relicNode) continue;
            if (!ReferenceEquals(RelicEntryField.GetValue(relicNode), entry)) continue;

            try
            {
                UpdateVisualMethod.Invoke(relicNode, null);
            }
            catch (Exception ex)
            {
                Log.Warn($"刷新商店遗物图标失败：{ex.Message}");
            }

            return;
        }
    }

    private static IEnumerable<Node> Collect(Node root)
    {
        foreach (var child in root.GetChildren())
        {
            if (child == null) continue;
            yield return child;
            foreach (var nested in Collect(child)) yield return nested;
        }
    }
}
