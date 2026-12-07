using System;
using System.Collections.Generic;
using Godot;

namespace VoiceWish.Voice;

/// <summary>麦克风采集：AudioStreamMicrophone → 独立总线 → AudioEffectCapture。</summary>
internal sealed class MicCapture : IDisposable
{
    private const string BusName = "VoiceWishCapture";
    private const string SinkBusName = "VoiceWishCaptureSink";

    private readonly Node _owner;
    private AudioStreamPlayer? _player;

    /// <summary>当前活着的那一份，设置面板切设备时要用它重启播放器。</summary>
    private static MicCapture? _current;

    public MicCapture(Node owner)
    {
        _owner = owner;
        var mixRate = Math.Max(1, (int)MathF.Round(AudioServer.GetMixRate()));
        Resampler = new LinearPcm16Resampler(mixRate, 16000);
        _current = this;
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
        ApplySavedDevice();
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
        var devices = Devices();
        Log.Info($"麦克风已启动，输入设备：{CurrentDevice}，混音率：{AudioServer.GetMixRate()}" +
                 $"（可选 {devices.Length} 个，设置 → 声音 → 选择麦克风）");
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
        if (ReferenceEquals(_current, this)) _current = null;
    }

    // ── 设备 ────────────────────────────────────────────────

    /// <summary>
    /// 开机第一次枚举到的设备表。Godot 切过输入设备之后，驱动那边再枚举常常只剩一条
    /// （甚至空表），所以这里把「见过的」记下来，后面都拿它当底 —— 否则第二次点开
    /// 「选择麦克风」就会一支都列不出来。
    /// </summary>
    private static readonly List<string> KnownDevices = new();

    /// <summary>系统里能用的输入设备（Godot 的第一项通常是 "Default" = 跟随系统）。</summary>
    public static string[] Devices()
    {
        string[] fresh;
        try
        {
            fresh = AudioServer.GetInputDeviceList() ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Log.Warn($"读麦克风列表失败：{ex.Message}");
            fresh = Array.Empty<string>();
        }

        if (fresh.Length > 0) Remember(fresh);
        if (KnownDevices.Count == 0) return Array.Empty<string>();
        return KnownDevices.ToArray();
    }

    /// <summary>顺手记一条日志：这次枚举到几支、累计记了几支（下次再「扫不到」就能对日志）。</summary>
    private static void Remember(string[] fresh)
    {
        var added = 0;
        foreach (var name in fresh)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (KnownDevices.Exists(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase))) continue;
            KnownDevices.Add(name);
            added++;
        }

        if (added > 0 || fresh.Length != KnownDevices.Count)
            Log.Info($"麦克风列表：这次枚举 {fresh.Length} 支（新增 {added}），累计 {KnownDevices.Count} 支");
    }

    /// <summary>引擎当前实际在用的输入设备名。</summary>
    public static string CurrentDevice
    {
        get
        {
            try
            {
                var name = AudioServer.GetInputDevice();
                return string.IsNullOrEmpty(name) ? "Default" : name;
            }
            catch
            {
                return "Default";
            }
        }
    }

    /// <summary>这个名字要不要当成「系统默认」。</summary>
    public static bool IsDefaultDevice(string? name) =>
        string.IsNullOrWhiteSpace(name) || name!.Trim().Equals("Default", StringComparison.OrdinalIgnoreCase);

    /// <summary>切到某支麦克风（空 / "Default" = 跟随系统）。切完要 <see cref="Restart"/> 才真正换。</summary>
    public static bool SwitchTo(string? name, out string? error)
    {
        error = null;
        var target = IsDefaultDevice(name) ? "Default" : name!.Trim();
        if (!IsDefaultDevice(target))
        {
            var list = Devices();
            if (list.Length > 0 && !Array.Exists(list, d => string.Equals(d, target, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"系统里没有这支麦克风：{target}";
                return false;
            }
        }

        try
        {
            AudioServer.SetInputDevice(target);
            Log.Info($"麦克风输入设备 → {target}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>按配置里的设备名切一次；配置里那支不在了就退回系统默认（并记一条日志）。</summary>
    private static void ApplySavedDevice()
    {
        var want = Wish.WishConfig.InputDevice;
        if (IsDefaultDevice(want)) return;
        if (string.Equals(want, CurrentDevice, StringComparison.Ordinal)) return;

        var list = Devices();
        if (list.Length > 0 && !Array.Exists(list, d => string.Equals(d, want, StringComparison.OrdinalIgnoreCase)))
        {
            Log.Warn($"配置里的麦克风不在了：{want}（改用系统默认 {CurrentDevice}）");
            return;
        }

        if (!SwitchTo(want, out var why)) Log.Warn($"切到 {want} 失败：{why}（继续用 {CurrentDevice}）");
        else Log.Info($"按配置用麦克风：{want}");
    }

    /// <summary>换设备之后重启播放器，让它按新设备重新开流。</summary>
    public void Restart()
    {
        Resampler.Clear();
        Capture?.ClearBuffer();
        if (!GodotObject.IsInstanceValid(_player))
        {
            Log.Warn("麦克风播放器不在了，重启跳过");
            return;
        }

        _player!.Stop();
        _player.Play();
        Log.Info($"麦克风已重启，输入设备：{CurrentDevice}");
    }

    /// <summary>设置面板里切完设备后调用（找不到实例就什么都不做）。</summary>
    public static void RestartCurrent() => _current?.Restart();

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
