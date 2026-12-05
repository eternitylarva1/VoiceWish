using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Wish;

/// <summary>
/// 遗物索引：把 ModelDb 里的遗物名建一份表，供「念遗物名许愿」用。
/// 和 CardIndex 一样是懒建、失败就下一帧再来。
/// </summary>
internal static class RelicIndex
{
    private static List<RelicModel>? _relics;

    public static bool TryBuild(out IReadOnlyList<RelicModel> relics)
    {
        relics = Array.Empty<RelicModel>();
        if (_relics is { Count: > 0 })
        {
            relics = _relics;
            return true;
        }

        try
        {
            var map = new Dictionary<string, RelicModel>(StringComparer.Ordinal);
            foreach (var relic in ModelDb.AllRelics)
            {
                if (relic == null) continue;
                var id = relic.Id.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                map.TryAdd(id, relic);
            }

            if (map.Count == 0) return false;

            _relics = new List<RelicModel>(map.Values);
            Log.Info($"遗物索引建立完成：{_relics.Count} 件");
            relics = _relics;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"建立遗物索引失败：{ex.Message}");
            return false;
        }
    }

    public static string NameOf(RelicModel relic)
    {
        try
        {
            var name = relic.Title?.GetRawText();
            if (!string.IsNullOrWhiteSpace(name)) return CardIndex.Normalize(name);
        }
        catch
        {
            // 语言表还没就绪时退到 Id
        }

        return CardIndex.Normalize(relic.Id.Entry);
    }

    public static string DisplayName(RelicModel relic)
    {
        try
        {
            var name = relic.Title?.GetRawText();
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        }
        catch
        {
            // 忽略
        }

        return relic.Id.Entry;
    }

    /// <summary>把听到的话对上某件遗物；对不上返回 null。</summary>
    public static RelicModel? Match(string heard, IReadOnlyList<RelicModel> relics)
    {
        if (relics.Count == 0) return null;

        var core = CardIndex.Normalize(heard);
        if (core.Length == 0) return null;

        // 「遗物」「许愿」这类前缀并不影响匹配。
        core = core.Replace("遗物", string.Empty);
        if (core.Length == 0) return null;

        RelicModel? contains = null;
        var containsLen = 0;

        foreach (var relic in relics)
        {
            var name = NameOf(relic);
            if (name.Length == 0) continue;

            if (core == name) return relic;

            if (core.Contains(name) && core.Length <= name.Length + 2 && name.Length > containsLen)
            {
                contains = relic;
                containsLen = name.Length;
            }
        }

        if (contains != null) return contains;

        // 两字以内的遗物名不做读音拟合（太容易误命中）。
        if (core.Length < 3) return null;

        RelicModel? best = null;
        var bestScore = 0.0;

        foreach (var relic in relics)
        {
            var name = NameOf(relic);
            if (name.Length < 3) continue;
            if (Math.Abs(name.Length - core.Length) > 1) continue;

            double score;
            try
            {
                score = Pinyin.Similarity(core, name);
            }
            catch
            {
                continue;
            }

            if (score < 0.8) continue;
            if (score * name.Length < name.Length - 1) continue;
            if (score <= bestScore) continue;

            best = relic;
            bestScore = score;
        }

        if (best != null)
        {
            Log.Info($"按读音拟合遗物：{heard} → {DisplayName(best)}（相似度 {bestScore:0.00}）");
        }

        return best;
    }
}
