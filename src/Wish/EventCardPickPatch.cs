using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 事件里「从一张写死的小表里挑一张，然后 CreateCard 塞进牌堆」的兑现（垃圾堆 TrashHeap）。
///
/// 这类事件完全不经过 CardFactory，前面的补丁碰不到。
/// 注意：**不能**去补 <c>Rng.NextItem&lt;T&gt;</c>——那是泛型方法，Harmony 补泛型方法会把这个实例
/// 弄坏，运行时任何 NextItem 调用都会抛 EntryPointNotFoundException（实测把主菜单后加载资源整条链打断，
/// 直接黑屏）。所以改成补非泛型的 <c>RunState.CreateCard(CardModel, Player)</c>，
/// 用 Prefix 换掉传进去的卡，并用调用栈白名单限制只对特定事件生效。
/// </summary>
[HarmonyPatch]
internal static class EventCardPickPatch
{
    /// <summary>允许接管的事件（按声明类型名字前缀匹配，async 方法的 `<Grab>d__N` 也算）。</summary>
    private static readonly string[] AllowedCallers = { "TrashHeap" };

    private static readonly PropertyInfo? TrashHeapCards =
        AccessTools.Property(typeof(TrashHeap), "Cards");

    [HarmonyPatch(typeof(RunState), nameof(RunState.CreateCard),
        new[] { typeof(CardModel), typeof(Player) })]
    [HarmonyPrefix]
    private static void Prefix(ref CardModel canonicalCard)
    {
        try
        {
            if (canonicalCard == null) return;
            if (!WishConfig.AllowNonCombatRewards) return;
            if (WishService.Pending == 0) return;      // 没有待兑现的愿望就直接走原版，别加开销
            if (!CallerAllowed()) return;

            var table = ResolveTable();
            if (table == null || table.Count == 0) return;

            WishService.ApplyToPickedCard(table, ref canonicalCard);
        }
        catch (Exception ex)
        {
            Log.Error($"事件挑牌接管失败：{ex}");
        }
    }

    /// <summary>垃圾堆那张写死的 10 张表。</summary>
    private static IReadOnlyCollection<CardModel>? ResolveTable()
    {
        try
        {
            return TrashHeapCards?.GetValue(null) as CardModel[];
        }
        catch
        {
            return null;
        }
    }

    private static bool CallerAllowed()
    {
        if (AllowedCallers.Length == 0) return false;

        var trace = new System.Diagnostics.StackTrace(2, fNeedFileInfo: false);
        for (var i = 0; i < trace.FrameCount && i < 14; i++)
        {
            var type = trace.GetFrame(i)?.GetMethod()?.DeclaringType;
            while (type != null)
            {
                var name = type.Name;
                foreach (var allowed in AllowedCallers)
                {
                    if (name.StartsWith(allowed, StringComparison.Ordinal)) return true;
                }

                type = type.DeclaringType;
            }
        }

        return false;
    }
}
