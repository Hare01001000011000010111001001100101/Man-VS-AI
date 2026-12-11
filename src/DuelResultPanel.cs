using System;
using Godot;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;

namespace SpireDuel;

internal sealed class DuelResultPanel
{
    private readonly VBoxContainer rows;
    private readonly Label heading;
    private readonly NScoreLine firstLine;
    private readonly NScoreLine secondLine;
    private readonly Label replayStatus;
    internal Button WatchRetry { get; }
    internal Button PlayRetry { get; }
    internal bool IsOpen => GodotObject.IsInstanceValid(rows) && rows.IsVisibleInTree();
    internal Control Container => rows;
    internal Rect2 Bounds => rows.GetGlobalRect();

    internal DuelResultPanel(NGameOverScreen screen, Action watchMyDeath, Action tryAiDeath)
    {
        var summary = screen.GetNode<Control>("%RunSummaryContainer");
        rows = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rows.AddThemeConstantOverride("separation", 12);
        screen.GetNode<Control>("%Ui").AddChild(rows);
        rows.SetAnchorAndOffset(Side.Right, 1f, -38);
        rows.SetAnchorAndOffset(Side.Left, 1f, -494);
        rows.SetAnchorAndOffset(Side.Bottom, .5f, 315);
        rows.SetAnchorAndOffset(Side.Top, .5f, -4);
        summary.VisibilityChanged += () => rows.Visible = summary.Visible;

        heading = DuelHud.Text("", 34, new Color("#f5c65a"), FontType.Bold);
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        rows.AddChild(heading);
        firstLine = AddScoreLine();
        secondLine = AddScoreLine();

        replayStatus = DuelHud.Text("", 22, new Color("#fff2d7"));
        replayStatus.HorizontalAlignment = HorizontalAlignment.Center;
        rows.AddChild(replayStatus);
        WatchRetry = AddButton(watchMyDeath);
        PlayRetry = AddButton(tryAiDeath);
    }

    private NScoreLine AddScoreLine()
    {
        var scene = GD.Load<PackedScene>("res://scenes/screens/game_over_screen/score_line.tscn");
        var line = scene.Instantiate<NScoreLine>();
        line.CustomMinimumSize = new Vector2(430, 40);
        line.Modulate = Colors.White;
        line.GetNode<TextureRect>("%Icon").Hide();
        rows.AddChild(line);
        return line;
    }

    private static void SetScoreLine(NScoreLine line, string label, string value)
    {
        var left = line.GetNode<MegaLabel>("%Label");
        var right = line.GetNode<MegaLabel>("%Score");
        if (left.Text != label) left.SetTextAutoSize(label);
        if (right.Text != value) right.SetTextAutoSize(value);
    }

    private Button AddButton(Action action)
    {
        var button = DuelHud.CreateButton("", 0, 45, 21, true);
        button.Pressed += action;
        rows.AddChild(button);
        return button;
    }

    internal void Render(string result, string primary, string secondary, string replay, int? playerDeath,
        int? aiDeath, bool busy)
    {
        heading.Text = "Man VS AI  ·  " + result;
        SetScoreLine(firstLine, DuelText.Get("나", "You", "你"), primary);
        SetScoreLine(secondLine, "AI", secondary);
        replayStatus.Text = replay;
        replayStatus.Visible = replay.Length != 0;
        WatchRetry.Visible = playerDeath.HasValue;
        WatchRetry.Text = DuelText.Get("내가 사망한 {0}층 AI에게 재도전시키기.", "Let the AI retry your floor {0}.", "让 AI 重试你倒下的第 {0} 层", playerDeath);
        WatchRetry.Disabled = busy;
        PlayRetry.Visible = aiDeath.HasValue;
        PlayRetry.Text = DuelText.Get("AI가 사망한 {0}층 직접 해보기.", "Retry the AI’s floor {0} yourself.", "亲自挑战 AI 倒下的第 {0} 层", aiDeath);
        PlayRetry.Disabled = busy;
    }

    internal void Remove()
    {
        if (GodotObject.IsInstanceValid(rows)) rows.QueueFree();
    }
}
