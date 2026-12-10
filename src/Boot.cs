using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Models;
using VoiceWish.Ui;
using VoiceWish.Voice;
using VoiceWish.Wish;

namespace VoiceWish;

/// <summary>运行期节点：持有麦克风、识别器、HUD，并在每帧驱动它们。</summary>
public partial class Boot : Node
{
    private const float PeakDecay = 0.9f;

    /// <summary>
    ///     安静多久就主动把这句话结掉。按「最后一次听见字/听见声音」算，
    ///     所以不会在还在说话的时候插刀。
    /// </summary>
    private const int SilenceFinalMs = 650;

    /// <summary>一句话最多挂多久（秒）。超过就强制结句，避免识别状态越拖越长、越玩越迟钝。</summary>
    private const double MaxUtteranceSeconds = 8.0;

    /// <summary>每说满几句就把识别器整个重建一次（几毫秒的代价，换掉内部可能积的东西）。</summary>
    private const int RebuildEveryFinals = 15;

    private int _finalsSinceRebuild;

    private static Boot? _instance;

    private readonly short[] _pcmBuffer = new short[8192];
    private float[] _monoBuffer = Array.Empty<float>();

    private MicCapture? _mic;

    /// <summary>WASAPI 后端（只有 captureMode=wasapi 且打开成功时才非空）。</summary>
    private WasapiCapture? _wasapi;
    private LinearPcm16Resampler? _wasapiResampler;
    private float[] _wasapiMono = Array.Empty<float>();

    /// <summary>诊断录音（只在配置打开时才建）。</summary>
    private Voice.AudioDump? _dump;

    // 逐句音频统计：用来在不录音的情况下也能判断「送进去的是不是变速/噪声」。
    // 关键的一组数是「实时秒数 vs 音频秒数」——两者相等才说明送进识别器的是原速。
    private ulong _uttStartMs;
    private long _uttSamples;
    private double _uttSq;
    private double _uttDiffSq;
    private int _uttZc;
    private float _uttPrev;
    private VoskAsr? _asr;
    private Hud? _hud;
    private HashSet<string>? _vocab;
    private IReadOnlyList<CardModel> _cards = Array.Empty<CardModel>();
    private IReadOnlyList<RelicModel> _relics = Array.Empty<RelicModel>();

    private bool _grammarApplied;

    /// <summary>当前语法是按哪个场景建的（只有卡牌 / 只有遗物 / 两样都有）。</summary>
    private WishService.WishScene? _grammarScene;

    private volatile bool _modelLoading;
    private string? _fatal;
    private float _peak;
    /// <summary>底噪估计（跟着麦克风增益漂），说话阈值按它的倍数算，不写死 0.02。</summary>
    private float _noiseFloor = 0.004f;
    /// <summary>最后一次「听到声音」的时刻（毫秒），用来量「说完到成句」的延迟。</summary>
    private double _lastLoudMs;
    /// <summary>最后一次「听见一个字」（识别半截结果变化）的时刻，结句闸看它和 <see cref="_lastLoudMs"/> 的较大值。</summary>
    private double _lastSpeechMs;
    private long _lastPartialSeq;
    private double _lastDiagMs;
    private double _keyPanelAt, _keyListenAt, _keyClearAt, _keyUndoAt, _keyStatsAt;
    private bool _menuCleared = true;
    private bool _onboardingLogged;
    private bool _windowOpen;
    private double _suppressUntil;

    public static void Attach()
    {
        if (_instance != null) return;
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null)
        {
            Log.Error("无法获取 SceneTree");
            return;
        }
        var boot = new Boot { Name = "VoiceWishBoot" };
        tree.Root.AddChild(boot);
        _instance = boot;
        Log.Info($"Boot 已挂载到场景树 inside={boot.IsInsideTree()} ready={boot.IsNodeReady()}");

        // 这个模组是在运行时加载的程序集，Godot 不会派发 _Ready/_Process，
        // 所以生命周期全部手动驱动：初始化直接调用，逐帧走 SceneTree.ProcessFrame 信号。
        boot.Initialize();
        tree.ProcessFrame += boot.Tick;
    }

    public void Initialize()
    {
        Log.Info("Boot.Initialize 开始");
        try
        {
            _hud = new Hud();
            GetTree().Root.AddChild(_hud);
            _hud.SetState("语音许愿：启动中…");
            _hud.OnOpenPicker = OpenMicPicker;
            _hud.OnDismissOnboarding = MarkMicHintSeen;
            Log.Info("HUD 已创建");

            WishService.WishGranted += OnWishGranted;
            WishService.WishDenied += OnWishDenied;

            // 采集后端：默认 engine（Godot 麦克风流）；wasapi 是 0.3.16 加的额外选项，
            // 打不开（设备被独占 / 没权限 / COM 失败 / 没有设备）就记一行 WARN 并回落 engine。
            WasapiCapture.StartResult? wasapiResult = null;
            if (WishConfig.CaptureBackend == CaptureMode.wasapi)
            {
                try
                {
                    wasapiResult = OpenWasapi();
                }
                catch (Exception ex)
                {
                    var hr = ex.HResult == 0 ? unchecked((int)0x80004005) : ex.HResult;
                    wasapiResult = WasapiCapture.StartResult.Fail(hr, ex.Message);
                    Log.Warn("WASAPI 打开异常：" + ex.Message);
                }
            }

            var plan = CapturePlan.Choose(WishConfig.CaptureBackend, wasapiResult);
            if (plan.UseWasapi)
            {
                Log.Info("采集后端：" + plan.Summary);
            }
            else if (WishConfig.CaptureBackend == CaptureMode.wasapi)
            {
                Log.Warn(plan.Failure);
            }

            if (!plan.UseWasapi)
            {
                var input = MicCapture.InputEnabled;
                Log.Info($"音频输入开关：{input}");
                if (!input)
                {
                    // 引擎在模组之前就读完了 override.cfg，所以这一次救不回来 —— 但可以替玩家写好，让他重启一次。
                    var ok = OverrideCfg.TryEnableInput(out var how);
                    Log.Warn($"音频输入没开：{how}");
                    _fatal = ok
                        ? "第一次用：已经帮你在游戏根目录的 override.cfg 里打开音频输入\n重启一次游戏就能用（之后不会再提示）"
                        : $"音频输入未启用：{how}\n请手动在游戏根目录 override.cfg 写 [audio] driver/enable_input=true 后重启";
                    _hud.SetState(_fatal);
                    Log.Error(_fatal);
                    try { Say.ShowColored(_fatal, 14f, Say.Gold); } catch { /* 主菜单上弹个大的，别让人只在日志里找 */ }
                    return;
                }

                _mic = new MicCapture(this);
                Log.Info("MicCapture 已构造");
                if (!_mic.TryStart(out var error))
                {
                    _fatal = "麦克风初始化失败：" + error;
                    _hud.SetState(_fatal);
                    Log.Error(_fatal);
                    return;
                }
                Log.Info("麦克风已启动");
                Log.Info($"采集后端：engine（设备 {MicCapture.CurrentDevice}）");
            }

            StartModelLoad();
        }
        catch (Exception ex)
        {
            Log.Error("Boot.Initialize 异常：" + ex);
            try { _hud?.SetState("启动失败：" + ex.GetType().Name + "（详见日志）"); } catch { }
        }
    }

    private void StartModelLoad()
    {
        _modelLoading = true;
        _hud?.SetState("正在加载语音模型…");

        var thread = new Thread(() =>
        {
            try
            {
                var modelPath = FindModelPath();
                if (modelPath == null)
                {
                    _fatal = "未找到 Vosk 模型：mods/VoiceWish/models/vosk-model-small-cn-0.22";
                    Log.Error(_fatal);
                    return;
                }

                _vocab = VoskAsr.LoadVocabulary(modelPath, out var fromModel);
                var asr = new VoskAsr();
                asr.Load(modelPath, null);
                _asr = asr;
                // 拼音表（同音拟合）先读进内存，别等到第一次念牌时才现读——那一下要卡掉一秒。
                Pinyin.Preload();
                Log.Info("语音服务就绪");
            }
            catch (Exception ex)
            {
                _fatal = "语音模型加载失败：" + ex.Message;
                Log.Error($"{_fatal}\n{ex}");
            }
            finally
            {
                _modelLoading = false;
            }
        })
        {
            IsBackground = true,
            Name = "VoiceWishModel"
        };
        thread.Start();
    }

    private static string? FindModelPath()
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(ModEntry.ModDirectory, "models", "vosk-model-small-cn-0.22"),
                     Path.Combine(AppContext.BaseDirectory, "models", "vosk-model-small-cn-0.22")
                 })
        {
            // 路径里带中文的话 libvosk 打不开（它按 ANSI 开文件），先搬到 %TEMP% 的英文副本。
            if (Directory.Exists(candidate)) return ModelPathGuard.EnsureAscii(candidate);
        }
        return null;
    }

    /// <summary>
    ///     打开 WASAPI 后端。成功时顺手建好 16k 重采样器并记住实例；
    ///     失败时把带 HRESULT 的结果原样交给上层（上层决定回落 engine 并写 WARN）。
    /// </summary>
    private WasapiCapture.StartResult OpenWasapi()
    {
        var capture = new WasapiCapture();
        var result = capture.Start();
        if (!result.Ok)
        {
            capture.Dispose();
            return result;
        }

        _wasapi = capture;
        _wasapiResampler = new LinearPcm16Resampler(Math.Max(4000, result.SampleRate), 16000);
        return result;
    }

    public void Tick()
    {
        HandleKeys();
        TickHud();
        TickOnboarding();
        RewardScreenPatch.Tick();
        RoomScopeWatcher.EnsureAttached();
        Ui.MicProbe.Tick(WishConfig.MicTest);

        if (_fatal != null || _modelLoading) return;

        // 只有真正在爬塔里（已经进了某个房间）才收音频、跑识别。
        // 主菜单 / 选角色 / 选先古这些界面完全不工作，也不弹回响条。
        if (!RunGate.Active)
        {
            _peak = 0f;
            // 一离开对局就清干净：回到主菜单时左侧不留上一局的愿望和统计。
            if (!_menuCleared)
            {
                WishService.ClearAll();
                WishStats.Reset();
                _menuCleared = true;
                Log.Info("离开对局，愿望与念牌统计已清空");
            }

            // 麦克风测试是个例外：不爬塔也要能让玩家看音量条、看识别出来的字。
            if (WishConfig.MicTest)
            {
                TickCapture();
                TickProbeOnly();
            }
            return;
        }
        _menuCleared = false;

        // 词库跟着房间走：战斗/奖励只有卡名，宝箱只有遗物名，商店与精英战斗两样都有。
        // 只在该变的时候重建（重建识别器有几百毫秒代价，不能每帧做）。
        if (_asr?.Ready == true)
        {
            var scene = WishService.Scene;
            if (!_grammarApplied || _grammarScene != scene) TryApplyGrammar(scene);
        }

        // 第一次进宝箱房提一句：这里也能许愿。
        if (WishService.InTreasure && WishConfig.AllowTreasureRelic && !WishConfig.TreasureHintShown)
        {
            WishConfig.TreasureHintShown = true;
            WishConfig.Save();
            Ui.Say.ShowColored("宝箱也能许愿：念「遗物名 + 触发词」，开箱那件就换成你要的", 3.6f, Ui.Say.Gold);
        }

        // 许愿时段：进对局之后一直开着，战斗里、奖励界面、事件、商店都能念；
        // 只有面板上的「停许愿 / 配置里的开启语音许愿」会关掉它。
        var open = ListenWindow.Open;
        if (open != _windowOpen)
        {
            _windowOpen = open;
            FlushStaleAudio();
            Log.Info(open ? "许愿开启" : "许愿暂停");
        }
        if (!open)
        {
            _peak = 0f;
            if (WishConfig.MicTest)
            {
                TickCapture();
                TickProbeOnly();
            }
            return;
        }

        TickCapture();
        TickRecognition();
    }

    private void TryApplyGrammar(WishService.WishScene scene)
    {
        try
        {
            if (!CardIndex.TryBuild(out var cards)) return;
            _cards = cards;
            if (RelicIndex.TryBuild(out var relics)) _relics = relics;

            // 遗物名不再常驻：只在该房间真会给遗物时才进词库（见下面的 scene 分支）。

            if (_vocab == null || _vocab.Count == 0)
            {
                // 模型没带 words.txt 时退化成自由识别 + 模糊匹配
                _asr?.SetGrammar(null);
                _grammarApplied = true;
                _grammarScene = scene;
                Log.Info("模型无词表，使用自由识别模式");
                return;
            }

            bool Known(string word) => _vocab.Contains(word);
            var extras = new List<string> { "许愿", "清空", "取消", "撤销" };
            if (WishConfig.RequireTrigger && !string.IsNullOrWhiteSpace(WishConfig.TriggerWord))
            {
                // 触发词也要进语法，否则语法模式下这个词会被 Vosk 直接丢掉。
                extras.Add(WishConfig.TriggerWord.Trim());
                if (WishConfig.TriggerWord.Trim() == "爹")
                {
                    // 「爹」被听歪的各种结果（跌/叠/典/垫/家…）一并放进语法，
                    // 否则语法模式下这些词会被 Vosk 直接丢掉，只能硬吐成别的词。
                    foreach (var variant in WishService.DadHomophones) extras.Add(variant);
                }
            }

            // 词库按场景拼：只有卡牌 / 只有遗物 / 两样都有。
            // 卡牌场景里塞遗物名只会让 Vosk 把话听走样，反过来也一样。
            var names = scene switch
            {
                WishService.WishScene.Cards => cards.Select(CardIndex.NameOf),
                WishService.WishScene.Relics => _relics.Select(RelicIndex.NameOf),
                _ => cards.Select(CardIndex.NameOf).Concat(_relics.Select(RelicIndex.NameOf))
            };
            var grammar = CardIndex.BuildGrammarFromNames(names, Known, extras);
            _asr?.SetGrammar(grammar);
            _grammarApplied = true;
            _grammarScene = scene;
            Log.Info($"识别词库已按场景切换：{scene}");
        }
        catch (Exception ex)
        {
            Log.Warn($"生成词表失败：{ex.Message}");
        }
    }

    private void HandleKeys()
    {
        var now = Time.GetTicksMsec() / 1000.0;

        // 快捷键全部是 Ctrl+Alt+数字 这类组合，不占用游戏自己的 F 键/字母键。
        // 用「按住 + 冷却」代替严格的按下沿：偶尔一帧被加载/结算卡掉也不会漏按。
        if (Hotkeys.Stats.IsDown() && now - _keyStatsAt > 0.4)
        {
            _keyStatsAt = now;
            WishStats.Reset();
            Log.Info($"念牌统计已清零（{Hotkeys.Stats}）");
            Say.Show("念牌统计已清零", 1.2f);
        }

        if (Hotkeys.Panel.IsDown() && now - _keyPanelAt > 0.4)
        {
            _keyPanelAt = now;
            _hud?.ToggleCollapsed();
            Say.Show(_hud?.Collapsed == true ? "面板已收起" : "面板已展开", 1.0f);
        }

        if (Hotkeys.Listen.IsDown() && now - _keyListenAt > 0.4)
        {
            _keyListenAt = now;
            _hud?.ToggleListen();
        }

        if (Hotkeys.Clear.IsDown() && now - _keyClearAt > 0.4)
        {
            _keyClearAt = now;
            var had = WishService.Clear();
            _suppressUntil = now + 0.8;
            Log.Info(had ? $"愿望已清空（{Hotkeys.Clear}）" : $"{Hotkeys.Clear}：本来就没有愿望可清");
            Say.Show(had ? "愿望已清空" : "本来就没有愿望", 1.2f);
        }

        if (Hotkeys.Undo.IsDown() && now - _keyUndoAt > 0.4)
        {
            _keyUndoAt = now;
            var ok = WishService.RemoveLast();
            Log.Info(ok ? "已移除最后一个愿望" : "没有可撤销的愿望");
            Say.Show(ok ? "已撤销最后一个愿望" : "没有可撤销的愿望", 1.2f);
        }
    }

    private bool _audioSeen;
    private double _micStartedAt = -1;

    // 采集率实测：累计若干秒里到底收到多少帧，用来校正重采样比（见 MicCapture.Calibrate）。
    private double _rateStartedAt = -1;
    private long _rateFrames;
    private long _rateDropped;
    private bool _rateLogged;
    private bool _verdictLogged;
    private bool _backlogWarned;

    // 采样率设置上一次生效时的样子，用来发现「用户刚在测试窗里改了开关」。
    private bool _cfgRateAuto = true;

    // 倍速搜索（拿识别器当尺子）：启动后攒约 2 秒语音，试 1/2/4/8/13 倍慢放，挑成词最多的。
    private readonly List<float> _searchBuffer = new();
    private double _searchStartedAt = -1;
    private int _searchState; // 0 未开始 / 1 收集中 / 2 解码中 / 3 结束
    private int _searchCap = 16000;
    private int _searchMeasuredFps;
    private volatile bool _searchDone;
    private volatile int _searchFactor = 1;
    private string _searchSummary = "";
    private bool _ratePinnedBySearch;

    /// <summary>引擎混音率已经钉过一次（同一个会话里别反复写 override.cfg）。</summary>
    private bool _mixRatePinned;

    /// <summary>
    ///     设置里的采样率算法：自动（实测校正）/ 旧版（直接照 get_mix_rate 算）。
    ///     切了立刻重设重采样器，不用重启。
    /// </summary>
    private void SyncRateConfig(MicCapture mic)
    {
        if (mic.Resampler == null) return;
        var auto = WishConfig.MicRateAuto;
        if (auto == _cfgRateAuto) return;
        _cfgRateAuto = auto;

        if (!auto)
        {
            // 旧算法：照引擎的输出混音率算（就是 0.3.4 之前的行为，留作对照）。
            var mix = MicCapture.OutputMixRate;
            mic.SetSourceRate(mix);
            FlushStaleAudio();
            Log.Info($"采集率：旧算法，照引擎混音率 {mix} Hz（自动校正已关）");
            return;
        }

        // 切回自动：先把比例退回引擎报的输入率，等下一次测量自己纠。
        mic.SetSourceRate(MicCapture.InputMixRate);
        FlushStaleAudio();
        _rateStartedAt = -1;
        Log.Info("采集率：自动校正已开，等两秒实测量比例");
    }

    /// <summary>
    ///     每秒数一次「实际收到多少帧」。
    ///     引擎报的混音率不可信：有一台机器标称 48000，实际按 4 倍速出帧，
    ///     重采样比照着 48000 算，送进 Vosk 的就是 4 倍速语音 —— 回放能听见，识别一个字都不出。
    /// </summary>
    private void MaybeCalibrateRate(MicCapture mic)
    {
        // 无头模式（TestTheSpire）用的是哑音频驱动：帧按假速度来，量出来的东西没意义，
        // 照着它校正反而会把真机的比例改坏。这里直接不参与。
        if (DisplayServer.GetName() == "headless" || AudioServer.GetDriverName() == "Dummy") return;

        // 关掉自动校正：不该再自动改比例。
        if (!WishConfig.MicRateAuto) return;

        var now = Time.GetTicksMsec() / 1000.0;
        if (_rateStartedAt < 0)
        {
            _rateStartedAt = now;
            _rateFrames = 0;
            _rateDropped = 0;
            return;
        }

        var elapsed = now - _rateStartedAt;
        if (elapsed < 2.0) return;

        // 用「累计帧数 / 累计秒数」而不是每秒一窗口：中途卡一下（读盘、切后台）不会把这一秒算成低速，
        // 也就不会把重采样器改来改去。窗口满 2 秒量一次，量完清零重新累计。
        // 分母里要算上被积压保护丢掉的那些帧：它们是真实来过的，只是我们扔了。
        var total = _rateFrames + _rateDropped;
        var rate = total / elapsed;
        if (total <= 0) { _rateStartedAt = -1; return; }

        // 积压保护丢掉的帧也算「来过」，但它只是我们按 mixRate 估的排空量：
        // 一旦丢弃占比过半，量到的其实是「排空速度」而不是「设备出帧速度」，
        // 拿它校正会把重采样比带偏（见过量出 129000、644692 这种怪值）。
        var droppedShare = total > 0 ? (double)_rateDropped / total : 0.0;
        if (droppedShare > 0.5)
        {
            if (!_rateLogged)
            {
                _rateLogged = true;
                Log.Warn($"实测采集率 {rate:0} 帧/秒不可信：其中 {droppedShare * 100:0}% 是积压丢弃量（按 mixRate 估的），本次不校正");
            }
            _rateFrames = 0;
            _rateDropped = 0;
            _rateStartedAt = now;
            return;
        }

        if (rate >= 6000 && rate <= 768000)
        {
            // 引擎自报的混音率和实际出帧速度差两倍以上时，顺手把引擎混音率钉住（下次启动生效）。
            MaybePinMixRate(rate);

            var note = mic.Calibrate(rate);
            if (note != null)
            {
                Log.Warn(note);
                _dump?.Note($"采集率校正 → {rate:0} 帧/秒（{note}）");
                FlushStaleAudio();
                _rateLogged = false;
            }
            else if (!_rateLogged)
            {
                _rateLogged = true;
                Log.Info($"实测采集率：{rate:0} 帧/秒（引擎报输入率 {MicCapture.InputMixRate}；" +
                         $"Vosk 看到的是 {rate / 16000.0:0.##} 倍速）");
            }
        }

        // 一条自检结论：把「量到什么」和「由此能排除什么」写在同一行，
        // 免得事后再从三行日志里拼。只在第一次量完后写一次。
        if (!_verdictLogged)
        {
            _verdictLogged = true;
            var claimed = MicCapture.InputMixRate;
            var ratio = claimed > 0 ? rate / claimed : 0;
            var verdict = droppedShare > 0.5
                ? "测量被积压丢弃污染，本次不校正（设备可能没问题，先看下一窗口）"
                : ratio > 1.5
                    ? $"设备出帧是标称的 {ratio:0.#} 倍：若紧随其后出现「检测到帧重复」就是复读（可抽帧）；"
                      + "没有该行则是内容本身跑得快（引擎输入路径问题，抽帧无效）"
                    : "采集率与标称一致，采样率不是根因（应查模型、音量、静音判定）";
            Log.Info($"采集链路自检：设备={MicCapture.CurrentDevice}；引擎输入率={claimed}；" +
                     $"实测={rate:0} 帧/秒；丢帧占比={droppedShare * 100:0}%；" +
                     $"校正后源率={mic.Resampler.SourceRate}；抽帧={mic.SourceDecimation}:1；结论={verdict}");
        }

        _rateFrames = 0;
        _rateDropped = 0;
        _rateStartedAt = now;
    }

    /// <summary>
    ///     实测帧率是引擎自报输入率的两倍以上时，把音频混音率钉进 override.cfg。
    ///     这样下次启动引擎自己就按对的率出帧，不用每次都靠重采样补救。
    ///     同一个会话只写一次；写不进去只记 WARN，不动别的段落。
    /// </summary>
    private void MaybePinMixRate(double measuredFps)
    {
        if (_mixRatePinned) return;

        var engineRate = MicCapture.InputMixRate;
        if (OverrideCfg.ChooseMixRate(measuredFps, engineRate) is not { } target) return;

        _mixRatePinned = true;
        if (OverrideCfg.TrySetMixRate(target, out var how))
            Log.Info($"已把引擎混音率钉到 {target}（原 {engineRate}），重启一次生效 —— {how}");
        else
            Log.Warn($"想把引擎混音率钉到 {target}（原 {engineRate}）但没写成：{how}");
    }

    /// <summary>
    ///     WASAPI 后端的每帧采集：取走已下混的单声道 → 音量/静音判定 → 重采样到 16k → 喂识别队列。
    ///     这里不做帧重复判定与采集率校正：WASAPI 报的率就是设备原生率，本来就没有那类问题。
    /// </summary>
    private void TickCaptureWasapi()
    {
        var capture = _wasapi;
        var resampler = _wasapiResampler;
        if (capture == null || resampler == null) return;

        // 设备被拔掉/被别的程序抢走：降级回引擎采集并提示（已知限制：不热插拔重连）。
        if (capture.Failed)
        {
            DegradeToEngine(capture.LastError);
            return;
        }

        if (_wasapiMono.Length < 8192) _wasapiMono = new float[8192];
        var count = capture.Read(_wasapiMono);
        if (count <= 0)
        {
            WarnIfNoAudio();
            return;
        }

        if (!_audioSeen)
        {
            _audioSeen = true;
            Log.Info($"已收到麦克风音频帧（WASAPI 首帧 {count}）");
        }

        var peak = 0f;
        for (var i = 0; i < count; i++)
        {
            var abs = MathF.Abs(_wasapiMono[i]);
            if (abs > peak) peak = abs;
        }
        _peak = MathF.Max(peak, _peak * PeakDecay);

        if (peak < _noiseFloor * 1.7f) _noiseFloor = _noiseFloor * 0.995f + peak * 0.005f;
        var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
        if (peak > loudAt)
        {
            var heardAt = Time.GetTicksMsec();
            _lastLoudMs = heardAt;
            _lastSpeechMs = heardAt;
        }

        var span = new ReadOnlySpan<float>(_wasapiMono, 0, count);
        resampler.AddSamples(span);
        EnsureDump(resampler.SourceRate)?.AppendSource(span);
        while (true)
        {
            var n = resampler.ReadSamples(_pcmBuffer);
            if (n <= 0) break;

            _asr?.Enqueue(_pcmBuffer, n);
            _dump?.AppendPcm(_pcmBuffer, n);
            AccumulateUtterance(_pcmBuffer, n);
        }

        MaybeFinalizeOnSilence();

        if (WishConfig.MicTest) Ui.MicProbe.SetPeak(_peak);
        DiagnoseAudio(capture.Available);
    }

    /// <summary>
    ///     WASAPI 运行中断（设备拔出、端点失效）→ 当场回落到引擎采集。
    ///     引擎这边开不起来就只是停下来 + 日志，不会崩游戏；热插拔重连没做，写进日志当已知限制。
    /// </summary>
    private void DegradeToEngine(string why)
    {
        if (_wasapi == null) return;

        Log.Warn($"WASAPI 采集中断：{why} → 回落到引擎采集（已知限制：不做热插拔重连）");
        try { Say.ShowColored("麦克风切回引擎采集（WASAPI 断了）；没声音就重启游戏，或把采集后端改回 engine", 4f, Say.Red); }
        catch { /* 不在对局里不影响判断 */ }

        _wasapi.Dispose();
        _wasapi = null;
        _wasapiResampler = null;

        if (!MicCapture.InputEnabled)
        {
            Log.Warn("引擎音频输入没开（override.cfg 里的 audio/driver/enable_input），这次不再尝试开麦；" +
                     "音频输入开关缺失时请在游戏根目录补 override.cfg 后重启");
            return;
        }

        try
        {
            _mic = new MicCapture(this);
            if (_mic.TryStart(out var error))
            {
                Log.Info($"已回落到引擎采集（设备 {MicCapture.CurrentDevice}）");
                FlushStaleAudio();
            }
            else
            {
                Log.Warn("回落引擎采集失败：" + error);
                _mic?.Dispose();
                _mic = null;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("回落引擎采集异常：" + ex.Message);
            try { _mic?.Dispose(); } catch { /* 丢弃失败无所谓 */ }
            _mic = null;
        }
    }

    // ── 倍速搜索 ────────────────────────────────────────────

    private void CollectForRateSearch(int count)
    {
        if (count <= 0 || _searchBuffer.Count >= _searchCap) return;
        if (_searchCap <= 0) _searchCap = 16000;
        for (var i = 0; i < count && _searchBuffer.Count < _searchCap; i++) _searchBuffer.Add(_monoBuffer[i]);
    }

    /// <summary>
    ///     启动后攒约 2 秒语音，对 1/2/4/8/13 倍慢放各跑一遍临时解码，取「成词数 + 置信度」最高者，
    ///     把重采样源率定成「实测帧率 ÷ 倍速」。解码放后台线程，别在采集帧里卡住音频。
    ///     一个词都解不出来就什么都不改，沿用实测采集率校正那套。
    /// </summary>
    private void TickRateSearch(MicCapture mic)
    {
        if (!WishConfig.AutoRateSearch || _searchState == 3) return;

        if (_searchState == 0)
        {
            if (_asr?.Ready != true) return;
            var now = Time.GetTicksMsec() / 1000.0;
            if (_searchStartedAt < 0) _searchStartedAt = now;
            // 等一句人说话再开始攒：全是静音的话五个候选都是 0 词，白跑一趟。
            // 最多等 60 秒（一直没声音就随它去，反正后面还有实测采集率校正兜底）。
            if (_peak < 0.02f && now - _searchStartedAt < 60) return;

            _searchState = 1;
            _searchBuffer.Clear();
            _searchStartedAt = now;
            _searchCap = Math.Max(16000, MicCapture.InputMixRate * 4);
            Log.Info("倍速搜索：开始攒 2 秒语音");
            return;
        }

        if (_searchState == 1)
        {
            var elapsed = Time.GetTicksMsec() / 1000.0 - _searchStartedAt;
            if (elapsed < 2.0) return;
            if (_searchBuffer.Count < 8000)
            {
                if (elapsed < 10.0) return; // 还是一片静音，再等等
                _searchState = 3;
                Log.Warn("倍速搜索：10 秒还没攒到音频（麦克风没声音？），跳过，沿用实测采集率校正");
                return;
            }

            _searchMeasuredFps = (int)Math.Round(_searchBuffer.Count / elapsed);
            var samples = _searchBuffer.ToArray();
            _searchState = 2;
            StartRateSearchDecode(samples, _searchMeasuredFps);
            return;
        }

        if (_searchState != 2 || !_searchDone) return;

        _searchState = 3;
        var factor = _searchFactor;
        if (factor > 1)
        {
            var rate = RateSearch.SourceRateFor(_searchMeasuredFps, factor);
            _ratePinnedBySearch = true;
            // 比例已经由搜索定死：关掉帧重复抽帧与自动校正，免得两套机制各改一次。
            mic.LockRateFromSearch();
            mic.SetSourceRate(rate);
            FlushStaleAudio();
            Log.Info($"{_searchSummary}（重采样源率 {rate} Hz，本次会话不再自动校正）");
        }
        else
        {
            Log.Info(_searchSummary);
        }
    }

    private void StartRateSearchDecode(float[] samples, int measuredFps)
    {
        var thread = new Thread(() =>
        {
            try
            {
                var words = new int[RateSearch.Factors.Length];
                var confidence = new double[RateSearch.Factors.Length];

                for (var i = 0; i < RateSearch.Factors.Length; i++)
                {
                    var rate = RateSearch.SourceRateFor(measuredFps, RateSearch.Factors[i]);
                    // 每档按「这段音频慢放后有多长」精确开缓冲，别为最慢那档一次性开个大数组。
                    var capacity = (int)Math.Min(int.MaxValue / 2, (long)samples.Length * 16000 / rate + 1024);
                    var buffer = new short[Math.Max(1024, capacity)];
                    var count = RateSearch.FillPcm(samples, samples.Length, rate, buffer);
                    var decoded = _asr?.DecodeOnce(buffer, count) ?? DecodeResult.Empty;
                    words[i] = RateSearch.CountWords(decoded.Text);
                    confidence[i] = decoded.Confidence;
                }

                var chosen = RateSearch.Choose(words, confidence);
                _searchSummary = RateSearch.Format(words, chosen);
                _searchFactor = chosen;
            }
            catch (Exception ex)
            {
                _searchSummary = "倍速搜索：解码失败（" + ex.Message + "），沿用现有逻辑";
                _searchFactor = 1;
            }
            finally
            {
                _searchDone = true;
            }
        })
        {
            IsBackground = true,
            Name = "VoiceWishRateSearch"
        };
        thread.Start();
    }

    /// <summary>开麦 6 秒还没拿到任何帧，就把可能的原因写进日志（静音/设备/驱动）。</summary>
    private void WarnIfNoAudio()    {
        if (_audioSeen) return;
        var now = Time.GetTicksMsec() / 1000.0;
        if (_micStartedAt < 0) _micStartedAt = now;
        if (now - _micStartedAt < 6) return;
        _micStartedAt = now;
        Log.Warn("还没收到麦克风音频帧：检查系统默认输入设备、静音键，以及 override.cfg 里的 audio input 开关");
    }

    private void TickCapture()
    {
        // WASAPI 后端：数据由一个独立采集线程填进缓冲，这里只负责取走、下混后的单声道。
        if (_wasapi != null)
        {
            TickCaptureWasapi();
            return;
        }

        var mic = _mic;
        if (mic?.Capture == null) return;

        SyncRateConfig(mic);

        var available = mic.Capture.GetFramesAvailable();
        if (available <= 0)
        {
            WarnIfNoAudio();
            return;
        }

        // 积压保护：音频缓冲区里堆超过「采集率的一半秒」的旧数据，说明这一帧没跟上（低帧率/后台）。
        // 旧数据留着只会让识别越来越滞后，直接从头部丢掉，只保留最新的一小段。
        // ⚠ 这里的率必须用采集率，不能用输出混音率：标称 48000、实际 192000 的机器上，
        // 按 48k 算「0.5 秒」等于真实只积压了 0.125 秒，于是每帧都在丢音频 ——
        // 丢出来的空洞就是「偶尔出现奇怪的字」的来源（识别器听到的是打洞的语音）。
        var mixRate = Math.Max(8000, mic.Resampler.SourceRate);
        if (available > mixRate / 2)
        {
            var drop = available - mixRate / 8;
            mic.Capture.GetBuffer(drop);
            // 丢掉的也是「实际来过」的帧，算进采集率里，否则量出来的是「我们排空了多少」而不是
            // 「设备出多少」，按它校正只会把重采样比越带越偏（见过量出 129000 的）。
            _rateDropped += drop;
            // 这台机器上它会每帧都触发：只在第一次记一条，其余只累计到采集率的分母里。
            if (!_backlogWarned)
            {
                _backlogWarned = true;
                Log.Warn($"音频积压 {available} 帧（>{mixRate / 2}），丢弃最旧的 {drop} 帧（按采集率 {mixRate} 算）；后续同类情况不再逐条记");
            }
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) return;
        }

        if (!_audioSeen)
        {
            _audioSeen = true;
            Log.Info($"已收到麦克风音频帧（首帧 {available}，峰值 {_peak:0.000}）——静音回放不影响采集");
        }

        // 一帧里把缓冲读干净（最多 12 次 ≈ 1 秒）。低帧率/卡顿时光读 4096 帧会越欠越多，
        // 表现就是「说完好几秒才出字」。
        for (var pass = 0; pass < 12; pass++)
        {
            available = mic.Capture.GetFramesAvailable();
            if (available <= 0) break;

            var frames = Math.Min(available, 4096);
            var data = mic.Capture.GetBuffer(frames);
            if (data.Length == 0) break;


            if (_monoBuffer.Length < data.Length) _monoBuffer = new float[data.Length];
            var peak = 0f;
            for (var i = 0; i < data.Length; i++)
            {
                var mono = (data[i].X + data[i].Y) * 0.5f;
                _monoBuffer[i] = mono;
                var abs = MathF.Abs(mono);
                if (abs > peak) peak = abs;
            }
            _peak = MathF.Max(peak, _peak * PeakDecay);
            // 说话判定：原来是「固定 0.02」，小声耳麦（峰值常年 0.005）永远判不出在说话；
            // 后来改成「底噪 × 3」，又留了个死区——底噪会爬到峰值附近，说话反而落在
            // 「噪声」和「说话」之间，两边都不算，于是每 650ms 被切一刀，整句话被切碎。
            // 现在：底噪只跟着明显比它小的声音走，阈值压到 1.6 倍，并且保留绝对下限。
            if (peak < _noiseFloor * 1.7f) _noiseFloor = _noiseFloor * 0.995f + peak * 0.005f;
            var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
            if (peak > loudAt)
            {
                var heardAt = Time.GetTicksMsec();
                _lastLoudMs = heardAt;
                _lastSpeechMs = heardAt;
            }

            var span = new ReadOnlySpan<float>(_monoBuffer, 0, data.Length);
            var repeat = mic.DetectFrameRepeat(span);
            var feed = span;
            if (repeat != null)
            {
                Log.Warn(repeat);
                _dump?.Note(repeat);
                // 抽取生效后，进入重采样器的帧率就低了 d 倍：把重采样器的源率同步改掉，
                // 否则每秒量出来的速率会「突然变成 1/d」，校正又把它掰回去，来回打架。
                mic.SetSourceRate(Math.Max(4000, mic.Resampler.SourceRate / mic.SourceDecimation));
                _rateFrames = 0;
                _rateStartedAt = -1;
            }
            if (mic.SourceDecimation > 1) feed = mic.Preprocess(span);
            if (_searchState == 1) CollectForRateSearch(data.Length);
            _rateFrames += feed.Length;
            mic.Resampler.AddSamples(feed);
            EnsureDump(mic.Resampler.SourceRate)?.AppendSource(feed);
            while (true)
            {
                var count = mic.Resampler.ReadSamples(_pcmBuffer);
                if (count <= 0) break;

                _asr?.Enqueue(_pcmBuffer, count);
                _dump?.AppendPcm(_pcmBuffer, count);
                AccumulateUtterance(_pcmBuffer, count);
            }
        }

        // 倍速搜索：先用识别器把「多少倍速」定下来；定下来之后自动校正就不该再插手。
        TickRateSearch(mic);

        // 每秒量一次实际采集率，比例对不上就地校正（否则送进 Vosk 的是变速音频）。
        if (!_ratePinnedBySearch) MaybeCalibrateRate(mic);

        MaybeFinalizeOnSilence();

        if (WishConfig.MicTest) Ui.MicProbe.SetPeak(_peak);
        // 不开测试窗也隔一段时间记一行，出问题时有据可查（1 秒一次太吵，改成 10 秒）。
        DiagnoseAudio(mic.Capture.GetFramesAvailable());
    }

    /// <summary>
    ///     自己盯静音：安静超过 <see cref="SilenceFinalMs"/> 就把这句结掉。
    ///     Vosk 自己的 endpoint 规则要 1 秒（连续语音要 2 秒），而且背景一直有动静时永远等不到，
    ///     那才是「说完好几秒才出字」的来源 —— 这里不依赖它。
    /// </summary>
    private void MaybeFinalizeOnSilence()
    {
        var asr = _asr;
        if (asr == null || !asr.Ready) return;

        // 「还在出字」的心跳：不管谁去消费半截结果，这里都能看到序号变化。
        var seq = asr.PartialSeq;
        if (seq != _lastPartialSeq)
        {
            _lastPartialSeq = seq;
            _lastSpeechMs = Time.GetTicksMsec();
        }

        // 第二道闸：这一句已经挂了太久就强行结掉。
        // 游戏里背景音乐/音效一直有动静，静音永远等不到，一句话可能开十几分钟；
        // Vosk 的识别状态越长越慢，越到后面每个 partial 越磨 —— 这就是「越玩越迟钝」。
        if (asr.PendingSeconds >= MaxUtteranceSeconds)
        {
            asr.RequestFinal();
            _lastLoudMs = 0;
            _lastSpeechMs = 0;
            Log.Info($"这一句挂了 {asr.PendingSeconds:0.0}s，强制结句");
            return;
        }

        // 「最后听见动静」取两个来源的较大值：音量过阈 或 识别出了新字。
        // 只要还在出字就说明话没说完——哪怕麦克风很小声、峰值一直过不了阈。
        var lastActivity = Math.Max(_lastLoudMs, _lastSpeechMs);
        if (lastActivity <= 0) return;

        var now = Time.GetTicksMsec();
        var quietFor = (int)(now - lastActivity);
        if (quietFor < SilenceFinalMs) return;
        if (!asr.HasUtterance) return;
        // 太短的一截（<0.25 秒）不值得单独送去识别，留给下一句。
        if (asr.PendingSeconds < 0.25) return;

        asr.RequestFinal();
        _lastLoudMs = 0;
        _lastSpeechMs = 0;
        Log.Info($"静音 {SilenceFinalMs:0}ms，主动结句（安静 {quietFor}ms，本句 {asr.PendingSeconds:0.0}s）");
    }

    /// <summary>
    ///     丢掉管道里所有「不是现在说的」音频与残留结果。
    ///     不这么做的话，主菜单/读盘期间堆在采集缓冲里的旧声音会在开口瞬间一起喂进识别器，
    ///     第一句话就要先等那几秒旧音频消化完 —— 表现就是「刚开一局特别慢」。
    /// </summary>
    private void FlushStaleAudio()
    {
        _mic?.Capture?.ClearBuffer();
        _mic?.Resampler.Clear();
        _wasapi?.Clear();
        _asr?.ResetPending();
        _peak = 0f;
        _lastLoudMs = 0;
        _lastSpeechMs = 0;
        _lastPartialSeq = _asr?.PartialSeq ?? 0;
        ResetUtteranceStats();
        if (WishConfig.MicTest) Ui.MicProbe.SetPartial(string.Empty);
    }

    /// <summary>别的模块（进房间/开打）也可以要求清一次缓存。</summary>
    public static void FlushStale(string why)
    {
        if (_instance == null) return;
        _instance.FlushStaleAudio();
        Log.Info($"{why}：音频与识别缓存已清空");
    }

    /// <summary>
    ///     诊断录音按需建：开关开着才落盘，关掉时把正在写的这一段收尾（补 WAV 头长度）。
    ///     用实测源采样率建，校正之后的比例变化会记进 meta.txt。
    /// </summary>
    private Voice.AudioDump? EnsureDump(int sourceRate)
    {
        if (!WishConfig.RecordAudio)
        {
            _dump?.Dispose();
            _dump = null;
            return null;
        }

        _dump ??= Voice.AudioDump.Start(sourceRate);
        return _dump;
    }

    /// <summary>
    ///     逐句累计送进识别器的 16k 音频统计（O(1)/样本，不做 FFT）：
    ///     RMS 看音量、一阶差分能量比看高频占比（混叠噪声会把它抬高）、过零率看噪声性。
    /// </summary>
    private void AccumulateUtterance(short[] pcm, int count)
    {
        if (_uttStartMs == 0) _uttStartMs = Time.GetTicksMsec();
        _uttSamples += count;
        for (var i = 0; i < count; i++)
        {
            var x = pcm[i] / 32768f;
            _uttSq += x * x;
            var d = x - _uttPrev;
            _uttDiffSq += d * d;
            if (x >= 0 != _uttPrev >= 0) _uttZc++;
            _uttPrev = x;
        }
    }

    private void ResetUtteranceStats()
    {
        _uttStartMs = 0UL;
        _uttSamples = 0;
        _uttSq = 0;
        _uttDiffSq = 0;
        _uttZc = 0;
        _uttPrev = 0;
    }

    /// <summary>
    ///     一句收尾时打一行：实时秒数 / 音频秒数 / 倍数，加 RMS、高频比、过零率。
    ///     「倍数」= 音频时长 ÷ 真实时长，1.00 是原速；0.25 就是 4 倍速（音频只占真实时间的四分之一）。
    ///     这一行不需要录音文件就能判断是变速、静音还是噪声。
    /// </summary>
    private void LogUtteranceStats(string text)
    {
        if (_uttSamples <= 0) return;

        var audioSec = _uttSamples / 16000.0;
        var realSec = _uttStartMs > 0 ? (Time.GetTicksMsec() - _uttStartMs) / 1000.0 : 0.0;
        var speed = realSec > 0.05 ? audioSec / realSec : 1.0;
        var rms = Math.Sqrt(_uttSq / _uttSamples);
        // 一阶差分能量 / 原能量：白噪声约 2，浊音（元音）约 0.02~0.2，越高越"沙"。
        var hf = _uttSq > 1e-9 ? _uttDiffSq / (_uttSq * 4) : 0;
        var zcr = _uttZc / (double)_uttSamples;
        var chars = text.Count(c => !char.IsWhiteSpace(c));

        Log.Info($"本句音频：实时 {realSec:0.00}s / 音频 {audioSec:0.00}s（{speed:0.00} 倍速）" +
                 $" RMS {rms:0.0000} 高频比 {hf:0.00} 过零 {zcr:0.000} 字数 {chars}「{text}」");
        ResetUtteranceStats();
    }

    /// <summary>每秒（不开测试窗时每 10 秒）打一行管线状态——用来定位「说了字却半天不出来」卡在哪一段。</summary>
    private void DiagnoseAudio(int available)
    {
        var now = Time.GetTicksMsec();
        if (now - _lastDiagMs < (WishConfig.MicTest ? 1000 : 10000)) return;
        _lastDiagMs = now;
        var queued = _asr?.QueuedChunks ?? -1;
        var loudAt = MathF.Max(0.004f, _noiseFloor * 1.6f);
        Log.Info($"麦克风诊断：缓冲 {available} 帧 队列 {queued} 块 峰值 {_peak:0.000} 底噪 {_noiseFloor:0.000} 阈值 {loudAt:0.000} 本句 {_asr?.PendingSeconds ?? 0:0.0}s 引擎 {Engine.GetFramesPerSecond():0}fps");
    }

    private void TickRecognition()
    {
        if (_asr == null) return;

        // 刚按过 F8 清空：正在管道里的那句是清空之前说的话，丢掉，免得「清完又冒出来」。
        var now = Time.GetTicksMsec() / 1000.0;
        if (now < _suppressUntil)
        {
            while (_asr.TryTakePartial(out _)) { }
            while (_asr.TryTake(out _)) { }
            return;
        }

        // 先吃「半截结果」：念到一个词就立刻判定，不用等 Vosk 认为这句话说完了。
        while (_asr.TryTakePartial(out var partial))
        {
            if (string.IsNullOrWhiteSpace(partial)) continue;
            // 诊断只数条数、不逐条打日志：说话时 partial 一秒能来好几条，逐条写会把日志撑爆，
            // 写日志本身还会拖帧率。要看具体内容，测试窗一直在显示最近 6 句。

            // 还在出字 = 还在说话，结句闸往后推。
            _lastSpeechMs = Time.GetTicksMsec();
            _hud?.SetHeard(partial);
            if (WishConfig.MicTest) Ui.MicProbe.SetPartial(partial);
            var canonical = WishService.OnHeard(partial, _cards, _relics, isFinal: false);
            // 认出来了就把显示换成标准写法：听成「肚魔形态」也只显示「恶魔形态」。
            if (canonical != null)
            {
                _hud?.SetHeard(canonical);
                // 念对过一次，说明麦克风这条路是通的，新手提示就可以收了。
                MarkMicHintSeen();
            }
        }

        var finals = 0;
        var lastFinal = string.Empty;
        while (_asr.TryTake(out var text))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            finals++;
            lastFinal = text;

            var lag = _lastLoudMs > 0 ? (int)(Time.GetTicksMsec() - _lastLoudMs) : -1;
            Log.Info($"听到：{text}" + (lag >= 0 ? $"（说完到成句约 {lag}ms）" : ""));
            var canonical = WishService.OnHeard(text, _cards, _relics, isFinal: true);
            _hud?.SetHeard(canonical ?? text);
            if (canonical != null) MarkMicHintSeen();
            if (WishConfig.MicTest)
            {
                Ui.MicProbe.PushFinal(text, canonical);
                if (lag >= 0) Ui.MicProbe.SetLatency(lag);
            }
        }

        if (finals == 0) return;

        LogUtteranceStats(lastFinal);

        // 每说完一句就把管道清干净：残留的半截结果、没解码的旧音频一个不留。
        // 用户的原话是「触发之后直接把缓冲清空」—— 这样下一句永远从轻的状态开始。
        FlushStaleAudio();

        _finalsSinceRebuild += finals;
        if (_finalsSinceRebuild >= RebuildEveryFinals)
        {
            _finalsSinceRebuild = 0;
            _asr.RebuildRecognizer();
        }
    }

    /// <summary>麦克风测试专用：只把识别结果喂给测试窗，不参与许愿（主菜单里念什么都不会变成愿望）。</summary>
    private void TickProbeOnly()
    {
        if (_asr == null) return;

        while (_asr.TryTakePartial(out var partial))
        {
            if (!string.IsNullOrWhiteSpace(partial)) Ui.MicProbe.SetPartial(partial);
        }

        while (_asr.TryTake(out var text))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            Log.Info($"麦克风测试听到：{text}");
            Ui.MicProbe.PushFinal(text);
            Ui.MicProbe.SetPartial(string.Empty);
        }
    }

    /// <summary>
    /// 新手引导：第一次装好的人根本不知道要先去选麦克风，进游戏念半天没反应就以为坏了。
    /// 所以在左上角常驻一条，写着「第一步做什么」；点「知道了」或者第一次念对牌之后才收起来。
    /// </summary>
    private void TickOnboarding()
    {
        if (_hud == null) return;
        if (WishConfig.MicHintShown)
        {
            if (_hud.OnboardingVisible) _hud.HideOnboarding();
            return;
        }
        if (_hud.OnboardingVisible) return;
        var text = OnboardingText();
        _hud.ShowOnboarding(text);
        if (!_onboardingLogged)
        {
            _onboardingLogged = true;
            Log.Info("新手提示已显示：" + text.Replace("\n", " / "));
        }
    }

    private static string OnboardingText()
    {
        var lines = new List<string> { "第一次用语音许愿？三步走：" };

        var device = SafeCurrentDevice();
        if (string.IsNullOrEmpty(device))
            lines.Add("① 点「去选麦克风」，挑你在用的那支 —— 选完要重启一次游戏才生效");
        else if (MicCapture.IsDefaultDevice(device))
            lines.Add("① 现在跟着系统默认麦克风走。想指定哪一支，点「去选麦克风」，换完重启游戏才生效");
        else
            lines.Add($"① 现在用的是「{device}」。要换就点「去选麦克风」，换完重启游戏才生效");

        var demo = WishConfig.RequireTrigger && !string.IsNullOrEmpty(WishConfig.TriggerWord)
            ? $"「打击{WishConfig.TriggerWord}」"
            : "「打击」";
        lines.Add($"② 进战斗后对着麦克风念{demo}，念对了屏幕上会浮字");
        lines.Add("③ 没反应：设置 → 语音许愿 → 打开「麦克风测试」看音量条动没动");
        return string.Join("\n", lines);
    }

    private static string SafeCurrentDevice()
    {
        try { return MicCapture.CurrentDevice ?? string.Empty; }
        catch { return string.Empty; }
    }

    /// <summary>看过就算了：记进配置，之后不再出现（重装/删配置才会回来）。</summary>
    private void MarkMicHintSeen()
    {
        if (WishConfig.MicHintShown) return;
        WishConfig.MicHintShown = true;
        WishConfig.Save();
        _hud?.HideOnboarding();
        Log.Info("新手提示已收起");
    }

    private void OpenMicPicker()
    {
        try { MicPicker.Open(); }
        catch (Exception ex) { Log.Error("打开麦克风列表失败：" + ex.Message); }
    }

    private void TickHud()
    {
        if (_hud == null) return;

        // 主菜单不启用：只有真正进对局之后才显示面板、统计和回响。
        var inRun = IsInRun();
        var show = inRun && WishConfig.ShowPanel;
        if (!inRun) { _hud.Tick(false); return; }
        if (!show) { _hud.Tick(false); return; }

        if (_fatal != null)
        {
            _hud.SetState(_fatal);
            return;
        }
        if (_modelLoading || _asr == null)
        {
            _hud.SetState("正在加载语音模型…");
            return;
        }
        var state = ListenWindow.Reason(ListenWindow.Open);
        var wishes = WishService.Snapshot();
        _hud.SetState($"{state} · 愿望 {wishes.Count}/{WishConfig.MaxWishes}");
        _hud.SetWishes(wishes);
        _hud.SetRelicWishes(WishService.SnapshotRelics());
        _hud.SetStats(WishStats.Snapshot());
        _hud.Tick(true);
    }

    private static bool IsInRun()
    {
        // 主菜单、选角色、选先古都不算「在对局里」，统一交给 RunGate 判。
        return RunGate.Active;
    }

    /// <summary>
    /// 许愿应验：屏幕上说「此事已成。」——这是这个 mod 一直以来的固定说法，别改。
    /// 牌真正塞进来那一刻另有一条「已换好」的提示，两者各管一件事。
    /// </summary>
    private static void OnWishGranted(CardModel card)
    {
        var name = CardIndex.NameOf(card);
        var line = DoneLine();
        var done = $"{name} —— {line ?? "此事已成。"}";

        // 第一次许愿成功时顺带说一句：默认要带暗号，想改去哪儿改。
        if (!WishConfig.TriggerHintShown)
        {
            WishConfig.TriggerHintShown = true;
            WishConfig.Save();
            var tip = WishConfig.RequireTrigger
                ? $"想换暗号（现在是「{WishConfig.TriggerWord}」）：设置 → 语音许愿 → 前后缀"
                : "想让许愿带点仪式感：设置 → 语音许愿 → 前后缀";
            Say.ShowColored($"{done}\n{tip}", 3.4f, Say.Gold);
            return;
        }

        Say.Show(done, 2.6f);
    }

    /// <summary>知识恶魔那句「此事已成。」；取不到文案时退回字面。</summary>
    internal static string? DoneLine()
    {
        try
        {
            return Ui.Phrase.Text("monsters", "KNOWLEDGE_DEMON.moves.CURSE_OF_KNOWLEDGE.doneLine");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>许愿落空：不再说「不可能！」，改成「它没来」那一类——暗示是诚意/运气，不是不可能。</summary>
    private static void OnWishDenied(CardModel card)
    {
        var line = DenyLines[Random.Shared.Next(DenyLines.Length)];
        var pct = (int)Math.Round(WishStats.SummonChance(card) * 100);
        Say.ShowColored($"{line}（{CardIndex.NameOf(card)} · 这次 {pct}%）", 2.2f, Say.Red);
        Log.Info($"许愿落空：{CardIndex.NameOf(card)} —— {line}（本次成功率 {pct}%）");
    }

    /// <summary>遗物愿望落空时的反馈：卡牌走 WishDenied 事件，遗物这条直接调这里。</summary>
    internal static void SayDenied(string name, double chance)
    {
        try
        {
            var line = DenyLines[Random.Shared.Next(DenyLines.Length)];
            var pct = (int)Math.Round(chance * 100);
            Say.ShowColored($"{line}（{name} · 这次 {pct}%）", 2.2f, Say.Red);
            Log.Info($"遗物愿望落空：{name} —— {line}（本次成功率 {pct}%）");
        }
        catch
        {
            // 屏幕提示失败不影响判断
        }
    }

    /// <summary>落空时轮流用的几句话：都不说「不可能」，只说「没来 / 差点火候」。</summary>
    private static readonly string[] DenyLines =
    {
        "……没来。",
        "诚意还差一点。",
        "它好像没听见。",
        "这次运气不太行。",
        "心不诚，它不来。",
        "还差点火候，再喊两声。",
        "它对你没兴趣。",
        "……下一个吧。"
    };

    public void Shutdown()
    {
        WishService.WishGranted -= OnWishGranted;
        WishService.WishDenied -= OnWishDenied;
        _dump?.Dispose();
        _dump = null;
        _asr?.Dispose();
        _mic?.Dispose();
        _wasapi?.Dispose();
        _wasapi = null;
        Log.Info("VoiceWish 退出");
    }
}
