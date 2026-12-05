using System;
using Godot;

namespace VoiceWish.Voice;

/// <summary>麦克风采集：AudioStreamMicrophone → 独立总线 → AudioEffectCapture。</summary>
internal sealed class MicCapture : IDisposable
{
    private const string BusName = "VoiceWishCapture";
    private const string SinkBusName = "VoiceWishCaptureSink";

    private readonly Node _owner;
    private AudioStreamPlayer? _player;

    public MicCapture(Node owner)
    {
        _owner = owner;
        var mixRate = Math.Max(1, (int)MathF.Round(AudioServer.GetMixRate()));
        Resampler = new LinearPcm16Resampler(mixRate, 16000);
    }

    public AudioEffectCapture? Capture { get; private set; }
    public LinearPcm16Resampler Resampler { get; }
    public int BusIndex { get; private set; } = -1;

    /// <summary>Godot 的音频输入开关（必须为 true 才能拿到麦克风）。</summary>
    public static bool InputEnabled =>
        ProjectSettings.GetSetting("audio/driver/enable_input", false).AsBool();

    public bool TryStart(out string? error)
    {
        error = null;
        BusIndex = EnsureBus();
        Capture = GetOrCreateCapture(BusIndex);
        if (Capture == null)
        {
            error = "创建 AudioEffectCapture 失败";
            return false;
        }
        Capture.BufferLength = 1.0f;

        _player = new AudioStreamPlayer
        {
            Name = "VoiceWishMic",
            Stream = new AudioStreamMicrophone(),
            Bus = BusName,
            VolumeDb = 0f
        };
        _owner.AddChild(_player);
        _player.Play();
        Log.Info($"麦克风已启动，输入设备：{AudioServer.GetInputDevice()}，混音率：{AudioServer.GetMixRate()}");
        return true;
    }

    public void Start()
    {
        if (GodotObject.IsInstanceValid(_player)) _player!.Play();
    }

    public void Stop()
    {
        if (GodotObject.IsInstanceValid(_player)) _player!.Stop();
        Resampler.Clear();
        Capture?.ClearBuffer();
    }

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(_player)) _player!.QueueFree();
        _player = null;
        Capture = null;
    }

    private static int EnsureBus()
    {
        var index = AudioServer.GetBusIndex(BusName);
        if (index < 0)
        {
            AudioServer.AddBus();
            index = AudioServer.BusCount - 1;
            AudioServer.SetBusName(index, BusName);
        }

        // 捕获总线静音并送到静音 sink，避免把麦克风播出去
        var sink = AudioServer.GetBusIndex(SinkBusName);
        if (sink < 0)
        {
            AudioServer.AddBus();
            sink = AudioServer.BusCount - 1;
            AudioServer.SetBusName(sink, SinkBusName);
        }
        // 静音 sink：麦克风默认不放出来听。总线本身也压到 -80dB 并 mute，
        // 双保险——AudioEffectCapture 在效果链上取数据，取的是音量衰减之前的那一段，
        // 所以静音不影响识别，只保证你听不到自己的声音。
        AudioServer.SetBusMute(sink, true);
        var monitor = Wish.WishConfig.MonitorMic;
        AudioServer.SetBusVolumeDb(index, monitor ? 0f : -80f);
        AudioServer.SetBusMute(index, !monitor);
        if (!string.Equals(AudioServer.GetBusSend(index).ToString(), SinkBusName, StringComparison.Ordinal))
            AudioServer.SetBusSend(index, SinkBusName);

        Log.Info($"麦克风总线：capture={BusName} sink={SinkBusName} 回放={(monitor ? "开" : "关（默认，听不到自己）")}");

        return index;
    }

    /// <summary>设置面板里改了「回放麦克风」之后立刻生效，不用重进游戏。</summary>
    public static void ApplyMonitorSetting()
    {
        var index = AudioServer.GetBusIndex(BusName);
        if (index < 0) return;

        var monitor = Wish.WishConfig.MonitorMic;
        AudioServer.SetBusVolumeDb(index, monitor ? 0f : -80f);
        AudioServer.SetBusMute(index, !monitor);
        Log.Info($"回放麦克风已{(monitor ? "打开" : "关闭")}");
    }

    private static AudioEffectCapture? GetOrCreateCapture(int busIndex)
    {
        var count = AudioServer.GetBusEffectCount(busIndex);
        for (var i = 0; i < count; i++)
        {
            if (AudioServer.GetBusEffect(busIndex, i) is AudioEffectCapture existing) return existing;
        }
        var capture = new AudioEffectCapture();
        AudioServer.AddBusEffect(busIndex, capture);
        return capture;
    }
}
