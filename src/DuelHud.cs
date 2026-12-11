using System;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace SpireDuel;

internal sealed class DuelHud
{
    private sealed record SideView(Label Floor, Label Hp, Label Room);

    private const string TopBar = "res://images/packed/common_ui/top_bar/";
    private const string PositionFile = "user://spireduel/hud-position.cfg";
    internal const string EyeArt = "res://images/packed/common_ui/peek_button.png";
    private static readonly Color Paper = new("#fff6e2");
    private static readonly Color Gold = new("#efc851");
    private static readonly Color Muted = new("#a4b4b1");
    private static readonly Color Hp = new("#ff6960");
    private static readonly Color Floor = new("#c5dbce");
    private static Theme? controlTheme;
    private readonly CanvasLayer layer;
    private readonly SceneTree tree;
    private readonly PanelContainer panel;
    private readonly HBoxContainer header;
    private readonly Button collapseButton;
    private readonly Button compactButton;
    private readonly SideView human;
    private readonly SideView ai;
    private readonly Label seedLabel;
    private readonly Label status;
    private readonly Button? exit;
    private Vector2 preferredPosition;
    private bool dragging;

    internal Button Watch { get; }
    internal Button? Settings { get; }
    internal AdviceSettingsPanel? AdvicePanel { get; }

    internal DuelHud(SceneTree tree, Action toggleWatch, Action? leave, AdviceGuide? guide)
    {
        this.tree = tree;
        layer = new CanvasLayer { Layer = 190 };
        tree.Root.AddChild(layer);
        panel = new PanelContainer
        {
            Position = new Vector2(12, 162), CustomMinimumSize = new Vector2(404, 0),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var layout = new ConfigFile();
        if (layout.Load(PositionFile) == Error.Ok)
            panel.Position = layout.GetValue("duel", "position", panel.Position).AsVector2();
        preferredPosition = panel.Position;
        var frame = PanelArt();
        SetTextureMargins(frame, 55, 43, 91, 32);
        SetContentMargins(frame, 22, 15, 31, 20);
        panel.AddThemeStyleboxOverride("panel", frame);
        layer.AddChild(panel);

        var body = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        body.AddThemeConstantOverride("separation", 5);
        panel.AddChild(body);
        header = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Move,
            TooltipText = DuelText.Get("제목을 끌어서 상태판 이동", "Drag the title to move the panel", "拖动标题以移动状态面板"),
            Theme = ControlTheme(),
        };
        header.GuiInput += DragHeader;
        header.AddThemeConstantOverride("separation", 8);
        body.AddChild(header);
        var title = Text(DuelMod.DisplayName, 23, Gold, FontType.Bold);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(title);
        seedLabel = Text("", 17, Muted);
        header.AddChild(seedLabel);
        collapseButton = CreateButton("", 30, 28, 18, false);
        collapseButton.Icon = GD.Load<Texture2D>("res://images/packed/common_ui/settings_tiny_left_arrow.png");
        collapseButton.IconAlignment = HorizontalAlignment.Center;
        collapseButton.ExpandIcon = true;
        collapseButton.AddThemeConstantOverride("icon_max_width", 15);
        foreach (string style in new[] { "normal", "hover", "pressed", "disabled" })
            SetContentMargins(collapseButton.GetThemeStylebox(style), 5, 2, 5, 2);
        collapseButton.TooltipText = DuelText.Get("{0} 상태판 접기", "Collapse {0}", "折叠 {0}", DuelMod.DisplayName);
        collapseButton.Pressed += () => SetCollapsed(true);
        header.AddChild(collapseButton);

        compactButton = CreateButton(DuelMod.DisplayName, 62, 44, 21, true);
        compactButton.TooltipText = DuelText.Get("{0} 상태판 펼치기", "Expand {0}", "展开 {0}", DuelMod.DisplayName);
        compactButton.Hide();
        compactButton.Pressed += () => SetCollapsed(false);
        layer.AddChild(compactButton);

        human = AddSide(body, DuelText.Get("나", "You", "你"), Paper);
        ai = AddSide(body, "AI", Gold);
        status = Text("", 20, Gold);
        status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        body.AddChild(status);

        var actions = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        actions.AddThemeConstantOverride("separation", 5);
        body.AddChild(actions);
        Watch = CreateButton(DuelText.Get("AI 관전", "Watch AI", "观看 AI"), 176, 46, 22, true);
        Watch.Icon = GD.Load<Texture2D>(EyeArt);
        Watch.ExpandIcon = true;
        Watch.AddThemeConstantOverride("icon_max_width", 24);
        Watch.Pressed += toggleWatch;
        actions.AddChild(Watch);
        if (guide != null)
        {
            Settings = CreateButton(DuelText.Get("설정", "Settings", "设置"), 104, 46, 22, false);
            actions.AddChild(Settings);
        }
        if (leave != null)
        {
            exit = CreateButton(DuelText.Get("대결 취소", "Cancel Duel", "取消对决"), 134, 46, 22, false);
            exit.Pressed += leave;
            exit.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
            body.AddChild(exit);
        }
        if (guide != null && Settings != null)
        {
            AdvicePanel = new AdviceSettingsPanel(layer, guide, Settings);
            Settings.Pressed += AdvicePanel.Open;
        }
        tree.Root.SizeChanged += ClampPosition;
        panel.Resized += ClampPosition;
        ClampPosition();
    }

    internal void Render(Progress player, Progress opponent, string message, string seed, string? exitLabel, bool replaying)
    {
        seedLabel.Text = string.IsNullOrEmpty(seed) ? "" : DuelText.Get("시드 {0}", "Seed {0}", "种子 {0}", seed);
        SetSide(human, player);
        SetSide(ai, opponent);
        status.Text = message;
        Watch.Disabled = opponent.SpectatorOpen == null;
        Watch.Text = opponent.SpectatorOpen == true ? DuelText.Get("관전 접기", "Close View", "关闭观战") : replaying ? DuelText.Get("재도전 관전", "Watch Retry", "观看重试") : DuelText.Get("AI 관전", "Watch AI", "观看 AI");
        Watch.TooltipText = opponent.SpectatorOpen switch
        {
            true => DuelText.Get("AI 관전창 접기", "Close the AI spectator view", "关闭 AI 观战画面"),
            false => DuelText.Get("AI 관전창 열기", "Open the AI spectator view", "打开 AI 观战画面"),
            _ => DuelText.Get("AI 관전창 연결 중", "Connecting to the AI spectator view", "正在连接 AI 观战画面"),
        };
        if (exit != null)
        {
            exit.Visible = exitLabel != null;
            if (exitLabel != null) exit.Text = exitLabel;
        }
        // A container can grow while the wrapped status is laying out. Fit it again
        // once its rows have an available width and when the exit button disappears.
        panel.ResetSize();
    }

    internal void Show(bool show) => layer.Visible = show;

    internal void Remove()
    {
        tree.Root.SizeChanged -= ClampPosition;
        layer.QueueFree();
    }

    private void SetCollapsed(bool collapsed)
    {
        dragging = false;
        panel.Visible = !collapsed;
        compactButton.Visible = collapsed;
        if (!collapsed) panel.ResetSize();
        ClampPosition();
        if (collapsed) compactButton.GrabFocus();
        else collapseButton.GrabFocus();
    }

    private void DragHeader(InputEvent input)
    {
        if (input is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left)
        {
            if (dragging && !button.Pressed) SavePosition();
            dragging = button.Pressed;
            header.AcceptEvent();
        }
        else if (dragging && input is InputEventMouseMotion motion)
        {
            preferredPosition = panel.Position + motion.Relative;
            ClampPosition();
            header.AcceptEvent();
        }
    }

    private void ClampPosition()
    {
        var bounds = tree.Root.GetVisibleRect().Size;
        panel.Position = preferredPosition.Clamp(Vector2.Zero, (bounds - panel.Size).Max(Vector2.Zero));
        compactButton.Position = panel.Position.Clamp(Vector2.Zero, (bounds - compactButton.Size).Max(Vector2.Zero));
    }

    private void SavePosition()
    {
        System.IO.Directory.CreateDirectory(ProjectSettings.GlobalizePath("user://spireduel"));
        var layout = new ConfigFile();
        layout.SetValue("duel", "position", panel.Position);
        _ = layout.Save(PositionFile);
    }

    internal void VerifyDrag()
    {
        if (panel.Size.Y > panel.GetCombinedMinimumSize().Y + 2)
            throw new InvalidOperationException("Duel HUD height should fit its visible rows.");
        Vector2 original = preferredPosition;
        header.EmitSignal(Control.SignalName.GuiInput, new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true });
        header.EmitSignal(Control.SignalName.GuiInput, new InputEventMouseMotion { Relative = new Vector2(32, 26) });
        header.EmitSignal(Control.SignalName.GuiInput, new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false });
        var saved = new ConfigFile();
        if (panel.Position == original || saved.Load(PositionFile) != Error.Ok ||
            saved.GetValue("duel", "position").AsVector2() != panel.Position)
            throw new InvalidOperationException("Duel HUD drag and saved position did not match.");
        GD.Print("[SpireDuel] Duel HUD moved and saved its position by dragging the title");
        preferredPosition = original;
        ClampPosition();
        SavePosition();
    }

    internal void VerifyCollapse()
    {
        collapseButton.EmitSignal(Button.SignalName.Pressed);
        if (panel.Visible || !compactButton.Visible || compactButton.Text != DuelMod.DisplayName ||
            compactButton.Position != panel.Position)
            throw new InvalidOperationException("The duel HUD did not collapse into its icon at the same position.");
    }

    internal void VerifyExpand()
    {
        compactButton.EmitSignal(Button.SignalName.Pressed);
        if (!panel.Visible || compactButton.Visible || !Watch.IsVisibleInTree() || Settings?.IsVisibleInTree() == false)
            throw new InvalidOperationException("The duel HUD did not restore its controls from the icon.");
    }

    private static SideView AddSide(VBoxContainer parent, string name, Color nameColor)
    {
        var row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 7);
        parent.AddChild(row);
        var title = Text(name, 22, nameColor, FontType.Bold);
        title.CustomMinimumSize = new Vector2(37, 0);
        row.AddChild(title);
        row.AddChild(Icon(TopBar + "top_bar_floor.png"));
        var floor = Text("—", 22, Floor);
        floor.CustomMinimumSize = new Vector2(45, 0);
        row.AddChild(floor);
        row.AddChild(Icon(TopBar + "top_bar_heart.png"));
        var hp = Text("—", 22, Hp);
        hp.CustomMinimumSize = new Vector2(75, 0);
        row.AddChild(hp);
        var detail = Text("", 20, Paper);
        detail.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        row.AddChild(detail);
        return new SideView(floor, hp, detail);
    }

    private static void SetSide(SideView side, Progress progress)
    {
        side.Floor.Text = progress.Floor > 0 ? DuelText.Get("{0}층", "Floor {0}", "第 {0} 层", progress.Floor) : "—";
        side.Hp.Text = progress.MaxHp > 0 ? $"{progress.Hp}/{progress.MaxHp}" : "—";
        side.Room.Text = progress.Phase switch
        {
            Phase.Loading or Phase.Ready => DuelText.Get("시작 대기", "Waiting", "等待中"),
            Phase.Cancelled or Phase.Error => DuelText.Get("중단", "Stopped", "已中断"),
            Phase.Defeated => DuelText.Get("사망", "Defeated", "已倒下"),
            Phase.Cleared => DuelText.Get("클리어", "Cleared", "已通过"),
            _ => progress.Room,
        };
    }

    private static TextureRect Icon(string path) => new()
    {
        Texture = GD.Load<Texture2D>(path), CustomMinimumSize = new Vector2(25, 25),
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        MouseFilter = Control.MouseFilterEnum.Ignore,
    };

    internal static Label Text(string text, int size, Color color, FontType font = FontType.Regular)
    {
        var label = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeFontOverride("font", DuelMod.DuelFont(font));
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, .75f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 2);
        return label;
    }

    internal static Button CreateButton(string text, int width, int height, int fontSize, bool primary)
    {
        var button = new Button { Text = text, Theme = ControlTheme(), CustomMinimumSize = new Vector2(width, height) };
        button.AddThemeFontOverride("font", DuelMod.DuelFont(FontType.Bold));
        button.AddThemeFontSizeOverride("font_size", fontSize);
        button.AddThemeColorOverride("font_color", primary ? Gold : Paper);
        button.AddThemeColorOverride("font_hover_color", Paper);
        button.AddThemeColorOverride("font_pressed_color", Paper);
        button.AddThemeColorOverride("font_disabled_color", Muted);
        button.AddThemeColorOverride("font_outline_color", new Color("#152126"));
        button.AddThemeConstantOverride("outline_size", 4);
        var texture = GD.Load<Texture2D>("res://images/ui/reward_screen/reward_item_button.png");
        button.AddThemeStyleboxOverride("normal", ButtonArt(texture, primary ? new Color("#dce7ed") : new Color("#b4c0c4")));
        button.AddThemeStyleboxOverride("hover", ButtonArt(texture, Colors.White));
        button.AddThemeStyleboxOverride("pressed", ButtonArt(texture, new Color("#a2c5d2")));
        button.AddThemeStyleboxOverride("disabled", ButtonArt(texture, new Color("#737a7f")));
        var focus = new StyleBoxFlat { DrawCenter = false, BorderColor = Gold };
        focus.SetBorderWidthAll(2);
        focus.SetCornerRadiusAll(5);
        button.AddThemeStyleboxOverride("focus", focus);
        return button;
    }

    internal static Theme ControlTheme()
    {
        if (controlTheme != null) return controlTheme;
        var theme = new Theme();
        var tooltip = PanelArt();
        SetTextureMargins(tooltip, 22, 14, 28, 13);
        SetContentMargins(tooltip, 12, 7, 16, 9);
        theme.SetStylebox("panel", "TooltipPanel", tooltip);
        theme.SetFont("font", "TooltipLabel", DuelMod.DuelFont(FontType.Regular));
        theme.SetFontSize("font_size", "TooltipLabel", 19);
        theme.SetColor("font_color", "TooltipLabel", Paper);
        controlTheme = theme;
        return theme;
    }

    internal static StyleBoxTexture PanelArt() => new()
    {
        Texture = GD.Load<Texture2D>("res://images/ui/hover_tip.png"),
    };

    private static StyleBoxTexture ButtonArt(Texture2D texture, Color tint)
    {
        var style = new StyleBoxTexture { Texture = texture, ModulateColor = tint };
        SetContentMargins(style, 20, 5, 20, 5);
        return style;
    }

    private static void SetTextureMargins(StyleBoxTexture style, int left, int top, int right, int bottom)
    {
        style.SetTextureMargin(Side.Left, left);
        style.SetTextureMargin(Side.Top, top);
        style.SetTextureMargin(Side.Right, right);
        style.SetTextureMargin(Side.Bottom, bottom);
    }

    private static void SetContentMargins(StyleBox style, int left, int top, int right, int bottom)
    {
        style.SetContentMargin(Side.Left, left);
        style.SetContentMargin(Side.Top, top);
        style.SetContentMargin(Side.Right, right);
        style.SetContentMargin(Side.Bottom, bottom);
    }
}
