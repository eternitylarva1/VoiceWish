using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 许愿池：念到卡名的当下就判定成败并立刻给出结果；
/// 应验的愿望会锁定，在下一次卡牌奖励里必定替进来（用掉后消失）。
/// </summary>
internal static class WishService
{
    private const int MaxWishes = 5;

    /// <summary>许愿当场判定：这个概率决定“应验”。</summary>
    private const double GrantChance = 0.6;

    private static readonly List<CardModel> Granted = new();
    private static readonly object Gate = new();
    private static readonly Random Rng = new();

    /// <summary>许愿应验（当下告知）。</summary>
    public static event Action<CardModel>? WishGranted;

    /// <summary>许愿落空（当下告知）。</summary>
    public static event Action<CardModel>? WishDenied;

    public static int Count
    {
        get { lock (Gate) return Granted.Count; }
    }

    /// <summary>许愿入口：当场掷骰。返回是否应验。</summary>
    public static bool TryWish(CardModel card)
    {
        bool granted;
        lock (Gate)
        {
            if (Granted.Any(w => w.Id.Equals(card.Id))) return false;

            granted = Rng.NextDouble() < GrantChance;
            if (granted)
            {
                if (Granted.Count >= MaxWishes) Granted.RemoveAt(0);
                Granted.Add(card);
            }
        }

        if (granted) WishGranted?.Invoke(card);
        else WishDenied?.Invoke(card);
        return granted;
    }

    /// <summary>已应验、等待兑现的愿望（HUD 显示用）。</summary>
    public static IReadOnlyList<CardModel> Snapshot()
    {
        lock (Gate) return Granted.ToArray();
    }

    public static bool RemoveLast()
    {
        lock (Gate)
        {
            if (Granted.Count == 0) return false;
            Granted.RemoveAt(Granted.Count - 1);
            return true;
        }
    }

    public static bool Clear()
    {
        lock (Gate)
        {
            if (Granted.Count == 0) return false;
            Granted.Clear();
            return true;
        }
    }

    public static IReadOnlyList<string> Describe()
    {
        lock (Gate)
        {
            return Granted.Count == 0
                ? new[] { "（还没有应验的愿望）" }
                : Granted.Select((c, i) => $"{i + 1}. {CardIndex.NameOf(c)}").ToArray();
        }
    }

    /// <summary>识别结果回调：清空/撤销/匹配卡名。</summary>
    public static void OnHeard(string text, IReadOnlyList<CardModel> cards)
    {
        var normalized = CardIndex.Normalize(text);
        if (normalized.Length == 0) return;

        if (normalized.Contains("清空", StringComparison.Ordinal) ||
            normalized.Contains("清除", StringComparison.Ordinal))
        {
            Clear();
            return;
        }

        if (normalized.Contains("撤销", StringComparison.Ordinal) ||
            normalized.Contains("取消", StringComparison.Ordinal))
        {
            RemoveLast();
            return;
        }

        var card = CardIndex.Match(normalized, cards);
        if (card == null) return;

        var name = CardIndex.NameOf(card);
        try
        {
            var granted = TryWish(card);
            Log.Info($"许愿：{name} → {(granted ? "应验" : "未应验")}");
        }
        catch (Exception ex)
        {
            Log.Error($"许愿失败：{ex}");
        }
    }

    /// <summary>兑现：把奖励里的一张换成最早应验的愿望卡（同一张卡不会重复出现）。</summary>
    public static IEnumerable<CardCreationResult> Apply(
        Player player,
        CardCreationOptions options,
        IEnumerable<CardCreationResult> results)
    {
        var list = results.ToList();
        if (list.Count == 0) return list;

        CardModel? wish = null;
        lock (Gate)
        {
            foreach (var candidate in Granted)
            {
                if (Eligible(player, options, candidate, list))
                {
                    wish = candidate;
                    Granted.Remove(candidate);
                    break;
                }
            }
        }

        if (wish == null) return list;

        var index = Rng.Next(list.Count);
        list[index] = new CardCreationResult(player.RunState.CreateCard(wish, player));
        Log.Info($"愿望兑现：第 {index + 1} 张 → {CardIndex.NameOf(wish)}");
        return list;
    }

    private static bool Eligible(Player player, CardCreationOptions options, CardModel wish, List<CardCreationResult> list)
    {
        foreach (var existing in list)
        {
            if (existing?.Card?.Id.Equals(wish.Id) == true) return false;
        }

        try
        {
            if (options.GetPossibleCards(player).Any(c => c.Id.Equals(wish.Id))) return true;
            var pool = player.Character?.CardPool;
            return pool != null && pool.AllCards.Any(c => c.Id.Equals(wish.Id));
        }
        catch
        {
            return true;
        }
    }
}
