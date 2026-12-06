using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VoiceWish.Wish;

/// <summary>
/// 离线拼音表：把一个汉字映射到不带声调的拼音首读音，用于「同音/近音」拟合。
/// 数据来自 pypinyin 的 pinyin_dict.json（只取常用区 U+3400–U+9FFF），
/// 落成 mod 目录下的 pinyin.tsv（每行「字\拼音」），运行时不联网、不依赖第三方库。
/// </summary>
internal static class Pinyin
{
    private const string FileName = "pinyin.tsv";

    private static Dictionary<char, string>? _map;
    private static readonly Dictionary<string, string> _finals = new(StringComparer.Ordinal);
    private static bool _tried;

    public static int Count
    {
        get
        {
            EnsureLoaded();
            return _map?.Count ?? 0;
        }
    }

    /// <summary>
    ///     开局就把它读进内存。原来第一次匹配才懒加载，那一瞬间要读 2.6 万字，
    ///     恰好落在「说完等出字」的窗口里，体感就是第一句话特别慢。
    /// </summary>
    public static void Preload()
    {
        EnsureLoaded();
    }

    private static void EnsureLoaded()
    {
        if (_tried) return;
        _tried = true;

        try
        {
            var path = Path.Combine(ModEntry.ModDirectory, FileName);
            if (!File.Exists(path))
            {
                Log.Warn($"没有找到拼音表：{path}（同音拟合将不可用）");
                return;
            }

            var map = new Dictionary<char, string>(26700);
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (line.Length < 3) continue;
                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab + 1 >= line.Length) continue;
                map[line[0]] = line[(tab + 1)..].Trim();
            }

            if (map.Count == 0)
            {
                Log.Warn("拼音表为空，同音拟合不可用");
                return;
            }

            _map = map;
            Log.Info($"拼音表已加载：{map.Count} 个字");
        }
        catch (Exception ex)
        {
            Log.Error($"加载拼音表失败：{ex}");
        }
    }

    /// <summary>把一个字符串转成拼音音节列表；表里没有的字跳过。</summary>
    public static List<string> Syllables(string text)
    {
        EnsureLoaded();
        var list = new List<string>(text.Length);
        if (_map == null) return list;

        foreach (var ch in text)
        {
            if (_map.TryGetValue(ch, out var py) && py.Length > 0) list.Add(py);
        }
        return list;
    }

    /// <summary>
    /// 取出一个音节的「韵母」（归一化后比较用）：jū/jǔ 都算 ü，yī 算 i，wèi 算 uei，liú 算 iou。
    /// 声母听错很常见，韵母相对稳，所以「韵母一样」就当作念的是同一个词。
    /// </summary>
    public static string FinalOf(string syllable)
    {
        var s = syllable.Trim().ToLowerInvariant().Replace('ü', 'v');
        if (s.Length == 0) return "";
        if (_finals.TryGetValue(s, out var cached)) return cached;

        string rest;
        if (s[0] == 'y')
        {
            var tail = s.Length > 1 ? s[1..] : "";
            rest = tail switch
            {
                "" => "i",
                "i" => "i",
                "u" => "v",
                "ue" => "ve",
                "uan" => "van",
                "un" => "vn",
                "in" => "in",
                "ing" => "ing",
                "ong" => "iong",
                _ => "i" + tail
            };
        }
        else if (s[0] == 'w')
        {
            var tail = s.Length > 1 ? s[1..] : "";
            rest = tail switch
            {
                "" => "u",
                "u" => "u",
                "ei" => "uei",
                "en" => "uen",
                "eng" => "ueng",
                _ => "u" + tail
            };
        }
        else
        {
            if (s.StartsWith("zh") || s.StartsWith("ch") || s.StartsWith("sh")) rest = s[2..];
            else if ("bpmfdtnlgkhjqxrzcs".IndexOf(s[0]) >= 0) rest = s[1..];
            else rest = s;

            if ("jqx".IndexOf(s[0]) >= 0)
            {
                if (rest.StartsWith('u')) rest = "v" + rest[1..];   // ju→v、jue→ve、jun→vn
            }
            else
            {
                rest = rest switch { "ui" => "uei", "iu" => "iou", "un" => "uen", _ => rest };
            }
        }

        _finals[s] = rest;
        return rest;
    }

    /// <summary>两个字的读音韵母是否相同（「爹」die 与「跌」die、「铁」tie 都算）。</summary>
    public static bool SameFinal(char a, char b)
    {
        var pa = SyllableOf(a);
        var pb = SyllableOf(b);
        if (pa == null || pb == null) return false;
        var fa = FinalOf(pa);
        return fa.Length > 0 && fa == FinalOf(pb);
    }

    /// <summary>整段读音的韵母序列是否与词的每个字都吻合（「恰喽」≈「家楼」）。</summary>
    public static bool SameFinals(string heard, string word)
    {
        if (heard.Length != word.Length || word.Length == 0) return false;
        for (var i = 0; i < word.Length; i++)
        {
            if (!SameFinal(heard[i], word[i])) return false;
        }
        return true;
    }

    /// <summary>逐字比音节（去声调）：只要拼音相同就算——声调用哪个字都不管（咔咔 ≈ 卡卡）。</summary>
    public static bool SameSyllables(string heard, string word)
    {
        if (heard.Length != word.Length || word.Length == 0) return false;
        for (var i = 0; i < word.Length; i++)
        {
            var a = SyllableOf(heard[i]);
            var b = SyllableOf(word[i]);
            if (a == null || b == null) return false;
            if (!string.Equals(a, b, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// 「听起来是同一个词」：拼音完全相同（不管声调、不管用哪个字），或者退一步韵母全对。
    /// 表里的拼音本身就不带声调，所以「卡卡」和「咔咔」在这里是同一个东西。
    /// </summary>
    public static bool Sounds(string heard, string word)
    {
        if (heard.Length != word.Length || word.Length == 0) return false;

        var samePinyin = true;
        var sameFinal = true;
        for (var i = 0; i < word.Length; i++)
        {
            var pa = SyllableOf(heard[i]);
            var pb = SyllableOf(word[i]);
            if (pa == null || pb == null) return false;

            if (!string.Equals(pa, pb, StringComparison.Ordinal)) samePinyin = false;

            var fa = FinalOf(pa);
            var fb = FinalOf(pb);
            if (fa.Length == 0 || !string.Equals(fa, fb, StringComparison.Ordinal)) sameFinal = false;
        }

        return samePinyin || sameFinal;
    }

    private static string? SyllableOf(char ch)
    {
        EnsureLoaded();
        return _map != null && _map.TryGetValue(ch, out var py) && py.Length > 0 ? py : null;
    }

    /// <summary>
    /// 拼音层面的相似度：按音节做最长公共子序列，再除以卡名音节数。
    /// 完全同音（打击 / 大吉）得 1.0；听起来不像则接近 0。
    /// </summary>
    public static double Similarity(string heard, string name)
    {
        var a = Syllables(heard);
        var b = Syllables(name);
        if (b.Count == 0) return 0;

        var prev = new int[b.Count + 1];
        var cur = new int[b.Count + 1];

        foreach (var syllable in a)
        {
            for (var j = 1; j <= b.Count; j++)
            {
                cur[j] = string.Equals(syllable, b[j - 1], StringComparison.Ordinal)
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], cur[j - 1]);
            }
            (prev, cur) = (cur, prev);
            Array.Clear(cur, 0, cur.Length);
        }

        return (double)prev[b.Count] / b.Count;
    }
}
