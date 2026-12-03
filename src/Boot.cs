using System;
using System.Collections.Generic;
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

    private static Boot? _instance;

    private readonly short[] _pcmBuffer = new short[8192];
    private float[] _monoBuffer = Array.Empty<float>();

    private MicCapture? _mic;
    private VoskAsr? _asr;
    private Hud? _hud;
    private HashSet<string>? _vocab;
    private IReadOnlyList<CardModel> _cards = Array.Empty<CardModel>();
    private bool _grammarApplied;

    private volatile bool _listening = true;
    private volatile bool _modelLoading;
    private string? _fatal;
    private float _peak;
    private bool _f7Down, _f8Down, _f9Down;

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
            Log.Info("HUD 已创建");

            WishService.WishGranted += OnWishGranted;
            WishService.WishDenied += OnWishDenied;

            var input = MicCapture.InputEnabled;
            Log.Info($"音频输入开关：{input}");
            if (!input)
            {
                _fatal = "音频输入未启用：请在游戏根目录 override.cfg 写 [audio] driver/enable_input=true 后重启";
                _hud.SetState(_fatal);
                Log.Error(_fatal);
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

                _vocab = VoskAsr.LoadVocabulary(modelPath);
                var asr = new VoskAsr();
                asr.Load(modelPath, null);
                _asr = asr;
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
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    public void Tick()
    {
        HandleKeys();
        TickHud();

        if (_fatal != null || _modelLoading) return;

        if (!_grammarApplied && _asr?.Ready == true) TryApplyGrammar();

        TickCapture();
        TickRecognition();
    }

    private void TryApplyGrammar()
    {
        try
        {
            if (!CardIndex.TryBuild(out var cards)) return;
            _cards = cards;

            if (_vocab == null || _vocab.Count == 0)
            {
                // 模型没带 words.txt 时退化成自由识别 + 模糊匹配
                _asr?.SetGrammar(null);
                _grammarApplied = true;
                Log.Info("模型无词表，使用自由识别模式");
                return;
            }

            bool Known(string word) => _vocab.Contains(word);
            var grammar = CardIndex.BuildGrammar(cards, Known, new[] { "许愿", "清空", "取消", "撤销" });
            _asr?.SetGrammar(grammar);
            _grammarApplied = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"生成词表失败：{ex.Message}");
        }
    }

    private void HandleKeys()
    {
        var f7 = Input.IsPhysicalKeyPressed(Key.F7);
        if (f7 && !_f7Down)
        {
            _listening = !_listening;
            if (_listening) _mic?.Start(); else _mic?.Stop();
            Log.Info($"监听：{(_listening ? "开" : "关")}");
        }
        _f7Down = f7;

        var f8 = Input.IsPhysicalKeyPressed(Key.F8);
        if (f8 && !_f8Down && WishService.Clear()) Log.Info("愿望已清空");
        _f8Down = f8;

        var f9 = Input.IsPhysicalKeyPressed(Key.F9);
        if (f9 && !_f9Down && WishService.RemoveLast()) Log.Info("已移除最后一个愿望");
        _f9Down = f9;
    }

    private void TickCapture()
    {
        if (!_listening) return;
        var mic = _mic;
        if (mic?.Capture == null) return;

        var available = mic.Capture.GetFramesAvailable();
        if (available <= 0) return;

        var frames = Math.Min(available, 4096);
        var data = mic.Capture.GetBuffer(frames);
        if (data.Length == 0) return;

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

        mic.Resampler.AddSamples(new ReadOnlySpan<float>(_monoBuffer, 0, data.Length));
        while (true)
        {
            var count = mic.Resampler.ReadSamples(_pcmBuffer);
            if (count <= 0) break;
            _asr?.Enqueue(_pcmBuffer, count);
        }
    }

    private void TickRecognition()
    {
        if (_asr == null) return;
        while (_asr.TryTake(out var text))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            Log.Info($"听到：{text}");
            _hud?.SetHeard(text);
            WishService.OnHeard(text, _cards);
        }
    }

    private void TickHud()
    {
        if (_hud == null) return;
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
        var state = _listening ? (_peak > 0.06f ? "监听中（有声音）" : "监听中") : "已暂停";
        _hud.SetState($"语音许愿 · {state}　F7 开关 / F8 清空 / F9 撤销");
        _hud.SetWishes(WishService.Snapshot());
    }

    /// <summary>许愿应验：知识恶魔的「此事已成。」。</summary>
    private static void OnWishGranted(CardModel card)
    {
        var line = Phrase.Text("monsters", "KNOWLEDGE_DEMON.moves.CURSE_OF_KNOWLEDGE.doneLine");
        Say.Show(line ?? CardIndex.NameOf(card), 2.2f);
    }

    /// <summary>许愿落空：祭司的「不可能！」。</summary>
    private static void OnWishDenied(CardModel card)
    {
        var line = Phrase.Text("monsters", "KIN_PRIEST.followersDeathLine");
        Say.Show(line ?? CardIndex.NameOf(card), 1.6f);
    }

    public void Shutdown()
    {
        WishService.WishGranted -= OnWishGranted;
        WishService.WishDenied -= OnWishDenied;
        _asr?.Dispose();
        _mic?.Dispose();
        Log.Info("VoiceWish 退出");
    }
}
