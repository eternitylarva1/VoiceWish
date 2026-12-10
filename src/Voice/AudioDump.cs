using System;
using System.Globalization;
using System.IO;
using System.Text;
using Godot;

namespace VoiceWish.Voice;

/// <summary>
///     诊断录音：把「送进识别器的那一路音频」原样落盘，事后不用猜。
///     mic.f32  —— 采集到的原始单声道 float32（源采样率），用它可以量出「每秒到底来多少帧」，
///                 判断是设备只给 48k、还是驱动按 4 倍速在推。
///     vosk.wav —— 16 kHz 单声道 pcm16，就是 Vosk 真正听到的东西；拿任何播放器一放就知道
///                 是「语速被拉快」还是「声音糊成噪声」——这两件事的修法完全不同。
///     meta.txt —— 开始时间、设备、引擎报的混音率、中途的校正记录。
/// </summary>
internal sealed class AudioDump : IDisposable
{
    private const int MaxSourceSeconds = 180;
    private const int VoskRate = 16000;

    private readonly FileStream _raw;
    private readonly FileStream _wav;
    private readonly StringBuilder _meta = new();
    private readonly int _sourceRate;
    private readonly string _dir;
    private long _sourceFrames;
    private long _wavSamples;
    private byte[] _scratch = new byte[8192];
    private bool _full;
    private bool _disposed;

    private AudioDump(string dir, int sourceRate)
    {
        _dir = dir;
        _sourceRate = sourceRate;
        Directory.CreateDirectory(dir);
        _raw = new System.IO.FileStream(System.IO.Path.Combine(dir, "mic.f32"),
            System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read);
        _wav = new System.IO.FileStream(System.IO.Path.Combine(dir, "vosk.wav"),
            System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read);
        WriteWavHeader();

        _meta.AppendLine("VoiceWish 诊断录音");
        _meta.AppendLine($"开始：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _meta.AppendLine($"源采样率（开始时）：{sourceRate} Hz");
        _meta.AppendLine($"引擎混音率：{AudioServer.GetMixRate()} Hz");
        _meta.AppendLine($"输入设备：{AudioServer.GetInputDevice()}");
        _meta.AppendLine($"单次上限：{MaxSourceSeconds} 秒");
        _meta.AppendLine();
    }

    /// <summary>开始一段录音；开关没开或建文件失败时返回 null（不影响主流程）。</summary>
    public static AudioDump? Start(int sourceRate)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            // 放在游戏的日志目录里：玩家报问题时一向是「把 logs 整个压包发过来」，
            // 录音跟着日志走就不会被落下；单独一个 rec 目录，十次有八次要单独再问一遍。
            var dir = System.IO.Path.Combine(Wish.WishConfig.LogDirPath, "VoiceWish-rec", stamp);
            var dump = new AudioDump(dir, sourceRate);
            Log.Info($"诊断录音已开始：{dir}（最多 {MaxSourceSeconds} 秒，mic.f32 + vosk.wav + meta.txt）");
            return dump;
        }
        catch (Exception ex)
        {
            Log.Warn($"诊断录音开不起来：{ex.Message}");
            return null;
        }
    }

    /// <summary>往 meta.txt 里追加一行（校正、换设备这类事件，事后对得上时间轴）。</summary>
    public void Note(string line)
    {
        if (_disposed) return;
        _meta.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
    }

    /// <summary>原始采集样本（源采样率）。</summary>
    public void AppendSource(ReadOnlySpan<float> src)
    {
        if (_disposed || _full || src.Length == 0) return;
        if (_sourceFrames > (long)_sourceRate * MaxSourceSeconds)
        {
            _full = true;
            Log.Info($"诊断录音已达上限（{MaxSourceSeconds} 秒），后续不再写盘");
            return;
        }

        var need = src.Length * 4;
        if (_scratch.Length < need) _scratch = new byte[need];
        for (var i = 0; i < src.Length; i++) BitConverter.TryWriteBytes(_scratch.AsSpan(i * 4), src[i]);
        _raw.Write(_scratch, 0, need);
        _sourceFrames += src.Length;
    }

    /// <summary>送进 Vosk 的 pcm16 片段。</summary>
    public void AppendPcm(short[] pcm, int count)
    {
        if (_disposed || count <= 0) return;
        var need = count * 2;
        if (_scratch.Length < need) _scratch = new byte[need];
        for (var i = 0; i < count; i++) BitConverter.TryWriteBytes(_scratch.AsSpan(i * 2), pcm[i]);
        try
        {
            _wav.Write(_scratch, 0, need);
            _wavSamples += count;
        }
        catch (Exception ex)
        {
            Log.Warn($"诊断录音写 WAV 失败：{ex.Message}");
        }
    }

    private void WriteWavHeader()
    {
        var h = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(h, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(h, 12);
        BitConverter.TryWriteBytes(h.AsSpan(16), 16);
        BitConverter.TryWriteBytes(h.AsSpan(20), (short)1);
        BitConverter.TryWriteBytes(h.AsSpan(22), (short)1);
        BitConverter.TryWriteBytes(h.AsSpan(24), VoskRate);
        BitConverter.TryWriteBytes(h.AsSpan(28), VoskRate * 2);
        BitConverter.TryWriteBytes(h.AsSpan(32), (short)2);
        BitConverter.TryWriteBytes(h.AsSpan(34), (short)16);
        Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
        _wav.Write(h, 0, 44);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            var dataBytes = _wavSamples * 2;
            _wav.Seek(4, SeekOrigin.Begin);
            _wav.Write(BitConverter.GetBytes((int)(36 + dataBytes)), 0, 4);
            _wav.Seek(40, SeekOrigin.Begin);
            _wav.Write(BitConverter.GetBytes((int)dataBytes), 0, 4);
            _wav.Flush();

            _meta.AppendLine();
            _meta.AppendLine($"结束：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            _meta.AppendLine($"原始帧数：{_sourceFrames}（{_sourceFrames / (double)_sourceRate:0.0} 秒 @ {_sourceRate} Hz）");
            _meta.AppendLine($"Vosk 样本数：{_wavSamples}（{_wavSamples / (double)VoskRate:0.0} 秒 @ {VoskRate} Hz）");
            if (_wavSamples > 0 && _sourceFrames > 0)
            {
                var ratio = _wavSamples / (double)_sourceRate / (_wavSamples / (double)VoskRate);
                _meta.AppendLine($"送进识别器的实际语速倍数：{ratio:0.00}（1.00 为正常）");
            }
            File.WriteAllText(System.IO.Path.Combine(_dir, "meta.txt"), _meta.ToString(), new UTF8Encoding(false));
            Log.Info($"诊断录音已收尾：{_dir}（原始 {_sourceFrames} 帧，Vosk {_wavSamples} 样本）");
        }
        catch (Exception ex)
        {
            Log.Warn($"诊断录音收尾失败：{ex.Message}");
        }
        finally
        {
            _raw.Dispose();
            _wav.Dispose();
        }
    }
}
