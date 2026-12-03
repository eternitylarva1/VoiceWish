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
            Log.Info($"卡牌索引建立完成：{list.Count} 张");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"卡牌索引尚未就绪：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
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
            var tokens = Tokenize(name, known);
            if (tokens == null) continue;
            words.Add(string.Join(" ", tokens));
            foreach (var token in tokens) words.Add(token);
        }

        return JsonSerializer.Serialize(words.OrderBy(w => w, StringComparer.Ordinal).ToList(), JsonOptions);
    }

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

    /// <summary>在识别文本中找出最匹配的卡名：先整名包含，再按字符重合度模糊匹配。</summary>
    public static CardModel? Match(string heard, IReadOnlyList<CardModel> cards)
    {
        var text = Normalize(heard);
        if (text.Length == 0) return null;

        CardModel? exact = null;
        var exactLength = 0;
        CardModel? fuzzy = null;
        var fuzzyScore = 0.0;

        foreach (var card in cards)
        {
            var name = NameOf(card);
            if (name.Length < 2) continue;

            if (text.Contains(name, StringComparison.Ordinal))
            {
                if (name.Length > exactLength)
                {
                    exact = card;
                    exactLength = name.Length;
                }
                continue;
            }

            var score = Similarity(text, name);
            if (score > fuzzyScore)
            {
                fuzzyScore = score;
                fuzzy = card;
            }
        }

        if (exact != null) return exact;
        return fuzzyScore >= 0.75 ? fuzzy : null;
    }

    /// <summary>最长公共子序列占比，容忍多字/少字/语序抖动。</summary>
    private static double Similarity(string text, string name)
    {
        var prev = new int[name.Length + 1];
        var cur = new int[name.Length + 1];
        foreach (var ch in text)
        {
            for (var j = 1; j <= name.Length; j++)
            {
                cur[j] = ch == name[j - 1]
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], cur[j - 1]);
            }
            (prev, cur) = (cur, prev);
            Array.Clear(cur, 0, cur.Length);
        }
        return (double)prev[name.Length] / name.Length;
    }
}
