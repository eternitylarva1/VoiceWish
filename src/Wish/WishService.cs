using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace VoiceWish.Wish;

/// <summary>
/// 许愿池。规则（2026-12-04 按需求重订）：
/// 1. 念到卡名的当下判定成败，应验的愿望锁定；
/// 2. 愿望不随房间作废——一直留到兑现，或被上限挤掉，或你说「清空/撤销」；
/// 3. 兑现遵守「这个位置本来可能出现什么」：
///    · 卡还没生成（战斗结算的那一刻）→ 生成时替换（CardFactory.CreateForReward 那条）；
///    · 卡已经摆出来（奖励界面三选一）→ 当场替换已生成的那一批（RewardScreenPatch）；
///    · 商店货架、事件挑牌、随机变形/发现 → 各自按原规则换；
/// 4. 绝不做无中生有：愿望卡不在该位置的可能范围里就不动。
/// </summary>
internal static class WishService
{
    private static readonly List<CardModel> Granted = new();
    private static readonly object Gate = new();
    private static readonly Random Rng = new();

    /// <summary>同一次说话里已经判定过的牌（半截结果会反复出现同一张，不能重复触发）。</summary>
    private static readonly HashSet<string> UtteranceSeen = new(StringComparer.Ordinal);

    /// <summary>本房间已经兑现过的卡（同一张卡一间房只兑现一次，避免重复念就重复塞）。</summary>
    private static readonly HashSet<string> FulfilledThisRoom = new(StringComparer.Ordinal);

    private static readonly object UtteranceGate = new();

    // ---- 遗物愿望（目前只在商店的遗物货位兑现）----
    private static readonly List<RelicModel> GrantedRelics = new();
    private static readonly HashSet<string> FulfilledRelicsThisRoom = new(StringComparer.Ordinal);

    /// <summary>刚兑现过的遗物——面板上还要显示一会儿（带 ✓）。</summary>
    private static readonly List<RelicModel> RecentRelics = new();

    public static event Action<CardModel>? WishGranted;
    public static event Action<CardModel>? WishDenied;

    public static int Count
    {
        get { lock (Gate) return Granted.Count; }
    }

    public static bool TryWish(CardModel card)
    {
        // 不在对局里（主菜单/选角色）念什么都当没发生。
        if (!RunGate.Active) return false;

        // 这张牌有可能真的出现在本局里吗？基础牌、状态/诅咒、别的角色的牌——许了也发不出来。
        if (!CanWish(card, out var blocked))
        {
            RejectCard(card, blocked);
            return false;
        }

        bool granted;
        lock (Gate)
        {
            if (Granted.Any(w => w.Id.Equals(card.Id))) return false;
            if (FulfilledThisRoom.Contains(card.Id.ToString()))
            {
                Log.Info($"这张本房间已经兑现过了，不再重复塞：{CardIndex.NameOf(card)}");
                return false;
            }

            // 概率来自本场战斗的念牌次数：念得最多的那张是 100%，其余按次数摊开。
            var chance = WishStats.ChanceOf(card);
            granted = chance >= 1.0 || Rng.NextDouble() < chance;
            if (granted)
            {
                if (Granted.Count >= WishConfig.MaxWishes) Granted.RemoveAt(0);
                Granted.Add(card);
            }
        }

        if (granted) WishGranted?.Invoke(card);
        else WishDenied?.Invoke(card);

        if (!granted) return false;

        // 已经摆出来的东西：商店货架、奖励界面三选一——当场换一个。
        if (ShopLivePatch.Available)
        {
            if (ShopLivePatch.TrySwapNow(card, out var reason))
            {
                lock (Gate)
                {
                    Granted.Remove(card);
                    MarkFulfilled(card);
                }

                return true;
            }

            Log.Info($"商店当场没换成：{CardIndex.NameOf(card)} —— {reason}");
        }

        if (RewardScreenPatch.Available)
        {
            if (RewardScreenPatch.TrySwapNow(card, out var reason))
            {
                lock (Gate)
                {
                    Granted.Remove(card);
                    MarkFulfilled(card);
                }

                return true;
            }

            Log.Info($"奖励界面当场没换成：{CardIndex.NameOf(card)} —— {reason}");
        }

        return true;
    }

    /// <summary>
    /// 这张牌有没有可能真的出现在本局里。基础牌（打击/防御，只在开局牌组里）、
    /// 状态/诅咒牌、别的角色的牌都不算——许了只会挂在愿望表里一直发不出去，
    /// 玩家看到的就是「说了此事已成，但什么都没来」。
    /// 拿不到对局或卡池时放行：宁可放过，也不要误杀。
    /// </summary>
    public static bool CanWish(CardModel card, out string? why)
    {
        why = null;
        if (card == null)
        {
            why = "没有这张牌";
            return false;
        }

        var name = CardIndex.NameOf(card);

        // 设置里放开了「本局不该出现的牌也认」：卡池归属、基础牌、状态/诅咒一律不再拦，
        // 念到就收下，兑现时也是硬塞。
        if (WishConfig.AllowForeignCards) return true;

        if (card.Rarity == CardRarity.Basic && !WishConfig.AllowBasicCards)
        {
            why = $"「{name}」是基础牌，不进任何卡池（设置 → 许愿范围 里可以放开）";
            return false;
        }

        if (card.Rarity is CardRarity.Status or CardRarity.Curse ||
            card.Type is CardType.Status or CardType.Curse)
        {
            why = $"「{name}」是状态/诅咒牌，不进卡池";
            return false;
        }

        var pool = CurrentPlayer()?.Character?.CardPool;
        if (pool == null) return true;

        try
        {
            if (pool.IsColorless) return true;          // 无色池：本来就什么都能出
            if (card.Pool is { IsColorless: true }) return true;
            if (pool.AllCardIds.Contains(card.Id)) return true;
        }
        catch
        {
            return true;
        }

        why = $"「{name}」是别的角色的牌，本局卡池里没有";
        return false;
    }

    /// <summary>这张牌在不在本局角色的卡池里（无色牌算在）。拿来判断「本局根本没有的牌」。</summary>
    private static bool InOwnPool(CardModel card)
    {
        try
        {
            var pool = CurrentPlayer()?.Character?.CardPool;
            if (pool == null) return true;
            if (pool.IsColorless) return true;
            if (card.Pool is { IsColorless: true }) return true;
            return pool.AllCardIds.Contains(card.Id);
        }
        catch
        {
            return true;
        }
    }

    private static Player? CurrentPlayer()
    {
        try
        {
            var state = RunManager.Instance?.DebugOnlyGetState();
            if (state == null || state.Players.Count == 0) return null;
            return state.Players[0];
        }
        catch
        {
            return null;
        }
    }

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
            var had = Granted.Count > 0;
            Granted.Clear();
            GrantedRelics.Clear();
            return had;
        }
    }

    /// <summary>回主菜单时用：愿望、已兑现记录、当前这句的去重一起清掉。</summary>
    public static void ClearAll()
    {
        lock (Gate)
        {
            Granted.Clear();
            FulfilledThisRoom.Clear();
            GrantedRelics.Clear();
            FulfilledRelicsThisRoom.Clear();
            RecentRelics.Clear();
        }
        ResetUtterance();
        // 回主菜单/清空一切的时候，「兑现过几次」的账也归零。
        WishStats.ResetGranted();
    }

    /// <summary>
    /// 离开房间：愿望作废（愿望只在当前房间有效）。
    /// 战斗结束到奖励界面这一段仍算同一个房间，所以那时说的话照样能用；
    /// 真正清空发生在离开这个房间的时候。
    /// </summary>
    public static void OnRoomExit()
    {
        lock (Gate)
        {
            Granted.Clear();
            GrantedRelics.Clear();
            FulfilledThisRoom.Clear();
            FulfilledRelicsThisRoom.Clear();
            RecentRelics.Clear();
        }
        ShopLivePatch.Clear();
    }

    /// <summary>进入新房间：兜底再清一次（读档/异常路径下可能没收到 RoomExited）。</summary>
    public static void OnRoomEntered()
    {
        lock (Gate)
        {
            FulfilledThisRoom.Clear();
            FulfilledRelicsThisRoom.Clear();
            RecentRelics.Clear();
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

    /// <summary>
    /// 处理一句识别结果。<paramref name="isFinal"/> = false 表示这是「还在说」的半截结果：
    /// 只要里面出现了卡名就先兑现，让反应时间从「说完 + 静音判定」压到零点几秒。
    /// 同一次说话里同一张牌只算一次，句末清空。
    /// </summary>
    public static string? OnHeard(string text, IReadOnlyList<CardModel> cards, IReadOnlyList<RelicModel>? relics = null, bool isFinal = true)
    {
        var normalized = CardIndex.Normalize(text);
        if (normalized.Length == 0) return null;

        if (isFinal)
        {
            // 命令词只在整句确定时才认，半截文本里蹦出「清空」不当真。
            if (normalized.Contains("清空", StringComparison.Ordinal) ||
                normalized.Contains("清除", StringComparison.Ordinal))
            {
                Clear();
                ResetUtterance();
                return null;
            }

            if (normalized.Contains("撤销", StringComparison.Ordinal) ||
                normalized.Contains("取消", StringComparison.Ordinal))
            {
                RemoveLast();
                ResetUtterance();
                return null;
            }
        }

        // 触发词（默认「爹」）：位置可配（后置/前置/前后都行）。没带触发词就当没听见。
        if (!TryStripTrigger(normalized, out var core))
        {
            if (isFinal)
            {
                var missed = CardIndex.Match(normalized, cards);
                if (missed != null && HintShownForUtterance != missed.Id.ToString())
                {
                    HintShownForUtterance = missed.Id.ToString();
                    Log.Info($"没念触发词：听到「{normalized}」，不算数");
                    Ui.Say.Show($"要说「{WithTrigger(CardIndex.NameOf(missed))}」\n" +
                                $"（后缀可以在设置里改：语音许愿 → 触发词）", 2.6f);
                }

                ResetUtterance();
            }

            return null;
        }

        // 半截结果走快路径（不做读音兜底），句末结果才跑完整匹配。
        var card = isFinal ? CardIndex.Match(core, cards) : CardIndex.MatchFast(core);
        if (card == null)
        {
            // 卡名没对上时，再试遗物名——但只在当前房间真会给遗物时才试
            // （宝箱、商店、精英战斗；事件默认不许，设置里能放开）。
            var relic = Scene == WishScene.Cards || relics == null || relics.Count == 0
                ? null
                : RelicIndex.Match(core, relics);
            if (relic != null)
            {
                bool relicFirst;
                lock (UtteranceGate) relicFirst = UtteranceSeen.Add(relic.Id.ToString());

                if (relicFirst)
                {
                    try
                    {
                        TryWishRelic(relic);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"遗物许愿失败：{ex}");
                    }
                }

                if (isFinal) ResetUtterance();
                return RelicIndex.DisplayName(relic);
            }

            if (isFinal) ResetUtterance();
            return null;
        }

        bool first;
        lock (UtteranceGate) first = UtteranceSeen.Add(card.Id.ToString());

        if (first && !CanWish(card, out var blocked))
        {
            // 许了也发不出来的牌（打击、别的角色的牌…）：不当成一次许愿，也不进念牌统计。
            RejectCard(card, blocked);
            if (isFinal) ResetUtterance();
            return CardIndex.NameOf(card);
        }

        if (first) WishStats.Record(card);

        if (first)
        {
            var name = CardIndex.NameOf(card);

            // 已经在本房间兑现过 / 已经在愿望表里：不要再掷一次骰子，也不要在屏幕上装没事。
            // 之前这两条都只是静默 return false，玩家看到的就是「念对了却什么都没发生」。
            if (IsFulfilledHere(card))
            {
                Log.Info($"本房间已经兑现过：{name}（不再重复收）");
                Ui.Say.Show($"{name}：这个房间已经给过了", 1.8f);
                if (isFinal) ResetUtterance();
                return name;
            }

            if (IsGranted(card))
            {
                Log.Info($"已经在愿望里了：{name}（等下一次给牌）");
                Ui.Say.ShowColored($"{name} 已经在愿望里了\n下一次给牌时换成它", 2.2f, Ui.Say.Gold);
                if (isFinal) ResetUtterance();
                return name;
            }

            try
            {
                var granted = TryWish(card);
                Log.Info($"许愿：{name} → {(granted ? "应验" : "未应验")}（概率 {WishStats.ChanceOf(card):P0}）");
                if (granted && WishConfig.AllowForeignCards && !InOwnPool(card))
                {
                    // 本局根本没有的牌，不会出现在任何正常卡池里 —— 只能靠奖励生成时硬塞。
                    // 给它一条明确回执，免得「应了但一直没见着」被当成开关没生效。
                    Log.Info($"硬塞愿望：{name}（本局卡池里没有这张，下一次给牌时直接塞进去）");
                    Ui.Say.ShowColored($"已收下（本局没有的牌）：{name}\n下一次给牌时硬塞进去", 2.6f, Ui.Say.Gold);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"许愿失败：{ex}");
            }
        }

        if (isFinal) ResetUtterance();
        return CardIndex.NameOf(card);
    }

    /// <summary>这张牌是不是已经在愿望表里（等下一次给牌）。</summary>
    public static bool IsGranted(CardModel card)
    {
        lock (Gate) return Granted.Any(w => w.Id.Equals(card.Id));
    }

    /// <summary>这张牌是不是本房间已经兑现过了。</summary>
    public static bool IsFulfilledHere(CardModel card)
    {
        lock (Gate) return FulfilledThisRoom.Contains(card.Id.ToString());
    }

    internal static void ResetUtterance()    {
        lock (UtteranceGate) UtteranceSeen.Clear();
        HintShownForUtterance = null;
    }

    /// <summary>
    /// 「爹」在实际识别里很难被吐对：小模型对句尾单个音节很弱，实测常出 典/垫/点/电/店/甸/殿/惦/掂/淀/巅/颠/佃/钿，
    /// 甚至干脆吐成 家。这些都是「同一个词被听歪」，不是玩家念错，所以一并认。
    /// </summary>
    internal static readonly string[] DadHomophones =
    {
        "跌", "叠", "碟", "蝶", "谍", "典", "垫", "点", "电", "店",
        "甸", "殿", "惦", "掂", "淀", "巅", "颠", "佃", "钿", "家"
    };

    private static string? HintShownForUtterance;

    /// <summary>把触发词按配置拼到卡名前面或后面（只用于提示文案）。</summary>
    private static string WithTrigger(string name)
    {
        if (!WishConfig.RequireTrigger || string.IsNullOrEmpty(WishConfig.TriggerWord)) return name;
        return WishConfig.TriggerPlacement == TriggerPlacement.前置
            ? WishConfig.TriggerWord + name
            : name + WishConfig.TriggerWord;
    }

    /// <summary>当前触发词的全部可接受写法（含「爹」的同音字）。</summary>
    private static IEnumerable<string> TriggerVariants()
    {
        var word = WishConfig.TriggerWord?.Trim();
        if (string.IsNullOrEmpty(word)) yield break;
        yield return word;
        if (word == "爹")
            foreach (var homophone in DadHomophones)
                yield return homophone;
    }

    /// <summary>
    /// 剥掉触发词。返回 false 表示这句话没念触发词，整句作废。
    /// 关掉触发词要求时永远返回 true（原文原样）。
    /// </summary>
    private static bool TryStripTrigger(string text, out string core)
    {
        core = text;
        if (!WishConfig.RequireTrigger) return true;

        var allowFront = WishConfig.TriggerPlacement is TriggerPlacement.前置 or TriggerPlacement.前后都行;
        var allowBack = WishConfig.TriggerPlacement is TriggerPlacement.后置 or TriggerPlacement.前后都行;

        // 触发词后面常跟一个语气词（「打击爹吧」「打击爹啊」），尾部最多剥两个再找。
        var tailPad = allowBack ? TrailingFillerLength(text, 2) : 0;
        var body = tailPad > 0 ? text[..^tailPad] : text;

        foreach (var word in TriggerVariants())
        {
            if (allowBack && body.EndsWith(word, StringComparison.Ordinal) && body.Length > word.Length)
            {
                core = body[..^word.Length];
                return true;
            }

            if (allowFront && text.StartsWith(word, StringComparison.Ordinal) && text.Length > word.Length)
            {
                core = text[word.Length..];
                return true;
            }
        }

        // 再放宽：只要「听起来是这个词」就算。
        // 单字触发词（爹）允许只对韵母：die ≈ tie / xie / jie；
        // 多字触发词要求逐字同音（不管声调、不管写成哪个字，咔咔 ≈ 卡卡）——
        // 多字再放韵母就太松了，会把「卡吧」「卡他」这类一律当成触发词。
        var trigger = WishConfig.TriggerWord?.Trim();
        if (!string.IsNullOrEmpty(trigger) && trigger.Length > 0)
        {
            var sameSounding = trigger.Length == 1
                ? (Func<string, bool>)(s => Pinyin.Sounds(s, trigger))
                : s => Pinyin.SameSyllables(s, trigger);

            if (allowBack && body.Length > trigger.Length && sameSounding(body[^trigger.Length..]))
            {
                core = body[..^trigger.Length];
                Log.Info($"触发词按读音认下：「{body[^trigger.Length..]}」≈「{trigger}」");
                return true;
            }

            if (allowFront && text.Length > trigger.Length && sameSounding(text[..trigger.Length]))
            {
                core = text[trigger.Length..];
                Log.Info($"触发词按读音认下：「{text[..trigger.Length]}」≈「{trigger}」");
                return true;
            }
        }

        core = text;
        return false;
    }

    private const string FillerChars = "吧啊呀哦嗯呢啦了嘛哈的诶唉哎噢喔哟诶";

    /// <summary>末尾最多 <paramref name="max"/> 个语气词的长度（「…爹吧」是 1，「…爹啊呀」是 2）。</summary>
    private static int TrailingFillerLength(string text, int max)
    {
        var n = 0;
        while (n < max && n < text.Length - 1 && FillerChars.IndexOf(text[^(n + 1)]) >= 0) n++;
        return n;
    }

    /// <summary>
    /// 给麦克风测试窗用：按当前配置试着剥触发词，返回是否命中。
    /// 测试窗里前后缀常常不是游戏里的词，识别偏差大，所以这里要能单独开关。
    /// </summary>
    public static bool ProbeStripTrigger(string text, out string core)
    {
        core = CardIndex.Normalize(text);
        if (core.Length == 0) return false;
        return TryStripTrigger(core, out core);
    }

    /// <summary>
    /// 卡牌奖励兑现：把三选一里的一张换成愿望卡，并补一次与原版完全相同的升级掷骰。
    /// 只有战斗奖励默认生效；其它来源（事件/遗物/药水/Blitz）要 config 里打开。
    /// </summary>
    public static IEnumerable<CardCreationResult> Apply(
        Player player,
        CardCreationOptions options,
        IEnumerable<CardCreationResult> results)
    {
        var list = results.ToList();
        if (list.Count == 0) return list;

        var isCombatReward = options.Source == CardCreationSource.Encounter;
        if (!isCombatReward && !WishConfig.AllowNonCombatRewards) return list;

        // 一批里有几个空位就尽量兑几条愿望：三条愿望遇到三选一，就该三张都出现，
        // 而不是只有呼声最高的那一条挤掉别人、剩下的继续等下批。
        var slots = Enumerable.Range(0, list.Count).OrderBy(_ => Rng.Next()).ToList();
        var put = new List<(CardModel Wish, int Slot, CardModel Card)>();
        lock (Gate)
        {
            // 念得最多的排前面：优先兑现呼声最高的那张。
            foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
            {
                if (put.Count >= slots.Count) break;
                if (!Eligible(player, options, candidate, list)) continue;

                var index = slots[put.Count];
                var card = player.RunState.CreateCard(candidate, player);
                RollForUpgrade(player, card, options);
                list[index] = new CardCreationResult(card);

                Granted.Remove(candidate);
                MarkFulfilled(candidate);
                put.Add((candidate, index, card));
            }
        }

        if (put.Count == 0) return list;

        foreach (var (wish, index, card) in put)
        {
            Log.Info($"愿望兑现（{(isCombatReward ? "战斗奖励" : "非战斗来源")}）：第 {index + 1} 张 → " +
                     $"{CardIndex.NameOf(wish)}{(card.IsUpgraded ? "（升级）" : string.Empty)}");
        }

        return list;
    }

    /// <summary>
    /// 商店兑现：严格按货位原本的规则挑一张——只换“本来就可能出现在这个位置”的卡。
    /// 商店卡不升级（和原版商店一致），价格随后由原版 CalcCost 按稀有度算。
    /// </summary>
    public static bool TryApplyToMerchant(
        Player player,
        IEnumerable<CardModel> pool,
        IEnumerable<CardModel> blacklist,
        CardType? type,
        CardRarity? rarity,
        out CardModel? wish)
    {
        wish = null;
        if (!WishConfig.AllowShop) return false;

        try
        {
            var poolSet = pool.ToHashSet();
            var banned = blacklist.ToHashSet();
            var foreign = WishConfig.AllowForeignCards;

            lock (Gate)
            {
                foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
                {
                    if (banned.Contains(candidate.CanonicalInstance)) continue;
                    // 默认只换「这个货位本来就可能出的牌」；放开了「本局不该出现的牌」之后连货位规则也不看。
                    if (!foreign && !poolSet.Contains(candidate.CanonicalInstance)) continue;
                    if (!foreign && candidate.Rarity == CardRarity.Basic) continue;

                    if (!foreign && type.HasValue && candidate.Type != type.Value) continue;
                    if (!foreign && rarity.HasValue && candidate.Rarity != rarity.Value) continue;

                    wish = candidate;
                    Granted.Remove(candidate);
                    MarkFulfilled(candidate);
                    Log.Info($"商店愿望兑现：{CardIndex.NameOf(candidate)}" +
                             $"（货位 {(type.HasValue ? type.Value.ToString() : rarity?.ToString())}）");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"商店兑现失败：{ex}");
        }

        if (Pending > 0)
        {
            Log.Info($"商店货位未兑现（货位 {type?.ToString() ?? "稀有度 " + rarity}，候选池 {pool?.Count() ?? 0} 张，" +
                     $"待兑现愿望 {Pending} 条）：池里没有愿望卡，或类型/稀有度对不上");
        }

        return false;
    }

    // ---------------- 遗物愿望（目前只走商店的遗物货位） ----------------

    /// <summary>当前是否就在商店房间里——遗物只在商店认，别的地方不主动去猜遗物名。</summary>
    public static bool InShop
    {
        get
        {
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

    /// <summary>当前挂着的遗物愿望（给面板显示用）。</summary>
    public static IReadOnlyList<RelicModel> SnapshotRelics()
    {
        lock (Gate) return GrantedRelics.Concat(RecentRelics).DistinctBy(r => r.Id.ToString()).ToList();
    }

    public static int PendingRelics
    {
        get { lock (Gate) return GrantedRelics.Count; }
    }

    /// <summary>念到一件遗物名时调用。能不能许由当前房间决定（商店 / 宝箱 / 精英战斗）。</summary>
    public static bool TryWishRelic(RelicModel relic)
    {
        if (relic == null) return false;
        if (!RunGate.Active) return false;

        if (!CanWishRelicHere(out var hereWhy))
        {
            Log.Info($"愿望不收：{RelicIndex.DisplayName(relic)} —— {hereWhy}");
            try
            {
                if (!string.IsNullOrEmpty(hereWhy)) Ui.Say.ShowColored(hereWhy!, 2.2f, Ui.Say.Red);
            }
            catch
            {
                // 屏幕提示失败不影响判断
            }
            return false;
        }

        var key = relic.Id.ToString();
        var chance = WishConfig.GrantChance;

        lock (Gate)
        {
            if (FulfilledRelicsThisRoom.Contains(key))
            {
                Log.Info($"这件遗物本房间已经兑现过了：{RelicIndex.DisplayName(relic)}");
                return false;
            }

            if (GrantedRelics.Any(r => r.Id.Equals(relic.Id)))
            {
                Log.Info($"这件遗物已经在愿望列表里了：{RelicIndex.DisplayName(relic)}");
                return false;
            }
        }

        if (!(chance >= 0.999 || Rng.NextDouble() < chance))
        {
            // 落空不能静默：否则玩家只会看到「念了没反应」，分不清是没认出来还是没掷中。
            Boot.SayDenied(RelicIndex.DisplayName(relic), chance);
            return false;
        }

        lock (Gate)
        {
            if (GrantedRelics.Count >= WishConfig.MaxWishes) GrantedRelics.RemoveAt(0);
            GrantedRelics.Add(relic);
        }

        Log.Info($"遗物愿望：{RelicIndex.DisplayName(relic)} → 应验（等下一次给遗物：商店 / 宝箱 / 事件）");
        Ui.Say.Show($"遗物愿望：{RelicIndex.DisplayName(relic)}", 1.6f);

        if (ShopRelicPatch.Available)
        {
            if (ShopRelicPatch.TrySwapNow(relic, out var reason))
            {
                lock (Gate)
                {
                    GrantedRelics.Remove(relic);
                    FulfilledRelicsThisRoom.Add(key);
                }
                Log.Info($"商店当场换上遗物：{RelicIndex.DisplayName(relic)}");
                AnnounceRelicDone(relic);
            }
            else
            {
                Log.Info($"商店遗物当场没换成：{RelicIndex.DisplayName(relic)} —— {reason}");
            }
        }

        // 宝箱界面已经摆出来（界面才出现就对着它念）：当场换列表和图标。
        if (TreasureRoomPatch.Available)
        {
            if (TreasureRoomPatch.TrySwapNow(relic, out var reason))
            {
                lock (Gate)
                {
                    GrantedRelics.Remove(relic);
                    FulfilledRelicsThisRoom.Add(key);
                }
                AnnounceRelicDone(relic);
            }
            else
            {
                Log.Info($"宝箱当场没换：{RelicIndex.DisplayName(relic)} —— {reason}");
            }
        }

        return true;
    }

    /// <summary>这件遗物本房间是否已经兑现（面板上打 ✓）。</summary>
    public static bool IsRelicFulfilled(RelicModel relic) => relic != null && FulfilledRelicsThisRoom.Contains(relic.Id.ToString());

    /// <summary>遗物兑现的屏幕反馈：和卡一样用知识恶魔那句「此事已成。」。</summary>
    internal static void AnnounceRelicDone(RelicModel relic)
    {
        var name = RelicIndex.DisplayName(relic);
        lock (Gate)
        {
            if (RecentRelics.Count >= 3) RecentRelics.RemoveAt(0);
            RecentRelics.Add(relic);
        }
        try
        {
            var line = Ui.Phrase.Text("monsters", "KNOWLEDGE_DEMON.moves.CURSE_OF_KNOWLEDGE.doneLine");
            Ui.Say.Show(line ?? $"遗物已兑现：{name}", 2.2f);
        }
        catch
        {
            Ui.Say.Show($"遗物已兑现：{name}", 2.2f);
        }
    }

    /// <summary>遗物货位生成时按稀有度取一件愿望遗物；没有对得上的就返回 null。</summary>
    public static RelicModel? TakeRelicForShop(RelicRarity rarity)
    {
        lock (Gate)
        {
            var candidate = GrantedRelics.FirstOrDefault(r => r.Rarity == rarity);
            if (candidate == null) return null;

            GrantedRelics.Remove(candidate);
            FulfilledRelicsThisRoom.Add(candidate.Id.ToString());
            return candidate;
        }
    }

    /// <summary>记一次兑现：本房间去重 + 同一张牌下次更难喊到。真的塞进去了才走这里。</summary>
    private static void MarkFulfilled(CardModel card)
    {
        if (card == null) return;
        FulfilledThisRoom.Add(card.Id.ToString());
        WishStats.RecordGranted(card);
        AnnounceCardDone(card);
    }

    /// <summary>
    /// 卡牌真的塞进池子/货位的那一刻：报一句「已换好」。
    /// 「此事已成。」归许愿当下的 WinsGranted 用，两条提示各管一件事，别混。
    /// </summary>
    private static void AnnounceCardDone(CardModel card)
    {
        try
        {
            Ui.Say.Show($"{CardIndex.NameOf(card)} —— 已换好，就在这次的牌里", 2.4f);
        }
        catch (Exception ex)
        {
            Log.Warn($"兑现提示没弹出来：{ex.Message}");
        }
    }

    /// <summary>这张牌发不出去：念的时候就明说，别让它挂在愿望表里假装应验。</summary>
    private static void RejectCard(CardModel card, string? why)
    {
        Log.Info($"愿望不收：{CardIndex.NameOf(card)} —— {why}");
        try
        {
            Ui.Say.ShowColored(why ?? "这张牌不在本局的卡池里", 2.4f, Ui.Say.Red);
        }
        catch (Exception ex)
        {
            Log.Warn($"拒绝提示没弹出来：{ex.Message}");
        }
    }

    /// <summary>宝箱里那件遗物：随便哪件都行，取一条还没兑现的愿望遗物。</summary>
    public static RelicModel? TakeRelicForTreasure()
    {
        lock (Gate)
        {
            // 优先挑「商店也会卖」的（一定在抓包里），没有就随便给一件：
            // 宝箱本来就是随机稀有度，愿望不该因为这条过滤而落空。
            var candidate = GrantedRelics.FirstOrDefault(r => r.IsAllowedInShops)
                            ?? GrantedRelics.FirstOrDefault();
            if (candidate == null) return null;

            GrantedRelics.Remove(candidate);
            FulfilledRelicsThisRoom.Add(candidate.Id.ToString());
            return candidate;
        }
    }

    /// <summary>
    ///     精英战斗打完掉的那件遗物：取一条还没兑现的遗物愿望。
    ///     只在精英战斗房间里生效（奖励生成时房间还是精英战斗），多人直接放弃。
    /// </summary>
    public static RelicModel? TakeRelicForElite()
    {
        try
        {
            var run = RunManager.Instance?.DebugOnlyGetState();
            if (run?.CurrentRoom?.RoomType != RoomType.Elite) return null;
            if (run.Players.Count > 1)
            {
                if (PendingRelics > 0) Log.Info("精英遗物：多人局，不动（避免同步不一致）");
                return null;
            }
        }
        catch
        {
            return null;
        }

        lock (Gate)
        {
            var candidate = GrantedRelics.FirstOrDefault();
            if (candidate == null) return null;

            GrantedRelics.Remove(candidate);
            FulfilledRelicsThisRoom.Add(candidate.Id.ToString());
            return candidate;
        }
    }

    /// <summary>
    ///     事件里发的那件遗物（先古事件这类「选一件遗物」的选项）：取一条还没兑现的遗物愿望。
    ///     只在事件房间里生效，且必须显式打开「事件里的遗物」；多人直接放弃。
    /// </summary>
    public static RelicModel? TakeRelicForEvent()
    {
        try
        {
            if (!WishConfig.AllowEventRelic) return null;
            var run = RunManager.Instance?.DebugOnlyGetState();
            if (run?.CurrentRoom?.RoomType != RoomType.Event) return null;
            if (run.Players.Count > 1)
            {
                if (PendingRelics > 0) Log.Info("事件遗物：多人局，不动（避免同步不一致）");
                return null;
            }
        }
        catch
        {
            return null;
        }

        lock (Gate)
        {
            var candidate = GrantedRelics.FirstOrDefault();
            if (candidate == null) return null;

            GrantedRelics.Remove(candidate);
            FulfilledRelicsThisRoom.Add(candidate.Id.ToString());
            return candidate;
        }
    }

    /// <summary>当前场景允许念什么：只有卡牌 / 只有遗物 / 两样都行。</summary>
    public enum WishScene
    {
        Cards = 0,
        Relics = 1,
        Both = 2
    }

    /// <summary>当前房间是不是宝箱房。</summary>
    public static bool InTreasure => RoomTypeNow == RoomType.Treasure;

    /// <summary>当前房间是不是精英战斗（打完会掉一件遗物）。</summary>
    public static bool InEliteCombat => RoomTypeNow == RoomType.Elite;

    private static RoomType? RoomTypeNow
    {
        get
        {
            try
            {
                return RunManager.Instance?.DebugOnlyGetState()?.CurrentRoom?.RoomType;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    ///     按房间决定词库与可许范围：
    ///     商店 = 卡 + 遗物；宝箱 = 只有遗物；精英战斗 = 卡 + 遗物（许打完掉的遗物）；其余 = 只有卡。
    ///     拿不到对局状态（主菜单、测试）时按 Both 放行，别把功能锁死。
    /// </summary>
    public static WishScene Scene
    {
        get
        {
            // 测试环境没有真实房间，按「两样都有」放行，别让用例去猜房间。
            if (MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn) return WishScene.Both;

            var room = RoomTypeNow;
            if (room == null) return WishScene.Both;

            switch (room.Value)
            {
                case RoomType.Shop:
                    return WishConfig.AllowShop ? WishScene.Both : WishScene.Cards;
                case RoomType.Treasure:
                    return WishConfig.AllowTreasureRelic ? WishScene.Relics : WishScene.Cards;
                case RoomType.Elite:
                    return WishConfig.AllowEliteRelic ? WishScene.Both : WishScene.Cards;
                default:
                    return WishScene.Cards;
            }
        }
    }

    /// <summary>这一种房间能不能许遗物；不能时给一句人话原因。</summary>
    public static bool CanWishRelicHere(out string? why)
    {
        why = null;
        if (MegaCrit.Sts2.Core.TestSupport.TestMode.IsOn) return true;

        var room = RoomTypeNow;
        if (room == null) return true;

        switch (room.Value)
        {
            case RoomType.Shop:
                if (WishConfig.AllowShop) return true;
                why = "商店许愿在设置里关着（许愿范围 → 商店）";
                return false;
            case RoomType.Treasure:
                if (WishConfig.AllowTreasureRelic) return true;
                why = "宝箱遗物许愿在设置里关着（许愿范围 → 宝箱）";
                return false;
            case RoomType.Elite:
                if (WishConfig.AllowEliteRelic) return true;
                why = "精英遗物许愿在设置里关着（许愿范围 → 精英）";
                return false;
            case RoomType.Event:
                if (WishConfig.AllowEventRelic) return true;
                why = "事件里的遗物默认不许（选项文案是写死的；设置 → 许愿范围 → 事件遗物）";
                return false;
            default:
                why = "这里没有会掉遗物的东西";
                return false;
        }
    }
    /// <summary>待兑现的愿望条数。</summary>
    public static int Pending
    {
        get { lock (Gate) return Granted.Count; }
    }

    /// <summary>
    /// 事件里「从一张固定小表挑一张再塞进牌堆」的兑现（例如垃圾堆 TrashHeap）。
    /// 愿望卡必须就在那张表里，否则不动——不无中生有。
    /// </summary>
    public static void ApplyToPickedCard(IReadOnlyCollection<CardModel> allowed, ref CardModel result)
    {
        try
        {
            if (allowed == null || allowed.Count == 0) return;

            var set = allowed.Select(c => c.CanonicalInstance.Id).ToHashSet();

            lock (Gate)
            {
                foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
                {
                    if (!set.Contains(candidate.Id)) continue;

                    Granted.Remove(candidate);
                    MarkFulfilled(candidate);
                    result = candidate;
                    Log.Info($"事件挑牌兑现：{CardIndex.NameOf(candidate)}（备选 {allowed.Count} 张）");
                    return;
                }

                if (Pending > 0)
                {
                    Log.Info($"事件挑牌未兑现（备选 {allowed.Count} 张，待兑现愿望 {Pending} 条）：愿望卡不在这个事件的备选里");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"事件挑牌兑现失败：{ex}");
        }
    }

    /// <summary>
    /// 随机变形兑现：只在“这张卡原本就可能变出来的那批卡”里挑，别的一律照旧。
    /// </summary>
    public static CardModel ApplyToTransform(CardModel original, bool isInCombat, CardModel current)
    {
        if (!WishConfig.AllowRandomGeneration) return current;

        try
        {
            var options = CardFactory.GetDefaultTransformationOptions(original, isInCombat).ToList();
            if (options.Count == 0) return current;

            lock (Gate)
            {
                foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
                {
                    if (candidate.Id.Equals(original.Id)) continue;
                    if (!options.Any(c => c.Id.Equals(candidate.Id))) continue;

                    Granted.Remove(candidate);
                    MarkFulfilled(candidate);
                    var scope = original.CardScope;
                    if (scope == null) return current;
                    var card = scope.CreateCard(candidate, original.Owner);
                    Log.Info($"随机变形兑现：{CardIndex.NameOf(original)} → {CardIndex.NameOf(candidate)}");
                    return card;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"随机变形兑现失败：{ex}");
        }

        return current;
    }

    /// <summary>
    /// 随机获得兑现（发现、攻击药水这类“从一堆牌里随机拿一张”）：
    /// 候选必须是它本来就能抽到的池子里的卡，否则不动。
    /// </summary>
    public static IEnumerable<CardModel> ApplyToCombatGeneration(
        Player player,
        IEnumerable<CardModel> pool,
        IEnumerable<CardModel> current)
    {
        if (!WishConfig.AllowRandomGeneration) return current;

        var list = current.ToList();
        if (list.Count == 0) return current;

        try
        {
            var allowed = CardFactory.FilterForCombat(pool).Select(c => c.CanonicalInstance).ToHashSet();
            var combatState = player.Creature?.CombatState;
            if (combatState == null) return list;

            lock (Gate)
            {
                foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
                {
                    if (!allowed.Contains(candidate.CanonicalInstance)) continue;

                    Granted.Remove(candidate);
                    MarkFulfilled(candidate);
                    var card = combatState.CreateCard(candidate, player);
                    var index = Rng.Next(list.Count);
                    list[index] = card;
                    Log.Info($"随机获得兑现：第 {index + 1} 张 → {CardIndex.NameOf(candidate)}");
                    return list;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"随机获得兑现失败：{ex}");
        }

        return list;
    }

    /// <summary>
    /// 奖励界面当场替换：把已经摆出来的三选一里的一张换成愿望卡。
    /// 供 RewardScreenPatch 调用（界面刚弹出时补一次，界面开着时说话立刻换）。
    /// </summary>
    internal static bool TryReplaceShown(
        Player player,
        IList<CardCreationResult> shown,
        out CardModel? replaced,
        out string reason,
        out int index)
    {
        replaced = null;
        reason = "";
        index = -1;

        if (shown == null || shown.Count == 0)
        {
            reason = "这一批是空的";
            return false;
        }

        CardModel? wish = null;
        lock (Gate)
        {
            foreach (var candidate in Granted.OrderByDescending(WishStats.ChanceOf).ThenByDescending(WishStats.SeqOf).ToList())
            {
                if (shown.Any(r => r?.Card?.Id.Equals(candidate.Id) == true)) continue;

                try
                {
                    var pool = player?.Character?.CardPool;
                    if (!WishConfig.AllowForeignCards && pool != null &&
                        !pool.AllCards.Any(c => c.Id.Equals(candidate.Id))) continue;
                }
                catch
                {
                    continue;
                }

                wish = candidate;
                Granted.Remove(candidate);
                MarkFulfilled(candidate);
                break;
            }
        }

        if (wish == null)
        {
            reason = Pending == 0 ? "没有待兑现的愿望" : "愿望卡不在当前角色卡池里，或已经在选项里";
            return false;
        }

        var slot = Rng.Next(shown.Count);
        var card = player!.RunState.CreateCard(wish, player);
        RollForUpgradePlain(player, card);
        shown[slot] = new CardCreationResult(card);
        replaced = wish;
        index = slot;

        Log.Info($"奖励界面当场替换：第 {slot + 1} 张 → {CardIndex.NameOf(wish)}{(card.IsUpgraded ? "（升级）" : string.Empty)}");
        return true;
    }

    private static bool Eligible(Player player, CardCreationOptions options, CardModel wish, List<CardCreationResult> list)
    {
        var foreign = WishConfig.AllowForeignCards;

        // 基础牌不进奖励池：这条跟「老板/奖励」的原始规则一致，别让它在三选一里冒出来。
        if (!foreign && wish.Rarity == CardRarity.Basic && !WishConfig.AllowBasicCards) return false;

        foreach (var existing in list)
        {
            if (existing?.Card?.Id.Equals(wish.Id) == true) return false;
        }

        // 放开了「本局不该出现的牌」：不看卡池，直接塞。
        if (foreign) return true;

        try
        {
            if (options.GetPossibleCards(player).Any(c => c.Id.Equals(wish.Id))) return true;
            var pool = player.Character?.CardPool;
            return pool != null && pool.AllCards.Any(c => c.Id.Equals(wish.Id));
        }
        catch
        {
            // 拿不到卡池时按“不可用”处理：宁可这拍不兑现，也不塞一张本局不该出现的卡。
            return false;
        }
    }

    /// <summary>
    /// 复刻原版 CardFactory.RollForUpgrade（它是 private，调不到）。
    /// 奖励链基础概率 0，非稀有再加「当前幕数 × 0.25（苦难道具下 0.125）」，再交给 Hook 修正。
    /// </summary>
    private static void RollForUpgrade(Player player, CardModel card, CardCreationOptions options)
    {
        if (options.Flags.HasFlag(CardCreationFlags.NoUpgradeRoll)) return;

        var rng = options.RngOverride ?? player.PlayerRng.Rewards;
        var roll = (decimal)rng.NextFloat();

        if (!card.IsUpgradable) return;

        decimal odds = 0m;
        if (card.Rarity != CardRarity.Rare)
        {
            odds += player.RunState.CurrentActIndex *
                    AscensionHelper.GetValueIfAscension(AscensionLevel.Scarcity, 0.125m, 0.25m);
        }

        odds = Hook.ModifyCardRewardUpgradeOdds(player.RunState, player, card, odds);
        if (roll <= odds) CardCmd.Upgrade(card);
    }

    /// <summary>奖励界面里没有 CardCreationOptions，用同一套规则（基础概率 0 + 幕数加成）掷一次。</summary>
    private static void RollForUpgradePlain(Player player, CardModel card)
    {
        try
        {
            if (!card.IsUpgradable) return;

            var rng = player.PlayerRng.Rewards;
            var roll = (decimal)rng.NextFloat();

            decimal odds = 0m;
            if (card.Rarity != CardRarity.Rare)
            {
                odds += player.RunState.CurrentActIndex *
                        AscensionHelper.GetValueIfAscension(AscensionLevel.Scarcity, 0.125m, 0.25m);
            }

            odds = Hook.ModifyCardRewardUpgradeOdds(player.RunState, player, card, odds);
            if (roll <= odds) CardCmd.Upgrade(card);
        }
        catch (Exception ex)
        {
            Log.Warn($"奖励界面升级掷骰失败（保持不升级）：{ex.Message}");
        }
    }
}
