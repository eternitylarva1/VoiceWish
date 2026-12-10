using System;
using BaseLib.Config;
using VoiceWish.Wish;

namespace VoiceWish.Config;

/// <summary>
/// 出现在「模组配置」面板里的选项页（BaseLib 提供 UI）。
/// 每个属性都直接读写 <see cref="WishConfig"/>，改完立刻生效并写回 config.ini。
/// </summary>
[ConfigHoverTipsByDefault]
public sealed class WishModConfig : SimpleModConfig
{
    [ConfigSection("许愿范围")]
    public static bool 战斗里念牌
    {
        get => WishConfig.AllowCombatCards;
        set => Store(WishConfig.AllowCombatCards, value, v => WishConfig.AllowCombatCards = v);
    }

    public static bool 战斗外来源也兑现
    {
        get => WishConfig.AllowNonCombatRewards;
        set => Store(WishConfig.AllowNonCombatRewards, value, v => WishConfig.AllowNonCombatRewards = v);
    }

    public static bool 商店也能兑现
    {
        get => WishConfig.AllowShop;
        set => Store(WishConfig.AllowShop, value, v => WishConfig.AllowShop = v);
    }

    public static bool 随机生成也兑现
    {
        get => WishConfig.AllowRandomGeneration;
        set => Store(WishConfig.AllowRandomGeneration, value, v => WishConfig.AllowRandomGeneration = v);
    }

    public static bool 允许许基础牌
    {
        get => WishConfig.AllowBasicCards;
        set => Store(WishConfig.AllowBasicCards, value, v => WishConfig.AllowBasicCards = v);
    }

    public static bool 允许许本局不该出现的牌
    {
        get => WishConfig.AllowForeignCards;
        set => Store(WishConfig.AllowForeignCards, value, v => WishConfig.AllowForeignCards = v);
    }

    [ConfigSection("遗物许愿")]
    public static bool 宝箱里的遗物
    {
        get => WishConfig.AllowTreasureRelic;
        set => Store(WishConfig.AllowTreasureRelic, value, v => WishConfig.AllowTreasureRelic = v);
    }

    public static bool 精英掉落的遗物
    {
        get => WishConfig.AllowEliteRelic;
        set => Store(WishConfig.AllowEliteRelic, value, v => WishConfig.AllowEliteRelic = v);
    }

    public static bool 事件里的遗物
    {
        get => WishConfig.AllowEventRelic;
        set => Store(WishConfig.AllowEventRelic, value, v => WishConfig.AllowEventRelic = v);
    }

    [ConfigSection("前后缀（可选）")]
    public static bool 必须念前后缀
    {
        get => WishConfig.RequireTrigger;
        set => Store(WishConfig.RequireTrigger, value, v => WishConfig.RequireTrigger = v);
    }

    public static string 前后缀
    {
        get => WishConfig.TriggerWord;
        set
        {
            var word = (value ?? "").Trim();
            if (word.Length == 0 || word == WishConfig.TriggerWord) return;
            WishConfig.TriggerWord = word;
            WishConfig.Save();
        }
    }

    public static TriggerPlacement 前后缀位置
    {
        get => WishConfig.TriggerPlacement;
        set => Store(WishConfig.TriggerPlacement, value, v => WishConfig.TriggerPlacement = v);
    }

    [ConfigSection("概率与上限")]
    [ConfigSlider(0, 1, 0.05, Format = "{0:0.##}")]
    public static double 基础成功率
    {
        get => WishConfig.GrantChance;
        set => Store(WishConfig.GrantChance, value, v => WishConfig.GrantChance = v);
    }

    [ConfigSlider(0, 0.5, 0.05, Format = "{0:0.##}")]
    public static double 每多喊一次加多少
    {
        get => WishConfig.SummonStep;
        set => Store(WishConfig.SummonStep, value, v => WishConfig.SummonStep = v);
    }

    [ConfigSlider(0.1, 1, 0.05, Format = "{0:0.##}")]
    public static double 成功率上限
    {
        get => WishConfig.SummonCap;
        set => Store(WishConfig.SummonCap, value, v => WishConfig.SummonCap = v);
    }

    [ConfigSlider(0, 0.5, 0.05, Format = "{0:0.##}")]
    public static double 兑现一次之后降多少
    {
        get => WishConfig.SuccessPenalty;
        set => Store(WishConfig.SuccessPenalty, value, v => WishConfig.SuccessPenalty = v);
    }

    [ConfigSlider(0, 1, 0.05, Format = "{0:0.##}")]
    public static double 最低降到多少
    {
        get => WishConfig.SuccessFloor;
        set => Store(WishConfig.SuccessFloor, value, v => WishConfig.SuccessFloor = v);
    }

    [ConfigSlider(1, 10, 1)]
    public static double 同时锁定上限
    {
        get => WishConfig.MaxWishes;
        set => Store((double)WishConfig.MaxWishes, value, v => WishConfig.MaxWishes = (int)Math.Round(v));
    }

    [ConfigSection("声音")]
    [ConfigButton("选择麦克风")]
    public static void 打开麦克风选择()
    {
        Ui.MicPicker.Open();
    }

    [ConfigButton("测试麦克风")]
    public static void 打开麦克风测试()
    {
        Ui.MicProbe.Open();
    }

    public static bool 回放麦克风
    {
        get => WishConfig.MonitorMic;
        set
        {
            if (WishConfig.MonitorMic == value) return;
            WishConfig.MonitorMic = value;
            WishConfig.Save();
            Voice.MicCapture.ApplyMonitorSetting();
        }
    }

    /// <summary>
    ///     采集后端（默认 wasapi，打不开自动回落 engine）。wasapi 是自己开 WASAPI 采默认录音设备，
    ///     不依赖 override.cfg 的音频输入开关；改完要重启游戏。
    /// </summary>
    public static CaptureMode 采集后端
    {
        get => WishConfig.CaptureBackend;
        set
        {
            if (WishConfig.CaptureBackend == value) return;
            WishConfig.CaptureBackend = value;
            WishConfig.Save();
            Log.Info(value == CaptureMode.wasapi
                ? "采集后端改成 WASAPI：重启游戏生效（打不开会自动回落引擎采集）"
                : "采集后端改成引擎采集：重启游戏生效");
            // 面板上改完必须让人看见「要重启」：屏幕上方大字，不是配置框里的一行小字。
            Ui.Say.ShowNotice(value == CaptureMode.wasapi
                ? "已切到 WASAPI 采集 —— 重启游戏后生效"
                : "已切回引擎采集 —— 重启游戏后生效");
        }
    }

    /// <summary>倍速搜索：启动后用识别器试 1/2/4/8/13 倍慢放，挑成词最多的那个。</summary>
    public static bool 自动倍速搜索
    {
        get => WishConfig.AutoRateSearch;
        set => Store(WishConfig.AutoRateSearch, value, v => WishConfig.AutoRateSearch = v);
    }

    /// <summary>
    ///     诊断录音：开着时把送进识别器的音频存成 wav，认不出字的时候拿它说话最省事。
    ///     关掉即停；文件在 %APPDATA%\SlayTheSpire2\VoiceWish\rec\ 下，每段最多 180 秒。
    /// </summary>
    public static bool 诊断录音
    {
        get => WishConfig.RecordAudio;
        set
        {
            if (WishConfig.RecordAudio == value) return;
            WishConfig.RecordAudio = value;
            WishConfig.Save();
            Log.Info(value
                ? $"诊断录音已打开，下一次采集开始时写盘：{System.IO.Path.Combine(WishConfig.LogDirPath, "VoiceWish-rec")}"
                : "诊断录音已关闭");
        }
    }

    /// <summary>把新手提示改回「没看过」，下次进对局会再提一句。</summary>
    public static bool 显示麦克风新手提示
    {
        get => !WishConfig.MicHintShown;
        set
        {
            if (WishConfig.MicHintShown == !value) return;
            WishConfig.MicHintShown = !value;
            WishConfig.Save();
        }
    }

    [ConfigSection("界面")]
    public static bool 显示面板
    {
        get => WishConfig.ShowPanel;
        set => Store(WishConfig.ShowPanel, value, v => WishConfig.ShowPanel = v);
    }

    public static bool 开启语音许愿
    {
        get => WishConfig.ListenEnabled;
        set => Store(WishConfig.ListenEnabled, value, v => WishConfig.ListenEnabled = v);
    }

    [ConfigSection("快捷键")]
    [ConfigTextInput("Ctrl+Alt+1")]
    public static string 面板快捷键
    {
        get => WishConfig.HotkeyPanel;
        set => Store(WishConfig.HotkeyPanel, value, v => { WishConfig.HotkeyPanel = v; Hotkeys.Load(); });
    }

    [ConfigTextInput("Ctrl+Alt+2")]
    public static string 监听快捷键
    {
        get => WishConfig.HotkeyListen;
        set => Store(WishConfig.HotkeyListen, value, v => { WishConfig.HotkeyListen = v; Hotkeys.Load(); });
    }

    [ConfigTextInput("Ctrl+Alt+3")]
    public static string 清空快捷键
    {
        get => WishConfig.HotkeyClear;
        set => Store(WishConfig.HotkeyClear, value, v => { WishConfig.HotkeyClear = v; Hotkeys.Load(); });
    }

    [ConfigTextInput("Ctrl+Alt+4")]
    public static string 撤销快捷键
    {
        get => WishConfig.HotkeyUndo;
        set => Store(WishConfig.HotkeyUndo, value, v => { WishConfig.HotkeyUndo = v; Hotkeys.Load(); });
    }

    [ConfigTextInput("Ctrl+Alt+5")]
    public static string 清统计快捷键
    {
        get => WishConfig.HotkeyStats;
        set => Store(WishConfig.HotkeyStats, value, v => { WishConfig.HotkeyStats = v; Hotkeys.Load(); });
    }

    private static void Store<T>(T current, T next, Action<T> apply)
    {
        if (Equals(current, next)) return;
        apply(next);
        WishConfig.Save();
    }
}
