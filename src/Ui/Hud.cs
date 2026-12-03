using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace VoiceWish.Ui;

/// <summary>左上角小面板：监听状态、最近听到的内容、愿望列表（可点开看卡牌正文）。</summary>
internal sealed partial class Hud : CanvasLayer
{
    private Label? _state;
    private Label? _heard;
    private VBoxContainer? _wishBox;
    private Label? _detail;
    private string _signature = "\u0000";

    public Hud()
    {
        Layer = 95;
        Name = "VoiceWishHud";
        Build();
    }

    private void Build()
    {
        var panel = new PanelContainer { Name = "VoiceWishPanel" };
        panel.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
        panel.Position = new Vector2(16, 120);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.05f, 0.08f, 0.72f),
            BorderColor = new Color(0.45f, 0.35f, 0.75f, 0.9f),
            ContentMarginLeft = 12,
            ContentMarginRight = 12,
            ContentMarginTop = 8,
            ContentMarginBottom = 8
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(6);
        panel.AddThemeStyleboxOverride("panel", style);

        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 3);
        box.CustomMinimumSize = new Vector2(330, 0);
        panel.AddChild(box);

        _state = MakeLabel(14, new Color(0.85f, 0.85f, 1f));
        _heard = MakeLabel(13, new Color(0.7f, 0.9f, 0.75f));
        var caption = MakeLabel(12, new Color(0.75f, 0.7f, 0.6f));
        caption.Text = "愿望（点击查看卡牌）：";

        _wishBox = new VBoxContainer();
        _wishBox.AddThemeConstantOverride("separation", 1);

        _detail = MakeLabel(12, new Color(0.88f, 0.84f, 0.72f));
        _detail.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        box.AddChild(_state);
        box.AddChild(_heard);
        box.AddChild(caption);
        box.AddChild(_wishBox);
        box.AddChild(_detail);
        AddChild(panel);

        SetHeard("");
        SetWishes(Array.Empty<CardModel>());
    }

    private static Label MakeLabel(int size, Color color)
    {
        var label = new Label { Text = "" };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0, 0, 0, 0.8f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        return label;
    }

    public void SetState(string text)
    {
        if (_state != null) _state.Text = text;
    }

    public void SetHeard(string text)
    {
        if (_heard != null) _heard.Text = string.IsNullOrEmpty(text) ? "听到：（等待语音）" : "听到：" + text;
    }

    public void SetWishes(IReadOnlyList<CardModel> cards)
    {
        if (_wishBox == null) return;

        var signature = string.Join(",", cards.Select(c => c?.Id.Entry ?? "?"));
        if (signature == _signature) return;
        _signature = signature;

        foreach (var child in _wishBox.GetChildren())
        {
            _wishBox.RemoveChild(child);
            child.QueueFree();
        }

        if (cards.Count == 0)
        {
            var empty = MakeLabel(12, new Color(0.6f, 0.6f, 0.65f));
            empty.Text = "（还没有愿望——对着麦克风念卡牌名）";
            _wishBox.AddChild(empty);
            if (_detail != null) _detail.Text = "";
            return;
        }

        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var button = new Button
            {
                Text = $"{i + 1}. {TitleOf(card)}",
                Flat = true,
                Alignment = HorizontalAlignment.Left
            };
            button.AddThemeFontSizeOverride("font_size", 13);
            button.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.5f));
            button.Pressed += () => ShowDetail(card);
            _wishBox.AddChild(button);
        }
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

        _detail.Text = $"{title}\n{body}";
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
