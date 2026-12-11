using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;

namespace SpireDuel;

internal sealed class DuelReviewPanel
{
    private static readonly Color Parchment = new("#fff2d7");
    private static readonly Color Ink = new("#e4d0b3");
    private static readonly Color FadedInk = new("#c4a78a");
    private static readonly Color Gold = new("#f5c65a");
    private static readonly Color Gain = new("#b6d5a2");
    private static readonly Color Loss = new("#ff7669");
    internal Control Container { get; }

    internal DuelReviewPanel(NGameOverScreen screen, DuelReview review)
    {
        var content = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        Container = content;
        screen.GetNode<Control>("%Ui").AddChild(content);
        content.OffsetLeft = 40;
        content.OffsetRight = 550;
        content.SetAnchorAndOffset(Side.Bottom, .967f, 0);
        content.SetAnchorAndOffset(Side.Top, .596f, 0);
        content.AddThemeConstantOverride("separation", 10);
        var summary = screen.GetNode<Control>("%RunSummaryContainer");
        content.Visible = summary.Visible;
        summary.VisibilityChanged += () => content.Visible = summary.Visible;

        var header = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 11);
        content.AddChild(header);
        AddRule(header, fadesIn: true);
        var title = DuelHud.Text(DuelText.Get("승률 복기", "Run Review", "胜率复盘"), 26, Parchment, FontType.Bold);
        title.TooltipText = DuelText.Get("전투는 내 턴 시작부터 다음 내 턴 시작까지, 그 밖의 상황은 선택 하나씩 비교합니다.",
            "Combat compares one player-turn start to the next. Elsewhere, each choice is scored individually.",
            "战斗比较相邻两个玩家回合的开始时刻，其他场景逐个比较选择。");
        title.MouseFilter = Control.MouseFilterEnum.Pass;
        header.AddChild(title);
        AddRule(header, fadesIn: false);

        if (review.BiggestRise == null && review.BiggestFall == null)
        {
            var empty = DuelHud.Text(review.Compared == 0 ? DuelText.Get("아직 복기할 기록이 없다.", "There are no choices to review yet.", "暂无可复盘的选择。") :
                DuelText.Get("AI 추천과 다른 선택에서 큰 승률 변화가 없었다.", "Choices that differed from the AI’s advice had no major swings.", "与 AI 建议不同的选择未带来明显的胜率变化。"), 20, FadedInk);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            content.AddChild(empty);
            return;
        }

        var scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        content.AddChild(scroll);
        var bar = scroll.GetVScrollBar();
        bar.AddThemeStyleboxOverride("scroll", ScrollStyle(new Color("#2d190f")));
        bar.AddThemeStyleboxOverride("grabber", ScrollStyle(new Color("#835f3d")));
        bar.AddThemeStyleboxOverride("grabber_highlight", ScrollStyle(new Color("#b08b5b")));
        bar.AddThemeStyleboxOverride("grabber_pressed", ScrollStyle(new Color("#b08b5b")));

        var inset = new MarginContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        inset.AddThemeConstantOverride("margin_left", 10);
        inset.AddThemeConstantOverride("margin_right", 10);
        scroll.AddChild(inset);
        var entries = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        entries.AddThemeConstantOverride("separation", 9);
        inset.AddChild(entries);
        if (review.BiggestRise is { } rise)
            AddMoment(entries, rise, DuelText.Get("가장 크게 오른 순간", "Biggest Gain", "最大提升"), "+", Gain);
        if (review.BiggestRise != null && review.BiggestFall != null)
            entries.AddChild(new ColorRect
            {
                Color = new Color("#b2926848"), CustomMinimumSize = new Vector2(0, 1),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            });
        if (review.BiggestFall is { } fall)
            AddMoment(entries, fall, DuelText.Get("가장 크게 떨어진 순간", "Biggest Drop", "最大下降"), "−", Loss);
    }

    private static void AddMoment(VBoxContainer entries, DuelReview.Moment moment, string title, string sign, Color color)
    {
        var entry = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        entry.AddThemeConstantOverride("separation", 3);
        entries.AddChild(entry);

        var heading = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        heading.AddThemeConstantOverride("separation", 12);
        entry.AddChild(heading);
        var caption = DuelHud.Text(title, 22, Parchment, FontType.Bold);
        caption.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        heading.AddChild(caption);
        heading.AddChild(DuelHud.Text($"{sign}{System.Math.Abs(moment.Change) * 100:F1}%p", 22, color, FontType.Bold));

        string turn = moment.Turn > 0 ? DuelText.Get(" · {0}턴", " · Turn {0}", " · 第 {0} 回合", moment.Turn) : "";
        string room = string.IsNullOrEmpty(moment.Context) ? "" : $" · {moment.Context}";
        var location = DuelHud.Text(DuelText.Get("{0}층{1}{2}", "Floor {0}{1}{2}", "第 {0} 层{1}{2}", moment.Floor, room, turn), 20, Ink);
        location.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        entry.AddChild(location);

        var choices = new RichTextLabel
        {
            FitContent = true, ScrollActive = false, MouseFilter = Control.MouseFilterEnum.Ignore,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        choices.AddThemeFontOverride("normal_font", DuelMod.DuelFont(FontType.Regular));
        choices.AddThemeFontSizeOverride("normal_font_size", 20);
        choices.AddThemeColorOverride("default_color", Ink);
        entry.AddChild(choices);
        bool korean = DuelText.Language == "kor" && moment.Language == "kor";
        if (moment.IsCombatTurn)
        {
            choices.PushColor(FadedInk);
            choices.AddText(DuelText.Get("이 턴의 첫 차이", "First differing choice this turn", "本回合首个不同的选择"));
            choices.Pop();
            choices.AddText("\n");
        }
        if (moment.DiffersFromRecommendation)
        {
            choices.AddText(korean ? "AI는 " : DuelText.Get("AI 추천  ", "AI recommendation    ", "AI 建议  "));
            choices.PushColor(Gold);
            choices.AddText(moment.Recommendation!);
            choices.Pop();
            choices.AddText(korean ? "하길 권했다.\n" : "\n");
        }
        choices.AddText(korean ? $"나는 {moment.Action}했다." :
            DuelText.Get("내 선택  {0}", "Your choice    {0}", "你的选择  {0}", moment.Action));
        entry.AddChild(DuelHud.Text(DuelText.Get("예상 승률  {0:F1}% → {1:F1}%", "Estimated win chance  {0:F1}% → {1:F1}%", "预计胜率  {0:F1}% → {1:F1}%", moment.Before * 100, moment.After * 100), 18, FadedInk));
    }

    private static void AddRule(HBoxContainer heading, bool fadesIn)
    {
        var edge = new Color("#b69a70");
        var transparent = new Color(edge, 0f);
        var gradient = new Gradient
        {
            Colors = fadesIn ? [transparent, edge] : [edge, transparent],
        };
        heading.AddChild(new TextureRect
        {
            Texture = new GradientTexture2D { Gradient = gradient, Width = 128, Height = 2 },
            CustomMinimumSize = new Vector2(0, 2), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });
    }

    private static StyleBoxFlat ScrollStyle(Color color)
    {
        var style = new StyleBoxFlat { BgColor = color, ContentMarginLeft = 3, ContentMarginRight = 3 };
        style.SetCornerRadiusAll(3);
        return style;
    }
}
