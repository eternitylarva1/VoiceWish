using System.Collections.Generic;
using Godot;

namespace VoiceWish.Ui;

/// <summary>
/// 屏幕下方的“回响”提示条：不挂在任何生物身上，纯粹是玩家自己的许愿反馈。
/// 跨平台，只用 Godot 控件，不依赖系统语音。
/// </summary>
internal sealed partial class Say : CanvasLayer
{
    private const float FadeIn = 0.18f;
    private const float FadeOut = 0.35f;

    private static Say? _instance;

    private readonly Queue<(string Text, float Seconds)> _queue = new();
    private PanelContainer? _panel;
    private Label? _label;
    private Tween? _tween;
    private bool _busy;

    public Say()
    {
        Layer = 96;
        Name = "VoiceWishSay";
        Build();
    }

    public static void Show(string text, float seconds = 2.0f)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var say = _instance;
        if (say == null || !GodotObject.IsInstanceValid(say))
        {
            var tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null) return;
            say = new Say();
            tree.Root.AddChild(say);
            _instance = say;
        }

        say.Enqueue(text, seconds);
    }

    private void Build()
    {
        var margin = new MarginContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        margin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_bottom", 150);

        var vbox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        vbox.AddThemeConstantOverride("separation", 0);
        margin.AddChild(vbox);

        var hbox = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        vbox.AddChild(hbox);

        _panel = new PanelContainer { Modulate = new Color(1, 1, 1, 0), Visible = false };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.03f, 0.06f, 0.82f),
            BorderColor = new Color(0.62f, 0.5f, 0.22f, 0.85f),
            ContentMarginLeft = 22,
            ContentMarginRight = 22,
            ContentMarginTop = 10,
            ContentMarginBottom = 10
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(4);
        _panel.AddThemeStyleboxOverride("panel", style);
        hbox.AddChild(_panel);

        _label = new Label
        {
            Text = "",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _label.AddThemeFontSizeOverride("font_size", 21);
        _label.AddThemeColorOverride("font_color", new Color(0.95f, 0.88f, 0.66f));
        _label.AddThemeColorOverride("font_shadow_color", new Color(0, 0, 0, 0.9f));
        _label.AddThemeConstantOverride("shadow_offset_x", 1);
        _label.AddThemeConstantOverride("shadow_offset_y", 1);
        _panel.AddChild(_label);

        AddChild(margin);
    }

    private void Enqueue(string text, float seconds)
    {
        _queue.Enqueue((text, Mathf.Max(0.8f, seconds)));
        if (!_busy) Next();
    }

    private void Next()
    {
        if (_queue.Count == 0)
        {
            _busy = false;
            if (_panel != null) _panel.Visible = false;
            return;
        }

        var (text, seconds) = _queue.Dequeue();
        _busy = true;
        if (_label != null) _label.Text = text;
        if (_panel != null)
        {
            _panel.Visible = true;
            _panel.Modulate = new Color(1, 1, 1, 0);
        }

        _tween?.Kill();
        _tween = CreateTween();
        _tween.TweenProperty(_panel, "modulate:a", 1.0f, FadeIn);
        _tween.TweenInterval(seconds);
        _tween.TweenProperty(_panel, "modulate:a", 0.0f, FadeOut);
        _tween.TweenCallback(Callable.From(Next));
    }

    public override void _ExitTree()
    {
        if (_instance == this) _instance = null;
    }
}
