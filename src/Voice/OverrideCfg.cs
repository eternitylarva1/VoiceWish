using System;
using System.IO;
using Godot;
using System.Text;

namespace VoiceWish.Voice;

/// <summary>
/// Godot 的麦克风开关是**引擎级**设置（<c>audio/driver/enable_input</c>），引擎在加载任何模组之前
/// 就把 <c>override.cfg</c> 读完了 —— 所以模组没法让「这一次」立刻生效。
/// 但可以让它自己写：第一次启动发现没开，就替玩家把 override.cfg 补好，提示重启一次，之后永久生效。
/// </summary>
internal static class OverrideCfg
{
    private const string Section = "[audio]";
    private const string Key = "driver/enable_input";
    private const string Line = "driver/enable_input=true";

    /// <summary>游戏根目录（override.cfg 必须放在 exe 旁边，Godot 只认那里）。</summary>
    public static string? GameDir
    {
        get
        {
            try
            {
                var exe = OS.GetExecutablePath();
                if (string.IsNullOrEmpty(exe)) return null;
                return Path.GetDirectoryName(exe);
            }
            catch
            {
                return null;
            }
        }
    }

    public static string FilePath => Path.Combine(GameDir ?? ".", "override.cfg");

    /// <summary>
    /// 把 <c>[audio] driver/enable_input=true</c> 写进 override.cfg。
    /// 已经有这一行就什么都不做；有别的段落就只往 [audio] 里补一行，别的原样保留（先存一份 .bak）。
    /// 返回 true = 文件现在是对的（可能本来就是对的），false = 写不进去（<paramref name="message"/> 是原因）。
    /// </summary>
    public static bool TryEnableInput(out string message)
    {
        var dir = GameDir;
        if (string.IsNullOrEmpty(dir))
        {
            message = "拿不到游戏目录";
            return false;
        }

        var path = Path.Combine(dir, "override.cfg");
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path) : "";

            if (HasTrueKey(text))
            {
                message = "override.cfg 里已经有 driver/enable_input=true";
                return true;
            }

            if (File.Exists(path))
            {
                var backup = path + ".voicewish-bak";
                try { File.Copy(path, backup, overwrite: true); }
                catch (Exception ex) { Log.Warn($"备份 override.cfg 失败（不影响继续）：{ex.Message}"); }
            }

            var updated = Patch(text);
            File.WriteAllText(path, updated, new UTF8Encoding(false));
            message = $"已写入 {path}";
            return true;
        }
        catch (Exception ex)
        {
            message = $"写不进 {path}：{ex.Message}（游戏装在 Program Files 下时可能需要管理员权限）";
            return false;
        }
    }

    /// <summary>文件里是否已经有 <c>driver/enable_input=true</c>。</summary>
    private static bool HasTrueKey(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (!line[..eq].Trim().Equals(Key, StringComparison.OrdinalIgnoreCase)) continue;
            if (line[(eq + 1)..].Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>往文本里补/改那一行：[audio] 存在就在它后面插，不存在就新起一段。</summary>
    private static string Patch(string text)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = new System.Collections.Generic.List<string>(text.Replace("\r\n", "\n").Split('\n'));

        var sectionAt = -1;
        var keyAt = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.Equals(Section, StringComparison.OrdinalIgnoreCase)) { sectionAt = i; continue; }
            var eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals(Key, StringComparison.OrdinalIgnoreCase)) { keyAt = i; break; }
        }

        if (keyAt >= 0) lines[keyAt] = Line;
        else if (sectionAt >= 0) lines.Insert(sectionAt + 1, Line);
        else
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add(Section);
            lines.Add(Line);
        }

        return string.Join(nl, lines).TrimEnd() + nl;
    }
}
