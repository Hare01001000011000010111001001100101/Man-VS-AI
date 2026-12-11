using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireDuel;

internal sealed class AdviceGuide : IDisposable
{
    private const string PositionFile = "user://spireduel/advice-position.cfg";
    private const float Left = 17, Right = 22, Top = 12, Bottom = 15, Gap = 5;
    private static float Width => DuelText.Language == "eng" ? 410 : 334;
    private static float ContentWidth => Width - Left - Right;
    private static Vector2 InitialPosition => new(20, DuelText.Language == "zhs" ? 405 : 382);
    private static readonly System.Reflection.FieldInfo RunStart = AccessTools.Field(typeof(RunManager), "_startTime");
    private static readonly Color AdviceGold = new("#f5d475");
    private readonly SceneTree tree;
    private readonly AdviceSession session;
    private readonly CanvasLayer layer;
    private readonly Panel panel;
    private readonly HBoxContainer header;
    private readonly TextureRect icon;
    private readonly Label speaker;
    private readonly Label allowanceCaption;
    private readonly RichTextLabel speech;
    private readonly AdviceAllowance allowance = new();
    private RunState? shownRun;
    private CharacterModel? character;
    private Vector2? savedPosition;
    private bool dragging;
    private bool pending;
    private bool inDuel;
    private long requestedScan = -1;
    private long scanAtRunStart = -1;
    private ulong dueAt;
    private ulong nextAutomaticCheck;
    private ulong reviewConnectAt;
    private ulong? shownHash;
    private uint nextVoice;

    internal Button Ask { get; }
    internal string CurrentAdvice { get; private set; } = "";
    internal string AllowanceText => allowanceCaption.Text;
    internal AdviceSettings Options { get; private set; } = AdviceSettings.Load();
    private bool AdviceEnabled => Options.Enabled && (inDuel || Options.SoloEnabled);
    private bool CanAsk => AdviceEnabled && (Options.Always || !Options.Limited || allowance.Remaining > 0);

    internal AdviceGuide(SceneTree scene, string runtime)
    {
        tree = scene;
        session = new AdviceSession(runtime);
        layer = new CanvasLayer { Layer = 186 };
        tree.Root.AddChild(layer);
        panel = new Panel
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        var layout = new ConfigFile();
        if (layout.Load(PositionFile) == Error.Ok)
            savedPosition = layout.GetValue("guide", "position", InitialPosition).AsVector2();
        var frame = DuelHud.PanelArt();
        frame.SetTextureMargin(Side.Left, 55);
        frame.SetTextureMargin(Side.Top, 43);
        frame.SetTextureMargin(Side.Right, 91);
        frame.SetTextureMargin(Side.Bottom, 32);
        frame.SetContentMargin(Side.Left, Left);
        frame.SetContentMargin(Side.Top, Top);
        frame.SetContentMargin(Side.Right, Right);
        frame.SetContentMargin(Side.Bottom, Bottom);
        panel.AddThemeStyleboxOverride("panel", frame);
        layer.AddChild(panel);

        header = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Stop, MouseDefaultCursorShape = Control.CursorShape.Move,
            Theme = DuelHud.ControlTheme(), TooltipText = DuelText.Get("끌어서 안내자 위치 이동", "Drag to move the advice panel", "拖动以移动建议面板"),
        };
        header.GuiInput += Drag;
        panel.AddChild(header);
        icon = new TextureRect
        {
            CustomMinimumSize = new Vector2(42, 42), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        header.AddChild(icon);
        var identity = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        identity.AddThemeConstantOverride("separation", 0);
        header.AddChild(identity);
        speaker = MakeLabel(22, FontType.Bold, new Color("#efc851"));
        speaker.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        identity.AddChild(speaker);
        allowanceCaption = MakeLabel(17, FontType.Regular, new Color("#c5dbce"));
        allowanceCaption.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        identity.AddChild(allowanceCaption);
        Ask = DuelHud.CreateButton(DuelText.Get("조언받기", "Ask Advice", "寻求建议"), 110, 41, 20, true);
        Ask.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        Ask.Pressed += Request;
        header.AddChild(Ask);
        speech = new RichTextLabel
        {
            MouseFilter = Control.MouseFilterEnum.Ignore, AutowrapMode = TextServer.AutowrapMode.WordSmart,
            FitContent = true, ScrollActive = false,
        };
        speech.AddThemeFontOverride("normal_font", DuelMod.DuelFont(FontType.Regular));
        speech.AddThemeFontSizeOverride("normal_font_size", 20);
        speech.AddThemeColorOverride("default_color", new Color("#fff0d1"));
        speech.Hide();
        panel.AddChild(speech);
        speech.Size = new Vector2(ContentWidth, 0);
        tree.Root.SizeChanged += Clamp;
    }

    internal void SetOptions(AdviceSettings options)
    {
        if (Options == options) return;
        Options = options;
        options.Save();
        pending = false;
        nextAutomaticCheck = 0;
        UpdateAvailability();
        ClearAdvice();
    }

    internal void Show(bool show) => layer.Visible = show;

    private void UpdateAvailability()
    {
        panel.Visible = character != null && AdviceEnabled;
        session.AllowFrames = character != null && (inDuel || AdviceEnabled);
    }

    internal void SampleForReview()
    {
        ulong now = Time.GetTicksMsec();
        if (now < reviewConnectAt) return;
        reviewConnectAt = now + 1000;
        try { session.TryConnect(); }
        catch (Exception error)
        {
            reviewConnectAt = now + 5000;
            GD.PushWarning("[SpireDuel] 승률 복기 AI에 연결하지 못했습니다. " + error.GetBaseException().Message);
        }
    }

    internal void Update(bool duel)
    {
        var manager = RunManager.Instance;
        var run = manager.IsInProgress && !manager.HasRunEnded &&
            manager.NetService?.Type is not (NetGameType.Host or NetGameType.Client or NetGameType.Replay)
            ? manager.DebugOnlyGetState() : null;
        if (run?.Players.Count != 1) run = null;
        if (duel != inDuel || !ReferenceEquals(run, shownRun))
        {
            inDuel = duel;
            shownRun = run;
            character = run?.Players[0].Character;
            scanAtRunStart = session.ScanGeneration;
            pending = false;
            nextAutomaticCheck = 0;
            speech.Hide();
            shownHash = null;
            nextVoice = 0;
            CurrentAdvice = "";
            UpdateAvailability();
            if (character == null || run == null) return;
            layer.Show();
            string slot = (duel ? "duel_" : "solo_") + SaveManager.Instance.CurrentProfileId;
            allowance.Begin(slot, $"{RunStart.GetValue(manager)}:{run.Rng.Seed}");
            icon.Texture = character.IconTexture;
            speaker.Text = character.Title.GetFormattedText();
            UpdateAsk();
            Fit();
        }
        if (character == null || !AdviceEnabled) return;
        if (shownHash.HasValue && (!session.HasDecision || session.DecisionHash != shownHash)) ClearAdvice();
        ulong now = Time.GetTicksMsec();
        if (!pending && (!Options.Always || !CanAsk || now < nextAutomaticCheck)) return;
        nextAutomaticCheck = now + 200;
        try
        {
            if (pending && now >= dueAt)
            {
                Finish(DuelText.Get("아직 읽을 수 있는 선택지가 없어. 선택 화면에서 다시 눌러 줘.", "No choices yet. Ask again when you have a decision to make.", "还没有可分析的选项，有选择时再来问吧。"));
                return;
            }
            if (!session.TryConnect()) return;
            if (pending && requestedScan < 0)
            {
                requestedScan = session.ScanGeneration;
                session.Refresh();
                return;
            }
            long scan = session.ScanGeneration;
            if (scan <= scanAtRunStart || pending && scan <= requestedScan) return;
            ulong decision = session.DecisionHash;
            if (shownHash == decision || session.GetAdvice() is not { } recommendation) return;
            shownHash = decision;
            if (!Options.Always && Options.Limited && !allowance.TrySpend(decision))
            {
                Finish(DuelText.Get("이번 런에서 받을 수 있는 조언을 모두 사용했어.", "You’ve used all your advice for this run.", "这局冒险的建议次数已经用完了。"));
                return;
            }
            var line = AdviceText.Format(character.Id.Entry, recommendation, nextVoice++);
            Finish(line.Text, line);
        }
        catch (Exception error)
        {
            GD.PushWarning("[SpireDuel] Advice failed: " + error.GetBaseException().Message);
            if (pending) Finish(DuelText.Get("조언을 불러오지 못했어. 잠시 후 다시 눌러 줘.", "Advice is unavailable. Try again in a moment.", "暂时无法给出建议，稍后再试。"));
            else nextAutomaticCheck = now + 2000;
        }
    }

    private void Request()
    {
        if (character == null || !CanAsk || pending || shownHash == session.DecisionHash) return;
        pending = true;
        requestedScan = -1;
        dueAt = Time.GetTicksMsec() + 24000;
        UpdateAsk();
        CurrentAdvice = "";
        ShowText(DuelText.Get("지금 상황을 살피는 중…", "Weighing your options…", "正在分析选项…"), null);
    }

    private void UpdateAsk()
    {
        Ask.Disabled = pending || !CanAsk;
        allowanceCaption.Text = Options.Always ? DuelText.Get("상시 조언 · 무제한", "Auto advice · Unlimited", "自动 · 不限") :
            Options.Limited ? DuelText.Get("남은 조언 {0}/{1}회", "Advice left {0}/{1}", "建议剩余 {0}/{1} 次", allowance.Remaining, AdviceSettings.RunLimit) : DuelText.Get("수동 조언 · 무제한", "Manual advice · Unlimited", "手动 · 不限");
        Ask.TooltipText = Options.Always ? DuelText.Get("선택지가 바뀌면 자동으로 조언합니다.", "Advice updates automatically when your choices change.", "选项改变时自动更新建议。") :
            Options.Limited ? DuelText.Get("이번 런에서 남은 수동 조언 {0}/{1}회", "Manual advice left this run: {0}/{1}", "本局剩余手动建议 {0}/{1} 次", allowance.Remaining, AdviceSettings.RunLimit) : "";
    }

    private void ClearAdvice()
    {
        shownHash = null;
        CurrentAdvice = "";
        speech.Hide();
        UpdateAsk();
        if (panel.Visible) Fit();
    }

    private void Finish(string text, AdviceLine? line = null)
    {
        pending = false;
        UpdateAsk();
        CurrentAdvice = line?.Text ?? "";
        ShowText(text, line);
    }

    private void ShowText(string text, AdviceLine? line)
    {
        speech.Clear();
        int offset = 0;
        if (line != null)
        {
            foreach (var (start, length) in line.Highlights)
            {
                speech.AddText(text[offset..start]);
                speech.PushColor(AdviceGold);
                speech.AddText(text.Substring(start, length));
                speech.Pop();
                offset = start + length;
            }
        }
        speech.AddText(text[offset..]);
        speech.Show();
        Fit();
    }

    private void Fit()
    {
        header.Position = new Vector2(Left, Top);
        header.Size = new Vector2(ContentWidth, header.GetCombinedMinimumSize().Y);
        float height = Top + header.Size.Y;
        if (speech.Visible)
        {
            // The fixed width is already set when the label measures its wrapped lines.
            speech.Position = new Vector2(Left, height + Gap);
            speech.Size = new Vector2(ContentWidth, speech.GetContentHeight());
            height += Gap + speech.Size.Y;
        }
        panel.Size = new Vector2(Width, height + Bottom);
        Clamp();
    }

    internal void VerifyLayout()
    {
        float height = speech.Visible ? speech.Position.Y + speech.Size.Y : header.Position.Y + header.Size.Y;
        float expected = Mathf.Max(height + Bottom, panel.GetMinimumSize().Y);
        if (Mathf.Abs(panel.Size.Y - expected) > 1 || speech.Visible && speech.GetLineCount() <= 2 && panel.Size.Y > 140)
            throw new InvalidOperationException($"Advice panel height {panel.Size.Y} does not fit its visible lines ({expected}, text visible: {speech.Visible}, text lines: {speech.GetLineCount()}).");
    }

#if SPIREDUEL_TESTS
    internal void VerifySoloAdvice(bool available)
    {
        if (inDuel || panel.Visible != available || Ask.Disabled == available || session.AllowFrames != available)
            throw new InvalidOperationException("The single-player advice setting did not control the panel and AI processing.");
    }
#endif

    private static Label MakeLabel(int size, FontType font, Color color)
    {
        var label = new Label { MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeFontOverride("font", DuelMod.DuelFont(font));
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    private void Drag(InputEvent input)
    {
        if (input is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left)
        {
            if (dragging && !button.Pressed && savedPosition.HasValue)
            {
                System.IO.Directory.CreateDirectory(ProjectSettings.GlobalizePath("user://spireduel"));
                var config = new ConfigFile();
                config.SetValue("guide", "position", savedPosition.Value);
                _ = config.Save(PositionFile);
            }
            dragging = button.Pressed;
        }
        else if (dragging && input is InputEventMouseMotion motion)
        {
            var maximum = (tree.Root.GetVisibleRect().Size - panel.Size).Max(Vector2.Zero);
            savedPosition = (panel.Position + motion.Relative).Clamp(Vector2.Zero, maximum);
            Clamp();
        }
    }

    private void Clamp()
    {
        var bounds = tree.Root.GetVisibleRect().Size;
        var origin = savedPosition ?? InitialPosition;
        panel.Position = origin.Clamp(Vector2.Zero, (bounds - panel.Size).Max(Vector2.Zero));
    }

    public void Dispose()
    {
        tree.Root.SizeChanged -= Clamp;
        session.Dispose();
        layer.QueueFree();
    }
}
