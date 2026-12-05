using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Wish;

/// <summary>卡牌索引：名称 → CardModel，以及给 Vosk 用的受限词表。</summary>
internal static class CardIndex
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static List<CardModel>? _cards;

    /// <summary>预计算好的「名字 + 长度」快照：匹配时不再反复读本地化字符串。</summary>
    private sealed record Entry(CardModel Card, string Name);

    private static Entry[] _entries = Array.Empty<Entry>();
    private static Dictionary<string, Entry> _byName = new(StringComparer.Ordinal);

    /// <summary>按卡名长度分桶，模糊/读音匹配时只扫相邻长度，省掉大半比较。</summary>
    private static Dictionary<int, List<Entry>> _byLength = new();

    /// <summary>尝试建立索引；ModelDb 尚未初始化时返回 false。</summary>
    public static bool TryBuild(out IReadOnlyList<CardModel> cards)
    {
        cards = Array.Empty<CardModel>();
        if (_cards != null)
        {
            cards = _cards;
            return true;
        }

        try
        {
            var list = new List<CardModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pool in ModelDb.AllCardPools)
            {
                IEnumerable<CardModel> poolCards;
                try { poolCards = pool.AllCards; }
                catch { continue; }

                foreach (var card in poolCards)
                {
                    if (!seen.Add(card.Id.ToString())) continue;
                    list.Add(card);
                }
            }

            if (list.Count == 0) return false;
            _cards = list;
            cards = list;
            BuildLookup(list);
            Log.Info($"卡牌索引建立完成：{list.Count} 张");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"卡牌索引尚未就绪：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>一次性把名字算好、按长度分桶：之后每句话的匹配只做字符串比较。</summary>
    private static void BuildLookup(List<CardModel> list)
    {
        var entries = new List<Entry>(list.Count);
        var byName = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var byLength = new Dictionary<int, List<Entry>>();

        foreach (var card in list)
        {
            var name = NameOf(card);
            if (name.Length < 2) continue;

            var entry = new Entry(card, name);
            entries.Add(entry);

            if (!byName.ContainsKey(name)) byName[name] = entry;

            if (!byLength.TryGetValue(name.Length, out var bucket))
            {
                bucket = new List<Entry>();
                byLength[name.Length] = bucket;
            }
            bucket.Add(entry);
        }

        _entries = entries.ToArray();
        _byName = byName;
        _byLength = byLength;
    }

    /// <summary>卡牌显示名（本地化，去掉升级后缀）。</summary>
    public static string NameOf(CardModel card)
    {
        try
        {
            var raw = card.TitleLocString.GetRawText();
            if (!string.IsNullOrWhiteSpace(raw)) return Normalize(raw);
        }
        catch { }
        return Normalize(card.Id.Entry);
    }

    /// <summary>归一化：去掉空白与常见标点，便于比对识别结果。</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (ch is '·' or '、' or '，' or '。' or '！' or '？' or '：' or '；' or '"' or '"' or '\'' or '-' or '—' or '(' or ')' or '（' or '）' or '/') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>生成 Vosk grammar JSON：卡名短语 + 分词 + 命令词。</summary>
    public static string BuildGrammar(IReadOnlyList<CardModel> cards, Func<string, bool> known, IEnumerable<string> extraWords)
    {
        var words = new HashSet<string>(StringComparer.Ordinal) { "[unk]" };

        foreach (var extra in extraWords)
        {
            if (known(extra)) words.Add(extra);
        }

        foreach (var card in cards)
        {
            var name = NameOf(card);
            if (string.IsNullOrEmpty(name)) continue;
            AddName(words, name, known);
        }

        return Serialize(words);
    }

    /// <summary>把一批名字（卡名 + 遗物名）拼成同一份 Vosk 语法。</summary>
    public static string BuildGrammarFromNames(IEnumerable<string> names, Func<string, bool> known, IEnumerable<string> extraWords)
    {
        var words = new HashSet<string>(StringComparer.Ordinal) { "[unk]" };

        foreach (var extra in extraWords)
        {
            if (known(extra)) words.Add(extra);
        }

        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            AddName(words, name, known);
        }

        return Serialize(words);
    }

    private static void AddName(HashSet<string> words, string name, Func<string, bool> known)
    {
        var tokens = Tokenize(name, known);
        if (tokens == null) return;
        words.Add(string.Join(" ", tokens));
        foreach (var token in tokens) words.Add(token);
    }

    private static string Serialize(HashSet<string> words) =>
        JsonSerializer.Serialize(words.OrderBy(w => w, StringComparer.Ordinal).ToList(), JsonOptions);

    /// <summary>贪心最长匹配，把中文卡名切成词表里存在的词；失败返回 null。</summary>
    private static List<string>? Tokenize(string name, Func<string, bool> known)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < name.Length)
        {
            var matched = false;
            for (var len = Math.Min(6, name.Length - i); len >= 1; len--)
            {
                var candidate = name.Substring(i, len);
                if (!known(candidate)) continue;
                tokens.Add(candidate);
                i += len;
                matched = true;
                break;
            }
            if (!matched) return null;
        }
        return tokens.Count > 0 ? tokens : null;
    }

    /// <summary>
    /// 在识别文本中找出最匹配的卡名。
    /// 规则刻意收紧：闲聊里蹦出一个卡名不算数，必须是「整句就是这个卡名」或「只多一两个字」，
    /// 两字卡名（打击/防御这类）只认完全相等，避免一句话里带个「攻击」就被记一次。
    /// </summary>
    public static CardModel? Match(string heard, IReadOnlyList<CardModel> cards) => MatchCore(heard, allowPinyin: true);

    /// <summary>半截结果用的快路径：跳过读音兜底，只做最便宜的两级。</summary>
    public static CardModel? MatchFast(string heard) => MatchCore(heard, allowPinyin: false);

    private static CardModel? MatchCore(string heard, bool allowPinyin)
    {
        var text = Normalize(heard);
        if (text.Length == 0) return null;

        var core = StripEdgeFillers(text);
        if (core.Length == 0) core = text;

        // 1) 整句等于卡名：词典直接命中，O(1)。
        if (_byName.TryGetValue(core, out var hit)) return hit.Card;
        if (!core.Equals(text, StringComparison.Ordinal) && _byName.TryGetValue(text, out var hit2)) return hit2.Card;

        // 2) 卡名出现在句子里：只有整句比卡名长不超过 2 个字才算（「打击吧」可以，「我要攻击他了」不算）。
        //    按长度从长到短看，先命中更具体的名字。
        var maxLen = Math.Min(text.Length, 12);
        for (var len = maxLen; len >= 2; len--)
        {
            if (!_byLength.TryGetValue(len, out var bucket)) continue;
            if (text.Length > len + 2) continue;
            foreach (var entry in bucket)
            {
                if (text.Contains(entry.Name, StringComparison.Ordinal)) return entry.Card;
            }
        }

        // 3) 两字卡名到此为止，不做模糊、不做读音——它们的误判率最高。
        if (core.Length <= 2) return null;

        // 4) 模糊：字数只许差一个；短名字最多错一个字，长名字（5 字及以上）允许错两个字。
        CardModel? fuzzy = null;
        var fuzzyScore = 0.0;
        var fuzzyLength = 0;
        foreach (var len in new[] { core.Length - 1, core.Length, core.Length + 1 })
        {
            if (len < 3 || !_byLength.TryGetValue(len, out var bucket)) continue;
            foreach (var entry in bucket)
            {
                var score = Similarity(core, entry.Name);
                if (score > fuzzyScore)
                {
                    fuzzyScore = score;
                    fuzzyLength = entry.Name.Length;
                    fuzzy = entry.Card;
                }
            }
        }
        if (fuzzy != null && fuzzyScore * fuzzyLength >= fuzzyLength - AllowedErrors(fuzzyLength)) return fuzzy;

        // 5) 读音兜底：只在句末结果上做（半截结果太容易误判，而且拼音转换不便宜）。
        return allowPinyin ? MatchByPinyin(core) : null;
    }

    private static readonly string[] FillPrefixes =
    {
        "许愿", "我想要", "我要", "我想", "想要", "要", "麻烦", "请", "给我", "来一张", "来个", "来",
        "抽一张", "抽个", "抽", "拿一张", "拿个", "拿", "那个", "这个", "我"
    };

    private static readonly string[] FillSuffixes =
    {
        "这张", "那张", "一下", "一张", "吧", "啊", "呀", "哦", "嗯", "呢", "啦", "了", "嘛", "哈", "的"
    };

    /// <summary>去掉句首句尾的口头语（许愿 / 我要 / 给我 / …… 吧 / 啊），只处理两端，不动卡名中间的词。</summary>
    private static string StripEdgeFillers(string text)
    {
        var s = text;
        for (var guard = 0; guard < 6; guard++)
        {
            var changed = false;
            foreach (var p in FillPrefixes)
            {
                if (s.Length > p.Length && s.StartsWith(p, StringComparison.Ordinal))
                {
                    s = s.Substring(p.Length);
                    changed = true;
                    break;
                }
            }
            foreach (var suf in FillSuffixes)
            {
                if (s.Length > suf.Length && s.EndsWith(suf, StringComparison.Ordinal))
                {
                    s = s.Substring(0, s.Length - suf.Length);
                    changed = true;
                    break;
                }
            }
            if (!changed) break;
        }
        return s;
    }

    /// <summary>同音字拟合：识别对了读音、字面写错时兜底（肚魔形态 → 恶魔形态）。两字卡名不参与。</summary>
    private static CardModel? MatchByPinyin(string text)
    {
        if (text.Length < 3 || Pinyin.Count == 0) return null;

        CardModel? best = null;
        var bestScore = 0.0;
        var bestLength = 0;

        foreach (var len in new[] { text.Length - 1, text.Length, text.Length + 1 })
        {
            if (len < 3 || !_byLength.TryGetValue(len, out var bucket)) continue;
            foreach (var entry in bucket)
            {
                var score = Pinyin.Similarity(text, entry.Name);

                // 短名字最多错一个字；5 字及以上的长名字允许错两个字（「念错一两个音也算」）。
                if (score * entry.Name.Length < entry.Name.Length - AllowedErrors(entry.Name.Length)) continue;

                // 同分时取更长的名字，避免「打击」抢掉「剑柄打击」这类更具体的命中。
                if (score > bestScore || (Math.Abs(score - bestScore) < 1e-6 && entry.Name.Length > bestLength))
                {
                    best = entry.Card;
                    bestScore = score;
                    bestLength = entry.Name.Length;
                }
            }
        }

        if (best != null) Log.Info($"按读音拟合：{text} → {NameOf(best)}（相似度 {bestScore:0.00}）");
        return best;
    }

    /// <summary>一个字名允许多少个错字：4 字以内 1 个，5 字及以上 2 个。</summary>
    private static int AllowedErrors(int nameLength) => nameLength >= 5 ? 2 : 1;

    /// <summary>最长公共子序列占比，容忍多字/少字/语序抖动。</summary>
    private static double Similarity(string text, string name)
    {
        var prev = new int[name.Length + 1];
        var cur = new int[name.Length + 1];
        foreach (var ch in text)
        {
            for (var j = 1; j <= name.Length; j++)
            {
                cur[j] = ch == name[j - 1] ? prev[j - 1] + 1 : Math.Max(prev[j], cur[j - 1]);
            }
            (prev, cur) = (cur, prev);
        }
        var lcs = prev[name.Length];
        return lcs / (double)name.Length;
    }
}
