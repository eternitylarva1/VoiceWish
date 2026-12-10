using System;
using System.Collections.Generic;
using System.IO;

namespace VoiceWish.Wish;

/// <summary>触发词放在卡名的哪一边。</summary>
public enum TriggerPlacement
{
    后置 = 0,
    前置 = 1,
    前后都行 = 2
}

/// <summary>
///     采集后端。engine = Godot 引擎的麦克风流（默认，一直以来的行为）；
///     wasapi = 自己开 WASAPI 共享模式采默认录音设备（0.3.16 的额外选项，失败会回落 engine）。
/// </summary>
public enum CaptureMode
{
    engine = 0,
    wasapi = 1
}

/// <summary>
/// 极简配置：%APPDATA%\SlayTheSpire2\VoiceWish\config.ini，一行一个 key=value。
/// 面板上的按钮和模组配置面板改的也是这份值。
/// </summary>
internal static class WishConfig
{
    private const string FileName = "config.ini";

    /// <summary>战斗奖励之外的卡牌来源（事件、遗物、药水、Blitz 等）是否也兑现。</summary>
    public static bool AllowNonCombatRewards { get; internal set; }

    /// <summary>是否允许商店兑现（进店那一刻按货位规则塞一张）。</summary>
    public static bool AllowShop { get; internal set; }

    /// <summary>随机生成类效果（随机变形、从一堆牌里随机拿一张）是否也兑现。</summary>
    public static bool AllowRandomGeneration { get; internal set; }

    /// <summary>
    /// 是否允许许「基础牌」——打击、防御这类只在开局牌组里的牌。默认关：
    /// 它们不进任何奖励池和商店货架，许了也只会挂在愿望表里发不出去。
    /// </summary>
    public static bool AllowBasicCards { get; internal set; }

    /// <summary>
    /// 是否允许许「本局本来不会出现的牌」——别的角色的牌、不在当前卡池里的牌，
    /// 甚至是状态/诅咒。默认关：许了发不出去只会挂在愿望表里。
    /// 打开后许愿不再看卡池归属，念叨什么就能塞什么（基础牌仍然单独受 AllowBasicCards 管）。
    /// </summary>
    public static bool AllowForeignCards { get; internal set; }

    /// <summary>战斗里（含战斗奖励界面）是否允许念牌许愿。</summary>
    public static bool AllowCombatCards { get; internal set; } = true;

    /// <summary>宝箱房：开箱那件遗物能不能许愿。</summary>
    public static bool AllowTreasureRelic { get; internal set; } = true;

    /// <summary>精英战斗：打完掉的那件遗物能不能许愿。</summary>
    public static bool AllowEliteRelic { get; internal set; } = true;

    /// <summary>
    /// 事件里给的遗物能不能许愿。默认关：事件选项的文案与代价是写死的，
    /// 换来的是「拿到的不是选项上写的那件」，看着像出了假。
    /// </summary>
    public static bool AllowEventRelic { get; internal set; }

    /// <summary>「宝箱也能许愿」的提示是否已经弹过一次。</summary>
    public static bool TreasureHintShown { get; internal set; }

    /// <summary>趣味模式：卡名后面必须加个「爹」才生效（喊爹才给概率）。</summary>
    public static bool FunMode
    {
        get => RequireTrigger && TriggerWord == "爹" && TriggerPlacement == TriggerPlacement.后置;
        internal set => RequireTrigger = value;
    }

    /// <summary>是否必须念触发词才算数。</summary>
    public static bool RequireTrigger { get; internal set; }

    /// <summary>触发词本身（默认「爹」）。</summary>
    public static string TriggerWord { get; internal set; } = "爹";

    /// <summary>触发词放在卡名前面还是后面。</summary>
    public static TriggerPlacement TriggerPlacement { get; internal set; } = TriggerPlacement.后置;

    /// <summary>是否把麦克风的声音回放出来（默认关；开着会听到自己的声音）。</summary>
    public static bool MonitorMic { get; internal set; }

    /// <summary>
    /// 用哪支麦克风：存设备名，空字符串 = 跟随系统默认设备。
    /// 设置面板里的「选择麦克风」改这个；下一帧就切，不用重启游戏。
    /// </summary>
    public static string InputDevice { get; internal set; } = "";

    /// <summary>
    ///     是否实测采集率并自动校正重采样比（默认开）。
    ///     关掉就是旧算法：直接拿 AudioServer.GetMixRate() 当采集流的采样率。
    ///     设备原生率与引擎混音率一致时两者等价；不一致时旧算法会把音频按错误的快慢送进识别器
    ///     （Godot 的输入混音率永远等于输出混音率，见 godotengine/godot#116460）。
    ///     留这个开关，是为了真出问题时能退回旧行为对照。
    /// </summary>
    public static bool MicRateAuto { get; internal set; } = true;

    /// <summary>
    ///     采集后端：wasapi（默认，P/Invoke 直连 WASAPI；打不开自动回落 engine）或 engine（Godot 引擎麦克风流）。
    ///     改完要重启游戏才生效。
    /// </summary>
    public static CaptureMode CaptureBackend { get; internal set; } = CaptureMode.wasapi;

    /// <summary>
    ///     倍速搜索：启动后攒约 2 秒语音，拿识别器当尺子试 1/2/4/8/13 倍慢放，挑成词最多的那个。
    ///     默认开；关掉就只用实测采集率校正（旧行为）。
    /// </summary>
    public static bool AutoRateSearch { get; internal set; } = true;

    /// <summary>是否在屏幕左侧显示面板。</summary>
    public static bool ShowPanel { get; internal set; } = true;

    /// <summary>
    /// 语音许愿的开关（面板上的「开许愿/停许愿」按钮切这个，记到配置里）。
    /// 关掉之后麦克风还在跑，但不再识别——想安静一下时用。
    /// </summary>
    public static bool ListenEnabled { get; internal set; } = true;

    /// <summary>
    /// 麦克风测试：不爬塔也能用，面板上实时显示音量条和识别出来的字，
    /// 供人确认「麦克风到底有没有收到声音、说出来的是不是那几个字」。
    /// </summary>
    public static bool MicTest { get; internal set; }

    /// <summary>新手提示是否已经显示过（第一次进对局时提一句去调麦克风）。</summary>
    public static bool MicHintShown { get; internal set; }

    /// <summary>第一次许愿成功时提过的「前后缀可以改」是否已经显示过。</summary>
    public static bool TriggerHintShown { get; internal set; }

    /// <summary>
    /// 测试窗里是否顺带检验触发词。前后缀常常不是游戏里的词，识别偏差大，
    /// 所以测麦时可以单独关掉这项检验，只看「听到了什么」。
    /// </summary>
    public static bool ProbeCheckTrigger { get; internal set; } = true;

    /// <summary>
    /// 诊断录音：把送进识别器的音频存成 wav，出问题时有据可查。默认关——正常玩不需要，
    /// 开着会占盘（每段最多 180 秒，约 11 MB）。
    /// </summary>
    public static bool RecordAudio { get; internal set; }

    /// <summary>面板是否收起成一行（收起只留状态栏和展开按钮）。</summary>
    public static bool Collapsed { get; internal set; }

    /// <summary>面板左上角位置（拖动后记下来）。</summary>
    public static float PanelX { get; internal set; } = 12f;
    public static float PanelY { get; internal set; } = 96f;

    /// <summary>面板尺寸（拖右下角改，记下来）。高度 0 表示随内容自动。</summary>
    public static float PanelW { get; internal set; } = 244f;
    public static float PanelH { get; internal set; }

    /// <summary>字号缩放系数：跟着面板宽度走，144..244 之间线性变化。</summary>
    public static float FontScale => Math.Clamp(PanelW / 244f, 0.78f, 2.4f);

    /// <summary>快捷键（默认全部带 Ctrl+Alt，避免撞游戏自己的 F 键和数字键）。</summary>
    public static string HotkeyPanel { get; internal set; } = "Ctrl+Alt+1";
    public static string HotkeyListen { get; internal set; } = "Ctrl+Alt+2";
    public static string HotkeyClear { get; internal set; } = "Ctrl+Alt+3";
    public static string HotkeyUndo { get; internal set; } = "Ctrl+Alt+4";
    public static string HotkeyStats { get; internal set; } = "Ctrl+Alt+5";

    /// <summary>第一次喊这张牌时的成功概率（之后每多喊一次加一档）。</summary>
    public static double GrantChance { get; internal set; }

    /// <summary>每多喊一次，成功概率加多少。</summary>
    public static double SummonStep { get; internal set; }

    /// <summary>成功率封顶（喊再多次也不会超过它，留一点「就是不来」的余地）。</summary>
    public static double SummonCap { get; internal set; }

    /// <summary>同一张牌兑现一次之后，下次再喊的基础概率降多少（越喊越难）。</summary>
    public static double SuccessPenalty { get; internal set; }

    /// <summary>兑现衰减的下限：扣到这条线就不再往下掉（默认 0.3）。</summary>
    public static double SuccessFloor { get; internal set; }

    /// <summary>同时最多锁定几条愿望。</summary>
    public static int MaxWishes { get; internal set; }

    public static string Path => System.IO.Path.Combine(DataDir, FileName);

    private static string DataDir =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SlayTheSpire2", "VoiceWish");

    /// <summary>给诊断录音之类需要往数据目录里放东西的地方用。</summary>
    internal static string DataDirPath => DataDir;

    /// <summary>游戏的日志目录（godot.log、VoiceWish.log 都在这儿）。诊断录音也放这里，跟日志一起打包。</summary>
    internal static string LogDirPath =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SlayTheSpire2", "logs");

    public static void Load()
    {
        ApplyDefaults();

        try
        {
            Directory.CreateDirectory(DataDir);
            if (!File.Exists(Path))
            {
                File.WriteAllText(Path, DefaultText());
                Log.Info($"已生成默认配置：{Path}");
            }

            foreach (var raw in File.ReadAllLines(Path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();

                switch (key.ToLowerInvariant())
                {
                    case "allownoncombatrewards":
                        AllowNonCombatRewards = ParseBool(value, AllowNonCombatRewards);
                        break;
                    case "allowshop":
                        AllowShop = ParseBool(value, AllowShop);
                        break;
                    case "allowrandomgeneration":
                        AllowRandomGeneration = ParseBool(value, AllowRandomGeneration);
                        break;
                    case "allowbasiccards":
                        AllowBasicCards = ParseBool(value, AllowBasicCards);
                        break;
                    case "allowforeigncards":
                        AllowForeignCards = ParseBool(value, AllowForeignCards);
                        break;
                    case "allowcombatcards":
                        AllowCombatCards = ParseBool(value, AllowCombatCards);
                        break;
                    case "allowtreasurerelic":
                        AllowTreasureRelic = ParseBool(value, AllowTreasureRelic);
                        break;
                    case "alloweliterelic":
                        AllowEliteRelic = ParseBool(value, AllowEliteRelic);
                        break;
                    case "alloweventrelic":
                        AllowEventRelic = ParseBool(value, AllowEventRelic);
                        break;
                    case "treasurehintshown":
                        TreasureHintShown = ParseBool(value, TreasureHintShown);
                        break;
                    case "funmode":
                    case "requiretrigger":
                        RequireTrigger = ParseBool(value, RequireTrigger);
                        break;
                    case "triggerword":
                        if (value.Length > 0) TriggerWord = value;
                        break;
                    case "triggerplacement":
                        TriggerPlacement = ParsePlacement(value, TriggerPlacement);
                        break;
                    case "monitormic":
                        MonitorMic = ParseBool(value, MonitorMic);
                        break;
                    case "inputdevice":
                        InputDevice = value;
                        break;
                    case "micrateauto":
                        MicRateAuto = ParseBool(value, MicRateAuto);
                        break;
                    case "capturemode":
                        CaptureBackend = ParseCaptureMode(value, CaptureBackend);
                        break;
                    case "autoratesearch":
                        AutoRateSearch = ParseBool(value, AutoRateSearch);
                        break;
                    case "showpanel":
                        ShowPanel = ParseBool(value, ShowPanel);
                        break;
                    case "listenabled":
                    case "listening":
                        ListenEnabled = ParseBool(value, ListenEnabled);
                        break;
                    case "mictest":
                        MicTest = ParseBool(value, MicTest);
                        break;
                    case "michintshown":
                        MicHintShown = ParseBool(value, MicHintShown);
                        break;
                    case "triggerhintshown":
                        TriggerHintShown = ParseBool(value, TriggerHintShown);
                        break;
                    case "probechecktrigger":
                        ProbeCheckTrigger = ParseBool(value, ProbeCheckTrigger);
                        break;
                    case "recordaudio":
                        RecordAudio = ParseBool(value, RecordAudio);
                        break;
                    case "collapsed":
                        Collapsed = ParseBool(value, Collapsed);
                        break;
                    case "panelx":
                        if (float.TryParse(value, out var px)) PanelX = px;
                        break;
                    case "panely":
                        if (float.TryParse(value, out var py)) PanelY = py;
                        break;
                    case "panelw":
                        if (float.TryParse(value, out var pw)) PanelW = Math.Clamp(pw, 150f, 900f);
                        break;
                    case "panelh":
                        if (float.TryParse(value, out var ph)) PanelH = Math.Clamp(ph, 0f, 1200f);
                        break;
                    case "hotkeypanel":
                        if (value.Length > 0) HotkeyPanel = value;
                        break;
                    case "hotkeylisten":
                        if (value.Length > 0) HotkeyListen = value;
                        break;
                    case "hotkeyclear":
                        if (value.Length > 0) HotkeyClear = value;
                        break;
                    case "hotkeyundo":
                        if (value.Length > 0) HotkeyUndo = value;
                        break;
                    case "hotkeystats":
                        if (value.Length > 0) HotkeyStats = value;
                        break;
                    case "grantchance":
                        if (double.TryParse(value, out var chance)) GrantChance = Math.Clamp(chance, 0.0, 1.0);
                        break;
                    case "summonstep":
                        if (double.TryParse(value, out var step)) SummonStep = Math.Clamp(step, 0.0, 1.0);
                        break;
                    case "summoncap":
                        if (double.TryParse(value, out var cap)) SummonCap = Math.Clamp(cap, 0.0, 1.0);
                        break;
                    case "successpenalty":
                        if (double.TryParse(value, out var pen)) SuccessPenalty = Math.Clamp(pen, 0.0, 1.0);
                        break;
                    case "successfloor":
                        if (double.TryParse(value, out var floorVal)) SuccessFloor = Math.Clamp(floorVal, 0.0, 1.0);
                        break;
                    case "maxwishes":
                        if (int.TryParse(value, out var max)) MaxWishes = Math.Clamp(max, 1, 20);
                        break;
                }
            }

            Log.Info($"配置：战斗外来源={AllowNonCombatRewards} 商店={AllowShop} " +
                     $"随机生成={AllowRandomGeneration} 触发词={(RequireTrigger ? TriggerWord + "（" + TriggerPlacement + "）" : "关")} " +
                     $"回放麦克风={MonitorMic} 采集后端={CaptureBackend} 倍速搜索={AutoRateSearch} " +
                     $"显示面板={ShowPanel} 许愿开关={ListenEnabled} 收起={Collapsed} " +
                     $"面板={PanelW:0}x{PanelH:0}@{PanelX:0},{PanelY:0} 基础成功率={GrantChance:0.##} 上限={MaxWishes}");
        }
        catch (Exception ex)
        {
            Log.Error($"读取配置失败，使用默认值：{ex.Message}");
        }
    }

    private static void ApplyDefaults()
    {
        AllowNonCombatRewards = true;
        AllowShop = true;
        AllowRandomGeneration = true;
        AllowBasicCards = false;
        AllowForeignCards = false;
        AllowCombatCards = true;
        AllowTreasureRelic = true;
        AllowEliteRelic = true;
        AllowEventRelic = false;
        TreasureHintShown = false;
        RequireTrigger = true;
        TriggerHintShown = false;
        TriggerWord = "爹";
        TriggerPlacement = TriggerPlacement.后置;
        MonitorMic = false;
        InputDevice = "";
        MicRateAuto = true;
        CaptureBackend = CaptureMode.wasapi;
        AutoRateSearch = true;
        ShowPanel = true;
        ListenEnabled = true;
        MicTest = false;
        MicHintShown = false;
        ProbeCheckTrigger = true;
        RecordAudio = false;
        Collapsed = false;
        PanelX = 12f;
        PanelY = 96f;
        PanelW = 244f;
        PanelH = 0f;
        HotkeyPanel = "Ctrl+Alt+1";
        HotkeyListen = "Ctrl+Alt+2";
        HotkeyClear = "Ctrl+Alt+3";
        HotkeyUndo = "Ctrl+Alt+4";
        HotkeyStats = "Ctrl+Alt+5";
        GrantChance = 0.5;
        SummonStep = 0.15;
        SummonCap = 0.95;
        SuccessPenalty = 0.25;
        SuccessFloor = 0.3;
        MaxWishes = 5;
    }

    private static string DefaultText() =>
        "# 语音许愿配置（游戏内：左侧面板上的按钮，或模组配置面板 → 语音许愿）\n" +
        "# 战斗奖励之外的卡牌来源（事件/遗物/药水/Blitz）是否也兑现\n" +
        "allowNonCombatRewards=true\n" +
        "# 是否允许商店兑现：进店生成货架时，按该货位原本的类型/稀有度规则塞一张\n" +
        "allowShop=true\n" +
        "# 随机生成类效果（随机变形、从一堆牌里随机拿一张）是否也兑现\n" +
        "allowRandomGeneration=true\n" +
        "# 是否允许许基础牌（打击/防御这类只在本局初始牌组里的牌）；默认关，它们不进任何卡池\n" +
        "allowBasicCards=false\n" +
        "# 是否允许许「本局本来不会出现的牌」：别的角色的牌、不在当前卡池里的牌，甚至状态/诅咒；默认关\n" +
        "allowForeignCards=false\n" +
        "# 战斗里（含战斗奖励界面）是否允许念牌许愿\n" +
        "allowCombatCards=true\n" +
        "# 宝箱房：开箱那件遗物能不能许愿\n" +
        "allowTreasureRelic=true\n" +
        "# 精英战斗：打完掉的那件遗物能不能许愿\n" +
        "allowEliteRelic=true\n" +
        "# 事件里给的遗物能不能许愿（默认关：选项文案写死，换了会名不副实）\n" +
        "allowEventRelic=false\n" +
        "# 「宝箱也能许愿」的提示是否已经弹过一次\n" +
        "treasureHintShown=false\n" +
        "# 是否必须念触发词才算数（趣味模式；默认关，念牌名就行）\n" +
        "requireTrigger=true\n" +
        "# 触发词本身，例如「爹」→「打击爹」\n" +
        "triggerWord=爹\n" +
        "# 触发词位置：后置 / 前置 / 前后都行\n" +
        "triggerPlacement=后置\n" +
        "# 是否回放麦克风（默认关；开着会听到自己的声音，只在调试时用）\n" +
        "# 用哪支麦克风：留空 = 跟随系统默认；设备名可以从设置面板的「选择麦克风」里挑\n" +
        "inputDevice=\n" +
        "monitorMic=false\n" +
        "# 采样率：默认实测采集率并自动校正（Godot 的输入混音率等于输出混音率，见 godot#116460）\n" +
        "# 关掉 = 旧算法，照 AudioServer.get_mix_rate() 算\n" +
        "micRateAuto=true\n" +
        "# 采集后端：wasapi = 自己开 WASAPI 采默认录音设备（默认，0.3.18 起）；engine = 引擎麦克风流\n" +
        "# 改完重启游戏生效；wasapi 打不开（设备被独占/没有设备/COM 失败）时自动回落 engine，不影响开麦\n" +
        "captureMode=wasapi\n" +
        "# 倍速搜索：启动后攒约 2 秒语音，拿识别器试 1/2/4/8/13 倍慢放，取成词最多的那个\n" +
        "# 关掉就只用实测采集率校正（旧行为）\n" +
        "autoRateSearch=true\n" +
        "# 是否显示左侧面板\n" +
        "showPanel=true\n" +
        "# 语音许愿总开关（面板上「开许愿 / 停许愿」按钮切的就是它）\n" +
        "listenEnabled=true\n" +
        "# 麦克风测试：开着时主菜单也能看到音量条和识别出来的字（调麦克风用，平时关掉）\n" +
        "micTest=false\n" +
        "# 诊断录音：把送进识别器的音频存成 wav（%APPDATA%\\SlayTheSpire2\\VoiceWish\\rec\\），排障用，平时关\n" +
        "recordAudio=false\n" +
        "# 新手提示是否已经显示过（第一次进对局会提一句去调麦克风）\n" +
        "micHintShown=false\n" +
        "# 第一次许愿成功时提过的「前后缀可以改」是否已经显示过\n" +
        "triggerHintShown=false\n" +
        "# 测试窗里是否检验触发词（前后缀不是游戏词时可以关掉，只看听到了什么）\n" +
        "probeCheckTrigger=true\n" +
        "# 面板收起状态与位置、尺寸\n" +
        "collapsed=false\n" +
        "panelX=12\n" +
        "panelY=96\n" +
        "panelW=244\n" +
        "panelH=0\n" +
        "# 快捷键（面板上不显示，只在配置面板里能改）\n" +
        "hotkeyPanel=Ctrl+Alt+1\n" +
        "hotkeyListen=Ctrl+Alt+2\n" +
        "hotkeyClear=Ctrl+Alt+3\n" +
        "hotkeyUndo=Ctrl+Alt+4\n" +
        "hotkeyStats=Ctrl+Alt+5\n" +
        "# 第一次喊某张牌时的成功率（0~1）\n" +
        "grantChance=0.5\n" +
        "# 每多喊一次加多少成功率\n" +
        "summonStep=0.15\n" +
        "# 成功率上限（喊再多次也不会超过它）\n" +
        "summonCap=0.95\n" +
        "# 同一张牌兑现一次之后，下次再喊的基础成功率降多少（0 = 不衰减）\n" +
        "successPenalty=0.25\n" +
        "# 兑现衰减的下限：降到这里就不再降（0~1，默认 0.3）\n" +
        "successFloor=0.3\n" +
        "# 同时最多锁定几条愿望\n" +
        "maxWishes=5\n";

    private static bool ParseBool(string value, bool fallback)
    {
        return value.ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => fallback
        };
    }

    private static TriggerPlacement ParsePlacement(string value, TriggerPlacement fallback)
    {
        return value.Trim() switch
        {
            "前置" or "front" or "prefix" => TriggerPlacement.前置,
            "后置" or "back" or "suffix" => TriggerPlacement.后置,
            "前后都行" or "both" or "any" => TriggerPlacement.前后都行,
            _ => fallback
        };
    }

    private static CaptureMode ParseCaptureMode(string value, CaptureMode fallback)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "wasapi" or "1" or "true" or "on" or "yes" => CaptureMode.wasapi,
            "engine" or "godot" or "0" or "false" or "off" or "no" => CaptureMode.engine,
            _ => fallback
        };
    }

    /// <summary>把当前值写回 config.ini（面板按钮/配置面板每次改动后调用）。</summary>
    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(Path,
                "# 语音许愿配置（游戏内：左侧面板上的按钮，或模组配置面板 → 语音许愿）\n" +
                "# 战斗奖励之外的卡牌来源（事件/遗物/药水/Blitz）是否也兑现\n" +
                $"allowNonCombatRewards={Bool(AllowNonCombatRewards)}\n" +
                "# 是否允许商店兑现：进店生成货架时，按该货位原本的类型/稀有度规则塞一张\n" +
                $"allowShop={Bool(AllowShop)}\n" +
                "# 随机生成类效果（随机变形、从一堆牌里随机拿一张）是否也兑现\n" +
                $"allowRandomGeneration={Bool(AllowRandomGeneration)}\n" +
                "# 是否允许许基础牌（打击/防御这类只在本局初始牌组里的牌）；默认关，它们不进任何卡池\n" +
                $"allowBasicCards={Bool(AllowBasicCards)}\n" +
                "# 是否允许许「本局本来不会出现的牌」：别的角色的牌、不在当前卡池里的牌，甚至状态/诅咒；默认关\n" +
                $"allowForeignCards={Bool(AllowForeignCards)}\n" +
                "# 战斗里（含战斗奖励界面）是否允许念牌许愿\n" +
                $"allowCombatCards={Bool(AllowCombatCards)}\n" +
                "# 宝箱房：开箱那件遗物能不能许愿\n" +
                $"allowTreasureRelic={Bool(AllowTreasureRelic)}\n" +
                "# 精英战斗：打完掉的那件遗物能不能许愿\n" +
                $"allowEliteRelic={Bool(AllowEliteRelic)}\n" +
                "# 事件里给的遗物能不能许愿\n" +
                $"allowEventRelic={Bool(AllowEventRelic)}\n" +
                $"treasureHintShown={Bool(TreasureHintShown)}\n" +
                "# 是否必须念触发词才算数（趣味模式）\n" +
                $"requireTrigger={Bool(RequireTrigger)}\n" +
                "# 触发词本身，例如「爹」→「打击爹」\n" +
                $"triggerWord={TriggerWord}\n" +
                "# 触发词位置：后置 / 前置 / 前后都行\n" +
                $"triggerPlacement={TriggerPlacement}\n" +
                "# 是否回放麦克风（默认关；开着会听到自己的声音，只在调试时用）\n" +
                "# 用哪支麦克风：留空 = 跟随系统默认\n" +
                $"inputDevice={InputDevice}\n" +
                $"monitorMic={Bool(MonitorMic)}\n" +
                "# 采样率：micRateAuto=true 时实测采集率并自动校正；关掉则照 AudioServer.get_mix_rate() 算（旧算法）\n" +
                $"micRateAuto={Bool(MicRateAuto)}\n" +
                "# 采集后端：wasapi（默认，失败自动回落 engine）/ engine，改完重启生效\n" +
                $"captureMode={CaptureBackend}\n" +
                "# 倍速搜索：启动时用识别器挑 1/2/4/8/13 倍慢放里最合适的那档\n" +
                $"autoRateSearch={Bool(AutoRateSearch)}\n" +
                "# 是否显示左侧面板\n" +
                $"showPanel={Bool(ShowPanel)}\n" +
                "# 语音许愿总开关（面板上「开许愿 / 停许愿」按钮切的就是它）\n" +
                $"listenEnabled={Bool(ListenEnabled)}\n" +
                "# 麦克风测试（主菜单也能看到音量条与识别结果）\n" +
                $"micTest={Bool(MicTest)}\n" +
                $"recordAudio={Bool(RecordAudio)}\n" +
                $"micHintShown={Bool(MicHintShown)}\n" +
                $"triggerHintShown={Bool(TriggerHintShown)}\n" +
                $"probeCheckTrigger={Bool(ProbeCheckTrigger)}\n" +
                "# 面板收起状态与位置、尺寸\n" +
                $"collapsed={Bool(Collapsed)}\n" +
                $"panelX={PanelX:0.##}\n" +
                $"panelY={PanelY:0.##}\n" +
                $"panelW={PanelW:0.##}\n" +
                $"panelH={PanelH:0.##}\n" +
                "# 快捷键（面板上不显示，只在配置面板里能改）\n" +
                $"hotkeyPanel={HotkeyPanel}\n" +
                $"hotkeyListen={HotkeyListen}\n" +
                $"hotkeyClear={HotkeyClear}\n" +
                $"hotkeyUndo={HotkeyUndo}\n" +
                $"hotkeyStats={HotkeyStats}\n" +
                "# 第一次喊某张牌时的成功率（0~1）\n" +
                $"grantChance={GrantChance:0.##}\n" +
                "# 每多喊一次加多少成功率\n" +
                $"summonStep={SummonStep:0.##}\n" +
                "# 成功率上限（喊再多次也不会超过它）\n" +
                $"summonCap={SummonCap:0.##}\n" +
                "# 同一张牌兑现一次之后，下次再喊的基础成功率降多少（0 = 不衰减）\n" +
                $"successPenalty={SuccessPenalty:0.##}\n" +
                "# 兑现衰减的下限：降到这里就不再降（0~1）\n" +
                $"successFloor={SuccessFloor:0.##}\n" +
                "# 同时最多锁定几条愿望\n" +
                $"maxWishes={MaxWishes}\n");
            Log.Info($"配置已保存：{Path}");
        }
        catch (Exception ex)
        {
            Log.Error($"保存配置失败：{ex.Message}");
        }
    }

    /// <summary>恢复默认值并保存。</summary>
    public static void ResetToDefaults()
    {
        ApplyDefaults();
        Save();
    }

    private static string Bool(bool value) => value ? "true" : "false";

    public static IEnumerable<string> Describe()
    {
        return new[]
        {
            $"战斗外来源：{(AllowNonCombatRewards ? "开" : "关")}",
            $"商店：{(AllowShop ? "开" : "关")}",
            $"随机生成：{(AllowRandomGeneration ? "开" : "关")}",
            $"基础牌：{(AllowBasicCards ? "开" : "关")}",
            $"本局没有的牌：{(AllowForeignCards ? "开" : "关")}",
            $"战斗念牌：{(AllowCombatCards ? "开" : "关")}",
            $"宝箱遗物：{(AllowTreasureRelic ? "开" : "关")}",
            $"精英遗物：{(AllowEliteRelic ? "开" : "关")}",
            $"事件遗物：{(AllowEventRelic ? "开" : "关")}",
            $"触发词：{(RequireTrigger ? TriggerWord + "（" + TriggerPlacement + "）" : "关")}",
            $"麦克风：{(InputDevice.Length == 0 ? "系统默认" : InputDevice)}",
            $"采集后端：{CaptureBackend}（倍速搜索：{(AutoRateSearch ? "开" : "关")}）",
            $"回放麦克风：{(MonitorMic ? "开" : "关")}",
            $"显示面板：{(ShowPanel ? "开" : "关")}",
            $"许愿开关：{(ListenEnabled ? "开" : "关")}",
            $"麦克风测试：{(MicTest ? "开" : "关")}（窗内检验触发词：{(ProbeCheckTrigger ? "开" : "关")}）",
            $"面板：{PanelW:0}x{PanelH:0} @ {PanelX:0},{PanelY:0}（字号 x{FontScale:0.00}）",
            $"概率：基础 {GrantChance:0.##} 步进 {SummonStep:0.##} 上限 {SummonCap:0.##} 衰减 {SuccessPenalty:0.##} 下限 {SuccessFloor:0.##}",
            $"上限：{MaxWishes}"
        };
    }
}
