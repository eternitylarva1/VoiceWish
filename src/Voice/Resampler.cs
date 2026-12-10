using System;
using System.Collections.Generic;

namespace VoiceWish.Voice;

/// <summary>
/// 绾挎€ф彃鍊?PCM16 閲嶉噰鏍峰櫒锛氫换鎰忛噰鏍风巼 鈫?16kHz锛圴osk 闇€瑕侊級銆?///
/// 0.3.9 璧峰湪杈撳叆绔寕浜嗘姉娣峰彔浣庨€氾紙4 绾у弻浜岄樁锛屾埅姝?6.5 kHz锛夈€?/// 涔嬪墠鍙湁瑁哥嚎鎬ф彃鍊硷紝绛変簬銆屾瘡 step 涓牱鏈彇涓€涓€嶏細浠?48k 闄嶅埌 16k 鏃?/// 8 kHz 浠ヤ笂鐨勮兘閲忎細鏁寸墖鎶樺洖鍒?0鈥? kHz锛岃闊冲氨鎴愪簡绯婃帀鐨勫櫔澹?鈥斺€?琛ㄧ幇涓?/// 璇嗗埆鍣ㄥ彧鍚愬緱鍑恒€屽摝銆嶃€屽晩銆嶈繖绉嶅厓闊崇鐗囥€傛牱鏈巼宸埌 4 鍊嶏紙192k鈫?6k锛夋椂
/// 鎶樺洖鐨勮兘閲忔洿澶э紝鍑犱箮涓€涓瓧閮借涓嶅嚭鏉ャ€?/// </summary>
internal sealed class LinearPcm16Resampler
{
    /// <summary>鎶楁贩鍙犱綆閫氭埅姝㈤鐜囥€傜暀鍑轰綑閲忕粰 16 kHz 杈撳嚭锛圢yquist 8 kHz锛夈€?/summary>
    private const float CutoffHz = 7000f;

    private readonly bool _passthrough;
    private readonly List<float> _samples = new();
    private readonly double _step;
    private readonly bool _filtered;
    private readonly BiquadChain _lowPass;
    private double _sourcePosition;

    public LinearPcm16Resampler(int sourceRate, int targetRate)
    {
        SourceRate = sourceRate;
        TargetRate = targetRate;
        _passthrough = sourceRate == targetRate;
        _step = (double)sourceRate / targetRate;
        _filtered = sourceRate > (int)(CutoffHz * 1.2f);
        _lowPass = _filtered ? BiquadChain.LowPass(3, CutoffHz, sourceRate) : BiquadChain.Empty;
    }

    /// <summary>鏋勯€犳椂璁ゅ畾鐨勬簮閲囨牱鐜囷紙鐢ㄦ潵璺熷疄娴嬪€兼瘮瀵癸紝瑙?MicCapture.Calibrate锛夈€?/summary>
    public int SourceRate { get; }

    public int TargetRate { get; }

    public int SourceCount => _samples.Count;

    /// <summary>鏄惁寮€鐫€鎶楁贩鍙犱綆閫氾紙婧愮巼楂樹簬鎴棰戠巼鎵嶉渶瑕侊級銆?/summary>
    public bool Filtering => _filtered;

    public void AddSamples(ReadOnlySpan<float> samples)
    {
        if (!_filtered)
        {
            for (var i = 0; i < samples.Length; i++) _samples.Add(samples[i]);
            return;
        }

        for (var i = 0; i < samples.Length; i++) _samples.Add(_lowPass.Process(samples[i]));
    }

    public int ReadSamples(Span<short> destination)
    {
        if (destination.IsEmpty || _samples.Count == 0) return 0;

        if (_passthrough)
        {
            var direct = Math.Min(destination.Length, _samples.Count);
            for (var i = 0; i < direct; i++) destination[i] = ToPcm16(_samples[i]);
            _samples.RemoveRange(0, direct);
            return direct;
        }

        var output = 0;
        while (output < destination.Length)
        {
            var left = (int)_sourcePosition;
            var right = left + 1;
            if (right >= _samples.Count) break;

            var a = _samples[left];
            var b = _samples[right];
            var fraction = (float)(_sourcePosition - left);
            destination[output++] = ToPcm16(a + (b - a) * fraction);
            _sourcePosition += _step;
        }

        var consumed = Math.Min((int)_sourcePosition, _samples.Count);
        if (consumed > 0)
        {
            _samples.RemoveRange(0, consumed);
            _sourcePosition -= consumed;
        }
        return output;
    }

    public void Clear()
    {
        _samples.Clear();
        _sourcePosition = 0;
        _lowPass.Reset();
    }

    private static short ToPcm16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (short)Math.Clamp((int)MathF.Round(clamped * short.MaxValue), short.MinValue, short.MaxValue);
    }
}

/// <summary>涓€涓?RBJ 鍙屼簩闃朵綆閫氫覆鑱旓紙绾ф暟瓒婂婊氶檷瓒婇櫋锛夈€?/summary>
internal sealed class BiquadChain
{
    private readonly float[] _b0, _b1, _b2, _a1, _a2;
    private readonly float[] _x1, _x2, _y1, _y2;

    private BiquadChain(int stages)
    {
        _b0 = new float[stages];
        _b1 = new float[stages];
        _b2 = new float[stages];
        _a1 = new float[stages];
        _a2 = new float[stages];
        _x1 = new float[stages];
        _x2 = new float[stages];
        _y1 = new float[stages];
        _y2 = new float[stages];
    }

    public static BiquadChain Empty { get; } = new(0);

    public static BiquadChain LowPass(int stages, float cutoffHz, int sampleRate)
    {
        var chain = new BiquadChain(stages);
        const float q = 0.7071f;
        var w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
        var cos = (float)Math.Cos(w0);
        var alpha = (float)Math.Sin(w0) / (2f * q);
        var a0 = 1f + alpha;
        for (var i = 0; i < stages; i++)
        {
            chain._b0[i] = (1f - cos) / 2f / a0;
            chain._b1[i] = (1f - cos) / a0;
            chain._b2[i] = (1f - cos) / 2f / a0;
            chain._a1[i] = -2f * cos / a0;
            chain._a2[i] = (1f - alpha) / a0;
        }
        return chain;
    }

    public float Process(float x)
    {
        for (var i = 0; i < _b0.Length; i++)
        {
            var y = _b0[i] * x + _b1[i] * _x1[i] + _b2[i] * _x2[i] - _a1[i] * _y1[i] - _a2[i] * _y2[i];
            _x2[i] = _x1[i];
            _x1[i] = x;
            _y2[i] = _y1[i];
            _y1[i] = y;
            x = y;
        }
        return x;
    }

    public void Reset()
    {
        Array.Clear(_x1);
        Array.Clear(_x2);
        Array.Clear(_y1);
        Array.Clear(_y2);
    }
}

