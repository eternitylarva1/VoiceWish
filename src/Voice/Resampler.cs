using System;
using System.Collections.Generic;

namespace VoiceWish.Voice;

/// <summary>线性插值 PCM16 重采样器：任意采样率 → 16kHz（Vosk 需要）。</summary>
internal sealed class LinearPcm16Resampler
{
    private readonly bool _passthrough;
    private readonly List<float> _samples = new();
    private readonly double _step;
    private double _sourcePosition;

    public LinearPcm16Resampler(int sourceRate, int targetRate)
    {
        SourceRate = sourceRate;
        TargetRate = targetRate;
        _passthrough = sourceRate == targetRate;
        _step = (double)sourceRate / targetRate;
    }

    /// <summary>构造时认定的源采样率（用来跟实测值比对，见 MicCapture.Calibrate）。</summary>
    public int SourceRate { get; }

    public int TargetRate { get; }

    public int SourceCount => _samples.Count;

    public void AddSamples(ReadOnlySpan<float> samples)
    {
        for (var i = 0; i < samples.Length; i++) _samples.Add(samples[i]);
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
    }

    private static short ToPcm16(float sample)
    {
        var clamped = Math.Clamp(sample, -1f, 1f);
        return (short)Math.Clamp((int)MathF.Round(clamped * short.MaxValue), short.MinValue, short.MaxValue);
    }
}
