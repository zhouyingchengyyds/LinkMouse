using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using LinkMouse.Core;
using LinkMouse.Win32;
using Microsoft.Win32;

namespace LinkMouse.App;

/// <summary>主控端想连接的一台被控端。MachineId 已知时，对方换了 IP 也能通过局域网发现找回来。</summary>
public sealed record PeerTarget(string Address, int Port, Side Side, string? MachineId = null,
    string Name = "对方电脑", Transport Transport = Transport.Tcp)
{
    /// <summary>是否走蓝牙。蓝牙时 Address 是 MAC、Port 是 RFCOMM 频道。</summary>
    public bool IsBluetooth => Transport == Transport.Bluetooth;
}

/// <summary>设备列表用：一条已保存的设备当前是什么状态。</summary>
public sealed record WantedState(PeerTarget Target, bool Paused, bool NeedsPairing, PeerLink? Peer);

public sealed class PeerLink : IDisposable
{
    public required string Id { get; init; }
    public required string Address { get; init; }
    public required VirtualRect Desktop { get; init; }
    public string Name { get; set; } = "对方电脑";
    public Side Side { get; set; } = Side.Right;

    /// <summary>这条连接走的是局域网还是蓝牙。</summary>
    public Transport Transport { get; init; } = Transport.Tcp;

    /// <summary>底层连接：局域网是 TcpClient，蓝牙是 BthStream。关掉它连接就断了。</summary>
    public IDisposable? Link { get; set; }

    public SecureChannel? Channel { get; set; }
    public Thread? Reader { get; set; }
    public volatile bool Alive;
    public long Sent;
    public long LastSeen = SteadyClock.Now;

    public bool IsBluetooth => Transport == Transport.Bluetooth;

    public void Dispose()
    {
        Alive = false;

        try
        {
            Channel?.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            Link?.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}

/// <summary>
/// 主控端：本机键鼠 → 按布局判断边缘 → 加密传输 → 目标机注入。
/// 指针在远程模式下把本机光标钉在显示器中心（锚点），用「事件坐标 - 锚点」还原单次位移。
///
/// 连上过的设备会记在 <see cref="_wanted"/> 里；断了由后台线程自动重连（配对过就不需要配对码），
/// 对方换了 IP 时按机器标识通过局域网发现找回。
/// </summary>
public sealed class HostEngine : IDisposable
{
    private const int ReconnectPollMs = 500;
    private static readonly int[] BackoffSeconds = { 3, 6, 12, 20 };

    private sealed class WantedEntry
    {
        public required PeerTarget Target;
        public long NextAttempt;
        public int Failures;
        public bool Paused;
        public bool NeedsPairing;
        public bool Announced;
    }

    private readonly object _gate = new();

    /// <summary>
    /// 保护本机/远端状态机（_active、_remote、CaptureMode 及指针几何）。
    /// 这些字段会被 PumpLoop、热键、心跳/读线程、UI 等多个线程修改，必须原子切换，
    /// 否则可能落得「钩子在吞键、引擎却把键丢弃」的不一致状态，把本机键盘永久锁死。
    /// 锁内只做快速字段读写，绝不做网络 IO；需要 _gate 时只能在 _stateGate 之内嵌套，反向不行。
    /// </summary>
    private readonly object _stateGate = new();

    private readonly List<PeerLink> _peers = new();
    private readonly List<WantedEntry> _wanted = new();
    private readonly BlockingCollection<RawInput> _queue = new(new ConcurrentQueue<RawInput>(), 8192);
    private readonly ConcurrentDictionary<ushort, bool> _downKeys = new();
    private readonly ConcurrentDictionary<string, byte> _connecting = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoResetEvent _reconnectSignal = new(false);
    private readonly Identity _identity;
    private readonly Guid _machineId;
    private readonly byte[] _nonce = new byte[4];
    private readonly Func<Guid, byte[]?> _lookupSecret;
    private readonly Action<Guid, string, byte[]> _savePairing;
    private readonly bool _installHooks;

    private InputHooks? _hooks;
    private Thread? _pump;
    private Thread? _reconnectThread;
    private System.Threading.Timer? _heartbeat;
    private volatile bool _running;
    private bool _powerSubscribed;

    private VirtualRect _localDesk;
    private PeerLink? _active;
    private volatile bool _remote;

    private double _vx;
    private double _vy;
    private double _scaleX = 1;
    private double _scaleY = 1;
    private int _anchorX;
    private int _anchorY;
    private int _push;
    private int _returnPush;
    private long _lastSwitch;
    private long _lastPushTick;
    private long _lastFlush;
    private bool _dirty;
    private int _returnX;
    private int _returnY;

    /// <summary>对方多久没有任何消息就当作断线。按不计睡眠的时钟算。</summary>
    public int HeartbeatTimeoutMs { get; set; } = 8000;

    /// <summary>直连失败后是否用局域网广播按机器标识找回对方的新 IP。自检时关掉以免广播到真实网络。</summary>
    public bool DiscoveryEnabled { get; set; } = true;

    public event Action<string>? Log;
    public event Action? StateChanged;
    public event Action? PeersChanged;
    public event Action<ClipboardContent>? ClipboardReceived;

    /// <summary>局域网发现对方换了地址，配置里保存的地址需要跟着更新。</summary>
    public event Action<string, PeerTarget>? TargetResolved;

    public HostEngine(Identity identity, string machineId, Func<Guid, byte[]?> lookupSecret,
        Action<Guid, string, byte[]> savePairing, bool installHooks = true)
    {
        _identity = identity;
        _machineId = Guid.Parse(machineId);
        _lookupSecret = lookupSecret;
        _savePairing = savePairing;
        _installHooks = installHooks;
        RandomNumberGenerator.Fill(_nonce);
        _localDesk = ScreenInfo.GetVirtualDesktop();
    }

    public bool IsRemote => _remote;
    public PeerLink? Active => _active;
    public VirtualRect LocalDesktop => _localDesk;

    public IReadOnlyList<PeerLink> Peers
    {
        get
        {
            lock (_gate)
                return _peers.ToList();
        }
    }

    /// <summary>所有已保存的设备及各自状态（已连接的带上 PeerLink）。</summary>
    public IReadOnlyList<WantedState> Wanted
    {
        get
        {
            lock (_gate)
            {
                var result = new List<WantedState>(_wanted.Count);

                foreach (var entry in _wanted)
                {
                    var peer = _peers.FirstOrDefault(p => p.Alive && Matches(p, entry.Target));
                    result.Add(new WantedState(entry.Target, entry.Paused, entry.NeedsPairing, peer));
                }

                // 连着但没被保存的（理论上不会出现）也要能在列表里看到
                foreach (var peer in _peers.Where(p => p.Alive))
                {
                    if (result.Any(w => w.Peer == peer))
                        continue;

                    result.Add(new WantedState(new PeerTarget(peer.Address, Protocol.DefaultPort, peer.Side, peer.Id, peer.Name),
                        false, false, peer));
                }

                return result;
            }
        }
    }

    public bool Start(out string error)
    {
        _localDesk = ScreenInfo.GetVirtualDesktop();

        if (_installHooks)
        {
            _hooks = new InputHooks
            {
                ObserveMoves = true,
                OnInput = raw => _queue.TryAdd(raw),
                OnHotkey = () => ThreadPool.QueueUserWorkItem(_ => Hotkey()),
            };

            if (!_hooks.Start(out error))
                return false;
        }

        _running = true;
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "LinkMouse.Pump" };
        _pump.Start();
        _heartbeat = new System.Threading.Timer(_ => Heartbeat(), null, 1000, 1000);
        _reconnectThread = new Thread(ReconnectLoop) { IsBackground = true, Name = "LinkMouse.Reconnect" };
        _reconnectThread.Start();

        // 锁屏/休眠/切用户时立即收回控制权，醒来再重装可能被系统摘掉的钩子。
        if (_installHooks)
        {
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.SessionSwitch += OnSessionSwitch;
                _powerSubscribed = true;
            }
            catch
            {
                // 没有消息泵等环境下订阅失败也不影响主流程
            }
        }

        error = string.Empty;
        return true;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume)
            ThreadPool.QueueUserWorkItem(_ => RecoverLocalAndHooks());
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.SessionLogoff:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                ThreadPool.QueueUserWorkItem(_ => ReturnLocal());
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.SessionLogon:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
            case SessionSwitchReason.SessionRemoteControl:
                ThreadPool.QueueUserWorkItem(_ => RecoverLocalAndHooks());
                break;
        }
    }

    /// <summary>先无条件收回本机控制权，再重装钩子（会话切换/休眠常把全局钩子摘掉）。</summary>
    private void RecoverLocalAndHooks()
    {
        ReturnLocal();
        _hooks?.RequestReinstall();
    }

    public PeerLink? Connect(string address, int port, Side side, Func<string, string?> pinProvider, out string error)
    {
        bool needsPairing;
        return ConnectCore(new PeerTarget(address, port, side), info => pinProvider(info.MachineName), false,
            out error, out needsPairing);
    }

    /// <summary>
    /// 通过蓝牙连接被控端。address 是对方「被控端」界面上显示的蓝牙地址；
    /// channel 为 0 时从默认频道起逐个试。实际连上的频道通过 <paramref name="usedChannel"/> 带回，保存下来下次就不用再扫。
    /// </summary>
    public PeerLink? ConnectBluetooth(string address, int channel, Side side, Func<string, string?> pinProvider,
        out string error, out int usedChannel)
    {
        bool needsPairing;
        usedChannel = channel;

        string? normalized = Bluetooth.TryParseAddress(address, out string mac, out _) ? mac : null;

        if (normalized == null)
        {
            error = Loc.T($"蓝牙地址格式不对：{address}。应该形如 AA:BB:CC:DD:EE:FF，在对方「被控端」界面上能看到。", $"Invalid Bluetooth address: {address}. Expected format AA:BB:CC:DD:EE:FF (shown on the other PC's Controlled screen).");
            return null;
        }

        var target = new PeerTarget(normalized, channel, side, Transport: Transport.Bluetooth);
        var peer = ConnectCore(target, info => pinProvider(info.MachineName), false, out error, out needsPairing,
            out int triedChannel);

        usedChannel = peer != null ? triedChannel : channel;
        return peer;
    }

    /// <summary>把设备加入自动重连名单，并立刻尝试连一次。</summary>
    public void Want(PeerTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Address))
            return;

        lock (_gate)
        {
            var entry = _wanted.FirstOrDefault(w => Matches(w.Target, target));

            if (entry == null)
            {
                _wanted.Add(new WantedEntry { Target = target });
            }
            else
            {
                // 保留旧地址解析出的信息（比如名字），其余以最新为准
                entry.Target = target with
                {
                    Name = target.Name == "对方电脑" && entry.Target.Name != "对方电脑" ? entry.Target.Name : target.Name,
                    MachineId = target.MachineId ?? entry.Target.MachineId,
                };
                entry.Paused = false;
                entry.NeedsPairing = false;
                entry.Announced = false;
                entry.Failures = 0;
                entry.NextAttempt = 0;
            }
        }

        _reconnectSignal.Set();
        PeersChanged?.Invoke();
    }

    /// <summary>用户手动断开：暂停自动重连，直到再点「连接」。</summary>
    public void Pause(string address)
    {
        lock (_gate)
        {
            var entry = _wanted.FirstOrDefault(w => SameAddress(w.Target.Address, address));
            if (entry == null)
                return;

            entry.Paused = true;
        }

        PeersChanged?.Invoke();
    }

    /// <summary>忘记这台设备：不再自动重连；若正连着也断开。</summary>
    public void Unwant(string address)
    {
        PeerLink? peer;

        lock (_gate)
        {
            _wanted.RemoveAll(w => SameAddress(w.Target.Address, address));
            peer = _peers.FirstOrDefault(p => p.Alive && SameAddress(p.Address, address));
        }

        if (peer != null)
            Disconnect(peer, Loc.T("已移除", "removed"));

        PeersChanged?.Invoke();
        StateChanged?.Invoke();
    }

    /// <summary>更新某台已保存设备的方向（未连接时也能改）。</summary>
    public void UpdateSide(string address, Side side)
    {
        lock (_gate)
        {
            var entry = _wanted.FirstOrDefault(w => SameAddress(w.Target.Address, address));
            if (entry != null)
                entry.Target = entry.Target with { Side = side };
        }
    }

    public void Disconnect(PeerLink peer, string? reason = null)
    {
        DropPeer(peer, reason ?? Loc.T("已断开", "disconnected"));
    }

    public void SetSide(PeerLink peer, Side side)
    {
        if (peer.Side == side)
            return;

        bool isActive;
        lock (_stateGate)
            isActive = ReferenceEquals(peer, _active);

        if (isActive)
            ReturnLocal();

        peer.Side = side;

        lock (_gate)
        {
            var entry = _wanted.FirstOrDefault(w => Matches(peer, w.Target));
            if (entry != null)
                entry.Target = entry.Target with { Side = side };
        }

        PeersChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void SendTo(PeerLink peer)
    {
        if (!peer.Alive)
            return;

        bool remote;
        lock (_stateGate)
            remote = _remote;

        if (remote)
            ReturnLocal();

        var (start, end) = SliceOf(peer, peer.Side);
        double u = (start + end) / 2;
        var d = _localDesk;

        int x;
        int y;

        switch (peer.Side)
        {
            case Side.Right:
                x = d.Right - 2;
                y = d.DenormY(u);
                break;
            case Side.Left:
                x = d.Left + 1;
                y = d.DenormY(u);
                break;
            case Side.Bottom:
                x = d.DenormX(u);
                y = d.Bottom - 2;
                break;
            default:
                x = d.DenormX(u);
                y = d.Top + 1;
                break;
        }

        Enter(peer, peer.Side, x, y);
    }

    public void ReturnLocal()
    {
        PeerLink? peer;
        int returnX, returnY;

        lock (_stateGate)
        {
            peer = _active;

            // 无论状态是否一致，都先关掉捕获、把控制权收回本机——这是本机键盘不被锁死的根本保证。
            _active = null;
            _remote = false;

            if (_hooks != null)
                _hooks.CaptureMode = false;

            _push = 0;
            _returnPush = 0;
            _lastSwitch = Environment.TickCount64;

            if (peer != null)
            {
                var d = _localDesk;
                var pd = peer.Desktop;

                double t = peer.Side is Side.Left or Side.Right
                    ? pd.NormY((int)Math.Round(_vy))
                    : pd.NormX((int)Math.Round(_vx));

                var (start, end) = SliceOf(peer, peer.Side);
                double u = start + Math.Clamp(t, 0, 1) * (end - start);

                switch (peer.Side)
                {
                    case Side.Right:
                        _returnX = d.Right - 2;
                        _returnY = d.DenormY(u);
                        break;
                    case Side.Left:
                        _returnX = d.Left + 1;
                        _returnY = d.DenormY(u);
                        break;
                    case Side.Bottom:
                        _returnX = d.DenormX(u);
                        _returnY = d.Bottom - 2;
                        break;
                    default:
                        _returnX = d.DenormX(u);
                        _returnY = d.Top + 1;
                        break;
                }
            }
            else if (_returnX == 0 && _returnY == 0)
            {
                _returnX = _localDesk.CenterX;
                _returnY = _localDesk.CenterY;
            }

            returnX = _returnX;
            returnY = _returnY;
        }

        // 释放按键要写网络、可能阻塞，移动光标会产生输入——都放到锁外，免得堵住其它线程收回控制权。
        if (peer != null)
            ReleaseKeys(peer);

        ScreenInfo.SetCursorPosition(returnX, returnY);

        Log?.Invoke(Loc.T("鼠标回到本机", "Mouse returned to this PC"));
        StateChanged?.Invoke();
    }

    /// <summary>
    /// 无条件强制收回控制权：不依赖 _remote/_active 是否一致，一定关掉捕获并释放按键。
    /// 供热键和托盘「强制收回」使用，是键盘万一卡死时的最后逃生口。
    /// </summary>
    public void ForceLocal()
    {
        ReturnLocal();
    }

    public void BroadcastClipboard(ClipboardContent content)
    {
        List<PeerLink> targets;
        lock (_gate)
            targets = _peers.Where(p => p.Alive).ToList();

        if (targets.Count == 0)
            return;

        if (content.Kind == ClipboardKind.Text && content.Text != null)
        {
            byte[] payload = Payloads.Text(content.Text);
            if (payload.Length > 512 * 1024)
            {
                Log?.Invoke(Loc.T("剪贴板文本超过 512KB，未同步", "Clipboard text exceeds 512 KB and was not synced"));
                return;
            }

            foreach (var peer in targets)
                SendOrDrop(peer, MessageType.ClipboardText, payload);

            return;
        }

        if (content.Kind == ClipboardKind.Files && content.Files is { Count: > 0 })
        {
            // 蓝牙只有一两百 KB/s，传个大文件要几十分钟，期间还会把键鼠帧挤在后面——直接不给传
            if (targets.Any(p => p.IsBluetooth))
            {
                Log?.Invoke(Loc.T("蓝牙连接不支持传输文件，已跳过（剪贴板文字仍会同步）", "File transfer is not supported over Bluetooth; skipped (clipboard text still syncs)"));
                targets = targets.Where(p => !p.IsBluetooth).ToList();

                if (targets.Count == 0)
                    return;
            }

            var files = content.Files.ToList();
            Task.Run(() =>
            {
                foreach (var peer in targets)
                {
                    if (!peer.Alive)
                        continue;

                    try
                    {
                        FileTransfer.Send(peer.Channel!, files, message => Log?.Invoke(message));
                    }
                    catch (Exception ex)
                    {
                        DropPeer(peer, Loc.T("文件传输失败：", "File transfer failed: ") + ex.Message);
                    }
                }
            });
        }
    }

    public void Dispose()
    {
        _running = false;

        if (_powerSubscribed)
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.SessionSwitch -= OnSessionSwitch;
            }
            catch
            {
                // ignore
            }

            _powerSubscribed = false;
        }

        try
        {
            _hooks?.Dispose();
        }
        catch
        {
            // ignore
        }

        _hooks = null;
        _heartbeat?.Dispose();
        _heartbeat = null;
        _queue.CompleteAdding();
        _reconnectSignal.Set();

        List<PeerLink> snapshot;
        lock (_gate)
        {
            snapshot = _peers.ToList();
            _peers.Clear();
        }

        foreach (var peer in snapshot)
            peer.Dispose();

        var pump = _pump;
        _pump = null;
        if (pump != null && pump.IsAlive && pump.ManagedThreadId != Environment.CurrentManagedThreadId)
            pump.Join(1500);

        var reconnect = _reconnectThread;
        _reconnectThread = null;
        if (reconnect != null && reconnect.IsAlive && reconnect.ManagedThreadId != Environment.CurrentManagedThreadId)
            reconnect.Join(1000);
    }

    private void Hotkey()
    {
        bool capturing;
        lock (_stateGate)
            capturing = _remote || (_hooks != null && _hooks.CaptureMode);

        if (capturing)
        {
            ForceLocal();
            return;
        }

        PeerLink? target;
        lock (_gate)
            target = _peers.FirstOrDefault(p => p.Alive);

        if (target != null)
            SendTo(target);
        else
            Log?.Invoke(Loc.T("还没有连接设备，按 Ctrl+Alt+Space 无效", "No device is connected; Ctrl+Alt+Space has no effect"));
    }

    private void PumpLoop()
    {
        _lastFlush = Environment.TickCount64;

        while (_running)
        {
            if (_queue.TryTake(out var raw, 3))
            {
                try
                {
                    Handle(raw);
                }
                catch (Exception ex)
                {
                    Log?.Invoke(Loc.T("处理输入失败：", "Input handling failed: ") + ex.Message);
                }
            }

            if (_dirty && Environment.TickCount64 - _lastFlush >= 3)
            {
                _lastFlush = Environment.TickCount64;
                FlushPointer();
            }
        }
    }

    private void Handle(RawInput raw)
    {
        if (raw.Kind == RawKind.Move)
        {
            bool remote;
            lock (_stateGate)
                remote = _remote;

            if (remote)
                HandleRemoteMove(raw.X, raw.Y);
            else
                HandleLocalMove(raw.X, raw.Y);

            return;
        }

        PeerLink? peer;
        lock (_stateGate)
        {
            if (!_remote)
                return;

            peer = _active;
            if (peer == null)
                return;
        }

        switch (raw.Kind)
        {
            case RawKind.ButtonDown:
                FlushPointer(true);
                SendOrDrop(peer, MessageType.Button, new[] { (byte)raw.Data, (byte)1 });
                break;

            case RawKind.ButtonUp:
                FlushPointer(true);
                SendOrDrop(peer, MessageType.Button, new[] { (byte)raw.Data, (byte)0 });
                break;

            case RawKind.Wheel:
            case RawKind.HorizontalWheel:
                FlushPointer(true);
                SendOrDrop(peer, MessageType.Wheel, WheelPayload(raw.Data, raw.Kind == RawKind.HorizontalWheel));
                break;

            case RawKind.KeyDown:
                FlushPointer(true);
                if (TrySend(peer, MessageType.Key, KeyPayload(raw.Scan, raw.VirtualKey, raw.Extended, true)))
                    _downKeys[raw.Scan] = raw.Extended;
                break;

            case RawKind.KeyUp:
                FlushPointer(true);
                TrySend(peer, MessageType.Key, KeyPayload(raw.Scan, raw.VirtualKey, raw.Extended, false));
                _downKeys.TryRemove(raw.Scan, out _);
                break;
        }
    }

    private void HandleLocalMove(int x, int y)
    {
        lock (_gate)
        {
            if (_peers.Count == 0)
                return;
        }

        long now = Environment.TickCount64;
        if (now - _lastSwitch < 250)
            return;

        var d = _localDesk;

        int parkRight = d.Right - 1 - LayoutMath.ParkInset;
        if (x >= parkRight)
        {
            var peer = Pick(Side.Right, y);
            if (peer != null && Accumulate(x - parkRight, now, parkRight, y))
            {
                Enter(peer, Side.Right, x, y);
                return;
            }
        }
        else if (x > parkRight - 40)
        {
            _push = 0;
        }

        int parkLeft = d.Left + LayoutMath.ParkInset;
        if (x <= parkLeft)
        {
            var peer = Pick(Side.Left, y);
            if (peer != null && Accumulate(parkLeft - x, now, parkLeft, y))
            {
                Enter(peer, Side.Left, x, y);
                return;
            }
        }
        else if (x < parkLeft + 40)
        {
            _push = 0;
        }

        int parkTop = d.Top + LayoutMath.ParkInset;
        if (y <= parkTop)
        {
            var peer = Pick(Side.Top, x);
            if (peer != null && Accumulate(parkTop - y, now, x, parkTop))
            {
                Enter(peer, Side.Top, x, y);
                return;
            }
        }
        else if (y < parkTop + 40)
        {
            _push = 0;
        }

        int parkBottom = d.Bottom - 1 - LayoutMath.ParkInset;
        if (y >= parkBottom)
        {
            var peer = Pick(Side.Bottom, x);
            if (peer != null && Accumulate(y - parkBottom, now, x, parkBottom))
            {
                Enter(peer, Side.Bottom, x, y);
                return;
            }
        }
        else if (y > parkBottom - 40)
        {
            _push = 0;
        }

        if (now - _lastPushTick > 400)
            _push = 0;
    }

    private bool Accumulate(int travel, long now, int parkX, int parkY)
    {
        if (travel <= 0)
            return false;

        if (now - _lastPushTick > 400)
            _push = 0;

        _lastPushTick = now;
        _push += travel;
        ScreenInfo.SetCursorPosition(parkX, parkY);

        if (_push < LayoutMath.CrossThreshold)
            return false;

        _push = 0;
        return true;
    }

    private void Enter(PeerLink peer, Side side, int localX, int localY)
    {
        var d = _localDesk;
        var pd = peer.Desktop;
        var (start, end) = SliceOf(peer, side);

        double t = side is Side.Left or Side.Right ? d.NormY(localY) : d.NormX(localX);
        double u = Math.Clamp((t - start) / Math.Max(1e-6, end - start), 0, 1);

        double vx, vy;
        if (side is Side.Left or Side.Right)
        {
            vy = pd.Top + u * (pd.Height - 1);
            // 设备在右侧时，指针从对方的左边缘进入；在左侧时从右边缘进入
            vx = side == Side.Right ? pd.Left : pd.Right - 1;
        }
        else
        {
            vx = pd.Left + u * (pd.Width - 1);
            // 设备在下方时从对方的上边缘进入；在上方时从下边缘进入
            vy = side == Side.Bottom ? pd.Top : pd.Bottom - 1;
        }

        double scaleX = pd.Width / (double)Math.Max(1, d.Width);
        double scaleY = pd.Height / (double)Math.Max(1, d.Height);

        var monitor = ScreenInfo.GetMonitors().FirstOrDefault(m => m.Bounds.Contains(localX, localY));
        var bounds = monitor?.Bounds ?? d;
        int anchorX = bounds.CenterX;
        int anchorY = bounds.CenterY;

        // 先钉锚点再开捕获，免得捕获到锚定前的旧坐标让远端指针跳一下。
        ScreenInfo.SetCursorPosition(anchorX, anchorY);

        lock (_stateGate)
        {
            _vx = vx;
            _vy = vy;
            _scaleX = scaleX;
            _scaleY = scaleY;
            _anchorX = anchorX;
            _anchorY = anchorY;

            _active = peer;
            _remote = true;

            if (_hooks != null)
                _hooks.CaptureMode = true;

            _returnPush = 0;
            _lastSwitch = Environment.TickCount64;
        }

        FlushPointer(true);

        Log?.Invoke(Loc.T($"鼠标进入「{peer.Name}」", $"Mouse entered \"{peer.Name}\""));
        StateChanged?.Invoke();
    }

    private void HandleRemoteMove(int x, int y)
    {
        bool shouldReturn = false;

        lock (_stateGate)
        {
            var peer = _active;
            if (peer == null)
                return;

            int dx = x - _anchorX;
            int dy = y - _anchorY;
            if (dx == 0 && dy == 0)
                return;

            ScreenInfo.SetCursorPosition(_anchorX, _anchorY);

            var d = peer.Desktop;
            double nx = _vx + dx * _scaleX;
            double ny = _vy + dy * _scaleY;

            switch (peer.Side)
            {
                case Side.Right:
                    if (nx < d.Left)
                    {
                        _returnPush += (int)Math.Min(48, d.Left - nx);
                        nx = d.Left;
                    }
                    else if (nx > d.Left + 8)
                    {
                        _returnPush = 0;
                    }

                    break;

                case Side.Left:
                    if (nx > d.Right - 1)
                    {
                        _returnPush += (int)Math.Min(48, nx - (d.Right - 1));
                        nx = d.Right - 1;
                    }
                    else if (nx < d.Right - 9)
                    {
                        _returnPush = 0;
                    }

                    break;

                case Side.Bottom:
                    if (ny < d.Top)
                    {
                        _returnPush += (int)Math.Min(48, d.Top - ny);
                        ny = d.Top;
                    }
                    else if (ny > d.Top + 8)
                    {
                        _returnPush = 0;
                    }

                    break;

                default:
                    if (ny > d.Bottom - 1)
                    {
                        _returnPush += (int)Math.Min(48, ny - (d.Bottom - 1));
                        ny = d.Bottom - 1;
                    }
                    else if (ny < d.Bottom - 9)
                    {
                        _returnPush = 0;
                    }

                    break;
            }

            _vx = d.ClampX(nx);
            _vy = d.ClampY(ny);
            _dirty = true;

            if (_returnPush >= LayoutMath.CrossThreshold)
                shouldReturn = true;
        }

        if (shouldReturn)
            ReturnLocal();
    }

    private void FlushPointer(bool force = false)
    {
        PeerLink? peer;
        int x, y;

        lock (_stateGate)
        {
            if (!force && !_dirty)
                return;

            _dirty = false;

            peer = _active;
            if (peer == null || !_remote)
                return;

            x = (int)Math.Round(_vx);
            y = (int)Math.Round(_vy);
        }

        SendOrDrop(peer, MessageType.PointerAbs, PointerPayload(x, y));
    }

    private void ReleaseKeys(PeerLink peer)
    {
        foreach (var pair in _downKeys)
        {
            try
            {
                peer.Channel?.Send(MessageType.Key, KeyPayload(pair.Key, 0, pair.Value, false));
            }
            catch
            {
                // 通道已经断了
            }
        }

        _downKeys.Clear();
    }

    private PeerLink? Pick(Side side, int along)
    {
        List<PeerLink> list;
        lock (_gate)
            list = _peers.Where(p => p.Alive && p.Side == side).ToList();

        if (list.Count == 0)
            return null;

        var d = _localDesk;
        double t = side is Side.Left or Side.Right
            ? (along - d.Top) / (double)Math.Max(1, d.Height - 1)
            : (along - d.Left) / (double)Math.Max(1, d.Width - 1);

        var slices = LayoutMath.Slices(list.Select(p => (p.Id, Weight(p, side))));

        foreach (var peer in list)
        {
            var (start, end) = slices[peer.Id];
            if (t >= start && t <= end)
                return peer;
        }

        return list[0];
    }

    private (double Start, double End) SliceOf(PeerLink peer, Side side)
    {
        List<PeerLink> list;
        lock (_gate)
            list = _peers.Where(p => p.Alive && p.Side == side).ToList();

        if (list.Count == 0)
            return (0, 1);

        var slices = LayoutMath.Slices(list.Select(p => (p.Id, Weight(p, side))));
        return slices.TryGetValue(peer.Id, out var slice) ? slice : (0, 1);
    }

    private static double Weight(PeerLink peer, Side side)
        => side is Side.Left or Side.Right ? peer.Desktop.Height : peer.Desktop.Width;

    private void Heartbeat()
    {
        if (!_running)
            return;

        List<PeerLink> snapshot;
        lock (_gate)
            snapshot = _peers.ToList();

        foreach (var peer in snapshot)
        {
            if (!peer.Alive)
                continue;

            // 用不计睡眠的时钟：合盖/休眠醒来不会把睡眠时间误判成心跳丢失
            if (SteadyClock.Now - peer.LastSeen > HeartbeatTimeoutMs)
            {
                DropPeer(peer, Loc.T("心跳超时", "heartbeat timeout"));
                continue;
            }

            SendOrDrop(peer, MessageType.Heartbeat, ReadOnlySpan<byte>.Empty);
        }
    }

    private void ReadLoop(PeerLink peer)
    {
        var receiver = new FileReceiver();
        receiver.Completed += files =>
            ClipboardReceived?.Invoke(new ClipboardContent(ClipboardKind.Files, null, files));
        receiver.Log += message => Log?.Invoke(message);

        try
        {
            while (peer.Alive)
            {
                if (!peer.Channel!.Receive(out var type, out var payload))
                    break;

                peer.LastSeen = SteadyClock.Now;

                if (type == MessageType.Bye)
                    break;

                if (type == MessageType.ClipboardText)
                {
                    ClipboardReceived?.Invoke(
                        new ClipboardContent(ClipboardKind.Text, Payloads.DecodeText(payload), null));
                    continue;
                }

                receiver.Handle(type, payload);
            }
        }
        catch
        {
            // 断开或解密失败
        }
        finally
        {
            receiver.Dispose();
            DropPeer(peer, Loc.T("连接已断开", "connection closed"));
        }
    }

    private void DropPeer(PeerLink peer, string reason)
    {
        if (!peer.Alive)
            return;

        peer.Alive = false;

        // 先收回控制权（关掉捕获），再去发 Bye / Dispose。
        // 否则同步写卡在死链路上时，Bye 和 Dispose 会抢同一把发送锁阻塞，把清捕获的 ReturnLocal
        // 堵在后面，本机键盘一直死着——8 秒心跳保险也就形同虚设了。
        bool wasActive;
        lock (_stateGate)
            wasActive = ReferenceEquals(_active, peer);

        if (wasActive)
            ReturnLocal();

        try
        {
            peer.Channel?.Send(MessageType.Bye, ReadOnlySpan<byte>.Empty);
        }
        catch
        {
            // ignore
        }

        peer.Dispose();

        bool willReconnect;

        lock (_gate)
        {
            _peers.Remove(peer);
            willReconnect = _wanted.Any(w => Matches(peer, w.Target) && !w.Paused);
        }

        // 断了之后别立刻又扑上去，给对方一点重启监听的时间
        lock (_gate)
        {
            foreach (var entry in _wanted.Where(w => Matches(peer, w.Target)))
                entry.NextAttempt = SteadyClock.Now + 1500;
        }

        Log?.Invoke(Loc.T(
            $"「{peer.Name}」{reason}" + (willReconnect ? "，将自动重连" : string.Empty),
            $"\"{peer.Name}\" {reason}" + (willReconnect ? ", will reconnect automatically" : string.Empty)));
        PeersChanged?.Invoke();
        StateChanged?.Invoke();
    }

    // ---- 连接与自动重连 ----

    private PeerLink? ConnectCore(PeerTarget target, Func<HelloInfo, string?> pinProvider, bool silent,
        out string error, out bool needsPairing)
    {
        int ignoredChannel;
        return ConnectCore(target, pinProvider, silent, out error, out needsPairing, out ignoredChannel);
    }

    /// <summary>建立连接并完成握手。<paramref name="usedChannel"/> 只有蓝牙有意义：实际连上的 RFCOMM 频道。</summary>
    private PeerLink? ConnectCore(PeerTarget target, Func<HelloInfo, string?> pinProvider, bool silent,
        out string error, out bool needsPairing, out int usedChannel)
    {
        error = string.Empty;
        needsPairing = false;
        usedChannel = target.Port;
        string address = target.Address.Trim();
        string key = KeyOf(target);

        // 同一地址正在连（用户点了连接 / 后台正在重试）就不重复发起
        if (!_connecting.TryAdd(key, 0))
        {
            error = Loc.T("正在连接中", "Already connecting");
            return null;
        }

        try
        {
            lock (_gate)
            {
                var existing = _peers.FirstOrDefault(p => p.Alive && p.Transport == target.Transport
                                                          && SameAddress(p.Address, address));
                if (existing != null)
                    return existing;
            }

            Stream stream;
            IDisposable link;
            SendMode mode;

            if (target.IsBluetooth)
            {
                var bluetooth = BthStream.Connect(address, target.Port, 8000, out error, out usedChannel);

                if (bluetooth == null)
                    return null;

                // 蓝牙只有一两百 KB/s，写会阻塞，发送必须走后台队列，否则指针和心跳全被堵住
                stream = bluetooth;
                link = bluetooth;
                mode = SendMode.Queued;
            }
            else
            {
                var tcp = new TcpClient { NoDelay = true };
                try
                {
                    if (!tcp.ConnectAsync(address, target.Port).Wait(6000))
                    {
                        tcp.Dispose();
                        error = Loc.T($"连接 {address}:{target.Port} 超时，检查 IP、防火墙和对方是否已开始监听", $"Timed out connecting to {address}:{target.Port}. Check the IP, firewall, and whether the other PC has started listening.");
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    tcp.Dispose();
                    error = Loc.T("连接失败：", "Connection failed: ") + Inner(ex).Message;
                    return null;
                }

                stream = tcp.GetStream();
                link = tcp;
                mode = SendMode.Synchronous;
            }

            try
            {
                var hello = new HelloInfo
                {
                    MachineName = Environment.MachineName,
                    MachineId = _machineId,
                    Role = PeerRole.Controller,
                    Desktop = _localDesk,
                    PublicKey = _identity.PublicKey,
                    NoncePrefix = _nonce,
                };

                var result = Handshake.Run(stream, PeerRole.Controller, _identity, hello,
                    null, pinProvider, _lookupSecret, out error);

                if (result == null)
                {
                    link.Dispose();

                    if (error.Contains(Loc.T("已取消配对", "Pairing cancelled"), StringComparison.Ordinal))
                    {
                        needsPairing = true;
                        error = Loc.T($"需要重新配对：请在对方电脑上查看配对码，再点「连接」", "Pairing required again: check the pairing code on the other PC, then click \"Connect\".");
                    }

                    return null;
                }

                var peer = new PeerLink
                {
                    Id = result.Peer.MachineId.ToString("N"),
                    Address = address,
                    Name = result.Peer.MachineName,
                    Desktop = result.Peer.Desktop,
                    Side = target.Side,
                    Transport = target.Transport,
                    Link = link,
                    Channel = new SecureChannel(stream, result.Key, _nonce, result.PeerNoncePrefix, mode),
                    Alive = true,
                    LastSeen = SteadyClock.Now,
                };

                // 蓝牙连上的频道可能不是保存的那个，以实际连上的为准
                if (target.IsBluetooth && usedChannel != target.Port)
                    target = target with { Port = usedChannel };

                stream.ReadTimeout = Timeout.Infinite;

                // 局域网走同步写：链路死掉时写会阻塞。给个有限超时让它尽快失败 → 触发断线收尾，
                // 而不是把 PumpLoop 卡住十几秒、期间本机键盘一直被捕获（热键仍可立即收回）。
                if (!target.IsBluetooth)
                    stream.WriteTimeout = 5000;

                if (result.NewPairSecret != null)
                    _savePairing(result.Peer.MachineId, result.Peer.MachineName, result.NewPairSecret);

                lock (_gate)
                {
                    _peers.Add(peer);

                    foreach (var entry in _wanted.Where(w => Matches(peer, w.Target)))
                    {
                        entry.Target = entry.Target with
                        {
                            Address = address,
                            Port = target.Port,
                            Side = target.Side,
                            Transport = target.Transport,
                            MachineId = peer.Id,
                            Name = peer.Name,
                        };
                        entry.NeedsPairing = false;
                        entry.Announced = false;
                        entry.Failures = 0;
                    }
                }

                peer.Reader = new Thread(() => ReadLoop(peer)) { IsBackground = true, Name = "LinkMouse.Peer" };
                peer.Reader.Start();

                Log?.Invoke(Loc.T(
                    $"已连接「{peer.Name}」 {result.Peer.Desktop}" +
                    (peer.IsBluetooth ? $"（蓝牙 {address} 频道 {target.Port}）" : string.Empty) +
                    (result.UsedPin ? "，已完成配对" : "，已配对设备直接进入"),
                    $"Connected to \"{peer.Name}\" {result.Peer.Desktop}" +
                    (peer.IsBluetooth ? $" (Bluetooth {address} channel {target.Port})" : string.Empty) +
                    (result.UsedPin ? ", paired" : ", known device")));
                PeersChanged?.Invoke();
                StateChanged?.Invoke();
                return peer;
            }
            catch (Exception ex)
            {
                link.Dispose();
                error = Loc.T("连接异常：", "Connection error: ") + Inner(ex).Message;
                return null;
            }
        }
        finally
        {
            _connecting.TryRemove(key, out _);
        }
    }

    /// <summary>「正在连接中」的去重键：局域网按 IP+端口，蓝牙按 MAC，两者互不干扰。</summary>
    private static string KeyOf(PeerTarget target)
        => (target.IsBluetooth ? "bth:" : "tcp:") + target.Address.Trim() + ":" + target.Port;

    private void ReconnectLoop()
    {
        while (_running)
        {
            try
            {
                _reconnectSignal.WaitOne(ReconnectPollMs);
            }
            catch
            {
                break;
            }

            if (!_running)
                break;

            List<WantedEntry> entries;
            lock (_gate)
                entries = _wanted.Where(w => !w.Paused).ToList();

            foreach (var entry in entries)
            {
                if (!_running)
                    break;

                bool connected;
                lock (_gate)
                    connected = _peers.Any(p => p.Alive && Matches(p, entry.Target));

                if (connected || entry.Paused)
                    continue;

                if (SteadyClock.Now < entry.NextAttempt)
                    continue;

                if (_connecting.ContainsKey(KeyOf(entry.Target)))
                    continue;

                try
                {
                    AttemptReconnect(entry);
                }
                catch (Exception ex)
                {
                    Log?.Invoke(Loc.T("自动重连出错：", "Auto-reconnect error: ") + ex.Message);
                    entry.NextAttempt = SteadyClock.Now + BackoffSeconds[^1] * 1000L;
                }
            }
        }
    }

    private void AttemptReconnect(WantedEntry entry)
    {
        var target = entry.Target;
        string label = LabelOf(target);

        if (!entry.Announced)
        {
            entry.Announced = true;
            Log?.Invoke(Loc.T($"「{label}」未连接，正在自动重连…", $"\"{label}\" is not connected; reconnecting automatically…"));
        }

        var peer = ConnectCore(target, _ => null, true, out string error, out bool needsPairing);

        if (peer != null)
        {
            Log?.Invoke(Loc.T($"「{peer.Name}」已自动重新连接，不需要重新输入 IP 和配对码", $"\"{peer.Name}\" reconnected automatically; no need to re-enter IP or pairing code"));
            return;
        }

        entry.Failures++;

        if (needsPairing)
        {
            if (!entry.NeedsPairing)
            {
                entry.NeedsPairing = true;
                Log?.Invoke(Loc.T($"「{label}」需要重新配对（对方可能清过配对记录）。点设备行的「连接」并输入配对码一次即可。", $"\"{label}\" needs pairing again (the other PC may have cleared its pairings). Click \"Connect\" on its row and enter the pairing code once."));
                PeersChanged?.Invoke();
            }

            entry.NextAttempt = SteadyClock.Now + 60_000;
            return;
        }

        // 对方换了 IP（DHCP 重新分配 / 换了 WiFi）：按机器标识在局域网里找一遍。
        // 蓝牙没有广播发现这回事，MAC 也不会变，直接退避重试就行。
        if (DiscoveryEnabled && target.Transport == Transport.Tcp && !string.IsNullOrEmpty(target.MachineId))
        {
            DiscoveredPeer? found = null;

            try
            {
                found = Discovery.Scan(TimeSpan.FromSeconds(1.2))
                    .FirstOrDefault(d => d.MachineId.Equals(target.MachineId, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                // 发现失败就算了
            }

            if (found != null && !SameAddress(found.Address, target.Address))
            {
                Log?.Invoke(Loc.T($"「{label}」的地址变成了 {found.Address}，改用新地址连接", $"\"{label}\" moved to {found.Address}; connecting with the new address"));
                string oldAddress = target.Address;
                target = target with { Address = found.Address, Port = found.Port };
                entry.Target = target;
                TargetResolved?.Invoke(oldAddress, target);
                PeersChanged?.Invoke();

                peer = ConnectCore(target, _ => null, true, out error, out needsPairing);

                if (peer != null)
                {
                    Log?.Invoke(Loc.T($"「{peer.Name}」已自动重新连接（新地址 {target.Address}）", $"\"{peer.Name}\" reconnected automatically (new address {target.Address})"));
                    return;
                }

                if (needsPairing)
                {
                    entry.NeedsPairing = true;
                    entry.NextAttempt = SteadyClock.Now + 60_000;
                    PeersChanged?.Invoke();
                    return;
                }
            }
        }

        // 静默重试，不刷屏：日志里只在开始重连时提示过一次
        entry.NextAttempt = SteadyClock.Now + BackoffSeconds[Math.Min(entry.Failures - 1, BackoffSeconds.Length - 1)] * 1000L;
    }

    private static string LabelOf(PeerTarget target)
        => target.Name == "对方电脑" || string.IsNullOrEmpty(target.Name) ? target.Address : target.Name;

    private static bool SameAddress(string? a, string? b)
        => string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>已连接的 PeerLink 与一条保存的记录是否指向同一台机器（且走的是同一条链路）。</summary>
    private static bool Matches(PeerLink peer, PeerTarget target)
    {
        if (peer.Transport != target.Transport)
            return false;

        if (!string.IsNullOrEmpty(peer.Id) && !string.IsNullOrEmpty(target.MachineId) &&
            string.Equals(peer.Id, target.MachineId, StringComparison.OrdinalIgnoreCase))
            return true;

        return SameAddress(peer.Address, target.Address);
    }

    private static bool Matches(PeerTarget a, PeerTarget b)
    {
        if (a.Transport != b.Transport)
            return false;

        if (!string.IsNullOrEmpty(a.MachineId) && !string.IsNullOrEmpty(b.MachineId) &&
            string.Equals(a.MachineId, b.MachineId, StringComparison.OrdinalIgnoreCase))
            return true;

        return SameAddress(a.Address, b.Address) && a.Port == b.Port;
    }

    private bool TrySend(PeerLink peer, MessageType type, ReadOnlySpan<byte> payload)
    {
        try
        {
            peer.Channel!.Send(type, payload);
            Interlocked.Increment(ref peer.Sent);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SendOrDrop(PeerLink peer, MessageType type, ReadOnlySpan<byte> payload)
    {
        if (!TrySend(peer, type, payload))
            DropPeer(peer, Loc.T("发送失败", "send failed"));
    }

    private static byte[] PointerPayload(int x, int y)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), y);
        return buffer;
    }

    private static byte[] WheelPayload(int delta, bool horizontal)
    {
        var buffer = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), delta);
        buffer[4] = (byte)(horizontal ? 1 : 0);
        return buffer;
    }

    private static byte[] KeyPayload(ushort scan, ushort vk, bool extended, bool down)
    {
        var buffer = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), scan);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), vk);
        buffer[4] = (byte)(extended ? 1 : 0);
        buffer[5] = (byte)(down ? 1 : 0);
        return buffer;
    }

    private static Exception Inner(Exception ex)
        => ex is AggregateException { InnerException: not null } agg ? agg.InnerException! : ex;
}
