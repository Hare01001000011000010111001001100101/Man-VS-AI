using System;
using System.IO;
using System.Runtime.InteropServices;
using Godot;
using SpireDuel;
internal static class SpectatorFrame
{
    private const uint NoActivateOrZOrder = 0x0014;
    private const uint RecalculateFrame = 0x0020;
    private const int Hide = 0;
    private const int ShowWithoutActivating = 4;
    private const int WindowStyle = -16;
    private const int ChildStyle = 0x40000000;
    private const int PopupStyle = unchecked((int)0x80000000);
    private const int ExpandedWidth = 640;
    private const int ExpandedHeight = 360;
    private static IntPtr window;
    private static IntPtr parent;
    private static bool embedded;
    private static Point pointerStart;
    private static Point windowStart;
    private static bool visible = true;
    private static bool dragging;

    internal static bool? IsOpen => embedded ? visible : null;

    internal static void ParkForCapture(Vector2I size)
    {
        if (!AttachToParent())
            throw new InvalidOperationException("AI 렌더링 창을 연결할 수 없습니다.");
        if (CaptureParkingWindow.IsVisible(parent))
            throw new InvalidOperationException("AI 렌더링 창이 숨겨진 대상에 연결되지 않았습니다.");
        if (!SetWindowPos(window, IntPtr.Zero, 0, 0,
            size.X, size.Y, NoActivateOrZOrder | RecalculateFrame))
            throw new InvalidOperationException("AI 렌더링 창의 위치를 설정할 수 없습니다.");
        GD.Print("[SpectatorFrame] AI renderer is attached to a hidden startup host");
    }

    private static bool AttachToParent()
    {
        window = new IntPtr(DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle, 0));
        parent = GetParent(window);
        if (window == IntPtr.Zero || parent == IntPtr.Zero) return false;
        int style = GetWindowLong(window, WindowStyle);
        if ((style & ChildStyle) == 0 || !IsChild(parent, window))
        {
            SetWindowLong(window, WindowStyle, (style | ChildStyle) & ~PopupStyle);
            SetParent(window, parent);
        }
        return IsChild(parent, window);
    }

    internal static void Embed()
    {
        if (!AttachToParent())
        {
            if (DisplayServer.GetName() != "headless")
                GD.PushError("[SpectatorFrame] The window could not be attached to the player window.");
            return;
        }

        var tree = (SceneTree)Engine.GetMainLoop();
        var layer = new CanvasLayer { Layer = 200 };
        tree.Root.AddChild(layer);
        var inputShield = new Control { MouseFilter = Control.MouseFilterEnum.Stop };
        layer.AddChild(inputShield);
        inputShield.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 5);
        layer.AddChild(header);
        header.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        header.OffsetLeft = -308;
        header.OffsetRight = -12;
        header.OffsetTop = 91;
        header.OffsetBottom = 159;
        var handle = DuelHud.CreateButton(DuelText.Get("AI 관전  ↔", "Watch AI  ↔", "观看 AI 对局  ↔"), 222, 68, 34, true);
        handle.TooltipText = DuelText.Get("드래그해서 화면 이동", "Drag to move the spectator view", "拖动以移动观战画面");
        handle.FocusMode = Control.FocusModeEnum.None;
        var close = DuelHud.CreateButton("×", 66, 68, 37, false);
        close.TooltipText = DuelText.Get("관전 화면 닫기", "Close spectator view", "关闭观战画面");
        close.FocusMode = Control.FocusModeEnum.None;
        handle.GuiInput += TrackDrag;
        close.Pressed += () => SetWatchVisible(false);
        header.AddChild(handle);
        header.AddChild(close);

        embedded = true;
        RepositionAtTopRight(RecalculateFrame);
        SetWatchVisible(false);
        var placement = new Godot.Timer { WaitTime = 0.25, Autostart = true };
        placement.Timeout += ClampAfterParentResize;
        layer.AddChild(placement);
        GD.Print("[SpectatorFrame] Attached to parent game window.");
        if (System.Environment.GetEnvironmentVariable("STS2_SPECTATOR_CHECK") == "1")
            tree.CreateTimer(2).Timeout += () => VerifyPlacement(close);
    }

    internal static void SetWatchVisible(bool open)
    {
        if (!embedded || open == visible) return;
        visible = open;
        ShowWindow(window, open ? ShowWithoutActivating : Hide);
        if (System.Environment.GetEnvironmentVariable("STS2_SPECTATOR_CHECK") != "1") return;
        var tree = (SceneTree)Engine.GetMainLoop();
        var path = System.Environment.GetEnvironmentVariable("STS2_DUEL_DIR");
        if (path == null) return;
        tree.CreateTimer(.45).Timeout += () => tree.Root.GetTexture().GetImage()
            .SavePng(Path.Combine(path, open ? "spectator-open.png" : "spectator-closed.png"));
    }

    private static Rect parentBounds;

    private static void ClampAfterParentResize()
    {
        if (!GetClientRect(parent, out Rect bounds) ||
            (bounds.Right == parentBounds.Right && bounds.Bottom == parentBounds.Bottom)) return;
        parentBounds = bounds;
        var position = GetPosition();
        Place(position.X, position.Y);
    }

    private static void TrackDrag(InputEvent input)
    {
        if (input is InputEventMouseButton button && button.ButtonIndex == MouseButton.Left)
        {
            dragging = button.Pressed;
            if (dragging)
            {
                GetCursorPos(out pointerStart);
                windowStart = GetPosition();
            }
            return;
        }

        if (!dragging || input is not InputEventMouseMotion)
            return;

        GetCursorPos(out Point pointer);
        var dx = pointer.X - pointerStart.X;
        var dy = pointer.Y - pointerStart.Y;
        Place(windowStart.X + dx, windowStart.Y + dy);
    }

    private static void RepositionAtTopRight(uint flags = 0)
    {
        GetClientRect(parent, out Rect bounds);
        Place(bounds.Right - ExpandedWidth - 24, 68, flags);
    }

    private static void VerifyPlacement(BaseButton close)
    {
        GetClientRect(parent, out Rect bounds);
        var start = GetPosition();
        int maxX = Math.Max(0, bounds.Right - ExpandedWidth);
        int maxY = Math.Max(0, bounds.Bottom - ExpandedHeight);
        int targetX = Math.Clamp(start.X >= 60 ? start.X - 60 : start.X + 60, 0, maxX);
        int targetY = Math.Clamp(start.Y >= 24 ? start.Y - 24 : start.Y + 24, 0, maxY);
        Place(targetX, targetY);
        var movedTo = GetPosition();
        close.EmitSignal(BaseButton.SignalName.Pressed);
        bool hidden = !CaptureParkingWindow.IsVisible(window);
        SetWatchVisible(true);
        GetWindowRect(window, out Rect opened);
        int openedWidth = opened.Right - opened.Left;
        int openedHeight = opened.Bottom - opened.Top;
        if (Math.Abs(movedTo.X - targetX) > 1 || Math.Abs(movedTo.Y - targetY) > 1 ||
            !hidden || !CaptureParkingWindow.IsVisible(window) ||
            openedWidth != Math.Min(ExpandedWidth, bounds.Right) || openedHeight != Math.Min(ExpandedHeight, bounds.Bottom))
        {
            GD.PushError($"[SpectatorFrame] Geometry check failed: ({start.X},{start.Y}) -> " +
                $"({movedTo.X},{movedTo.Y}), expected ({targetX},{targetY}), " +
                $"hidden {hidden}, expanded {openedWidth}x{openedHeight}, " +
                $"parent {bounds.Right}x{bounds.Bottom}.");
        }
        else
        {
            GD.Print($"[SpectatorFrame] Verified position change, hiding, " +
                $"and {openedWidth}x{openedHeight} restoration.");
        }
        RepositionAtTopRight();
    }

    private static Point GetPosition()
    {
        GetWindowRect(window, out Rect rect);
        var point = new Point { X = rect.Left, Y = rect.Top };
        ScreenToClient(parent, ref point);
        return point;
    }

    private static void Place(int x, int y, uint flags = 0)
    {
        GetClientRect(parent, out Rect bounds);
        int width = Math.Min(ExpandedWidth, bounds.Right);
        int height = Math.Min(ExpandedHeight, bounds.Bottom);
        if (width <= 0 || height <= 0)
            return;
        x = Math.Clamp(x, 0, bounds.Right - width);
        y = Math.Clamp(y, 0, bounds.Bottom - height);
        SetWindowPos(window, IntPtr.Zero, x, y, width, height, NoActivateOrZOrder | flags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr ancestor, IntPtr child);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr handle, int index, int value);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr handle, ref Point point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
}
