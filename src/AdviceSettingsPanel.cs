using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace SpireDuel;

internal sealed class AdviceSettingsPanel
{
    private const string UiArt = "res://images/packed/common_ui/";
    private const string Atlas = "res://images/atlases/ui_atlas.sprites/";
    private static readonly Color Paper = new("#fff6e2");
    private readonly AdviceGuide guide;
    private readonly Button opener;
    private readonly Control screen;
    private readonly CheckBox enabled;
    private readonly CheckBox solo;
    private readonly CheckBox always;
    private readonly CheckBox limited;
    private readonly NBackButton back;
    private readonly VBoxContainer adviceRows;
    private readonly VBoxContainer speedRows;
    private readonly (Button Button, TextureRect Outline) adviceTab;
    private readonly (Button Button, TextureRect Outline) speedTab;
    private readonly List<(DuelMod.AiDelay Delay, HSlider Slider, Label Value)> delayControls = new();

    internal AdviceSettingsPanel(CanvasLayer layer, AdviceGuide guide, Button opener)
    {
        this.guide = guide;
        this.opener = opener;
        screen = new Control { Visible = false, Theme = DuelHud.ControlTheme() };
        layer.AddChild(screen);
        screen.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var background = new TextureRect
        {
            Texture = new GradientTexture2D
            {
                Width = 512, Height = 288, Fill = GradientTexture2D.FillEnum.Linear,
                FillFrom = new Vector2(0, 1), FillTo = new Vector2(1, 0),
                Gradient = new Gradient
                {
                    Offsets = new[] { 0f, .64f, 1f },
                    Colors = new[] { new Color("#192127"), new Color("#151316"), new Color("#3f2817") },
                },
            },
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        screen.AddChild(background);
        background.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var rows = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rows.AddThemeConstantOverride("separation", 16);
        screen.AddChild(rows);
        rows.AnchorLeft = .235f;
        rows.AnchorRight = .765f;
        rows.OffsetTop = 72;
        var tabs = new HBoxContainer();
        tabs.AddThemeConstantOverride("separation", 10);
        rows.AddChild(tabs);
        var tabArt = GD.Load<Texture2D>(UiArt + "settings_tab_selected.png");
        var tabStroke = GD.Load<Texture2D>(UiArt + "settings_tab_stroke.png");
        adviceTab = AddTab(tabs, DuelText.Get("조언", "Advice", "建议"), tabArt, tabStroke);
        speedTab = AddTab(tabs, DuelText.Get("AI 행동 간격", "AI action delays", "AI 行动间隔"), tabArt, tabStroke);
        adviceRows = new VBoxContainer();
        speedRows = new VBoxContainer { Visible = false };
        rows.AddChild(adviceRows);
        rows.AddChild(speedRows);
        adviceTab.Button.Pressed += () => SelectTab(showDelays: false);
        speedTab.Button.Pressed += () => SelectTab(showDelays: true);

        enabled = AddToggle(adviceRows, DuelText.Get("조언", "Advice", "建议"), 0, (settings, value) => settings with { Enabled = value });
        solo = AddToggle(adviceRows, DuelText.Get("일반 싱글플레이에서도 조언받기", "Advice in regular single-player", "普通单人模式也可寻求建议"), 24,
            (settings, value) => settings with { SoloEnabled = value });
        always = AddToggle(adviceRows, DuelText.Get("상시 조언", "Automatic Advice", "自动建议"), 24, (settings, value) => settings with { Always = value });
        always.TooltipText = DuelText.Get("선택지가 바뀔 때마다 횟수 제한 없이 자동으로 조언합니다.", "Shows advice automatically as choices change, with no usage limit.", "选项改变时自动显示建议，不限次数。");
        limited = AddToggle(adviceRows, DuelText.Get("수동 조언 횟수 제한 (런당 {0}회)", "Limit manual advice ({0} per run)", "限制手动建议（每局 {0} 次）", AdviceSettings.RunLimit), 24,
            (settings, value) => settings with { Limited = value });
        foreach (var delay in DuelMod.AiDelays) AddDelay(delay);

        back = GD.Load<PackedScene>("res://scenes/ui/back_button.tscn").Instantiate<NBackButton>();
        screen.AddChild(back);
        back.Disable();
        back.Released += _ => Close();
        back.TooltipText = DuelText.Get("대결로 돌아가기", "Return to the duel", "返回对决");
    }

    private (Button Button, TextureRect Outline) AddTab(HBoxContainer tabs, string text, Texture2D art, Texture2D stroke)
    {
        var button = new Button { Text = text, ToggleMode = true, CustomMinimumSize = new Vector2(258, 86) };
        button.AddThemeFontOverride("font", DuelMod.DuelFont(FontType.Bold));
        button.AddThemeFontSizeOverride("font_size", 30);
        button.AddThemeColorOverride("font_color", new Color("#b7b1a2"));
        button.AddThemeColorOverride("font_hover_color", Paper);
        button.AddThemeColorOverride("font_pressed_color", Paper);
        button.AddThemeColorOverride("font_hover_pressed_color", Paper);
        button.AddThemeColorOverride("font_focus_color", Paper);
        button.AddThemeColorOverride("font_outline_color", new Color("#172329"));
        button.AddThemeConstantOverride("outline_size", 3);
        button.AddThemeStyleboxOverride("normal", TabArt(art, new Color("#bac5c8")));
        button.AddThemeStyleboxOverride("hover", TabArt(art, new Color("#e0edf0")));
        button.AddThemeStyleboxOverride("pressed", TabArt(art, Colors.White));
        button.AddThemeStyleboxOverride("hover_pressed", TabArt(art, Colors.White));
        var focus = new StyleBoxFlat { DrawCenter = false, BorderColor = new Color("#b3e7ee") };
        focus.SetBorderWidthAll(2);
        focus.SetCornerRadiusAll(12);
        button.AddThemeStyleboxOverride("focus", focus);
        button.GuiInput += input =>
        {
            if (!input.IsActionPressed("ui_cancel")) return;
            button.AcceptEvent();
            Close();
        };
        tabs.AddChild(button);

        var outline = new TextureRect
        {
            Texture = stroke,
            SelfModulate = new Color("#5ac8d4"),
            ShowBehindParent = true,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        button.AddChild(outline);
        outline.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        return (button, outline);
    }

    private static StyleBoxTexture TabArt(Texture2D texture, Color tint) => new()
    {
        Texture = texture, ModulateColor = tint, ContentMarginLeft = 14, ContentMarginRight = 14,
    };

    private void AddDelay(DuelMod.AiDelay delay)
    {
        var row = new HBoxContainer { CustomMinimumSize = new Vector2(0, 70) };
        speedRows.AddChild(row);
        var caption = DuelHud.Text(DuelText.Get(delay.Korean, delay.English, delay.Chinese), 25, Paper);
        caption.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(caption);
        var slider = new HSlider
        {
            MinValue = delay.Min, MaxValue = DuelMod.MaxAiDelay, Step = 50,
            CustomMinimumSize = new Vector2(230, 34), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            TooltipText = caption.Text,
        };
        row.AddChild(slider);
        var value = DuelHud.Text("", 24, Paper);
        value.CustomMinimumSize = new Vector2(108, 0);
        value.HorizontalAlignment = HorizontalAlignment.Right;
        row.AddChild(value);
        delayControls.Add((delay, slider, value));
        bool dragging = false;
        slider.DragStarted += () => dragging = true;
        slider.DragEnded += changed =>
        {
            dragging = false;
            if (changed) DuelMod.ChangeAiDelay(delay, (int)slider.Value);
        };
        slider.ValueChanged += changed =>
        {
            value.Text = DelayText(changed);
            if (!dragging) DuelMod.ChangeAiDelay(delay, (int)changed);
        };
        slider.GuiInput += input =>
        {
            if (!input.IsActionPressed("ui_cancel")) return;
            slider.AcceptEvent();
            Close();
        };
        speedRows.AddChild(new HSeparator());
    }

    private void RefreshDelays()
    {
        var settings = DuelMod.LoadAiTiming();
        foreach (var (delay, slider, value) in delayControls)
        {
            slider.SetValueNoSignal(settings[delay.Key]);
            value.Text = DelayText(slider.Value);
        }
    }

    private void SelectTab(bool showDelays)
    {
        adviceTab.Button.SetPressedNoSignal(!showDelays);
        speedTab.Button.SetPressedNoSignal(showDelays);
        adviceTab.Outline.Visible = !showDelays;
        speedTab.Outline.Visible = showDelays;
        adviceRows.Visible = !showDelays;
        speedRows.Visible = showDelays;
        if (showDelays) RefreshDelays();
    }

#if SPIREDUEL_TESTS
    internal void VerifyAiTiming()
    {
        speedTab.Button.EmitSignal(Button.SignalName.Pressed);
        if (!speedTab.Button.ButtonPressed || adviceTab.Button.ButtonPressed || !speedRows.Visible || adviceRows.Visible ||
            !speedTab.Outline.Visible || adviceTab.Outline.Visible)
            throw new InvalidOperationException("The AI timing tab did not become selected.");
        VerifyAdviceTab();
        speedTab.Button.EmitSignal(Button.SignalName.Pressed);
        if (delayControls[0].Slider.Value != 500 || delayControls[1].Slider.Value != 500 ||
            delayControls[2].Slider.Value != 1000)
            throw new InvalidOperationException("Default AI delays did not match the settings.");
        delayControls[0].Slider.Value = 750;
        if (DuelMod.LoadAiTiming()[delayControls[0].Delay.Key] != 750)
            throw new InvalidOperationException("The AI card delay did not save.");
        delayControls[0].Slider.Value = 500;
    }

    internal void VerifyAdviceTab()
    {
        adviceTab.Button.EmitSignal(Button.SignalName.Pressed);
        if (!adviceTab.Button.ButtonPressed || speedTab.Button.ButtonPressed || !adviceRows.Visible || speedRows.Visible ||
            !adviceTab.Outline.Visible || speedTab.Outline.Visible)
            throw new InvalidOperationException("The advice tab did not become selected again.");
    }

    internal void SetTimingProbeValues()
    {
        SelectTab(showDelays: true);
        delayControls[0].Slider.Value = 1100;
        delayControls[1].Slider.Value = 1250;
        RefreshDelays();
        if (delayControls[0].Slider.Value != 1100 || delayControls[1].Slider.Value != 1250)
            throw new InvalidOperationException("The adjusted AI delays did not reload.");
    }
#endif

    private static string DelayText(double milliseconds) =>
        DuelText.Get("{0:0.00}초", "{0:0.00} s", "{0:0.00} 秒", milliseconds / 1000);

    private CheckBox AddToggle(VBoxContainer rows, string label, int indent, Func<AdviceSettings, bool, AdviceSettings> change)
    {
        var row = new HBoxContainer { CustomMinimumSize = new Vector2(0, 82), MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 0);
        rows.AddChild(row);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(12 + indent, 0), MouseFilter = Control.MouseFilterEnum.Ignore });
        var caption = DuelHud.Text(label, 29, Paper);
        caption.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        caption.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        row.AddChild(caption);
        var checkboxColumn = new CenterContainer
        {
            CustomMinimumSize = new Vector2(310, 0), MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        row.AddChild(checkboxColumn);
        var toggle = new CheckBox { TooltipText = label, CustomMinimumSize = new Vector2(62, 62) };
        toggle.AddThemeIconOverride("checked", GD.Load<Texture2D>(Atlas + "checkbox_ticked.tres"));
        toggle.AddThemeIconOverride("unchecked", GD.Load<Texture2D>(Atlas + "checkbox_unticked.tres"));
        toggle.AddThemeIconOverride("checked_disabled", GD.Load<Texture2D>(Atlas + "checkbox_ticked.tres"));
        toggle.AddThemeIconOverride("unchecked_disabled", GD.Load<Texture2D>(Atlas + "checkbox_unticked.tres"));
        toggle.Toggled += state =>
        {
            guide.SetOptions(change(guide.Options, state));
            Refresh();
        };
        toggle.GuiInput += input =>
        {
            if (!input.IsActionPressed("ui_cancel")) return;
            toggle.AcceptEvent();
            Close();
        };
        checkboxColumn.AddChild(toggle);
        var line = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        line.AddThemeStyleboxOverride("separator", new StyleBoxFlat
        {
            BgColor = new Color("#5b5248"),
            ContentMarginTop = 1, ContentMarginBottom = 1,
        });
        rows.AddChild(line);
        return toggle;
    }

    internal void Open()
    {
        Refresh();
        SelectTab(showDelays: false);
        screen.Show();
        back.Enable();
        enabled.GrabFocus();
    }

    private void Refresh()
    {
        var options = guide.Options;
        enabled.SetPressedNoSignal(options.Enabled);
        solo.SetPressedNoSignal(options.SoloEnabled);
        always.SetPressedNoSignal(options.Always);
        limited.SetPressedNoSignal(options.Limited);
        foreach (var button in new[] { solo, always, limited })
        {
            button.Disabled = !options.Enabled;
            button.Modulate = options.Enabled ? Colors.White : new Color(1, 1, 1, .45f);
        }
    }

    internal void VerifyMasterSwitch()
    {
        if (!screen.Visible || !enabled.ButtonPressed || solo.ButtonPressed || always.ButtonPressed || !limited.ButtonPressed)
            throw new InvalidOperationException("Advice settings did not open with the requested defaults.");
        enabled.ButtonPressed = false;
        if (guide.Options.Enabled || !solo.Disabled || !always.Disabled || !limited.Disabled)
            throw new InvalidOperationException("Switching off advice must disable its child settings.");
        enabled.ButtonPressed = true;
        if (!guide.Options.Enabled || solo.Disabled || always.Disabled || limited.Disabled)
            throw new InvalidOperationException("Switching on advice must restore the child settings.");
#if SPIREDUEL_TESTS
        guide.Update(duel: false);
        guide.VerifySoloAdvice(available: false);
        solo.ButtonPressed = true;
        guide.VerifySoloAdvice(available: true);
        if (!AdviceSettings.Load().SoloEnabled)
            throw new InvalidOperationException("The single-player advice choice was not saved.");
        solo.ButtonPressed = false;
        guide.VerifySoloAdvice(available: false);
        guide.Update(duel: true);
        if (guide.Ask.Disabled || AdviceSettings.Load().SoloEnabled)
            throw new InvalidOperationException("Turning off single-player advice also affected duel advice.");
        GD.Print("[SpireDuel] Verified that single-player advice defaults to off, can be enabled and saved, and is independent of duel advice");
#endif
    }

    internal void VerifyAlwaysSwitch()
    {
        always.ButtonPressed = true;
        if (!guide.Options.Always || !AdviceSettings.Load().Always)
            throw new InvalidOperationException("The advice checkbox settings did not take effect.");
        Close();
    }

    internal void VerifyBack()
    {
        if (!back.IsEnabled || !back.IsVisibleInTree() || back.GetGlobalRect().End.X < 45)
            throw new InvalidOperationException("The back arrow is missing from the settings screen.");
        back.ForceClick();
        if (screen.Visible) throw new InvalidOperationException("The back button did not close the advice settings.");
    }

    internal void Close()
    {
        back.Disable();
        screen.Hide();
        opener.GrabFocus();
    }
}
