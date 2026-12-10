using System;
using System.Collections.Generic;

namespace VoiceWish.Voice;

/// <summary>一次「临时解码」的结果：文本 + 逐词置信度均值（0~1）。</summary>
public readonly struct DecodeResult
{
    public DecodeResult(string text, double confidence)
    {
        Text = text ?? "";
        Confidence = confidence;
    }

    public string Text { get; }
    public double Confidence { get; }

    public static DecodeResult Empty => new("", 0);
}

/// <summary>
///     倍速搜索的纯计算部分：候选倍速、重采样成 16k PCM、计成词数、挑最高分、拼日志。
///     这里不碰 Vosk，也不碰采集 —— 识别器由调用方注入，所以无头测试能拿合成音频验「选对比例」。
/// </summary>
public static class RateSearch
{
    /// <summary>候选倍速。数字是「慢放几倍」：13 对应那台实测出帧快 13 倍的机器。</summary>
    public static readonly int[] Factors = { 1, 2, 4, 8, 13 };

    /// <summary>某个倍速对应的重采样源率：实测帧率 ÷ 倍速（慢放 k 倍 = 源率降 k 倍）。</summary>
    public static int SourceRateFor(int measuredFps, int factor)
    {
        if (factor <= 0) factor = 1;
        var rate = (int)Math.Round(measuredFps / (double)factor);
        return Math.Clamp(rate, 1000, 1536000);
    }

    /// <summary>
    ///     把一段原生率单声道音频按给定源率重采样成 16k PCM16，写进 <paramref name="dest"/>，返回写入的样本数。
    ///     <paramref name="dest"/> 不够大时就截断（调用方按最小候选率算好容量）。
    /// </summary>
    public static int FillPcm(float[] mono, int count, int sourceRate, short[] dest)
    {
        if (mono == null || dest == null || count <= 0 || dest.Length == 0) return 0;
        if (count > mono.Length) count = mono.Length;
        if (sourceRate < 1000) sourceRate = 1000;

        var resampler = new LinearPcm16Resampler(sourceRate, 16000);
        resampler.AddSamples(new ReadOnlySpan<float>(mono, 0, count));

        var total = 0;
        while (total < dest.Length)
        {
            var n = resampler.ReadSamples(new Span<short>(dest, total, dest.Length - total));
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>成词数：Vosk 的文本按空白切开，非空片段算一个词。</summary>
    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>
    ///     挑最高分：分数 = 成词数 + 置信度（置信度封在 0~1，只用来在同一档成词数里分高下）。
    ///     一个词都解不出来的候选直接出局；全都没词就返回 1x（沿用现有逻辑）。
    /// </summary>
    public static int Choose(IReadOnlyList<int> words, IReadOnlyList<double> confidence)
    {
        var chosen = 1;
        var best = -1.0;
        var count = Math.Min(words.Count, Factors.Length);
        for (var i = 0; i < count; i++)
        {
            if (words[i] <= 0) continue;
            var conf = i < confidence.Count ? Math.Clamp(confidence[i], 0, 1) : 0;
            var score = words[i] + conf;
            if (score > best + 1e-9)
            {
                best = score;
                chosen = Factors[i];
            }
        }
        return chosen;
    }

    /// <summary>
    ///     日志原文：「倍速搜索：1x 成词 0 / 2x 成词 1 / 4x 成词 7 / 8x 成词 0 / 13x 成词 0 → 采用 4x」。
    ///     只列真的跑过的候选（源率被夹到下限以外的也会列，成词 0）。
    /// </summary>
    public static string Format(IReadOnlyList<int> words, int chosen)
    {
        var parts = new List<string>(Factors.Length);
        for (var i = 0; i < Factors.Length; i++)
        {
            var n = i < words.Count ? words[i] : 0;
            parts.Add($"{Factors[i]}x 成词 {n}");
        }
        return $"倍速搜索：{string.Join(" / ", parts)} → 采用 {chosen}x";
    }
}
