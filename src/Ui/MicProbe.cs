using System;
using System.Collections.Generic;
using Godot;
using VoiceWish.Wish;

namespace VoiceWish.Ui;

/// <summary>
/// 麦克风测试窗：不爬塔也能开（主菜单同样可见）。
/// 屏幕正中一块大面板：音量条、状态、上一次成句的延迟、正在听（半截）、以及历史识别（新的在上面）。
/// 用来回答三个问题——「麦克风收到声音没有」「说出来被听成了什么」「为什么出字慢」。
/// </summary>
internal sealed partial class MicProbe : CanvasLayer
{
    private const int MaxLines = 6;
    private const float PanelWidth = 560f;

    private static MicProbe? _instance;

    private readonly List<Entry> _recent = new();
    private PanelContainer? _panel;
    private Label? _state;
    private Label? _latency;
    private Label? _partial;
    private Label? _history;
    private ProgressBar? _bar;
    private Label? _percent;
    private CheckBox? _check;
    private CheckBox? _rateAuto;
    private Label? _rateInfo;
    private bool _built;

    /// <summary>一条识别记录：原话、归一后的标准名（认出来才有）、触发词是否命中。</summary>
    private readonly record struct Entry(string Raw, string? Canonical, bool TriggerHit);

    public MicProbe()
    {
        Layer = 94;
        Name = "VoiceWishMicProbe";
    }

    /// <summary>从配置里点「测试麦克风」时调用：打开面板并开始采集。</summary>
    public static void Open()
    {
        WishConfig.MicTest = true;
        WishConfig.Save();
        var probe = Ensure();
        if (probe == null) return;
        probe._panel!.Visible = true;
    }

    public static void Tick(bool show)
    {
        if (!show)
        {
            if (_instance != null && GodotObject.IsInstanceValid(_instance) && _instance._panel != null)
                _instance._panel.Visible = false;
            return;
        }

        var probe = Ensure();
        if (probe == null) return;
        probe._panel!.Visible = true;
    }

    public static void SetPeak(float peak)
    {
        if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
        _instance._bar!.Value = Mathf.Clamp(peak, 0f, 1f);
        _instance._percent!.Text = $"{Mathf.RoundToInt(Mathf.Clamp(peak, 0f, 1f) * 100f)}%";
        _instance._state!.Text = peak switch
        {
            < 0.01f => "没声音：查输入设备 / 麦克风权限",
            < 0.05f => "很小声，靠近点或把输入音量调大",
            < 0.3f => "音量正常",
            _ => "有点爆音了，调小一点"
        };
    }

    public static void SetPartial(string text)
    {
        if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
        _instance._partial!.Text = text.Length == 0 ? "（没在说）" : text;
    }

    /// <summary>
    /// 新的识别结果插到最上面，旧的往下沉。
    /// <paramref name="canonical"/> 是「这句话被归一成哪张卡 / 哪个遗物」，没有就传 null。
    /// </summary>
    public static void PushFinal(string text, string? canonical = null)
    {
        if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
        var probe = _instance;

        var hit = false;
        try
        {
            hit = WishService.ProbeStripTrigger(text, out _);
        }
        catch
        {
            // 测试窗不能因为检验失败就断掉。
        }

        probe._recent.Insert(0, new Entry(text, canonical, hit));
        while (probe._recent.Count > MaxLines) probe._recent.RemoveAt(probe._recent.Count - 1);
        probe.RenderHistory();
        probe._partial!.Text = "（没在说）";
    }

    /// <summary>按「是否检验触发词」重新排版历史：开着时用 ✓/✗ 标出触发词，关掉就只显示原话。</summary>
    private void RenderHistory()
    {
        if (_history == null) return;

        if (_recent.Count == 0)
        {
            _history.Text = "（还没有）";
            return;
        }

        var check = WishConfig.ProbeCheckTrigger;
        var lines = new List<string>(_recent.Count);
        foreach (var entry in _recent)
        {
            var head = check ? (entry.TriggerHit ? "✓ " : "✗ ") : "";
            var body = entry.Canonical ?? entry.Raw;
            var tail = entry.Canonical != null && !string.Equals(entry.Canonical, entry.Raw, StringComparison.Ordinal)
                ? $"　← {entry.Raw}"
                : "";
            lines.Add(head + body + tail);
        }

        _history.Text = string.Join("\n", lines);
    }

    /// <summary>上一次「说完到出整句」的间隔，毫秒。用来判断慢在识别还是慢在别处。</summary>
    public static void SetLatency(int ms)
    {
        if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
        _instance._latency!.Text = ms switch
        {
            < 0 => "上次成句：—",
            <= 800 => $"上次成句：{ms}ms（很快）",
            <= 1600 => $"上次成句：{ms}ms（正常）",
            _ => $"上次成句：{ms}ms（偏慢，日志里有「麦克风诊断」）"
        };
    }

    /// <summary>采样率那一行：标称多少、实测多少、Vosk 看到的是几倍速。</summary>
    public static void SetRateInfo(string text)
    {
        if (_instance == null || !GodotObject.IsInstanceValid(_instance)) return;
        if (_instance._rateInfo == null) return;
        _instance._rateInfo.Text = text;
    }

    private static MicProbe? Ensure()
    {
        if (_instance != null && GodotObject.IsInstanceValid(_instance)) return _instance;

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return null;

        var probe = new MicProbe();
        tree.Root.AddChild(probe);
        probe.Build();
        _instance = probe;
        return probe;
    }

    private void Build()
    {
        if (_built) return;
        _built = true;

        var viewport = GetViewport().GetVisibleRect().Size;
        var width = Mathf.Min(PanelWidth, viewport.X - 80f);

        _panel = new PanelContainer { Name = "VoiceWishMicProbePanel" };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.05f, 0.07f, 0.92f),
            BorderColor = new Color(0.45f, 0.35f, 0.75f, 0.65f),
            ContentMarginLeft = 16,
            ContentMarginRight = 16,
            ContentMarginTop = 12,
            ContentMarginBottom = 16
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(8);
        _panel.AddThemeStyleboxOverride("panel", style);
        _panel.CustomMinimumSize = new Vector2(width, 0f);
        AddChild(_panel);

        var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", 6);
        _panel.AddChild(box);

        // 标题行
        var header = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddChild(header);
        var title = MakeLabel("麦克风测试", 18, new Color(0.9f, 0.88f, 1f));
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);
        var close = new Button
        {
            Text = "×",
            Flat = true,
            TooltipText = "关掉（也可以在配置里再打开）",
            CustomMinimumSize = new Vector2(26f, 26f)
        };
        close.AddThemeFontSizeOverride("font_size", 18);
        close.Pressed += () =>
        {
            WishConfig.MicTest = false;
            WishConfig.Save();
            if (_panel != null) _panel.Visible = false;
        };
        header.AddChild(close);

        // 音量
        var barRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        barRow.AddThemeConstantOverride("separation", 8);
        box.AddChild(barRow);
        _bar = new ProgressBar
        {
            MaxValue = 1.0,
            Value = 0.0,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0f, 14f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        _bar.AddThemeStyleboxOverride("background", BarStyle(new Color(0.12f, 0.12f, 0.16f, 0.9f)));
        _bar.AddThemeStyleboxOverride("fill", BarStyle(new Color(0.78f, 0.62f, 0.25f, 0.95f)));
        barRow.AddChild(_bar);
        _percent = MakeLabel("0%", 14, new Color(0.85f, 0.82f, 0.7f));
        _percent.CustomMinimumSize = new Vector2(48f, 0f);
        barRow.AddChild(_percent);

        _state = MakeLabel("…", 13, new Color(0.66f, 0.66f, 0.76f));
        box.AddChild(_state);
        _latency = MakeLabel("上次成句：—", 13, new Color(0.66f, 0.66f, 0.76f));
        box.AddChild(_latency);

        // 采样率：两套算法可切（旧版照引擎混音率算，新版实测校正）
        var rateRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rateRow.AddThemeConstantOverride("separation", 10);
        box.AddChild(rateRow);

        _rateAuto = new CheckBox
        {
            Text = "自动校正采集率",
            ButtonPressed = WishConfig.MicRateAuto,
            TooltipText = "开：每秒实量采集流给多少帧，比例不对就改（推荐）。\n" +
                          "关：旧算法，直接照引擎混音率算——设备原生率与混音率不一致时，识别会一个字都出不来。\n" +
                          "Godot 的输入混音率永远等于输出混音率，这是退回旧行为的逃生口。",
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _rateAuto.Toggled += on =>
        {
            WishConfig.MicRateAuto = on;
            if (on) WishConfig.MicRateManual = 0;
            WishConfig.Save();
        };
        rateRow.AddChild(_rateAuto);

        _rateInfo = MakeLabel("采样率：等测量…", 12, new Color(0.66f, 0.66f, 0.76f));
        _rateInfo.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _rateInfo.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        rateRow.AddChild(_rateInfo);

        box.AddChild(Divider());

        // 正在听（最新的一笔）
        box.AddChild(MakeLabel("正在听", 12, new Color(0.6f, 0.6f, 0.72f)));
        _partial = MakeLabel("（没在说）", 22, Say.SkyBlue);
        _partial.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        box.AddChild(_partial);

        box.AddChild(Divider());

        // 历史：新的在最上面
        box.AddChild(MakeLabel("听到过的（新的在上）", 12, new Color(0.6f, 0.6f, 0.72f)));
        _history = MakeLabel("（还没有）", 16, Say.Gold);
        _history.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        box.AddChild(_history);

        // 触发词检验开关：前后缀不是游戏词时，识别偏差大，可以只关掉这一项
        _check = new CheckBox
        {
            Text = "检验触发词（前后缀不是游戏词时可关）",
            ButtonPressed = WishConfig.ProbeCheckTrigger,
            TooltipText = "开着：每条前面标 ✓/✗，看这句到底有没有带上触发词。\n关着：只显示听到的原话。"
        };
        _check.AddThemeFontSizeOverride("font_size", 12);
        _check.Toggled += pressed =>
        {
            WishConfig.ProbeCheckTrigger = pressed;
            WishConfig.Save();
            RenderHistory();
        };
        box.AddChild(_check);

        box.AddChild(Divider());
        var tip = MakeLabel("卡名念不出来先看这里：条不动＝没拿到麦克风；条动不出字＝太小声或太远。", 11,
            new Color(0.55f, 0.55f, 0.65f));
        tip.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        box.AddChild(tip);

        _panel.ResetSize();
        var size = _panel.GetCombinedMinimumSize();
        _panel.Position = new Vector2(
            Mathf.Max(20f, (viewport.X - size.X) * 0.5f),
            Mathf.Max(60f, (viewport.Y - size.Y) * 0.34f));
    }

    private static Control Divider()
    {
        var line = new ColorRect
        {
            Color = new Color(0.45f, 0.35f, 0.75f, 0.35f),
            CustomMinimumSize = new Vector2(0f, 1f),
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        return line;
    }

    private static Label MakeLabel(string text, int size, Color color)
    {
        var label = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, 0.9f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        return label;
    }

    private static StyleBoxFlat BarStyle(Color color)
    {
        var style = new StyleBoxFlat { BgColor = color };
        style.SetCornerRadiusAll(3);
        return style;
    }

    public override void _ExitTree()
    {
        if (_instance == this) _instance = null;
    }
}
