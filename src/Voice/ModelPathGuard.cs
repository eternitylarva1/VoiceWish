using System;
using System.IO;

namespace VoiceWish.Voice;

/// <summary>
///     把「路径里有非 ASCII 字符」的模型目录搬到 %TEMP% 下的纯英文路径再交给 libvosk。
///     libvosk 是 C++ 编的 Kaldi 库，Windows 上按系统 ANSI 码页去开文件：路径里只要有一个中文字，
///     整条路径就变成乱码，它报的是
///       Folder '...' does not contain model files. Make sure you specified the model path properly...
///     —— 看着像「文件缺了」，其实是路径没被解析。模型文件一个不少，只是打不开。
///     玩家把 mod 解压到「语音许愿-VoiceWish-0.3.2」这种中文目录里就会踩到。
///     这里做一次英文副本（带标记文件，只在源目录变了的时候重做），玩家不用改名。
/// </summary>
internal static class ModelPathGuard
{
    private const string StampName = ".voicewish-ascii-copy";

    /// <summary>返回一个 libvosk 能打开的模型路径：本身是英文就原样返回，否则返回 %TEMP% 里的英文副本。</summary>
    public static string EnsureAscii(string modelDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modelDir)) return modelDir;
            if (!Directory.Exists(modelDir)) return modelDir;
            if (IsAscii(modelDir)) return modelDir;

            var leaf = Path.GetFileName(modelDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(leaf)) return modelDir;

            // 副本路径本身也必须纯英文：%TEMP% 可能带中文用户名，模型文件夹也可能被改成中文名。
            var root = PickAsciiRoot();
            if (root == null)
            {
                Log.Warn("连临时目录都在中文路径下，找不到纯英文落点，仍按原路径加载：" + modelDir);
                return modelDir;
            }

            var target = Path.Combine(root, "VoiceWishModel", SafeLeaf(leaf));
            if (!IsAscii(target)) return modelDir;
            var stamp = Path.Combine(target, StampName);
            var source = Stamp(modelDir);

            if (File.Exists(stamp) && string.Equals(File.ReadAllText(stamp).Trim(), source, StringComparison.Ordinal))
            {
                Log.Info($"模型目录名含非 ASCII，沿用上次搬好的英文副本：{target}");
                return target;
            }

            Log.Warn($"模型路径含非 ASCII 字符，libvosk 打不开：{modelDir}");
            Log.Info($"正在把模型复制到英文路径：{target}（约 65 MB，只做这一次）");

            if (Directory.Exists(target)) Directory.Delete(target, true);
            CopyTree(modelDir, target);
            File.WriteAllText(stamp, source);

            Log.Info($"模型已复制到英文路径，改用这份：{target}");
            return target;
        }
        catch (Exception ex)
        {
            Log.Error("把模型搬到英文路径失败，仍按原路径加载：" + ex.Message);
            return modelDir;
        }
    }

    /// <summary>整条路径是不是纯 ASCII（libvosk 只认这个）。</summary>
    public static bool IsAscii(string? text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        foreach (var c in text)
        {
            if (c > 127) return false;
        }

        return true;
    }

    /// <summary>源目录的指纹：路径 + 文件数 + 总字节。源没变就不重复复制。</summary>
    private static string Stamp(string modelDir)
    {
        long bytes = 0;
        var count = 0;
        foreach (var file in Directory.GetFiles(modelDir, "*", SearchOption.AllDirectories))
        {
            count++;
            try { bytes += new FileInfo(file).Length; } catch { /* 读不到就不算，指纹差一点无所谓 */ }
        }

        return $"{modelDir}|{count}|{bytes}";
    }

    /// <summary>找一个纯英文的落点：临时目录 → ProgramData → 系统盘根。</summary>
    private static string? PickAsciiRoot()
    {
        var candidates = new[]
        {
            TryGet(() => Path.GetTempPath()),
            TryGet(() => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            TryGet(() => Path.GetPathRoot(Environment.SystemDirectory) ?? "")
        };

        foreach (var c in candidates)
        {
            if (!string.IsNullOrEmpty(c) && IsAscii(c)) return c;
        }

        return null;
    }

    private static string? TryGet(Func<string> get)
    {
        try { return get(); } catch { return null; }
    }

    /// <summary>把文件夹名压成纯英文（中文换成下划线，再挂一小段哈希防止撞名）。</summary>
    private static string SafeLeaf(string leaf)
    {
        if (IsAscii(leaf)) return leaf;

        var chars = new char[leaf.Length];
        for (var i = 0; i < leaf.Length; i++)
        {
            var c = leaf[i];
            chars[i] = c <= 127 && Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0 ? c : '_';
        }

        var safe = new string(chars).Trim('_');
        if (safe.Length == 0) safe = "model";

        var hash = 17;
        foreach (var c in leaf) hash = unchecked(hash * 31 + c);
        return $"{safe}_{(uint)hash:x8}";
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);

        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));

        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
    }
}
