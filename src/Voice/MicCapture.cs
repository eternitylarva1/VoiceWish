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

    /// <summary>做过几次校正。上限 3 次：再改下去多半是测量本身在抖，不是设备真有问题。</summary>
    private int _calibrations;

    public MicCapture(Node owner)
    {
        _owner = owner;
        // 采集流的采样率优先问引擎要 get_input_mix_rate()：它才是「输入这块」报的率。
        // 4.5 的默认实现是照抄输出混音率，只有平台驱动会真的覆盖它 —— 我们这游戏跑的是
        // 魔改 FMOD 驱动，代价是可能照抄、也可能说真话，所以下面还留着实测校正兜底。
        var inputRate = InputMixRate;
        Resampler = new LinearPcm16Resampler(inputRate, 16000);
        _current = this;
        if (inputRate != OutputMixRate)
            Log.Info($"引擎报的输入采样率：{inputRate}（输出混音率 {OutputMixRate}），重采样比按输入率算");
    }

    /// <summary>引擎报的输入采样率（get_input_mix_rate），拿不到就退回输出混音率。</summary>
    public static int InputMixRate
    {
        get
        {
            try
            {
                var r = (int)MathF.Round(AudioServer.GetInputMixRate());
                if (r >= 4000) return r;
            }
            catch
            {
                // 老版本没这个方法就退回混音率
            }

            return OutputMixRate;
        }
    }

    /// <summary>输出混音率（get_mix_rate）—— 很多机器上它同时也是采集率，但不保证。</summary>
    public static int OutputMixRate => Math.Max(1, (int)MathF.Round(AudioServer.GetMixRate()));

    public AudioEffectCapture? Capture { get; private set; }
    public LinearPcm16Resampler Resampler { get; private set; }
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

    /// <summary>
    ///     用实测的「每秒收到多少帧」校正重采样比。
    ///     引擎报的混音率不一定等于采集流实际出帧的速度（见过标称 48000、实际按 4 倍速出帧的机器）：
    ///     比例一旦对不上，送进 Vosk 的就是变速音频，表现是「回放听得见、一个字也识别不出」。
    ///     这种偏差只能靠实测量纠回来。返回 null 表示不用改。
    /// </summary>
    /// <summary>
    ///     把重采样器的源采样率改成指定值（设置面板里手填、或关掉自动校正时用）。
    ///     旧缓冲一起清掉：比例变了还留着旧数据，只会把变速的那一截继续送进识别器。
    /// </summary>
    public void SetSourceRate(int rate)
    {
        if (rate < 4000 || rate == Resampler.SourceRate) return;
        var old = Resampler;
        Resampler = new LinearPcm16Resampler(rate, 16000);
        old.Clear();
        Capture?.ClearBuffer();
        _calibrations = 0;
    }

    public string? Calibrate(double framesPerSecond)
    {
        if (framesPerSecond < 4000) return null;

        var measured = (int)Math.Round(framesPerSecond);
        var claimed = Resampler.SourceRate;
        if (Math.Abs(measured - claimed) <= Math.Max(400, claimed * 0.08)) return null;

        // 离谱的测量值（差六倍以上）一般是卡顿/假驱动造成的，宁可不改：
        // 改错了会把正常比例也带偏，用户听到的是忽快忽慢。
        if (measured > claimed * 6 || measured * 6 < claimed) return null;

        // 一般只校正 3 次（再多就是测量在抖）。但如果偏差大到 25% 以上，说明之前那次校正是错的
        // （比如按被积压保护截掉一部分的「排空量」算过），这种必须让它改回来，不能锁死。
        var grossOff = Math.Abs(measured - claimed) > claimed * 0.25;
        if (_calibrations >= 3 && !grossOff) return null;
        _calibrations++;

        var old = Resampler;
        Resampler = new LinearPcm16Resampler(measured, 16000);
        old.Clear();
        Capture?.ClearBuffer();
        return $"采集率校正：标称 {claimed} → 实测 {measured}（重采样比 {measured / 16000.0:0.###}），旧缓冲已清空";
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

    /// <summary>
    ///     切到某支麦克风（空 / "Default" = 跟随系统）。
    ///     ⚠ 只能在「还没开采集流」的时候调（也就是 TryStart 里、_player 建出来之前）。
    ///     采集流开着的时候切，FMOD 音频驱动会在拆旧端点/建新端点的过程中崩掉整个进程。
    ///     运行中改设备一律走「写配置 + 重启游戏」。
    /// </summary>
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

    // 这里原本有 Restart() / RestartCurrent()：给「设置面板里热切设备」用的，
    // 会在采集流开着的时候 Stop/Play 重开流，配合 SetInputDevice 直接把 FMOD 驱动搞崩。
    // 现在切设备只写配置、重启游戏生效，这两个入口一并去掉，免得以后又被人接回去。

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
