using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Wish;

/// <summary>
/// 本场战斗的「念牌统计」。
/// 每次成功匹配到一张牌就计一次；概率＝该牌次数 ÷ 本场最高次数，
/// 所以念得最多的那张概率是 100%（默认就会兑现），其余按念的次数摊开。
/// 战斗开始时清零，界面上用条形图标出来。
/// </summary>
internal static class WishStats
{
    private sealed class Entry
    {
        public CardModel Card = null!;
        public int Times;
        public int Seq;
    }

    private static readonly Dictionary<string, Entry> Map = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static int _seq;

    public static void Reset()
    {
        lock (Gate)
        {
            if (Map.Count > 0) Log.Info($"本场战斗统计清零（上一场念了 {Map.Count} 种牌）");
            Map.Clear();
        }
    }

    public static void Record(CardModel card)
    {
        if (card == null) return;
        var key = card.Id.ToString();
        lock (Gate)
        {
            if (Map.TryGetValue(key, out var entry))
            {
                entry.Times++;
                entry.Seq = ++_seq;
                entry.Card = card;
            }
            else
            {
                Map[key] = new Entry { Card = card, Times = 1, Seq = ++_seq };
            }
        }
    }

    /// <summary>本场这张牌已经兑现过几次（每兑现一次，再喊的门槛就高一点）。</summary>
    private static readonly Dictionary<string, int> _granted = new(StringComparer.Ordinal);

    public static void RecordGranted(CardModel card)
    {
        if (card == null) return;
        var key = card.Id.ToString();
        lock (Gate)
        {
            _granted[key] = (_granted.TryGetValue(key, out var n) ? n : 0) + 1;
        }
    }

    public static int GrantedTimes(CardModel card)
    {
        if (card == null) return 0;
        var key = card.Id.ToString();
        lock (Gate) return _granted.TryGetValue(key, out var n) ? n : 0;
    }

    public static void ResetGranted()
    {
        lock (Gate) _granted.Clear();
    }

    /// <summary>最近一次念到这张牌的次序（同分时用它决定谁先兑现，越近越优先）。</summary>
    public static int SeqOf(CardModel card)
    {
        var key = card.Id.ToString();
        lock (Gate) return Map.TryGetValue(key, out var entry) ? entry.Seq : 0;
    }

    /// <summary>把某张牌从统计里删掉（误识别时用来纠正，例如把「攻击」听成了「打击」）。</summary>
    public static bool Remove(CardModel card)
    {
        var key = card.Id.ToString();
        lock (Gate)
        {
            if (!Map.Remove(key)) return false;
            Log.Info($"已从念牌统计里移除：{CardIndex.NameOf(card)}");
            return true;
        }
    }

    /// <summary>本场这张牌被念过几次。</summary>
    public static int TimesOf(CardModel card)
    {
        if (card == null) return 0;
        var key = card.Id.ToString();
        lock (Gate) return Map.TryGetValue(key, out var entry) ? entry.Times : 0;
    }

    /// <summary>
    /// 召唤成功率：底概率起步，每多喊一次加一档，到上限封顶。
    /// 喊到上限也还是可能不来 —— 这就是「运气」的部分，失败台词会顺势说「这次没来」。
    /// <paramref name="extraAttempts"/> 传 1 时算的是「再喊一次」的概率，面板上用来预告。
    /// </summary>
    public static double SummonChance(CardModel card, int extraAttempts = 0)
    {
        var baseChance = Math.Clamp(WishConfig.GrantChance, 0.0, 1.0);
        var cap = Math.Clamp(WishConfig.SummonCap, 0.0, 1.0);
        if (cap < baseChance) cap = baseChance;

        // 设成 1 就是「喊了就给」，不吃衰减（测试和演示都用这个口径）。
        if (baseChance >= 0.999) return 1.0;

        var step = Math.Clamp(WishConfig.SummonStep, 0.0, 1.0);
        var calls = Math.Max(0, TimesOf(card) - 1 + extraAttempts);
        var decay = Math.Clamp(WishConfig.SuccessPenalty, 0.0, 1.0) * GrantedTimes(card);

        // 喊出来的原始概率（还没扣衰减）。
        var raw = baseChance + step * calls;
        // 衰减扣到「下限」就停；但下限不会把概率抬到没衰减时之上（基础设得极低时按原值）。
        var floorHere = Math.Min(Math.Clamp(WishConfig.SuccessFloor, 0.0, 1.0), raw);
        return Math.Max(0.05, Math.Max(floorHere, Math.Min(cap, raw - decay)));
    }

    /// <summary>某张牌的兑现概率：0~1（现在就是「再喊一次会是多少」）。</summary>
    public static double ChanceOf(CardModel card) => SummonChance(card);

    public static IReadOnlyList<(CardModel Card, int Times, double Chance)> Snapshot()
    {
        int max;
        List<Entry> entries;
        lock (Gate)
        {
            entries = Map.Values.ToList();
            max = entries.Count == 0 ? 0 : entries.Max(e => e.Times);
        }

        if (entries.Count == 0) return Array.Empty<(CardModel, int, double)>();

        return entries
            .OrderByDescending(e => e.Times)
            .ThenBy(e => CardIndex.NameOf(e.Card), StringComparer.Ordinal)
            .Select(e => (e.Card, e.Times, Math.Min(1.0, (double)e.Times / max)))
            .ToArray();
    }
}
