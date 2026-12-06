using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 「奖励界面已经摆出来了」这条路。
/// 背景：战斗奖励的三张卡在战斗结束那一刻就生成好了（CardReward.Populate → CardFactory.CreateForReward），
/// 奖励界面只是把它们摆出来。所以站在奖励界面上说话，走 CreateForReward 那条线已经来不及。
///
/// 做法：**原地换**。改 _options 里那一格，再让对应的卡架（NGridCardHolder）重新挂上这张卡：
/// holder.ReassignToCard(card, …) 会换模型、重画，并重算 _baseCard ——
/// 这样 SelectCard 里「点的这张 == _options 里的哪一张」的比对还能对上，跳过/选择都正常。
///
/// 早先的写法是换完之后调 screen.RefreshOptions(...)，那是**错的**：
/// 它会把整排卡架 QueueFree 再重建一遍（延迟释放，这一帧新旧两排都在，看上去像又开了一个界面），
/// 而且它重建的是新的节点，原来那套交互/焦点/完成回调全废 —— 表现就是「点卡没反应、点跳过也没反应」。
/// </summary>
[HarmonyPatch]
internal static class RewardScreenPatch
{
    // 这几个都是**私有字段**。以前用 AccessTools.Property 取 _options，永远是 null。
    private static readonly FieldInfo? OptionsField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_options");

    private static readonly FieldInfo? CardRowField =
        AccessTools.Field(typeof(NCardRewardSelectionScreen), "_cardRow");

    /// <summary>当前正开着奖励界面。</summary>
    public static bool Available
    {
        get
        {
            try
            {
                return Current() != null;
            }
            catch
            {
                return false;
            }
        }
    }

    private static NCardRewardSelectionScreen? Current()
    {
        if (NOverlayStack.Instance?.Peek() is NCardRewardSelectionScreen top) return top;

        // 兜底：有些场景（事件奖励、涅奥的遗物）界面挂在别处，栈顶不是它。
        try
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return null;
            return FindVisible(tree.Root);
        }
        catch
        {
            return null;
        }
    }

    private static NCardRewardSelectionScreen? FindVisible(Node node)
    {
        if (node is NCardRewardSelectionScreen screen && screen.IsVisibleInTree()) return screen;
        foreach (var child in node.GetChildren())
        {
            if (child is Node n && FindVisible(n) is { } found) return found;
        }
        return null;
    }

    /// <summary>屏幕里那一份真正的列表（要能写，不能是副本）。</summary>
    private static IList<CardCreationResult>? OptionsList(NCardRewardSelectionScreen screen)
    {
        return OptionsField?.GetValue(screen) as IList<CardCreationResult>;
    }

    private static List<NGridCardHolder> Holders(NCardRewardSelectionScreen screen)
    {
        if (CardRowField?.GetValue(screen) is not Control row) return new List<NGridCardHolder>();
        return row.GetChildren().OfType<NGridCardHolder>().ToList();
    }

    private static Player? LocalPlayer()
    {
        try
        {
            var state = RunManager.Instance?.DebugOnlyGetState();
            return state?.Players?.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>界面刚摆出来：如果这时已经有愿望，直接换掉一张。</summary>
    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.AfterOverlayOpened))]
    [HarmonyPostfix]
    private static void AfterOverlayOpened_Postfix(NCardRewardSelectionScreen __instance)
    {
        try
        {
            // 卡架可能还在这一帧里建，挪到下一帧再看。
            Callable.From(() =>
            {
                try
                {
                    TrySwapOnScreen(__instance, "界面弹出");
                }
                catch (Exception ex)
                {
                    Log.Error($"奖励界面弹出时替换失败：{ex}");
                }
            }).CallDeferred();
        }
        catch (Exception ex)
        {
            Log.Error($"奖励界面弹出时排替换失败：{ex}");
        }
    }

    /// <summary>界面开着时念到愿望：立刻换一张（供 WishService 调）。</summary>
    public static bool TrySwapNow(CardModel wish, out string reason)
    {
        reason = "";
        var screen = Current();
        if (screen == null)
        {
            reason = "当前没有奖励界面";
            try
            {
                var peek = NOverlayStack.Instance?.Peek();
                Log.Info($"奖励界面没找到，栈顶是：{peek?.GetType().Name ?? "空"}");
            }
            catch { }
            return false;
        }

        var options = OptionsList(screen);
        if (options == null || options.Count == 0)
        {
            reason = "拿不到这一批选项";
            return false;
        }

        var player = LocalPlayer();
        if (player == null)
        {
            reason = "拿不到本地玩家";
            return false;
        }

        if (options.Any(r => r?.Card?.Id.Equals(wish.Id) == true))
        {
            reason = "这张已经在选项里";
            return false;
        }

        try
        {
            // 默认只换「本角色卡池里有的牌」；设置里放开了「本局不该出现的牌」之后这层不拦，
            // 否则界面开着时念出来的别的角色的牌会在这儿被挡掉，表现就是「应了但没换」。
            var pool = player.Character?.CardPool;
            if (!WishConfig.AllowForeignCards && pool != null && !pool.AllCards.Any(c => c.Id.Equals(wish.Id)))
            {
                reason = "不在当前角色卡池里";
                return false;
            }
        }
        catch
        {
            reason = "读不到角色卡池";
            return false;
        }

        var holders = Holders(screen);
        if (holders.Count != options.Count)
        {
            reason = $"卡架数量对不上（{holders.Count}/{options.Count}）";
            return false;
        }

        var slot = Random.Shared.Next(options.Count);
        var card = player.RunState.CreateCard(wish, player);
        RollUpgrade(player, card);
        options[slot] = new CardCreationResult(card);
        holders[slot].ReassignToCard(card, PileType.None, null, ModelVisibility.Visible);

        Log.Info($"奖励界面当场替换：第 {slot + 1} 张 → {CardIndex.NameOf(wish)}{(card.IsUpgraded ? "（升级）" : "")}");
        return true;
    }

    /// <summary>
    ///     界面开着、愿望才刚许下（或者刚才没换成功）时兜一手：每隔一小会儿再看一眼。
    ///     只有真的有待兑现愿望才会动手，换完就把愿望从列表里取走，不会循环替换。
    /// </summary>
    public static void Tick()
    {
        try
        {
            if (WishService.Pending <= 0) return;

            var now = Time.GetTicksMsec();
            if (now - _lastSweepMs < 700) return;
            _lastSweepMs = now;

            var screen = Current();
            if (screen == null) return;
            TrySwapOnScreen(screen, "界面常驻");
        }
        catch (Exception ex)
        {
            Log.Warn($"奖励界面常驻检查失败：{ex.Message}");
        }
    }

    private static double _lastSweepMs;

    private static void TrySwapOnScreen(NCardRewardSelectionScreen screen, string when)
    {
        var options = OptionsList(screen);
        if (options == null || options.Count == 0) return;

        var player = LocalPlayer();
        if (player == null) return;

        var holders = Holders(screen);
        if (holders.Count != options.Count)
        {
            Log.Info($"奖励界面（{when}）先不动：卡架 {holders.Count} 个、选项 {options.Count} 个");
            return;
        }

        if (!WishService.TryReplaceShown(player, options, out var replaced, out var why, out var slot))
        {
            if (!string.IsNullOrEmpty(why)) Log.Info($"奖励界面（{when}）没换：{why}");
            return;
        }

        var card = options[slot].Card;
        holders[slot].ReassignToCard(card, PileType.None, null, ModelVisibility.Visible);
        Ui.Say.Show($"愿望兑现：{CardIndex.NameOf(replaced!)}", 1.6f);
        Log.Info($"奖励界面（{when}）替换成功：{CardIndex.NameOf(replaced!)}");
    }

    private static void RollUpgrade(Player player, CardModel card)
    {
        try
        {
            if (!card.IsUpgradable) return;
            var rng = player.PlayerRng.Rewards;
            var roll = (decimal)rng.NextFloat();
            var odds = card.Rarity == CardRarity.Rare
                ? 0m
                : player.RunState.CurrentActIndex *
                  AscensionHelper.GetValueIfAscension(AscensionLevel.Scarcity, 0.125m, 0.25m);
            if (roll <= odds) MegaCrit.Sts2.Core.Commands.CardCmd.Upgrade(card);
        }
        catch (Exception ex)
        {
            Log.Warn($"奖励界面升级掷骰失败（保持不升级）：{ex.Message}");
        }
    }
}
