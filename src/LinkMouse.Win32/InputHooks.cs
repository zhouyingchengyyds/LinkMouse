using System.ComponentModel;
using System.Runtime.InteropServices;
using LinkMouse.Core;

namespace LinkMouse.Win32;

/// <summary>
/// 独立的钩子线程：安装 WH_MOUSE_LL / WH_KEYBOARD_LL 并跑消息循环。
/// 回调里只做判断和入队，绝不做 IO，否则会被 Windows 静默摘掉钩子。
/// </summary>
public sealed class InputHooks : IDisposable
{
    private readonly NativeMethods.HookProc _mouseProc;
    private readonly NativeMethods.HookProc _keyProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private volatile bool _running;
    private int _installError;

    /// <summary>最近一次钩子回调的时刻。看门狗据此判断钩子是否被系统静默摘掉。</summary>
    private long _lastCallbackTick;
    private System.Threading.Timer? _watchdog;
    private const int WatchdogIntervalMs = 1000;
    private const int HookSilenceMs = 3000;

    private bool _ctrlDown;
    private bool _altDown;
    private bool _shiftDown;
    private bool _winDown;
    private bool _spaceDown;

    /// <summary>为 true 时吞掉所有键鼠事件并通过 <see cref="OnInput"/> 上报。</summary>
    public volatile bool CaptureMode;

    /// <summary>为 true 时上报本地鼠标移动（不拦截），用于边缘穿越判定。</summary>
    public volatile bool ObserveMoves;

    /// <summary>在钩子线程上回调，必须极快返回。</summary>
    public Action<RawInput>? OnInput;

    public Action? OnHotkey;

    public bool IsInstalled => _mouseHook != IntPtr.Zero && _keyHook != IntPtr.Zero;

    public InputHooks()
    {
        _mouseProc = MouseProc;
        _keyProc = KeyboardProc;
    }

    public bool Start(out string error)
    {
        if (_thread != null)
        {
            error = string.Empty;
            return IsInstalled;
        }

        _running = true;
        _ready.Reset();
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "LinkMouse.InputHooks",
        };
        _thread.Start();
        _ready.Wait(3000);

        if (!IsInstalled)
        {
            error = _installError != 0
                ? new Win32Exception(_installError).Message
                : Loc.T("安装全局键鼠钩子失败", "Failed to install global keyboard/mouse hooks");
            Stop();
            return false;
        }

        Interlocked.Exchange(ref _lastCallbackTick, Environment.TickCount64);
        _watchdog = new System.Threading.Timer(Watchdog, null, WatchdogIntervalMs, WatchdogIntervalMs);

        error = string.Empty;
        return true;
    }

    public void Stop()
    {
        CaptureMode = false;
        _running = false;

        _watchdog?.Dispose();
        _watchdog = null;

        if (_threadId != 0)
            NativeMethods.PostThreadMessage(_threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        var thread = _thread;
        _thread = null;

        if (thread != null && thread.IsAlive && thread.ManagedThreadId != Environment.CurrentManagedThreadId)
            thread.Join(2000);

        _threadId = 0;
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }

    private void Loop()
    {
        IntPtr module = NativeMethods.GetModuleHandle(null);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
        _keyHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyProc, module, 0);
        _installError = Marshal.GetLastWin32Error();

        NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _threadId = NativeMethods.GetCurrentThreadId();
        _ready.Set();

        if (!_running)
        {
            Uninstall();
            return;
        }

        while (_running && NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == NativeMethods.WM_REINSTALL)
            {
                Reinstall();
                continue;
            }

            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        Uninstall();
    }

    /// <summary>请求在钩子线程上重装钩子（线程安全）。看门狗和会话/电源恢复都走这里。</summary>
    public void RequestReinstall()
    {
        uint id = _threadId;
        if (id != 0)
            NativeMethods.PostThreadMessage(id, NativeMethods.WM_REINSTALL, IntPtr.Zero, IntPtr.Zero);
    }

    private void Watchdog(object? state)
    {
        if (!_running)
            return;

        try
        {
            // 句柄已为零（上次重装失败或被摘掉）：直接请求重装，下一秒再试，直到成功。
            if (!IsInstalled)
            {
                RequestReinstall();
                return;
            }

            // 探针会触发一次回调并刷新时间戳；若钩子被系统摘掉，探针收不到，时间戳一直不动。
            Injector.ProbeHook();

            if (Environment.TickCount64 - Interlocked.Read(ref _lastCallbackTick) > HookSilenceMs)
                RequestReinstall();
        }
        catch
        {
            // 探针失败不影响主流程
        }
    }

    /// <summary>只在钩子线程上调用：摘掉旧句柄再重新安装，恢复被系统静默卸载的钩子。</summary>
    private void Reinstall()
    {
        Uninstall();

        IntPtr module = NativeMethods.GetModuleHandle(null);
        _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
        _keyHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyProc, module, 0);

        Interlocked.Exchange(ref _lastCallbackTick, Environment.TickCount64);
    }

    private void Uninstall()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyHook);
            _keyHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        Interlocked.Exchange(ref _lastCallbackTick, Environment.TickCount64);

        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        try
        {
            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

            if (info.dwExtraInfo == Injector.Tag)
                return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

            if (CaptureMode)
            {
                var raw = TranslateMouse(wParam.ToInt32(), info);
                if (raw.HasValue)
                    OnInput?.Invoke(raw.Value);

                return new IntPtr(1);
            }

            if (ObserveMoves && wParam.ToInt32() == NativeMethods.WM_MOUSEMOVE)
                OnInput?.Invoke(RawInput.Move(info.pt.X, info.pt.Y));
        }
        catch
        {
            // 钩子回调绝不能抛异常
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        Interlocked.Exchange(ref _lastCallbackTick, Environment.TickCount64);

        if (nCode < 0)
            return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);

        try
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);

            if (info.dwExtraInfo == Injector.Tag)
                return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);

            int message = wParam.ToInt32();
            bool down = message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            int vk = (int)info.vkCode;

            TrackModifiers(vk, down);

            bool hotkey = vk == NativeMethods.VK_SPACE && down && !_spaceDown && _ctrlDown && _altDown;
            if (vk == NativeMethods.VK_SPACE)
                _spaceDown = down;

            if (hotkey)
            {
                OnHotkey?.Invoke();
                return new IntPtr(1);
            }

            if (CaptureMode)
            {
                OnInput?.Invoke(RawInput.Key(
                    (ushort)info.scanCode,
                    (ushort)vk,
                    (info.flags & NativeMethods.LLKHF_EXTENDED) != 0,
                    down));

                return new IntPtr(1);
            }
        }
        catch
        {
            // 同上
        }

        return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    private void TrackModifiers(int vk, bool down)
    {
        switch (vk)
        {
            case NativeMethods.VK_CONTROL:
            case 0xA2:
            case 0xA3:
                _ctrlDown = down;
                break;
            case NativeMethods.VK_MENU:
            case 0xA4:
            case 0xA5:
                _altDown = down;
                break;
            case NativeMethods.VK_SHIFT:
            case 0xA0:
            case 0xA1:
                _shiftDown = down;
                break;
            case NativeMethods.VK_LWIN:
            case NativeMethods.VK_RWIN:
                _winDown = down;
                break;
        }
    }

    private static RawInput? TranslateMouse(int message, NativeMethods.MSLLHOOKSTRUCT info)
    {
        switch (message)
        {
            case NativeMethods.WM_MOUSEMOVE:
                return RawInput.Move(info.pt.X, info.pt.Y);

            case NativeMethods.WM_LBUTTONDOWN:
                return RawInput.Button(MouseButtons.Left, true);
            case NativeMethods.WM_LBUTTONUP:
                return RawInput.Button(MouseButtons.Left, false);

            case NativeMethods.WM_RBUTTONDOWN:
                return RawInput.Button(MouseButtons.Right, true);
            case NativeMethods.WM_RBUTTONUP:
                return RawInput.Button(MouseButtons.Right, false);

            case NativeMethods.WM_MBUTTONDOWN:
                return RawInput.Button(MouseButtons.Middle, true);
            case NativeMethods.WM_MBUTTONUP:
                return RawInput.Button(MouseButtons.Middle, false);

            case NativeMethods.WM_XBUTTONDOWN:
            case NativeMethods.WM_XBUTTONUP:
            {
                int xbutton = (int)((info.mouseData >> 16) & 0xFFFF);
                int button = xbutton == 1 ? MouseButtons.X1 : MouseButtons.X2;
                return RawInput.Button(button, message == NativeMethods.WM_XBUTTONDOWN);
            }

            case NativeMethods.WM_MOUSEWHEEL:
                return RawInput.Wheel((short)((info.mouseData >> 16) & 0xFFFF), false);

            case NativeMethods.WM_MOUSEHWHEEL:
                return RawInput.Wheel((short)((info.mouseData >> 16) & 0xFFFF), true);

            default:
                return null;
        }
    }
}
