using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using VoiceWish.Wish;

namespace VoiceWish.Ui;

/// <summary>
/// 左上角面板。空白处按住可拖动位置，右下角 ◢ 拖动可改大小，字号跟着面板宽度缩放。
/// 面板上只放按钮（开许愿 / 清空列表 / 撤销 / 清统计 / 收起），不写任何快捷键文字。
/// 行数有上限：愿望只留最新 3 张，念牌统计只留概率最高的 3 张，多出来的折成「…还有 N 张」。
/// </summary>
internal sealed partial class Hud : CanvasLayer
{
    private const int MaxWishRows = 3;
    private const int MaxStatRows = 3;
    private const float MinPanelW = 170f;
    private const float MinPanelH = 64f;
    private const float MaxPanelW = 900f;
    private const float MaxPanelH = 1200f;
    private const float CollapsedWidth = 150f;
    private const float GripSize = 15f;

    private PanelContainer? _panel;
    private PanelContainer? _onboarding;
    private Label? _onboardingText;
    private ResizeGrip? _grip;
    private VBoxContainer? _box;
    private Label? _state;
    private Label? _heard;
    private Button? _collapse;
    private Button? _listen;
    private VBoxContainer? _wishBox;
    private VBoxContainer? _statBox;
    private VBoxContainer? _relicBox;
    private Label? _detail;
    private string _signature = "\u0000";
    private string _statSignature = "\u0000";
    private string _relicSignature = "\u0000";

    /// <summary>所有需要跟随缩放的控件（控件 + 基础字号）。</summary>
    private readonly List<(Control Node, int Base)> _sized = new();

    public bool Collapsed { get; private set; }

    /// <summary>新手提示条上「去选麦克风」按下去要做什么（由 Boot 接）。</summary>
    public Action? OnOpenPicker { get; set; }

    /// <summary>新手提示条上「知道了」按下去要做什么（由 Boot 接：记成看过、写盘）。</summary>
    public Action? OnDismissOnboarding { get; set; }

    public bool OnboardingVisible => _onboarding != null && _onboarding.Visible;

    public Hud()
    {
        Layer = 95;
        Name = "VoiceWishHud";
        Build();
        BuildOnboarding();
    }

    /// <summary>
    ///     左上角那条新手提示：一进游戏就挂在面板上方，直到玩家点「知道了」或者第一次念成功。
    ///     不是弹窗 —— 弹窗要玩家点一下才能继续，第一次装 mod 的人多半连面板在哪都不知道，
    ///     写在那儿一直看得见反而更快。
    /// </summary>
    private void BuildOnboarding()
    {
        var panel = new PanelContainer { Name = "VoiceWishOnboarding", Visible = false };
        panel.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        panel.Position = new Vector2(12f, 10f);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.05f, 0.1f, 0.88f),
            BorderColor = new Color(0.6f, 0.5f, 0.9f, 0.8f),
            ContentMarginLeft = 12,
            ContentMarginRight = 12,
            ContentMarginTop = 9,
            ContentMarginBottom = 9
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(8);
        panel.AddThemeStyleboxOverride("panel", style);

        var box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        box.AddThemeConstantOverride("separation", 7);

        _onboardingText = MakeLabel(13, new Color(0.93f, 0.91f, 1f));
        _onboardingText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _onboardingText.CustomMinimumSize = new Vector2(430f, 0f);

        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 8);

        var pick = MakeButton("去选麦克风", 13, new Color(0.7f, 0.95f, 0.78f), 90f);
        pick.TooltipText = "打开麦克风列表；选完要重启游戏才生效";
        pick.Pressed += () =>
        {
            try { OnOpenPicker?.Invoke(); }
            catch (Exception ex) { Log.Warn("打开麦克风选择失败：" + ex.Message); }
        };

        var ok = MakeButton("知道了", 13, new Color(0.82f, 0.82f, 0.92f), 70f);
        ok.TooltipText = "收起这条提示（以后可以在设置里让它再出现）";
        ok.Pressed += () =>
        {
            HideOnboarding();
            try { OnDismissOnboarding?.Invoke(); }
            catch (Exception ex) { Log.Warn("记录新手提示状态失败：" + ex.Message); }
        };

        row.AddChild(pick);
        row.AddChild(ok);

        box.AddChild(_onboardingText);
        box.AddChild(row);
        panel.AddChild(box);
        AddChild(panel);

        _onboarding = panel;
    }

    public void ShowOnboarding(string text)
    {
        if (_onboarding == null) return;
        if (_onboardingText != null && _onboardingText.Text != text) _onboardingText.Text = text;
        if (!_onboarding.Visible) _onboarding.Visible = true;
    }

    public void HideOnboarding()
    {
        if (_onboarding != null && _onboarding.Visible) _onboarding.Visible = false;
    }

    private void Build()
    {
        _panel = new DragPanel { Name = "VoiceWishPanel" };
        _panel.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        _panel.Position = new Vector2(WishConfig.PanelX, WishConfig.PanelY);
        ((DragPanel)_panel!).Dropped = pos =>
        {
            WishConfig.PanelX = Mathf.Round(pos.X);
            WishConfig.PanelY = Mathf.Round(pos.Y);
            WishConfig.Save();
            PlaceGrip();
        };

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.05f, 0.08f, 0.62f),
            BorderColor = new Color(0.45f, 0.35f, 0.75f, 0.55f),
            ContentMarginLeft = 9,
            ContentMarginRight = 9,
            ContentMarginTop = 5,
            ContentMarginBottom = 5
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(6);
        _panel.AddThemeStyleboxOverride("panel", style);

        _box = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _box.AddThemeConstantOverride("separation", 3);
        _panel.AddChild(_box);

        // ── 标题行：状态 + 收起 ──
        var header = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 4);

        _state = MakeLabel(12, new Color(0.85f, 0.85f, 1f));
        _state.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _state.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _collapse = MakeButton("−", 12, new Color(0.72f, 0.7f, 0.9f), 20);
        _collapse.TooltipText = "收起 / 展开面板";
        _collapse.Pressed += ToggleCollapsed;

        header.AddChild(_state);
        header.AddChild(_collapse);

        // ── 功能行：全是按钮，不写快捷键 ──
        var actions = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        actions.AddThemeConstantOverride("separation", 3);

        _listen = MakeButton("停许愿", 11, new Color(0.62f, 0.9f, 0.68f));
        _listen.TooltipText = "开关语音许愿（关掉后不再识别，面板还留着）";
        _listen.Pressed += ToggleListen;

        var clear = MakeButton("清空", 11, new Color(0.92f, 0.66f, 0.6f));
        clear.TooltipText = "清空全部愿望";
        clear.Pressed += () =>
        {
            var n = WishService.Pending;
            WishService.Clear();
            WishService.ResetUtterance();
            Say.Show(n > 0 ? $"已清空 {n} 条愿望" : "本来就没有愿望", 1.2f);
        };

        var undo = MakeButton("撤销", 11, new Color(0.85f, 0.8f, 0.95f));
        undo.TooltipText = "撤销最后一条愿望";
        undo.Pressed += () =>
        {
            var ok = WishService.RemoveLast();
            WishService.ResetUtterance();
            Say.Show(ok ? "已撤销最后一个愿望" : "没有可撤销的愿望", 1.2f);
        };

        var stat = MakeButton("清统计", 11, new Color(0.8f, 0.82f, 0.9f));
        stat.TooltipText = "清空本场的念牌统计";
        stat.Pressed += () =>
        {
            WishStats.Reset();
            Say.Show("念牌统计已清零", 1.2f);
        };

        actions.AddChild(_listen);
        actions.AddChild(clear);
        actions.AddChild(undo);
        actions.AddChild(stat);

        _heard = MakeLabel(12, new Color(0.7f, 0.9f, 0.75f));
        _heard.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _wishBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _wishBox.AddThemeConstantOverride("separation", 0);

        _relicBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _relicBox.AddThemeConstantOverride("separation", 0);

        _statBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _statBox.AddThemeConstantOverride("separation", 1);

        _detail = MakeLabel(11, new Color(0.88f, 0.84f, 0.72f));
        _detail.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _box.AddChild(header);
        _box.AddChild(actions);
        _box.AddChild(_heard);
        _box.AddChild(_wishBox);
        _box.AddChild(_relicBox);
        _box.AddChild(_statBox);
        _box.AddChild(_detail);
        AddChild(_panel);

        // ── 右下角缩放把手（单独挂，跟着面板走） ──
        _grip = new ResizeGrip
        {
            Name = "VoiceWishResize",
            MouseDefaultCursorShape = Control.CursorShape.Fdiagsize
        };
        _grip.QuerySize = () => _panel?.Size ?? Vector2.Zero;
        _grip.ApplySize = size => ApplyPanelSize(size, persist: false);
        _grip.Finished = () =>
        {
            ApplyPanelSize(_panel?.Size ?? Vector2.Zero, persist: true);
            Say.Show($"面板 {WishConfig.PanelW:0}×{WishConfig.PanelH:0}", 1.0f);
        };
        var gripLabel = new Label
        {
            Text = "◢",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        gripLabel.AddThemeFontSizeOverride("font_size", 13);
        gripLabel.AddThemeColorOverride("font_color", new Color(0.62f, 0.55f, 0.85f, 0.9f));
        gripLabel.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _grip.AddChild(gripLabel);
        AddChild(_grip);

        SetHeard("");
        SetWishes(Array.Empty<CardModel>());
        SetRelicWishes(Array.Empty<RelicModel>());
        SetStats(Array.Empty<(CardModel, int, double)>());
        ApplyCollapsed(WishConfig.Collapsed, persist: false);
        ApplyPanelSize(new Vector2(WishConfig.PanelW, ResolveHeight()), persist: false);
        RefreshListenButton();
    }

    private Label MakeLabel(int baseSize, Color color)
    {
        var label = new Label { Text = "", MouseFilter = Control.MouseFilterEnum.Ignore };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0, 0, 0, 0.8f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        _sized.Add((label, baseSize));
        label.AddThemeFontSizeOverride("font_size", baseSize);
        return label;
    }

    private Button MakeButton(string text, int baseSize, Color color, float minWidth = 0f)
    {
        var button = new Button
        {
            Text = text,
            Flat = true,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            CustomMinimumSize = new Vector2(minWidth, 18)
        };
        button.AddThemeColorOverride("font_color", color);
        _sized.Add((button, baseSize));
        button.AddThemeFontSizeOverride("font_size", baseSize);
        return button;
    }

    /// <summary>按面板宽度重算所有字号（内容由 Boot 每帧重灌，这里只把缓存失效掉）。</summary>
    private void ApplyScale()
    {
        var scale = WishConfig.FontScale;
        foreach (var (node, baseSize) in _sized)
        {
            if (!GodotObject.IsInstanceValid(node)) continue;
            node.AddThemeFontSizeOverride("font_size", Mathf.Max(8, Mathf.RoundToInt(baseSize * scale)));
        }

        _signature = "\u0000";
        _statSignature = "\u0000";
        _relicSignature = "\u0000";
    }

    private float ResolveHeight()
    {
        if (WishConfig.PanelH > 0f) return WishConfig.PanelH;
        if (_panel == null) return 0f;
        return Mathf.Max(_panel.GetCombinedMinimumSize().Y, MinPanelH);
    }

    /// <summary>应用面板尺寸（拖右下角时每帧调；松手时 persist=true 落盘）。</summary>
    private void ApplyPanelSize(Vector2 size, bool persist)
    {
        var w = Mathf.Clamp(size.X, MinPanelW, MaxPanelW);
        var h = size.Y <= 0f ? 0f : Mathf.Clamp(size.Y, MinPanelH, MaxPanelH);

        WishConfig.PanelW = Mathf.Round(w);
        WishConfig.PanelH = h > 0f ? Mathf.Round(h) : 0f;

        if (_panel != null)
        {
            _panel.CustomMinimumSize = new Vector2(w, h);
            _panel.Size = new Vector2(w, h);
        }

        if (_box != null) _box.CustomMinimumSize = new Vector2(Mathf.Max(0f, w - 18f), 0f);

        ApplyScale();
        PlaceGrip();

        if (persist) WishConfig.Save();
    }

    private void PlaceGrip()
    {
        if (_grip == null || _panel == null) return;
        var bottomRight = _panel.Position + _panel.Size;
        _grip.Position = bottomRight - new Vector2(GripSize, GripSize);
        _grip.Size = new Vector2(GripSize, GripSize);
        _grip.Visible = _panel.Visible;
    }

    /// <summary>遗物愿望：只在商店的遗物货位兑现，所以这里只是把挂着的那几条列出来。</summary>
    public void SetRelicWishes(IReadOnlyList<RelicModel> relics)
    {
        if (_relicBox == null) return;

        var signature = string.Join(",", relics.Select(r => r?.Id.Entry ?? "?"));
        if (signature == _relicSignature) return;
        _relicSignature = signature;

        Clear(_relicBox);
        if (relics.Count == 0) return;

        var ordered = relics.Reverse().Take(MaxWishRows).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var relic = ordered[i];
            var row = MakeLabel(11, new Color(0.78f, 0.74f, 0.92f));
            var done = WishService.IsRelicFulfilled(relic);
            row.Text = (i == 0 ? "› " : "  ") + "遗物·" + RelicIndex.DisplayName(relic) + (done ? "  ✓" : "");
            if (done) row.AddThemeColorOverride("font_color", new Color(0.85f, 0.68f, 0.2f));
            row.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            _relicBox.AddChild(row);
        }

        var rest = relics.Count - ordered.Count;
        if (rest > 0) AddMore(_relicBox, rest);
    }

    /// <summary>每帧由 Boot 调，只管「现在该不该显示」。</summary>
    public void Tick(bool masterShow)
    {
        if (_panel == null) return;
        if (_panel.Visible != masterShow) _panel.Visible = masterShow;
        if (_grip != null) _grip.Visible = masterShow;
        if (masterShow) PlaceGrip();
    }

    public void ToggleCollapsed() => ApplyCollapsed(!Collapsed, persist: true);

    /// <summary>面板上的「开许愿 / 停许愿」按钮。</summary>
    public void ToggleListen()
    {
        WishConfig.ListenEnabled = !WishConfig.ListenEnabled;
        WishConfig.Save();
        RefreshListenButton();
        Log.Info($"语音许愿：{(WishConfig.ListenEnabled ? "开" : "停")}");
        Say.Show(WishConfig.ListenEnabled ? "语音许愿：开" : "语音许愿：暂歇", 1.2f);
    }

    /// <summary>外部（快捷键）改过 ListenEnabled 之后刷新按钮文字。</summary>
    public void RefreshListenButton()
    {
        if (_listen == null) return;
        var on = WishConfig.ListenEnabled;
        _listen.Text = on ? "停许愿" : "开许愿";
        _listen.AddThemeColorOverride("font_color", on
            ? new Color(0.62f, 0.9f, 0.68f)
            : new Color(1f, 0.76f, 0.45f));
    }

    public void ApplyCollapsed(bool collapsed, bool persist)
    {
        Collapsed = collapsed;
        if (_heard != null) _heard.Visible = !collapsed;
        if (_wishBox != null) _wishBox.Visible = !collapsed;
        if (_relicBox != null) _relicBox.Visible = !collapsed;
        if (_statBox != null) _statBox.Visible = !collapsed;
        if (_detail != null)
        {
            _detail.Visible = !collapsed;
            if (collapsed) _detail.Text = "";
        }
        if (_collapse != null) _collapse.Text = collapsed ? "＋" : "−";

        if (collapsed)
        {
            ApplyPanelSize(new Vector2(CollapsedWidth, 0f), persist: false);
        }
        else
        {
            ApplyPanelSize(new Vector2(Mathf.Max(WishConfig.PanelW, MinPanelW), WishConfig.PanelH), persist: false);
        }

        if (!persist) return;
        WishConfig.Collapsed = collapsed;
        WishConfig.Save();
        Log.Info($"面板：{(collapsed ? "收起" : "展开")}");
    }

    public void SetState(string text)
    {
        if (_state != null && _state.Text != text) _state.Text = text;
    }

    public void SetHeard(string text)
    {
        if (_heard == null) return;
        var next = string.IsNullOrEmpty(text) ? "" : text;
        if (_heard.Text == next) return;
        _heard.Text = next;
    }

    /// <summary>愿望清单：只列最新 3 张，带各自的当前兑现概率。</summary>
    public void SetWishes(IReadOnlyList<CardModel> cards)
    {
        if (_wishBox == null) return;

        var signature = string.Join(",", cards.Select(c => $"{c?.Id.Entry ?? "?"}:{WishStats.TimesOf(c!)}"));
        if (signature == _signature) return;
        _signature = signature;

        Clear(_wishBox);
        if (cards.Count == 0) return;

        var ordered = cards.Reverse().Take(MaxWishRows).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var card = ordered[i];
            var button = MakeButton((i == 0 ? "› " : "  ") + TitleOf(card) + ChanceText(card), 12,
                new Color(1f, 0.85f, 0.5f));
            button.Alignment = HorizontalAlignment.Left;
            button.Pressed += () => ShowDetail(card);
            _wishBox.AddChild(button);
        }

        var rest = cards.Count - ordered.Count;
        if (rest > 0) AddMore(_wishBox, rest);
    }

    /// <summary>本场念牌：只留概率最高的 3 张，条形长度就是兑现几率。</summary>
    public void SetStats(IReadOnlyList<(CardModel Card, int Times, double Chance)> rows)
    {
        if (_statBox == null) return;

        var signature = string.Join("|", rows.Select(r => $"{r.Card?.Id.Entry}:{r.Times}"));
        if (signature == _statSignature) return;
        _statSignature = signature;

        Clear(_statBox);
        if (rows.Count == 0) return;

        var scale = WishConfig.FontScale;
        var top = rows.OrderByDescending(r => r.Chance).ThenByDescending(r => r.Times).Take(MaxStatRows).ToList();
        foreach (var (card, _, chance) in top)
        {
            var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride("separation", Mathf.RoundToInt(5 * scale));

            var name = MakeLabel(11, chance >= 1.0 ? new Color(1f, 0.9f, 0.55f) : new Color(0.82f, 0.82f, 0.9f));
            name.Text = TitleOf(card);
            name.CustomMinimumSize = new Vector2(Mathf.Round(88 * scale), 0);
            name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

            var bar = new ProgressBar
            {
                MinValue = 0,
                MaxValue = 1,
                Value = chance,
                ShowPercentage = false,
                CustomMinimumSize = new Vector2(Mathf.Round(80 * scale), Mathf.Max(8, Mathf.Round(9 * scale))),
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            bar.AddThemeStyleboxOverride("background", BarStyle(new Color(0.16f, 0.16f, 0.2f, 0.9f)));
            bar.AddThemeStyleboxOverride("fill", BarStyle(chance >= 1.0
                ? new Color(0.85f, 0.68f, 0.2f, 0.95f)
                : new Color(0.45f, 0.42f, 0.78f, 0.95f)));

            var percent = MakeLabel(11, new Color(0.9f, 0.88f, 0.8f));
            percent.Text = chance >= 1.0 ? "100%" : $"{chance * 100:0}%";
            percent.CustomMinimumSize = new Vector2(Mathf.Round(34 * scale), 0);

            row.AddChild(name);
            row.AddChild(bar);
            row.AddChild(percent);
            _statBox.AddChild(row);
        }

        var hidden = rows.Count - top.Count;
        if (hidden > 0) AddMore(_statBox, hidden);
    }

    private void AddMore(VBoxContainer box, int rest)
    {
        var more = MakeLabel(11, new Color(0.62f, 0.62f, 0.7f));
        more.Text = $"　…还有 {rest} 张";
        box.AddChild(more);
    }

    private static void Clear(Node box)
    {
        foreach (var child in box.GetChildren())
        {
            box.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static StyleBoxFlat BarStyle(Color color)
    {
        var style = new StyleBoxFlat { BgColor = color };
        style.SetCornerRadiusAll(2);
        return style;
    }

    private void ShowDetail(CardModel? card)
    {
        if (_detail == null || card == null) return;

        string title;
        string body;
        try
        {
            title = card.Title;
        }
        catch
        {
            title = card.Id.Entry;
        }

        try
        {
            body = Phrase.Clean(card.GetDescriptionForPile(PileType.None));
        }
        catch (Exception ex)
        {
            body = "(无法读取卡牌描述)";
            Log.Warn($"读取卡牌描述失败：{ex.Message}");
        }

        _detail.Text = $"{title}：{body}";
    }

    private static string ChanceText(CardModel? card)
    {
        if (card == null) return "";
        // 显示「再喊一次会是多少」：喊得越多越高，到上限就停住。
        var chance = WishStats.SummonChance(card, 1);
        return $"  下次 {chance * 100:0}%";
    }

    private static string TitleOf(CardModel? card)
    {
        if (card == null) return "?";
        try
        {
            return card.Title;
        }
        catch
        {
            return card.Id.Entry;
        }
    }
}

/// <summary>可拖动的面板：按住空白处拖动，松手时把位置回调出去保存。</summary>
internal sealed partial class DragPanel : PanelContainer
{
    /// <summary>拖动结束时回调，参数是最终左上角坐标。</summary>
    public Action<Vector2>? Dropped;

    private bool _dragging;

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                if (mb.Pressed)
                {
                    _dragging = true;
                    MouseDefaultCursorShape = CursorShape.Move;
                }
                else if (_dragging)
                {
                    _dragging = false;
                    MouseDefaultCursorShape = CursorShape.PointingHand;
                    Dropped?.Invoke(Position);
                }

                AcceptEvent();
                break;

            case InputEventMouseMotion mm when _dragging:
                Position += mm.Relative;
                ClampToViewport();
                AcceptEvent();
                break;
        }
    }

    private void ClampToViewport()
    {
        var view = GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        var pos = Position;
        pos.X = Mathf.Clamp(pos.X, 0f, Mathf.Max(0f, view.X - Size.X));
        pos.Y = Mathf.Clamp(pos.Y, 0f, Mathf.Max(0f, view.Y - Size.Y));
        Position = pos;
    }
}

/// <summary>右下角的缩放把手：按住往右下拖变大，往左上拖变小。位置由 Hud 每帧同步。</summary>
internal sealed partial class ResizeGrip : Control
{
    public Func<Vector2>? QuerySize;
    public Action<Vector2>? ApplySize;
    public Action? Finished;

    private bool _dragging;
    private Vector2 _startSize;
    private Vector2 _startMouse;

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                if (mb.Pressed)
                {
                    _dragging = true;
                    _startSize = QuerySize?.Invoke() ?? Size;
                    _startMouse = GetGlobalMousePosition();
                }
                else if (_dragging)
                {
                    _dragging = false;
                    Finished?.Invoke();
                }

                AcceptEvent();
                break;

            case InputEventMouseMotion when _dragging:
                var delta = GetGlobalMousePosition() - _startMouse;
                var next = new Vector2(_startSize.X + delta.X, _startSize.Y + delta.Y);
                ApplySize?.Invoke(next);
                AcceptEvent();
                break;
        }
    }
}
