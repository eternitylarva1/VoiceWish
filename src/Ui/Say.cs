using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace VoiceWish.Ui;

/// <summary>
/// 屏幕上方的大字回响：居中的粗体描边大字，带 1.6→1.0 的弹出、粒子爆点和纵向叠放。
/// 排版算法与视觉参数照 Star Runes（SpirePoker.Ui.DustToast / Native.Banner / ToastRules）的做法。
/// </summary>
internal sealed partial class Say : CanvasLayer
{
    private const int MaxStack = 4;
    private const float WidthShare = 0.8f;
    private const float LineHeight = 1.3f;
    private const float StepShare = 0.055f;
    private const float BaseTop = 0.18f;

    /// <summary>金色：许愿成功、兑现。</summary>
    public static readonly Color Gold = new(0.937255f, 0.784314f, 0.317647f);

    /// <summary>米白：中性提示。</summary>
    public static readonly Color Cream = new(1f, 0.964706f, 0.886275f);

    /// <summary>天蓝：识别、听到。</summary>
    public static readonly Color SkyBlue = new(0.529412f, 0.807843f, 0.921569f);

    /// <summary>暗红：没兑现、被拒。</summary>
    public static readonly Color Red = new(0.93f, 0.33f, 0.28f);

    private static Say? _instance;
    private static Font? _font;
    private static Texture2D? _dot;

    private readonly List<(int Start, int Len)> _slots = new();
    private readonly Queue<(string Text, float Seconds, Color Color)> _queue = new();

    public Say()
    {
        Layer = 96;
        Name = "VoiceWishSay";
    }

    public static void Show(string text, float seconds = 2.0f) => ShowColored(text, seconds, Gold);

    /// <summary>彩色版：和 <see cref="Show"/> 分开命名，避免反射按名字取方法时撞重载。</summary>
    public static void ShowColored(string text, float seconds, Color color) => Emit(text, seconds, color, true);

    /// <summary>
    ///     系统级提醒（「改完要重启」这类）：不受「必须在爬塔里」的限制，主菜单/配置面板上也看得到。
    ///     它就是屏幕上方那行大字，不是日志，所以文案要短。
    /// </summary>
    public static void ShowNotice(string text, float seconds = 4.0f) =>
        Emit(text, seconds, Cream, false);

    /// <summary>彩色版的系统提醒，命名同样避开重载。</summary>
    public static void ShowNoticeColored(string text, float seconds, Color color) =>
        Emit(text, seconds, color, false);

    private static void Emit(string text, float seconds, Color color, bool requireRun)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // 愿望类的回响只在真正爬塔时弹（主菜单 / 选角色界面一律不出现）；
        // 「重启生效」这种系统提醒不在此列，否则在配置面板上改完什么都看不到。
        if (requireRun && !RunGate.Active) return;

        var say = _instance;
        if (say == null || !GodotObject.IsInstanceValid(say))
        {
            var tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null) return;
            say = new Say();
            tree.Root.AddChild(say);
            _instance = say;
        }

        say.Spawn(text, Mathf.Max(0.9f, seconds), color);
    }

    private void Spawn(string text, float seconds, Color color)
    {
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return;

        var size = tree.Root.GetViewport().GetVisibleRect().Size;
        if (size.X < 64f || size.Y < 64f) size = new Vector2(1920f, 1080f);

        var px = (int)Mathf.Clamp(size.Y / 22f, 20f, 64f);
        var widthPx = size.X * WidthShare;
        var lines = CountLines(text, px, widthPx);
        var textH = (lines - 1) * px * LineHeight;
        var stepPx = size.Y * StepShare;
        var steps = CountSteps(lines, px, stepPx);

        var start = Place(steps);
        if (start < 0)
        {
            // 四条同时在放就排队，等前一条飘走再上。
            _queue.Enqueue((text, seconds, color));
            return;
        }

        _slots.Add((start, steps));

        var top = BaseTop + StepShare * start;
        var label = MakeBanner(text, px, color, lines > 1);
        label.AnchorTop = top;
        label.AnchorBottom = top;
        label.OffsetTop = -40f;
        label.OffsetBottom = 40f + textH;
        label.PivotOffset = new Vector2(size.X * WidthShare * 0.5f, 40f + textH * 0.5f);
        label.Scale = Vector2.One * 1.6f;
        label.Modulate = Colors.Transparent;
        AddChild(label);

        Burst(new Vector2(size.X * 0.5f, size.Y * top), color);

        var tween = label.CreateTween();
        tween.SetParallel(true);
        tween.TweenProperty(label, "scale", Vector2.One, 0.5f)
            .SetEase(Tween.EaseType.Out)
            .SetTrans(Tween.TransitionType.Expo);
        tween.TweenProperty(label, "modulate:a", 1f, 0.3f).SetEase(Tween.EaseType.Out);
        tween.Chain();
        tween.TweenInterval(seconds);
        tween.Chain();
        tween.TweenProperty(label, "modulate:a", 0f, 0.55f).SetEase(Tween.EaseType.In);
        var from = label.Position;
        tween.TweenProperty(label, "position:y", from.Y - 30f, 0.55f);
        tween.Chain().TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(label)) label.QueueFree();
            _slots.Remove((start, steps));
            Pump();
        }));
    }

    private void Pump()
    {
        if (_queue.Count == 0) return;
        var (text, seconds, color) = _queue.Dequeue();
        Spawn(text, seconds, color);
    }

    /// <summary>找一段连续空槽；放不下返回 -1。</summary>
    private int Place(int len)
    {
        len = Math.Max(1, len);
        for (var i = 0; i + len <= MaxStack; i++)
        {
            var free = true;
            foreach (var (slotStart, slotLen) in _slots)
            {
                if (i < slotStart + slotLen && slotStart < i + len)
                {
                    free = false;
                    break;
                }
            }

            if (free) return i;
        }

        return -1;
    }

    /// <summary>半角按 0.52 em 算，估这一句在给定宽度下会折成几行。</summary>
    private static int CountLines(string text, float fontPx, float widthPx)
    {
        if (string.IsNullOrEmpty(text) || fontPx <= 0f || widthPx <= 0f) return 1;

        var lines = 0;
        foreach (var line in text.Split('\n'))
        {
            float em = 0f;
            foreach (var c in line) em += c < '⺀' ? 0.52f : 1f;
            lines += Math.Max(1, (int)Math.Ceiling(em * fontPx * 1.08f / widthPx));
        }

        return Math.Max(1, lines);
    }

    private static int CountSteps(int lines, float fontPx, float stepPx)
    {
        if (lines <= 1 || stepPx <= 0f) return 1;
        return 1 + (int)Math.Ceiling((lines - 1) * fontPx * LineHeight / stepPx);
    }

    private static Label MakeBanner(string text, int px, Color color, bool wrap)
    {
        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };

        if (wrap)
        {
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            label.AnchorLeft = 0.1f;
            label.AnchorRight = 0.9f;
        }
        else
        {
            label.AnchorLeft = 0f;
            label.AnchorRight = 1f;
        }

        var font = BannerFont();
        if (font != null) label.AddThemeFontOverride("font", font);
        label.AddThemeFontSizeOverride("font_size", px);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.55f));
        label.AddThemeConstantOverride("outline_size", Mathf.Max(6, px / 4));
        return label;
    }

    /// <summary>粗体字：优先当前语言的替身字体，没有就用简体中文的（我们的文案全是中文），再退原版标题字体。</summary>
    private static Font? BannerFont()
    {
        if (_font != null && GodotObject.IsInstanceValid(_font)) return _font;

        try
        {
            var lang = LocManager.Instance?.Language;
            if (!string.IsNullOrEmpty(lang) && FontManager.NeedsFontSubstitution(lang))
            {
                _font = FontManager.GetSubstituteFont(lang, FontType.Bold);
                if (_font != null) return _font;
            }
        }
        catch (Exception e)
        {
            Log.Info($"取替身字体失败（{e.GetType().Name}），换中文兜底");
        }

        try
        {
            _font = FontManager.GetSubstituteFont("zhs", FontType.Bold);
            if (_font != null) return _font;
        }
        catch (Exception e)
        {
            Log.Info($"取中文字体失败：{e.Message}");
        }

        try
        {
            _font = ResourceLoader.Load<Font>("res://themes/spectral_bold_shared.tres");
        }
        catch (Exception e)
        {
            Log.Info($"取原版标题字体失败：{e.Message}");
        }

        return _font;
    }

    /// <summary>文字中心炸一小簇金屑：短促、向下掉，跟大字一起收掉。</summary>
    private void Burst(Vector2 at, Color color)
    {
        try
        {
            var dot = DotTexture();
            if (dot == null) return;

            var particles = new CpuParticles2D
            {
                Position = at,
                Amount = 16,
                Lifetime = 0.7f,
                OneShot = true,
                Explosiveness = 0.95f,
                Direction = new Vector2(0f, -1f),
                Spread = 180f,
                Gravity = new Vector2(0f, 680f),
                InitialVelocityMin = 120f,
                InitialVelocityMax = 260f,
                AngularVelocityMin = -360f,
                AngularVelocityMax = 360f,
                ScaleAmountMin = 0.3f,
                ScaleAmountMax = 0.6f,
                Texture = dot,
                ZIndex = 5,
                Emitting = false
            };

            var ramp = new Gradient();
            ramp.Offsets = new[] { 0f, 0.6f, 1f };
            ramp.Colors = new[] { Colors.White, color, new Color(color, 0f) };
            particles.ColorRamp = ramp;

            AddChild(particles);
            particles.Emitting = true;

            var tween = CreateTween();
            tween.TweenInterval(1.6f);
            tween.TweenCallback(Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(particles)) particles.QueueFree();
            }));
        }
        catch (Exception e)
        {
            Log.Info($"粒子没放出来：{e.Message}");
        }
    }

    /// <summary>24×24 的软光点贴图，运行时画一次就缓存。</summary>
    private static Texture2D? DotTexture()
    {
        if (_dot != null && GodotObject.IsInstanceValid(_dot)) return _dot;

        try
        {
            var img = Image.CreateEmpty(24, 24, false, Image.Format.Rgba8);
            img.Fill(new Color(0f, 0f, 0f, 0f));
            var center = new Vector2(11.5f, 11.5f);
            for (var y = 0; y < 24; y++)
            {
                for (var x = 0; x < 24; x++)
                {
                    var d = new Vector2(x, y).DistanceTo(center) / 11.5f;
                    if (d >= 1f) continue;
                    img.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Pow(1f - d, 1.6f)));
                }
            }

            _dot = ImageTexture.CreateFromImage(img);
        }
        catch (Exception e)
        {
            Log.Info($"光点贴图生成失败：{e.Message}");
        }

        return _dot;
    }

    public override void _ExitTree()
    {
        if (_instance == this) _instance = null;
    }
}
