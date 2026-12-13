using System.Runtime.InteropServices;
using LinkMouse.Core;

namespace LinkMouse.Win32;

/// <summary>用 SendInput 把输入注入到本机。所有注入事件都带同一个标记，便于钩子识别并放行。</summary>
public static class Injector
{
    public static readonly IntPtr Tag = new(Protocol.EventTag);

    public static int StructSize { get; } = Marshal.SizeOf<NativeMethods.INPUT>();

    public static bool MoveAbsolute(int x, int y, VirtualRect desktop)
    {
        if (desktop.Width <= 1 || desktop.Height <= 1)
            return false;

        int nx = (int)Math.Round((x - desktop.Left) * 65535.0 / (desktop.Width - 1));
        int ny = (int)Math.Round((y - desktop.Top) * 65535.0 / (desktop.Height - 1));

        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        input.U.mi = new NativeMethods.MOUSEINPUT
        {
            dx = nx,
            dy = ny,
            dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                      | NativeMethods.MOUSEEVENTF_ABSOLUTE
                      | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
            dwExtraInfo = Tag,
        };

        return Send(input);
    }

    public static bool MoveRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
            return true;

        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        input.U.mi = new NativeMethods.MOUSEINPUT
        {
            dx = dx,
            dy = dy,
            dwFlags = NativeMethods.MOUSEEVENTF_MOVE,
            dwExtraInfo = Tag,
        };

        return Send(input);
    }

    /// <summary>
    /// 看门狗探针：发一个带标记的 0 位移鼠标事件。它不会移动光标，钩子见到标记后直接放行，
    /// 但回调本身会被触发——据此判断钩子是否还活着（被系统静默摘掉后探针就再也收不到了）。
    /// </summary>
    public static void ProbeHook()
    {
        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        input.U.mi = new NativeMethods.MOUSEINPUT
        {
            dx = 0,
            dy = 0,
            dwFlags = NativeMethods.MOUSEEVENTF_MOVE,
            dwExtraInfo = Tag,
        };

        Send(input);
    }

    public static bool MouseButton(int button, bool down)
    {
        uint flag;
        uint data = 0;

        switch (button)
        {
            case MouseButtons.Left:
                flag = down ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP;
                break;
            case MouseButtons.Right:
                flag = down ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_RIGHTUP;
                break;
            case MouseButtons.Middle:
                flag = down ? NativeMethods.MOUSEEVENTF_MIDDLEDOWN : NativeMethods.MOUSEEVENTF_MIDDLEUP;
                break;
            case MouseButtons.X1:
                flag = down ? NativeMethods.MOUSEEVENTF_XDOWN : NativeMethods.MOUSEEVENTF_XUP;
                data = NativeMethods.XBUTTON1;
                break;
            case MouseButtons.X2:
                flag = down ? NativeMethods.MOUSEEVENTF_XDOWN : NativeMethods.MOUSEEVENTF_XUP;
                data = NativeMethods.XBUTTON2;
                break;
            default:
                return false;
        }

        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        input.U.mi = new NativeMethods.MOUSEINPUT
        {
            mouseData = data,
            dwFlags = flag,
            dwExtraInfo = Tag,
        };

        return Send(input);
    }

    public static bool Wheel(int delta, bool horizontal)
    {
        if (delta == 0)
            return true;

        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE };
        input.U.mi = new NativeMethods.MOUSEINPUT
        {
            mouseData = unchecked((uint)delta),
            dwFlags = horizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL,
            dwExtraInfo = Tag,
        };

        return Send(input);
    }

    public static bool Key(ushort scan, ushort vk, bool extended, bool down)
    {
        uint flags = 0;
        ushort code = scan;

        if (scan != 0)
        {
            flags |= NativeMethods.KEYEVENTF_SCANCODE;
        }
        else
        {
            code = vk;
        }

        if (extended)
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (!down)
            flags |= NativeMethods.KEYEVENTF_KEYUP;

        var input = new NativeMethods.INPUT { type = NativeMethods.INPUT_KEYBOARD };
        input.U.ki = new NativeMethods.KEYBDINPUT
        {
            wScan = code,
            wVk = 0,
            dwFlags = flags,
            dwExtraInfo = Tag,
        };

        return Send(input);
    }

    private static bool Send(NativeMethods.INPUT input)
        => Send(new[] { input });

    private static bool Send(NativeMethods.INPUT[] inputs)
    {
        uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        return sent == inputs.Length;
    }

    public static int LastError => Marshal.GetLastWin32Error();
}
