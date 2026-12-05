using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 宝箱：开箱时会给每个玩家一件遗物（多人是各投一票，单人就是自己的）。
/// 两条路都要管：
/// ① 愿望在开箱之前就记下了 —— <see cref="TreasureRoomRelicSynchronizer.BeginRelicPicking"/> 之后直接换列表；
/// ② 界面已经摆出来、才对着它念 —— 换列表 + 换那张图标（<see cref="TrySwapNow"/>）。
/// 多人不碰：每个人客户端算出来的列表本来就不一样，硬换会让「谁拿到哪件」对不上。
/// </summary>
[HarmonyPatch]
internal static class TreasureRoomPatch
{
    private static readonly FieldInfo? RelicsField =
        AccessTools.Field(typeof(TreasureRoomRelicSynchronizer), "_currentRelics");

    private static readonly FieldInfo? RunStateField =
        AccessTools.Field(typeof(TreasureRoomRelicSynchronizer), "_runState");

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking))]
    [HarmonyPostfix]
    private static void AfterBeginRelicPicking(TreasureRoomRelicSynchronizer __instance)
    {
        try
        {
            if (RelicsField?.GetValue(__instance) is not IList list || list.Count == 0) return;

            // 多人下不同步的风险不值得：只做单人。
            if (RunStateField?.GetValue(__instance) is IRunState run && run.Players.Count > 1)
            {
                Log.Info("宝箱：多人局，不动遗物（避免同步不一致）");
                return;
            }

            var wish = WishService.TakeRelicForTreasure();
            if (wish == null) return;

            // 这里必须放 canonical：NTreasureRoomRelicCollection.AnimateRelicAwards 会对列表里的模型调
            // ToMutable()，塞 mutable 进去会抛 MutableModelException，遗物就永远拿不到（点不动）。
            list[0] = wish;
            Log.Info($"宝箱兑现（开箱前就记下的愿望）：{RelicIndex.DisplayName(wish)}");
            WishService.AnnounceRelicDone(wish);
        }
        catch (System.Exception ex)
        {
            Log.Info($"宝箱替换失败：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    ///     现在换有没有意义：宝箱的遗物列表已经生成（进房间那一刻就有了），
    ///     只要还在宝箱房里、或者宝箱界面正摆在屏幕上，就换得动。
    /// </summary>
    public static bool Available
    {
        get
        {
            try
            {
                if (CurrentRelics() is not { Count: > 0 }) return false;
                if (FindCollection() != null) return true;
                return RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom is TreasureRoom;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    ///     界面已经摆出来才念的情况：把列表里那件换成愿望遗物，并把图标一起换掉。
    ///     不换图标的话，玩家看着「锚」点下去拿到「干瘪之手」，只会以为出了 bug。
    /// </summary>
    public static bool TrySwapNow(RelicModel wish, out string reason)
    {
        reason = "";
        try
        {
            var sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
            if (sync == null)
            {
                reason = "拿不到宝箱同步器";
                return false;
            }

            if (RunStateField?.GetValue(sync) is IRunState run && run.Players.Count > 1)
            {
                reason = "多人局不换（同步会对不上）";
                return false;
            }

            if (CurrentRelics() is not { Count: > 0 } list)
            {
                reason = "宝箱里没有遗物";
                return false;
            }

            // 已经有这件了就不动。
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].Id.Equals(wish.Id))
                {
                    reason = "宝箱里本来就是这件";
                    return false;
                }
            }

            // 同上：列表里放 canonical，界面显示也直接用 canonical（NRelic.Model 只读来做显示）。
            var slot = 0;
            list[slot] = wish;

            var collection = FindCollection();
            var holder = collection?.HoldersInUse.FirstOrDefault(h => h != null && h.Index == slot);
            if (holder?.Relic != null) holder.Relic.Model = wish;

            Log.Info($"宝箱当场换上遗物：{RelicIndex.DisplayName(wish)}（第 {slot + 1} 格）");
            return true;
        }
        catch (System.Exception ex)
        {
            reason = $"{ex.GetType().Name} {ex.Message}";
            return false;
        }
    }

    private static IList<RelicModel>? CurrentRelics()
    {
        var sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
        if (sync == null || RelicsField == null) return null;
        return RelicsField.GetValue(sync) as IList<RelicModel>;
    }

    private static NTreasureRoomRelicCollection? FindCollection()
    {
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return null;
        return Find(tree.Root);
    }

    private static NTreasureRoomRelicCollection? Find(Node node)
    {
        if (node is NTreasureRoomRelicCollection collection && collection.IsVisibleInTree()) return collection;
        foreach (var child in node.GetChildren())
        {
            var hit = Find(child);
            if (hit != null) return hit;
        }
        return null;
    }
}
