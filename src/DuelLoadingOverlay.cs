using System;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace SpireDuel;

internal sealed class DuelLoadingOverlay
{
    private readonly CanvasLayer layer;
    private readonly Control cover;
    private readonly Label heading;
    private readonly Label detail;
    private readonly ProgressBar activity;
    private readonly Button cancel;
    private readonly Button? retry;
    private bool closing;

    internal DuelLoadingOverlay(SceneTree tree, Action onCancel, Action? onRetry = null)
    {
        using var screenshot = tree.Root.GetTexture().GetImage();
        layer = new CanvasLayer { Layer = 240 };
        tree.Root.AddChild(layer);
        cover = new Control { MouseFilter = Control.MouseFilterEnum.Stop };
        layer.AddChild(cover);
        cover.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        if (!screenshot.IsEmpty())
        {
            var backdrop = new TextureRect
            {
                Texture = ImageTexture.CreateFromImage(screenshot),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            cover.AddChild(backdrop);
            backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }
        var shade = new ColorRect { Color = new Color("#132026b8"), MouseFilter = Control.MouseFilterEnum.Ignore };
        cover.AddChild(shade);
        shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Pass };
        cover.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(478, 0), MouseFilter = Control.MouseFilterEnum.Stop };
        var frame = DuelHud.PanelArt();
        frame.SetTextureMargin(Side.Left, 55);
        frame.SetTextureMargin(Side.Top, 43);
        frame.SetTextureMargin(Side.Right, 91);
        frame.SetTextureMargin(Side.Bottom, 32);
        frame.SetContentMargin(Side.Left, 30);
        frame.SetContentMargin(Side.Top, 24);
        frame.SetContentMargin(Side.Right, 40);
        frame.SetContentMargin(Side.Bottom, 27);
        panel.AddThemeStyleboxOverride("panel", frame);
        center.AddChild(panel);
        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 12);
        panel.AddChild(rows);
        heading = MakeLabel(DuelText.Get("대결 준비 중", "Preparing Duel", "正在准备对决"), 32, new Color("#efc851"), FontType.Bold);
        rows.AddChild(heading);
        detail = MakeLabel(DuelText.Get("AI를 연결하고 있습니다.", "Connecting to the AI.", "正在连接 AI。"), 22, new Color("#fff6e2"), FontType.Regular);
        detail.CustomMinimumSize = new Vector2(340, 0);
        detail.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        rows.AddChild(detail);
        activity = new ProgressBar
        {
            Indeterminate = true, ShowPercentage = false, CustomMinimumSize = new Vector2(0, 7),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        activity.AddThemeStyleboxOverride("background", new StyleBoxFlat { BgColor = new Color("#101c20") });
        activity.AddThemeStyleboxOverride("fill", new StyleBoxFlat { BgColor = new Color("#dbac42") });
        rows.AddChild(activity);
        cancel = DuelHud.CreateButton(DuelText.Get("대결 취소", "Cancel Duel", "取消对决"), 134, 43, 21, false);
        cancel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
        cancel.Pressed += onCancel;
        var buttons = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        rows.AddChild(buttons);
        if (onRetry != null)
        {
            retry = DuelHud.CreateButton(DuelText.Get("다시 시도", "Retry", "重试"), 134, 43, 21, false);
            retry.Pressed += onRetry;
            retry.Hide();
            buttons.AddChild(retry);
        }
        buttons.AddChild(cancel);
    }

    internal void Update(bool embarking, bool failed, string message, bool restarting = false, bool retryAllowed = false)
    {
        if (closing) return;
        heading.Text = failed ? DuelText.Get("대결을 시작하지 못했습니다", "Could not start the duel", "无法开始对决") : DuelText.Get("대결 준비 중", "Preparing Duel", "正在准备对决");
        detail.Text = failed ? message : restarting ? DuelText.Get("AI 연결을 다시 시도하고 있습니다.", "Retrying the AI connection.", "正在重新连接 AI。") :
            embarking ? DuelText.Get("첨탑에 입장하고 있습니다.", "Entering the Spire.", "正在进入尖塔。") : DuelText.Get("AI를 연결하고 있습니다.", "Connecting to the AI.", "正在连接 AI。");
        activity.Visible = !failed;
        cancel.Visible = failed || !embarking;
        cancel.Text = failed ? DuelText.Get("메인 메뉴", "Main Menu", "主菜单") : DuelText.Get("대결 취소", "Cancel Duel", "取消对决");
        if (retry != null) retry.Visible = failed && retryAllowed;
    }

    internal void ShowCombatReplayLoad()
    {
        heading.Text = DuelText.Get("전투 재도전 준비 중", "Preparing Combat Retry", "正在准备重试战斗");
        detail.Text = DuelText.Get("전투 시작 상태를 불러오고 있습니다.", "Restoring the start of combat.", "正在恢复战斗初始状态。");
        cancel.Hide();
    }

    internal void Close(bool fade)
    {
        if (closing) return;
        closing = true;
        cover.MouseFilter = Control.MouseFilterEnum.Ignore;
        if (!fade)
        {
            layer.QueueFree();
            return;
        }
        var transition = cover.CreateTween();
        transition.TweenProperty(cover, "modulate:a", 0.0f, .22);
        transition.Finished += layer.QueueFree;
    }

    private static Label MakeLabel(string value, int size, Color color, FontType type)
    {
        var label = new Label { Text = value, HorizontalAlignment = HorizontalAlignment.Center };
        label.AddThemeFontOverride("font", DuelMod.DuelFont(type));
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }
}
