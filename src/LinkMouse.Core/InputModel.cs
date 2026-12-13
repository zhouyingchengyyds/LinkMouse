namespace LinkMouse.Core;

/// <summary>底层输入事件的种类。</summary>
public enum RawKind
{
    Move,
    ButtonDown,
    ButtonUp,
    Wheel,
    HorizontalWheel,
    KeyDown,
    KeyUp,
}

/// <summary>从系统钩子里取出的一条原始输入事件。</summary>
public readonly record struct RawInput(
    RawKind Kind,
    int X,
    int Y,
    int Data,
    ushort Scan,
    ushort VirtualKey,
    bool Extended)
{
    public static RawInput Move(int x, int y) => new(RawKind.Move, x, y, 0, 0, 0, false);

    public static RawInput Button(int button, bool down)
        => new(down ? RawKind.ButtonDown : RawKind.ButtonUp, 0, 0, button, 0, 0, false);

    public static RawInput Wheel(int delta, bool horizontal)
        => new(horizontal ? RawKind.HorizontalWheel : RawKind.Wheel, 0, 0, delta, 0, 0, false);

    public static RawInput Key(ushort scan, ushort vk, bool extended, bool down)
        => new(down ? RawKind.KeyDown : RawKind.KeyUp, 0, 0, 0, scan, vk, extended);

    public override string ToString()
        => Kind switch
        {
            RawKind.Move => $"Move({X},{Y})",
            RawKind.Wheel or RawKind.HorizontalWheel => $"{Kind}({Data})",
            RawKind.ButtonDown or RawKind.ButtonUp => $"{Kind}(btn {Data})",
            _ => $"{Kind}(scan 0x{Scan:X2})",
        };
}

/// <summary>鼠标按键编号，与协议一致。</summary>
public static class MouseButtons
{
    public const int Left = 0;
    public const int Right = 1;
    public const int Middle = 2;
    public const int X1 = 3;
    public const int X2 = 4;
}
