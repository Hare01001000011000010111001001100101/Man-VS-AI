using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Saves;

namespace SpireDuel;

internal sealed class SpectatorDock : IDisposable
{
    private static readonly Vector2 PictureSize = new(640, 360);
    private static readonly Vector2 ExpandedSize = PictureSize + new Vector2(0, 46);
    private readonly SceneTree tree;
    private readonly CanvasLayer layer;
    private readonly Control dock;
    private readonly TextureRect picture;
    private readonly SpectatorFeed feed;
    private readonly string caption;
    private NBackgroundModeHandler? backgroundHandler;
    private Window? floating;
    private TextureRect? floatingPicture;
    private bool restoreExclusive;
    private ImageTexture? texture;
    private SpectatorGraphics currentGraphics;
    private bool expanded;
    private bool dragging;
    private bool disposed;
    private ulong syncAt;

    internal bool IsOpen => expanded;
    internal bool IsDetached => floating is { Visible: true };
    internal bool IsInGameVisible => dock.Visible;
    internal Button DetachButton { get; }
    internal int FramesShown { get; private set; }
    internal long FramesPublished => feed.PublishedFrames;
    internal int TargetFps => feed.FpsLimit;
    internal Vector2I VideoSize => texture?.GetSize() is Vector2 size ? (Vector2I)size : Vector2I.Zero;

    internal SpectatorDock(SceneTree scene, string match, string? caption = null)
    {
        caption ??= DuelText.Get("AI 관전", "Watch AI", "观看 AI");
        tree = scene;
        this.caption = caption;
        feed = new SpectatorFeed(match);
        SyncSettings();
        layer = new CanvasLayer { Layer = 185 };
        tree.Root.AddChild(layer);
        dock = new Control { Visible = false, Size = ExpandedSize, MouseFilter = Control.MouseFilterEnum.Ignore };
        layer.AddChild(dock);
        dock.Position = new Vector2(tree.Root.GetVisibleRect().Size.X - ExpandedSize.X - 22, 92);
        ClampPosition();
        tree.Root.SizeChanged += ClampPosition;

        var view = new VBoxContainer();
        view.AddThemeConstantOverride("separation", 0);
        dock.AddChild(view);
        var titleBar = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Stop };
        view.AddChild(titleBar);
        var title = DuelHud.CreateButton($"{caption}  ↔", 0, 46, 22, true);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        title.TooltipText = DuelText.Get("드래그해서 관전 화면 이동", "Drag to move the spectator view", "拖动以移动观战画面");
        title.GuiInput += Drag;
        titleBar.AddChild(title);
        DetachButton = DuelHud.CreateButton(DuelText.Get("창으로 빼기", "Pop Out", "弹出窗口"), 161, 46, 21, false);
        DetachButton.TooltipText = DuelText.Get("게임 바깥의 별도 관전창으로 열기", "Open the spectator view in a separate window", "在独立窗口中打开观战画面");
        DetachButton.Pressed += Detach;
        titleBar.AddChild(DetachButton);
        var close = DuelHud.CreateButton("×", 50, 46, 22, false);
        close.TooltipText = DuelText.Get("관전 화면 닫기", "Close spectator view", "关闭观战画面");
        close.Pressed += Toggle;
        titleBar.AddChild(close);
        picture = new TextureRect
        {
            MouseFilter = Control.MouseFilterEnum.Stop,
            CustomMinimumSize = PictureSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        };
        view.AddChild(picture);

        tree.ProcessFrame += Poll;
    }

    internal void Toggle()
    {
        if (IsDetached) HideFloating();
        expanded = !expanded;
        dock.Visible = expanded && texture != null;
        feed.Watching = expanded;
    }

    private void Detach()
    {
        if (texture == null || IsDetached) return;
        int gameScreen = tree.Root.CurrentScreen;
        int preferredScreen = DisplayServer.GetScreenCount() > 1 ? (gameScreen + 1) % DisplayServer.GetScreenCount() : gameScreen;
        var area = DisplayServer.ScreenGetUsableRect(preferredScreen);
        if (floating == null)
        {
            var video = texture.GetSize();
            float scale = Math.Min(1f, Math.Min((area.Size.X - 80) / video.X, (area.Size.Y - 150) / video.Y));
            var windowSize = (Vector2I)(video * scale) + new Vector2I(0, 46);
            CreateFloatingWindow(windowSize.Max(new Vector2I(340, 246)));
        }
        var window = floating!;
        restoreExclusive = preferredScreen == gameScreen && tree.Root.Mode == Window.ModeEnum.ExclusiveFullscreen;
        if (restoreExclusive) tree.Root.Mode = Window.ModeEnum.Fullscreen;
        window.Position = new Vector2I(area.End.X - window.Size.X - 24, area.Position.Y + 82);
        floatingPicture!.Texture = texture;
        window.Show();
        if (window.IsEmbedded())
        {
            HideFloating();
            GD.PushWarning("[SpireDuel] Could not open a native spectator window.");
            return;
        }
        dock.Hide();
        SyncSettings();
        window.GrabFocus();
    }

    private void CreateFloatingWindow(Vector2I size)
    {
        backgroundHandler = FindBackgroundHandler(tree.Root);
        floating = new Window
        {
            Visible = false,
            Title = $"Slay the Spire 2 · {caption}",
            ForceNative = true, Transient = false,
            InitialPosition = Window.WindowInitialPosition.Absolute,
            Size = size, MinSize = new Vector2I(340, 246),
        };
        tree.Root.AddChild(floating);
        floating.CloseRequested += RestoreInGame;
        floating.FocusEntered += QueueFocusUpdate;
        floating.FocusExited += QueueFocusUpdate;
        var surface = new ColorRect { Color = new Color("#14232a") };
        floating.AddChild(surface);
        surface.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var content = new VBoxContainer();
        content.AddThemeConstantOverride("separation", 0);
        surface.AddChild(content);
        content.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 2);
        content.AddChild(bar);
        var title = new Label { Text = caption, HorizontalAlignment = HorizontalAlignment.Center };
        title.AddThemeFontOverride("font", DuelMod.DuelFont(FontType.Bold));
        title.AddThemeColorOverride("font_color", new Color("#efc851"));
        title.AddThemeFontSizeOverride("font_size", 22);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        bar.AddChild(title);
        var inside = DuelHud.CreateButton(DuelText.Get("게임 안으로", "Dock in Game", "返回游戏内"), 157, 46, 20, true);
        inside.Pressed += RestoreInGame;
        bar.AddChild(inside);
        floatingPicture = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        content.AddChild(floatingPicture);
    }

    private void RestoreInGame()
    {
        HideFloating();
        dock.Show();
        SyncSettings();
    }

    private void HideFloating()
    {
        bool refocusGame = floating is { Visible: true } window && window.HasFocus();
        floating?.Hide();
        if (restoreExclusive && tree.Root.Mode == Window.ModeEnum.Fullscreen)
            tree.Root.Mode = Window.ModeEnum.ExclusiveFullscreen;
        restoreExclusive = false;
        if (refocusGame) tree.Root.GrabFocus();
    }

    private static NBackgroundModeHandler? FindBackgroundHandler(Node node)
    {
        if (node is NBackgroundModeHandler handler) return handler;
        foreach (var child in node.GetChildren())
            if (FindBackgroundHandler(child) is { } found) return found;
        return null;
    }

    private void QueueFocusUpdate() => Callable.From(UpdateWindowFocus).CallDeferred();

    private void UpdateWindowFocus()
    {
        if (!IsDetached || tree.Root.HasFocus() || !GodotObject.IsInstanceValid(backgroundHandler)) return;
        // The base game tracks the main window's focus. Keep its foreground rate while the watch window has focus.
        string method = floating!.HasFocus() ? "ExitBackgroundMode" : "EnterBackgroundMode";
        AccessTools.Method(typeof(NBackgroundModeHandler), method).Invoke(backgroundHandler, null);
        SyncSettings();
    }

    internal void VerifyDetached(string screenshot)
    {
        if (floating is not { Visible: true } window || window.IsEmbedded() ||
            window.GetWindowId() == tree.Root.GetWindowId() ||
            DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, window.GetWindowId()) == 0)
            throw new InvalidOperationException("The detached spectator did not open in its own native window.");
        if (DisplayServer.WindowGetFlag(DisplayServer.WindowFlags.AlwaysOnTop, window.GetWindowId()))
            throw new InvalidOperationException("The detached spectator must use normal window stacking.");
        using var image = window.GetTexture().GetImage();
        image.SavePng(screenshot);
        window.EmitSignal(Window.SignalName.CloseRequested);
        if (IsDetached || !dock.Visible || !expanded)
            throw new InvalidOperationException("Closing the detached spectator must put it back in the game.");
    }

    private void Poll()
    {
        if (disposed) return;
        ulong now = Time.GetTicksMsec();
        if (now >= syncAt) SyncSettings();
        if (!expanded) return;
        using var frame = feed.NextFrame();
        if (frame == null) return;
        if (texture == null)
        {
            texture = ImageTexture.CreateFromImage(frame);
            picture.Texture = texture;
            dock.Show();
        }
        else if (VideoSize == frame.GetSize()) texture.Update(frame);
        else texture.SetImage(frame);
        FramesShown++;
    }

    private void SyncSettings()
    {
        if (disposed) return;
        var root = tree.Root;
        var graphics = new SpectatorGraphics(root.Size, root.ContentScaleSize, root.ContentScaleMode,
            root.ContentScaleAspect, root.ContentScaleStretch, root.ContentScaleFactor,
            root.Oversampling ? 1 : 0, root.OversamplingOverride, SaveManager.Instance.SettingsSave.Msaa);
        if (graphics != currentGraphics && feed.SetGraphics(graphics)) currentGraphics = graphics;
        int limit = Engine.MaxFps;
        var vsync = DisplayServer.WindowGetVsyncMode(tree.Root.GetWindowId());
        if (vsync != DisplayServer.VSyncMode.Disabled)
        {
            int refresh = Mathf.RoundToInt(DisplayServer.ScreenGetRefreshRate(tree.Root.CurrentScreen));
            if (refresh > 0) limit = limit == 0 ? refresh : Math.Min(limit, refresh);
        }
        if (feed.FpsLimit != limit) feed.FpsLimit = limit;
        if (floating is { Visible: true } window && DisplayServer.WindowGetVsyncMode(window.GetWindowId()) != vsync)
            DisplayServer.WindowSetVsyncMode(vsync, window.GetWindowId());
        syncAt = Time.GetTicksMsec() + 250;
    }

    private void Drag(InputEvent input)
    {
        if (input is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left)
        {
            dragging = button.Pressed;
        }
        else if (dragging && input is InputEventMouseMotion motion)
        {
            dock.Position += motion.Relative;
            ClampPosition();
        }
    }

    private void ClampPosition()
    {
        var area = tree.Root.GetVisibleRect().Size;
        dock.Position = dock.Position.Clamp(Vector2.Zero, (area - dock.Size).Max(Vector2.Zero));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        tree.ProcessFrame -= Poll;
        tree.Root.SizeChanged -= ClampPosition;
        picture.Texture = null;
        if (floatingPicture != null) floatingPicture.Texture = null;
        texture?.Dispose();
        HideFloating();
        floating?.QueueFree();
        layer.QueueFree();
        feed.Dispose();
    }
}
