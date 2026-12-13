using LinkMouse.Core;

namespace LinkMouse.Win32;

public sealed record MonitorInfo(string Device, VirtualRect Bounds, VirtualRect WorkArea, bool Primary);

public static class ScreenInfo
{
    /// <summary>所有显示器的并集，物理像素坐标。</summary>
    public static VirtualRect GetVirtualDesktop()
    {
        int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;

        NativeMethods.MonitorEnumProc proc = (IntPtr hMonitor, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
        {
            left = Math.Min(left, rect.left);
            top = Math.Min(top, rect.top);
            right = Math.Max(right, rect.right);
            bottom = Math.Max(bottom, rect.bottom);
            return true;
        };

        if (!NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero) ||
            right <= left || bottom <= top)
        {
            left = 0;
            top = 0;
            right = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            bottom = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        }

        GC.KeepAlive(proc);
        return VirtualRect.FromBounds(left, top, right, bottom);
    }

    public static IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();

        NativeMethods.MonitorEnumProc proc = (IntPtr hMonitor, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
        {
            var info = new NativeMethods.MONITORINFOEX
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
                szDevice = string.Empty,
            };

            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
            {
                list.Add(new MonitorInfo(
                    info.szDevice,
                    VirtualRect.FromBounds(info.rcMonitor.left, info.rcMonitor.top, info.rcMonitor.right, info.rcMonitor.bottom),
                    VirtualRect.FromBounds(info.rcWork.left, info.rcWork.top, info.rcWork.right, info.rcWork.bottom),
                    (info.dwFlags & 1) != 0));
            }

            return true;
        };

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        GC.KeepAlive(proc);

        return list.Count > 0
            ? list
            : new[] { new MonitorInfo("PRIMARY", GetVirtualDesktop(), GetVirtualDesktop(), true) };
    }

    public static (int X, int Y) GetCursorPosition()
    {
        return NativeMethods.GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    public static bool SetCursorPosition(int x, int y) => NativeMethods.SetCursorPos(x, y);

    /// <summary>剪贴板变化序号，用来做轮询同步。</summary>
    public static uint ClipboardSequence => NativeMethods.GetClipboardSequenceNumber();

    /// <summary>判断当前进程是否以管理员身份运行（UIPI 限制相关）。</summary>
    public static bool IsElevated
    {
        get
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }
}
