using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

/// <summary>被控端：监听端口、校验配对码、把收到的事件注入本机，同时收发剪贴板和文件。</summary>
public sealed class ClientEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly List<ClientSession> _sessions = new();

    private TcpListener? _listener;
    private Thread? _acceptThread;
    private BthListener? _bthListener;
    private Thread? _bthThread;
    private DiscoveryResponder? _responder;
    private volatile bool _running;

    private readonly Identity _identity;
    private readonly Guid _machineId;
    private readonly Func<Guid, byte[]?> _lookupSecret;
    private readonly Action<Guid, string, byte[]> _savePairing;

    public ClientEngine(Identity identity, string machineId, Func<Guid, byte[]?> lookupSecret,
        Action<Guid, string, byte[]> savePairing)
    {
        _identity = identity;
        _machineId = Guid.Parse(machineId);
        _lookupSecret = lookupSecret;
        _savePairing = savePairing;
    }

    public int Port { get; private set; }
    public string Pin { get; private set; } = string.Empty;
    public bool IsListening => _running;

    /// <summary>蓝牙监听是否已开启。没有适配器或蓝牙不可用时为 false，局域网监听不受影响。</summary>
    public bool IsBluetoothListening => _bthListener != null;

    /// <summary>本机蓝牙地址，形如 AA:BB:CC:DD:EE:FF；蓝牙没开启时为 null。主控端要填这个。</summary>
    public string? BluetoothAddress { get; private set; }

    /// <summary>蓝牙 RFCOMM 频道。主控端保存下来，下次直接连这个频道。</summary>
    public int BluetoothChannel { get; private set; }

    /// <summary>蓝牙监听没开成的原因（开成了就是空字符串）。界面上直接显示这个，别让用户去翻日志。</summary>
    public string BluetoothError { get; private set; } = string.Empty;

    /// <summary>主控端多久没有任何消息就当作断线。按不计睡眠的时钟算。</summary>
    public int HeartbeatTimeoutMs { get; set; } = 8000;

    /// <summary>是否开启局域网广播应答。自检时关掉，不占 UDP 端口、不往真实网络发包。</summary>
    public bool DiscoveryEnabled { get; set; } = true;

    public event Action<string>? Log;
    public event Action? StateChanged;
    public event Action<ClipboardContent>? ClipboardReceived;

    public IReadOnlyList<ClientSession> Sessions
    {
        get
        {
            lock (_gate)
                return _sessions.ToList();
        }
    }

    internal Identity Identity => _identity;
    internal string CurrentPin => Pin;
    internal string MachineIdText => _machineId.ToString("N");
    internal Func<Guid, byte[]?> LookupSecret => _lookupSecret;
    internal Action<Guid, string, byte[]> SavePairing => _savePairing;

    /// <summary>
    /// 开始监听。局域网端口连不上直接失败；蓝牙开不了只记一条日志，不影响局域网——
    /// 很多台式机根本没有蓝牙，这不该拦住用户用局域网。
    /// </summary>
    public bool Start(int port, string pin, out string error, bool bluetooth = true)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();

            _listener = listener;
            _running = true;
            Port = port;
            Pin = pin;

            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "LinkMouse.Accept" };
            _acceptThread.Start();

            if (DiscoveryEnabled)
            {
                _responder = new DiscoveryResponder();
                if (!_responder.Start(Environment.MachineName, port, _machineId.ToString("N"), out string discoveryError))
                    Log?.Invoke(Loc.T("局域网发现不可用：", "LAN discovery unavailable: ") + discoveryError);
                else
                    Log?.Invoke(Loc.T("已开启局域网自动发现", "LAN auto-discovery enabled"));
            }

            string bluetoothError;

            if (bluetooth)
                StartBluetooth(out bluetoothError);
            else
            {
                bluetoothError = Loc.T("未开启蓝牙监听", "Bluetooth listening is off");
                BluetoothError = bluetoothError;
            }

            error = string.Empty;
            Log?.Invoke(Loc.T(
                $"正在监听 {port} 端口，配对码 {Pin}" +
                (IsBluetoothListening
                    ? $"；蓝牙 {BluetoothAddress} 频道 {BluetoothChannel}"
                    : bluetoothError.Length > 0 ? $"；{bluetoothError}" : string.Empty),
                $"Listening on port {port}, pairing code {Pin}" +
                (IsBluetoothListening
                    ? $"; Bluetooth {BluetoothAddress} channel {BluetoothChannel}"
                    : bluetoothError.Length > 0 ? $"; {bluetoothError}" : string.Empty)));
            return true;
        }
        catch (Exception ex)
        {
            error = Loc.T($"监听 {port} 端口失败：{ex.Message}\r\n可能是端口被占用，或防火墙拦截。", $"Failed to listen on port {port}: {ex.Message}\r\nThe port may be in use, or blocked by the firewall.");
            _running = false;
            return false;
        }
    }

    private void StartBluetooth(out string error)
    {
        var listener = new BthListener();
        // 频道 0 = 从 5 往上找第一个空闲的。主控端默认也从 5 开始试，正常情况下一次就中
        if (!listener.Start(0, out int channel, out error))
        {
            BluetoothError = error;
            Log?.Invoke(Loc.T("蓝牙监听未开启：", "Bluetooth listening not enabled: ") + error + Loc.T("。局域网连接不受影响。", ". LAN connections are unaffected."));
            return;
        }

        _bthListener = listener;
        BluetoothAddress = listener.LocalAddress;
        BluetoothChannel = channel;
        BluetoothError = string.Empty;

        _bthThread = new Thread(BluetoothAcceptLoop) { IsBackground = true, Name = "LinkMouse.AcceptBth" };
        _bthThread.Start();

        Log?.Invoke(Loc.T(
            $"已开启蓝牙监听：{BluetoothAddress}，频道 {channel}。" +
            "对方在主控端把连接方式切到「蓝牙」填这个地址；两台电脑要先在 Windows 设置里配对。",
            $"Bluetooth listening started: {BluetoothAddress}, channel {channel}. " +
            "On the host, set the transport to \"Bluetooth\" and enter this address; pair both PCs in Windows Settings first."));
    }

    /// <summary>
    /// 蓝牙没开成时再试一次（用户可能刚把蓝牙开关打开）。成功返回 true，界面上的蓝牙行会跟着更新。
    /// 不需要停止再开始监听，局域网连接也不会被打断。
    /// </summary>
    public bool RetryBluetooth(out string error)
    {
        error = string.Empty;

        if (!_running)
            return false;

        if (IsBluetoothListening)
            return true;

        StartBluetooth(out error);
        StateChanged?.Invoke();
        return IsBluetoothListening;
    }

    public void Stop()
    {
        if (!_running && _listener == null)
            return;

        _running = false;

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // ignore
        }

        _listener = null;

        var bth = _bthListener;
        _bthListener = null;

        try
        {
            bth?.Stop();
        }
        catch
        {
            // ignore
        }

        _responder?.Dispose();
        _responder = null;

        List<ClientSession> sessions;
        lock (_gate)
        {
            sessions = _sessions.ToList();
            _sessions.Clear();
        }

        foreach (var session in sessions)
            session.Stop();

        var accept = _acceptThread;
        _acceptThread = null;

        if (accept != null && accept.IsAlive && accept.ManagedThreadId != Environment.CurrentManagedThreadId)
            accept.Join(1500);

        var bthAccept = _bthThread;
        _bthThread = null;

        if (bthAccept != null && bthAccept.IsAlive && bthAccept.ManagedThreadId != Environment.CurrentManagedThreadId)
            bthAccept.Join(1500);

        Log?.Invoke(Loc.T("已停止监听", "Stopped listening"));
        StateChanged?.Invoke();
    }

    public void BroadcastClipboard(ClipboardContent content)
    {
        List<ClientSession> sessions;
        lock (_gate)
            sessions = _sessions.ToList();

        foreach (var session in sessions)
            session.SendClipboard(content);
    }

    public void Dispose() => Stop();

    internal void Report(string message) => Log?.Invoke(message);

    internal void RaiseClipboard(ClipboardContent content) => ClipboardReceived?.Invoke(content);

    internal void OnSessionClosed(ClientSession session)
    {
        lock (_gate)
            _sessions.Remove(session);

        StateChanged?.Invoke();
    }

    /// <summary>同一台主控端重新连上来时，把它旧的那条会话收掉，避免一台机器占着两条连接。</summary>
    internal void OnSessionReady(ClientSession session)
    {
        List<ClientSession> stale;

        lock (_gate)
        {
            stale = _sessions.Where(s => !ReferenceEquals(s, session) && s.PeerId == session.PeerId).ToList();
        }

        foreach (var old in stale)
        {
            Log?.Invoke(Loc.T($"「{session.PeerName}」重新连接，关闭旧会话", $"\"{session.PeerName}\" reconnected; closing the old session"));
            old.Stop();
        }
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            TcpClient client;

            try
            {
                client = _listener!.AcceptTcpClient();
            }
            catch
            {
                break;
            }

            client.NoDelay = true;
            client.ReceiveTimeout = 120_000;

            var session = new ClientSession(client.GetStream(), client, Transport.Tcp,
                (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown", this);
            session.Start();

            lock (_gate)
                _sessions.Add(session);

            Log?.Invoke(Loc.T($"收到来自 {session.Address} 的连接请求", $"Connection request from {session.Address}"));
            StateChanged?.Invoke();
        }
    }

    private void BluetoothAcceptLoop()
    {
        var listener = _bthListener;

        while (_running && listener != null)
        {
            BthStream? stream;

            try
            {
                stream = listener.Accept();
            }
            catch
            {
                break;
            }

            // 监听被停掉时 Accept 返回 null
            if (stream == null)
                break;

            var session = new ClientSession(stream, stream, Transport.Bluetooth, stream.RemoteAddress, this);
            session.Start();

            lock (_gate)
                _sessions.Add(session);

            Log?.Invoke(Loc.T($"收到来自 {session.Address} 的蓝牙连接请求", $"Bluetooth connection request from {session.Address}"));
            StateChanged?.Invoke();
        }

        if (_running)
            Log?.Invoke(Loc.T("蓝牙监听已停止，局域网监听不受影响", "Bluetooth listening stopped; LAN listening is unaffected"));
    }
}

public sealed class ClientSession : IDisposable
{
    private readonly Stream _stream;
    private readonly IDisposable _link;
    private readonly ClientEngine _owner;
    private readonly VirtualRect _desktop;
    private readonly FileReceiver _files = new();
    private readonly ConcurrentDictionary<ushort, byte> _keysDown = new();
    private readonly ConcurrentDictionary<int, byte> _buttonsDown = new();

    private SecureChannel? _channel;
    private Thread? _thread;
    private System.Threading.Timer? _heartbeat;
    private volatile bool _running;
    private int _stopped;
    private long _lastSeen = SteadyClock.Now;
    private int _injectFailures;

    public ClientSession(Stream stream, IDisposable link, Transport transport, string address, ClientEngine owner)
    {
        _stream = stream;
        _link = link;
        _owner = owner;
        Transport = transport;
        Address = address;
        _desktop = ScreenInfo.GetVirtualDesktop();

        _files.Completed += files =>
            _owner.RaiseClipboard(new ClipboardContent(ClipboardKind.Files, null, files));
        _files.Log += message => _owner.Report(message);
    }

    public string Address { get; }
    public Transport Transport { get; }

    /// <summary>这条会话走的是蓝牙。蓝牙带宽只有一两百 KB/s，大文件不走它。</summary>
    public bool IsBluetooth => Transport == Transport.Bluetooth;

    public string PeerName { get; private set; } = Loc.T("未知设备", "Unknown device");
    public string PeerId { get; private set; } = string.Empty;
    public SecureChannel? Channel => _channel;
    public bool IsAlive => _running;

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "LinkMouse.Session" };
        _thread.Start();
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;

        _running = false;
        _heartbeat?.Dispose();
        _heartbeat = null;

        ReleaseInputs();
        _files.Dispose();

        try
        {
            _channel?.Dispose();
        }
        catch
        {
            // ignore
        }

        try
        {
            _link.Dispose();
        }
        catch
        {
            // ignore
        }

        _owner.OnSessionClosed(this);
    }

    public void Dispose() => Stop();

    public void SendClipboard(ClipboardContent content)
    {
        var channel = _channel;
        if (channel == null || !_running)
            return;

        try
        {
            if (content.Kind == ClipboardKind.Text && content.Text != null)
            {
                byte[] payload = Payloads.Text(content.Text);
                if (payload.Length <= 512 * 1024)
                    channel.Send(MessageType.ClipboardText, payload);
            }
            else if (content.Kind == ClipboardKind.Files && content.Files is { Count: > 0 })
            {
                if (IsBluetooth)
                {
                    _owner.Report(Loc.T("蓝牙连接不支持传输文件，已跳过（剪贴板文字仍会同步）", "File transfer is not supported over Bluetooth; skipped (clipboard text still syncs)"));
                    return;
                }

                var files = content.Files.ToList();
                Task.Run(() =>
                {
                    try
                    {
                        FileTransfer.Send(channel, files, _owner.Report);
                    }
                    catch (Exception ex)
                    {
                        _owner.Report(Loc.T("文件发送失败：", "File send failed: ") + ex.Message);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _owner.Report(Loc.T("剪贴板发送失败：", "Clipboard send failed: ") + ex.Message);
        }
    }

    private void Run()
    {
        try
        {
            var stream = _stream;
            var nonce = new byte[4];
            RandomNumberGenerator.Fill(nonce);

            var hello = new HelloInfo
            {
                MachineName = Environment.MachineName,
                MachineId = Guid.Parse(_owner.MachineIdText),
                Role = PeerRole.Target,
                Desktop = _desktop,
                PublicKey = _owner.Identity.PublicKey,
                NoncePrefix = nonce,
            };

            var result = Handshake.Run(stream, PeerRole.Target, _owner.Identity, hello,
                _owner.CurrentPin, _ => null, _owner.LookupSecret, out string error);

            if (result == null)
            {
                _owner.Report(Loc.T($"配对失败：{error}", $"Pairing failed: {error}"));
                Stop();
                return;
            }

            // 蓝牙带宽低、写会阻塞，发送走后台队列，免得指针和心跳被大帧堵在后面
            _channel = new SecureChannel(stream, result.Key, nonce, result.PeerNoncePrefix,
                IsBluetooth ? SendMode.Queued : SendMode.Synchronous);
            PeerName = result.Peer.MachineName;
            PeerId = result.Peer.MachineId.ToString("N");

            if (result.NewPairSecret != null)
                _owner.SavePairing(result.Peer.MachineId, result.Peer.MachineName, result.NewPairSecret);

            stream.ReadTimeout = Timeout.Infinite;
            _lastSeen = SteadyClock.Now;

            _owner.Report(Loc.T(
                $"「{PeerName}」已连接" + (IsBluetooth ? "（蓝牙）" : string.Empty) +
                (result.UsedPin ? "（已配对）" : "（已配对设备）"),
                $"\"{PeerName}\" connected" + (IsBluetooth ? " (Bluetooth)" : string.Empty) +
                (result.UsedPin ? " (paired)" : " (known device)")));

            _owner.OnSessionReady(this);
            _heartbeat = new System.Threading.Timer(_ => HeartbeatTick(), null, 1000, 1000);

            while (_running)
            {
                if (!_channel.Receive(out var type, out var payload))
                    break;

                _lastSeen = SteadyClock.Now;

                if (type == MessageType.Bye)
                    break;

                if (type == MessageType.ClipboardText)
                {
                    _owner.RaiseClipboard(
                        new ClipboardContent(ClipboardKind.Text, Payloads.DecodeText(payload), null));
                    continue;
                }

                if (_files.Handle(type, payload))
                    continue;

                Dispatch(type, payload);
            }
        }
        catch (Exception ex)
        {
            _owner.Report(Loc.T("会话异常：", "Session error: ") + ex.Message);
        }

        _owner.Report(Loc.T($"「{PeerName}」已断开", $"\"{PeerName}\" disconnected"));
        Stop();
    }

    private void Dispatch(MessageType type, byte[] payload)
    {
        switch (type)
        {
            case MessageType.PointerAbs:
                if (Protocol.TryDecodePointer(payload, out int x, out int y))
                    Inject(Injector.MoveAbsolute(x, y, _desktop));
                break;

            case MessageType.Button:
                if (payload.Length >= 2)
                {
                    int button = payload[0];
                    bool down = payload[1] != 0;

                    if (down)
                        _buttonsDown[button] = 0;
                    else
                        _buttonsDown.TryRemove(button, out _);

                    Inject(Injector.MouseButton(button, down));
                }

                break;

            case MessageType.Wheel:
                if (payload.Length >= 5)
                    Inject(Injector.Wheel(BitConverter.ToInt32(payload, 0), payload[4] != 0));
                break;

            case MessageType.Key:
                if (payload.Length >= 6)
                {
                    ushort scan = BitConverter.ToUInt16(payload, 0);
                    ushort vk = BitConverter.ToUInt16(payload, 2);
                    bool extended = payload[4] != 0;
                    bool down = payload[5] != 0;

                    if (scan != 0)
                    {
                        if (down)
                            _keysDown[scan] = 0;
                        else
                            _keysDown.TryRemove(scan, out _);
                    }

                    Inject(Injector.Key(scan, vk, extended, down));
                }

                break;
        }
    }

    private void ReleaseInputs()
    {
        foreach (ushort scan in _keysDown.Keys)
            Injector.Key(scan, 0, false, false);
        _keysDown.Clear();

        foreach (int button in _buttonsDown.Keys)
            Injector.MouseButton(button, false);
        _buttonsDown.Clear();
    }

    private void Inject(bool ok)
    {
        if (ok)
            return;

        if (Interlocked.Increment(ref _injectFailures) == 1)
        {
            _owner.Report(Loc.T(
                $"输入注入被系统拒绝（错误 {Injector.LastError}）。" +
                "如果前台窗口以管理员权限运行，请用管理员身份重启 LinkMouse。",
                $"Input injection was rejected by Windows (error {Injector.LastError}). " +
                "If the foreground window is running as administrator, restart LinkMouse as administrator."));
        }
    }

    private void HeartbeatTick()
    {
        if (!_running)
            return;

        try
        {
            _channel?.Send(MessageType.Heartbeat, ReadOnlySpan<byte>.Empty);
        }
        catch
        {
            Stop();
            return;
        }

        if (SteadyClock.Now - Interlocked.Read(ref _lastSeen) > _owner.HeartbeatTimeoutMs)
            Stop();
    }
}
