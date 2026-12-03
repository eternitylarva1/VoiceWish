using System;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Localization;

namespace VoiceWish.Ui;

/// <summary>
/// 读取游戏自带本地化文本。所有台词都走这里，跟随玩家语言，不依赖任何语音合成。
/// </summary>
internal static class Phrase
{
    private static readonly Regex TagPattern =
        new(@"\[/?(?:[A-Za-z_][A-Za-z0-9_]*)(?:=[^\]]*)?\]", RegexOptions.Compiled);

    /// <summary>取一条本地化文本；缺失或异常返回 null（调用方自行回退）。</summary>
    public static string? Text(string table, string key)
    {
        try
        {
            var loc = LocString.GetIfExists(table, key);
            if (loc == null) return null;
            var text = Clean(loc.GetFormattedText());
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex)
        {
            Log.Warn($"读取本地化失败 {table}/{key}：{ex.Message}");
            return null;
        }
    }

    /// <summary>去掉 BBCode 标签，保留纯文本（我们的气泡不解析游戏样式标签）。</summary>
    public static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var stripped = TagPattern.Replace(text, string.Empty);
        return stripped.Replace("\r", string.Empty).Trim();
    }
}
