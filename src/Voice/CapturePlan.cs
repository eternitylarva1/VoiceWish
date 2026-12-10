using System;

namespace VoiceWish.Voice;

/// <summary>
///     采集后端的选择规则。单独拿出来（纯函数）是为了能在无头环境里验降级：
///     「想要 wasapi」和「wasapi 到底开没开起来」分开判，开不起来就一句话写清原因并回落引擎。
/// </summary>
public static class CapturePlan
{
    public sealed class Decision
    {
        /// <summary>true = 这次用 WASAPI 采集；false = 走引擎采集。</summary>
        public bool UseWasapi;

        /// <summary>成功时给日志用的摘要（「wasapi（设备 …，48000 Hz，2 声道）」）。</summary>
        public string Summary = "";

        /// <summary>回落时的原因（带 HRESULT），只有 <see cref="UseWasapi"/> 为假且是主动回退时才有内容。</summary>
        public string Failure = "";
    }

    public static Decision Choose(Wish.CaptureMode mode, WasapiCapture.StartResult? result)
    {
        if (mode != Wish.CaptureMode.wasapi)
            return new Decision { UseWasapi = false, Summary = "engine" };

        if (result == null)
            return new Decision { UseWasapi = false, Failure = "WASAPI 没有给出结果，已回落到引擎采集" };

        if (result.Ok)
            return new Decision
            {
                UseWasapi = true,
                Summary = $"wasapi（设备 {result.DeviceName}，{result.SampleRate} Hz，{result.Channels} 声道）"
            };

        return new Decision
        {
            UseWasapi = false,
            Failure = $"WASAPI 打不开：{result.Describe()}，已回落到引擎采集"
        };
    }
}
