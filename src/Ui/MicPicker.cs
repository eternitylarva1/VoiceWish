using System;
using System.Collections.Generic;
using Godot;
using VoiceWish.Voice;
using VoiceWish.Wish;

namespace VoiceWish.Ui;

/// <summary>
/// 选麦克风的小窗（设置面板 → 声音 → 选择麦克风）。
/// 列出系统里所有的输入设备，点一下只写进配置，重启游戏后生效。
/// 为什么不当场切：游戏的音频后端是 MegaCrit 换过的 FMOD 驱动，采集流开着的时候
/// 调 AudioServer.SetInputDevice 会让驱动拆掉旧端点再建新的，混音线程还在读旧对象，
/// 直接原生访问违例（进程消失、日志断在半句、C# 侧拦不到）。实测两台机器上必崩。
/// 开机路径是安全的：先按配置切设备、再开流，那时候还没有任何采集流。
/// 之所以自己画：BaseLib 的下拉框只吃 enum，设备名是动态字符串，塞不进去。
/// </summary>
internal sealed partial class MicPicker : CanvasLayer
{
    private const float PanelWidth = 520f;

    private static MicPicker? _instance;

    private PanelContainer? _panel;
    private VBoxContainer? _list;
    private Label? _current;
    private Label? _hint;
    private bool _built;

    public MicPicker()
    {
        Layer = 95;
        Name = "VoiceWishMicPicker";
    }

    /// <summary>配置面板里点按钮时调用。</summary>
    public static void Open()
    {
        // 每次打开都重建：第一次能列、第二次空白的原因出在「复用同一个已经排过版的窗口」上，
        // 干脆不复用 —— 关掉就整只释放，下次按第一次那条路重新搭一遍。
        if (_instance != null && GodotObject.IsInstanceValid(_instance))
        {
            _instance.QueueFree();
            _instance = null;
        }

        var picker = Ensure();
        if (picker == null) return;
        picker._panel!.Visible = true;
    }

    private static MicPicker? Ensure()
    {
        if (_instance != null && GodotObject.IsInstanceValid(_instance)) return _instance;

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return null;

        var picker = new MicPicker();
        tree.Root.AddChild(picker);
        picker.Build();
        _instance = picker;
        return picker;
    }

    private void Build()
    {
        if (_built) return;
        _built = true;

        var viewport = GetViewport().GetVisibleRect().Size;
        var width = Mathf.Min(PanelWidth, viewport.X - 80f);

        _panel = new PanelContainer { Name = "VoiceWishMicPickerPanel" };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.04f, 0.05f, 0.07f, 0.94f),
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

        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(box);

        // 标题行
        var header = new HBoxContainer();
        box.AddChild(header);
        var title = MakeLabel("选择麦克风", 18, new Color(0.9f, 0.88f, 1f));
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);

        var rescan = new Button
        {
            Text = "重新扫描",
            TooltipText = "插拔麦克风之后点一下（Godot 只在启动时列一次设备）",
            CustomMinimumSize = new Vector2(0f, 28f)
        };
        rescan.AddThemeFontSizeOverride("font_size", 13);
        rescan.Pressed += Refresh;
        header.AddChild(rescan);

        var close = new Button
        {
            Text = "×",
            Flat = true,
            TooltipText = "关掉",
            CustomMinimumSize = new Vector2(26f, 26f)
        };
        close.AddThemeFontSizeOverride("font_size", 18);
        close.Pressed += Close;
        header.AddChild(close);

        _current = MakeLabel("现在用的是：—", 13, new Color(0.72f, 0.7f, 0.82f));
        box.AddChild(_current);

        box.AddChild(Divider());

        // 设备列表（可滚）—— 给一个固定高度：不然列表靠内容撑，
        // 行是 Refresh 里后加的，容器不会跟着长高，第二次打开就成了看不见的空窗。
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(width - 40f, 240f),
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        box.AddChild(scroll);

        _list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _list.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(_list);

        box.AddChild(Divider());

        _hint = MakeLabel("点一支记进配置，重启游戏后生效（运行中切设备会让游戏崩溃，所以这里不当场切换）。", 11, new Color(0.55f, 0.55f, 0.65f));
        _hint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        box.AddChild(_hint);

        _panel.ResetSize();
        var size = _panel.GetCombinedMinimumSize();
        _panel.Position = new Vector2(
            Mathf.Max(20f, (viewport.X - size.X) * 0.5f),
            Mathf.Max(60f, (viewport.Y - size.Y) * 0.28f));

        Refresh();
    }

    /// <summary>重扫设备并重排列表：第一行「系统默认」，后面是系统里那几支。</summary>
    private void Refresh()
    {
        if (_list == null) return;

        foreach (var child in _list.GetChildren())
        {
            _list.RemoveChild(child);
            child.QueueFree();
        }

        var devices = new List<string>(MicCapture.Devices());
        // Godot 的列表里第一项通常就是 "Default"，那是「跟随系统」，单独一行更清楚
        devices.RemoveAll(MicCapture.IsDefaultDevice);

        Log.Info($"选择麦克风：列出 {devices.Count} 支（当前 {MicCapture.CurrentDevice}）");
        var saved = WishConfig.InputDevice;
        var current = MicCapture.CurrentDevice;
        _current!.Text = $"现在用的是：{CurrentDeviceText(saved, current)}";

        AddRow("", "系统默认（跟随 Windows）", current, MicCapture.IsDefaultDevice(saved));
        foreach (var device in devices)
        {
            AddRow(device, device, current, string.Equals(saved, device, StringComparison.Ordinal));
        }

        if (devices.Count == 0)
        {
            var empty = MakeLabel("系统里一支输入设备都没列出来。先查 Windows 隐私设置里「允许桌面应用访问麦克风」。",
                12, new Color(0.85f, 0.55f, 0.55f));
            empty.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _list.AddChild(empty);
        }

        Log.Info($"选择麦克风：列表里 {_list.GetChildCount()} 行（面板高 {(int)(_panel?.Size.Y ?? 0f)}）");

        _panel?.ResetSize();
    }

    private void AddRow(string value, string label, string current, bool saved)
    {
        var inUse = MicCapture.IsDefaultDevice(value)
            ? MicCapture.IsDefaultDevice(current)
            : string.Equals(value, current, StringComparison.Ordinal);

        var prefix = saved ? "● " : (inUse ? "· " : "　");
        var button = new Button
        {
            Text = prefix + label,
            Alignment = HorizontalAlignment.Left,
            TooltipText = inUse ? "现在正在用这支" : (saved ? "配置里记的是这支（重启后用它）" : "点一下记下这支，重启游戏后生效"),
            CustomMinimumSize = new Vector2(0f, 30f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Disabled = saved
        };
        button.AddThemeFontSizeOverride("font_size", 14);
        button.Pressed += () => Choose(value);
        _list!.AddChild(button);
    }

    private static string CurrentDeviceText(string saved, string current)
    {
        var now = MicCapture.IsDefaultDevice(current) ? "系统默认" : current;
        if (MicCapture.IsDefaultDevice(saved)) return $"{now}（跟随系统）";
        return string.Equals(saved, current, StringComparison.Ordinal) ? now : $"{now}（配置里记的是 {saved}）";
    }

    /// <summary>
    ///     选中一支：只写配置，不碰运行中的音频设备，重启游戏后生效。
    ///     以前的版本在这里当场 SetInputDevice + 重启采集流，会让 FMOD 音频驱动原生崩溃，
    ///     整局连同存档一起没了 —— 那点「不用重启」的便利不值得。
    /// </summary>
    private void Choose(string value)
    {
        var target = MicCapture.IsDefaultDevice(value) ? "" : value.Trim();
        WishConfig.InputDevice = target;
        WishConfig.Save();

        var shown = target.Length == 0 ? "系统默认" : target;
        Log.Info($"选了麦克风（重启游戏后生效）：{shown}");
        if (_hint != null)
            _hint.Text = $"已记下 {shown}。重启游戏后才会用它 —— 运行中切设备会让游戏崩溃，所以这里不当场切换。";
        // 和采集后端一样：要重启就用屏幕上方的大字说，别只写在这块面板的小字里。
        Say.ShowNotice("已记下麦克风 —— 重启游戏后生效");

        Refresh();
    }

    private static Control Divider() => new ColorRect
    {
        Color = new Color(0.45f, 0.35f, 0.75f, 0.35f),
        CustomMinimumSize = new Vector2(0f, 1f)
    };

    private static Label MakeLabel(string text, int size, Color color)
    {
        var label = new Label { Text = text };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, 0.9f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        return label;
    }

    /// <summary>关掉：整只释放，下次 Open 从头搭一遍（不吃复用窗口的亏）。</summary>
    private void Close()
    {
        if (_panel != null) _panel.Visible = false;
        if (_instance == this) _instance = null;
        QueueFree();
    }

    public override void _ExitTree()
    {
        if (_instance == this) _instance = null;
    }
}
