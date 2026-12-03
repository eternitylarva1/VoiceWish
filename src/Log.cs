using System;
using System.IO;
using System.Text;

namespace VoiceWish;

/// <summary>极简文件日志：写入 %AppData%\SlayTheSpire2\logs\VoiceWish.log，同时输出到 Godot 控制台。</summary>
internal static class Log
{
    private static readonly object Lock = new();
    private static string? _path;

    public static void Init()
    {
        try
        {
            var dir = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
                "SlayTheSpire2", "logs");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "VoiceWish.log");
            File.WriteAllText(_path, $"=== VoiceWish {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\r\n", new UTF8Encoding(false));
        }
        catch
        {
            _path = null;
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}";
        try { Godot.GD.Print(line); } catch { /* 无 Godot 环境时忽略 */ }

        if (_path == null) return;
        lock (Lock)
        {
            try { File.AppendAllText(_path, line + "\r\n", new UTF8Encoding(false)); }
            catch { /* 日志失败不影响主流程 */ }
        }
    }
}
