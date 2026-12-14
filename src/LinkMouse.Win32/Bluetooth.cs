using System.Net.Sockets;
using System.Runtime.InteropServices;
using LinkMouse.Core;

namespace LinkMouse.Win32;

/// <summary>
/// 蓝牙 RFCOMM：不走 IP 栈，直接在 Winsock 的蓝牙地址族（AF_BTH）上开一条流式 socket，
/// 语义和 TCP 一样——双向有序字节流。配对由 Windows 设置完成，这里只管建链。
///
/// 不做 SDP 服务注册：两端都是 LinkMouse，服务端从 <see cref="FirstChannel"/> 起扫一个空闲频道，
/// 客户端先连保存的频道、不行再逐个试，省掉了拼二进制 SDP 记录那一大块。
/// </summary>
public static class Bluetooth
{
    public const int FirstChannel = 5;
    public const int LastChannel = 30;

    public const int AddressFamilyBth = 32;
    public const int ProtocolRfcomm = 3;

    private const int WsaNotInitialised = 10093;
    private const int WsaenetDown = 10050;
    private const int Wsaetimedout = 10060;
    private const int Wsaconnrefused = 10061;
    private const int Wsaafnosupport = 10047;
    private const int Wsaeaddrinuse = 10048;
    private const int Wsaeaddrnotavail = 10049;
    private const int Wsaehostdown = 10064;
    private const int Wsaeacces = 10013;
    private const int Wsaenotsock = 10038;

    private static readonly object _init = new();
    private static bool _started;

    /// <summary>地址是否像蓝牙 MAC（AA:BB:CC:DD:EE:FF，分隔符可省略或换成短横线）。</summary>
    public static bool LooksLikeAddress(string? text)
        => TryParseAddress(text, out _, out _);

    public static bool TryParseAddress(string? text, out string normalized, out ulong address)
    {
        normalized = string.Empty;
        address = 0;

        string digits = (text ?? string.Empty)
            .Replace(":", string.Empty).Replace("-", string.Empty)
            .Replace(" ", string.Empty).Trim();

        if (digits.Length != 12)
            return false;

        foreach (char c in digits)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        address = Convert.ToUInt64(digits, 16);
        normalized = FormatAddress(address);
        return true;
    }

    public static string FormatAddress(ulong address)
        => string.Join(':', new[]
        {
            ((address >> 40) & 0xFF).ToString("X2"),
            ((address >> 32) & 0xFF).ToString("X2"),
            ((address >> 24) & 0xFF).ToString("X2"),
            ((address >> 16) & 0xFF).ToString("X2"),
            ((address >> 8) & 0xFF).ToString("X2"),
            (address & 0xFF).ToString("X2"),
        });

    /// <summary>
    /// 本机蓝牙地址。没有适配器、适配器被禁用、飞行模式或蓝牙协议栈不可用时返回 null，
    /// <paramref name="error"/> 里是给用户看的原因。
    /// </summary>
    public static string? LocalAddress(out string error)
    {
        error = string.Empty;

        string? radio = FindRadioAddress();

        if (!EnsureStartup(out string startupError))
        {
            error = startupError;
            return null;
        }

        // socket 建不出来说明协议栈压根没起来（蓝牙关着、驱动没装、适配器被禁用）
        IntPtr probe = NativeMethods.socket(AddressFamilyBth, (int)SocketType.Stream, ProtocolRfcomm);

        if (probe == NativeMethods.InvalidSocket)
        {
            int code = NativeMethods.WSAGetLastError();
            error = radio == null
                ? Loc.T($"没有蓝牙适配器，或蓝牙协议栈没起来（错误码 {code}）", $"No Bluetooth adapter, or the Bluetooth stack is not running (error code {code})")
                : Loc.T($"{Describe(code)}（错误码 {code}）", $"{Describe(code)} (error code {code})");
            return null;
        }

        var local = new SockAddrBth { AddressFamily = AddressFamilyBth };
        int size = Marshal.SizeOf<SockAddrBth>();

        try
        {
            int bindCode = NativeMethods.bind(probe, ref local, size);

            // 枚举到了 radio 就认为可用：真正的绑定由 BthListener 在具体频道上做，那里的报错更准确。
            // 这里不再因为探测性 bind 失败就判死，免得把「能用的蓝牙」误报成不可用。
            if (radio != null)
                return radio;

            if (bindCode != 0)
            {
                int code = NativeMethods.WSAGetLastError();
                error = Loc.T($"{Describe(code)}（错误码 {code}）", $"{Describe(code)} (error code {code})");
                return null;
            }

            // 枚举不到 radio（极少见的驱动）就从 socket 上读：绑定到任意地址后再问它是谁
            if (NativeMethods.getsockname(probe, ref local, ref size) == 0 && local.Address != 0)
                return FormatAddress(local.Address);

            error = Loc.T("读不到蓝牙适配器地址", "Cannot read the Bluetooth adapter address");
            return null;
        }
        finally
        {
            NativeMethods.closesocket(probe);
        }
    }

    public static bool IsAvailable => LocalAddress(out _) != null;

    /// <summary>
    /// 能不能真的在某个 RFCOMM 频道上监听。适配器在、但蓝牙开关关着（或飞行模式）时，这一步才会失败；
    /// 自检和界面诊断都用它，避免把「适配器在但没开」说成「可以用」。
    /// </summary>
    public static bool CanListen(out string error)
    {
        error = string.Empty;

        if (LocalAddress(out error) == null)
            return false;

        if (!EnsureStartup(out error))
            return false;

        int lastError = 0;

        for (int channel = FirstChannel; channel <= LastChannel; channel++)
        {
            IntPtr probe = NativeMethods.socket(AddressFamilyBth, (int)SocketType.Stream, ProtocolRfcomm);

            if (probe == NativeMethods.InvalidSocket)
            {
                int code = NativeMethods.WSAGetLastError();
                error = Loc.T($"蓝牙不可用：{Describe(code)}（错误码 {code}）", $"Bluetooth unavailable: {Describe(code)} (error code {code})");
                return false;
            }

            try
            {
                var address = new SockAddrBth { AddressFamily = AddressFamilyBth, Port = channel };

                if (NativeMethods.bind(probe, ref address, Marshal.SizeOf<SockAddrBth>()) == 0)
                    return true;

                lastError = NativeMethods.WSAGetLastError();

                // 频道被占说明蓝牙是好的，只是这个频道有人用
                if (lastError == Wsaeaddrinuse)
                    return true;
            }
            finally
            {
                NativeMethods.closesocket(probe);
            }
        }

        error = Loc.T($"蓝牙不可用：{Describe(lastError)}（错误码 {lastError}）", $"Bluetooth unavailable: {Describe(lastError)} (error code {lastError})");
        return false;
    }

    /// <summary>把 Winsock 错误码翻译成用户看得懂、且带下一步提示的话。</summary>
    public static string Describe(int code)
    {
        return code switch
        {
            WsaNotInitialised => Loc.T("Winsock 没有初始化", "Winsock has not been initialised"),
            Wsaafnosupport => Loc.T("系统没有可用的蓝牙协议栈（可能是精简版系统，或驱动没装好）", "No Bluetooth stack is available (the OS may be a trimmed build, or the driver is not installed)"),
            WsaenetDown => Loc.T("蓝牙适配器没有启用——检查蓝牙开关、飞行模式，或设备管理器里是否被禁用", "The Bluetooth adapter is not enabled — check the Bluetooth switch, Airplane mode, or Device Manager"),
            Wsaetimedout => Loc.T("对方没有响应——确认对方蓝牙已打开、两台电脑已配对、并且在范围内（约 10 米）", "The other PC is not responding — make sure Bluetooth is on, the PCs are paired, and both are in range (about 10 m)"),
            Wsaconnrefused => Loc.T("对方这个频道上没有监听——确认对方已点「开始监听」，且两台电脑的版本一致", "Nothing is listening on that channel — make sure the other PC clicked \"Start listening\" and both PCs run the same version"),
            Wsaehostdown => Loc.T("对方设备不可达——先在 Windows 蓝牙设置里配对这两台电脑", "The other device is unreachable — pair the two PCs in Windows Bluetooth settings first"),
            Wsaeaddrinuse => Loc.T("蓝牙频道已被占用", "The Bluetooth channel is already in use"),
            Wsaeaddrnotavail => Loc.T("系统拒绝了蓝牙地址——多半是本机蓝牙没打开、适配器被禁用或驱动异常。打开蓝牙、退出飞行模式，或在设备管理器里启用蓝牙适配器后重试", "The system rejected the Bluetooth address — Bluetooth is probably off, the adapter disabled, or the driver is faulty. Turn on Bluetooth, exit Airplane mode, or enable the adapter in Device Manager and retry"),
            Wsaeacces => Loc.T("系统拒绝了蓝牙连接——两台电脑需要先在 Windows 设置里配对", "The system rejected the Bluetooth connection — pair the two PCs in Windows Settings first"),
            Wsaenotsock => Loc.T("蓝牙连接已关闭", "The Bluetooth connection is closed"),
            _ => Loc.T($"蓝牙错误 {code}（{new SocketException(code).Message}）", $"Bluetooth error {code} ({new SocketException(code).Message})"),
        };
    }

    internal static bool EnsureStartup(out string error)
    {
        error = string.Empty;

        lock (_init)
        {
            if (_started)
                return true;

            // .NET 自己用 Winsock 时会调用 WSAStartup，但不能假设它先于我们执行，所以这里自己来一次。
            var data = new NativeMethods.WsaData
            {
                Description = string.Empty,
                SystemStatus = string.Empty,
            };

            if (NativeMethods.WSAStartup(0x0202, ref data) != 0)
            {
                error = Loc.T("网络子系统不可用（WSAStartup 失败）", "The network subsystem is unavailable (WSAStartup failed)");
                return false;
            }

            _started = true;
            return true;
        }
    }

    /// <summary>绑定到任意蓝牙地址，返回这块 radio 的地址；没有 radio 返回 null。</summary>
    private static string? FindRadioAddress()
    {
        var find = new BluetoothFindRadioParams { Size = Marshal.SizeOf<BluetoothFindRadioParams>() };
        IntPtr handle = NativeMethods.BluetoothFindFirstRadio(ref find, out IntPtr radio);

        if (handle == NativeMethods.InvalidHandle)
            return null;

        try
        {
            do
            {
                var info = new BluetoothRadioInfo { Size = Marshal.SizeOf<BluetoothRadioInfo>() };

                if (NativeMethods.BluetoothGetRadioInfo(radio, ref info) == 0 && info.Address != 0)
                    return FormatAddress(info.Address);
            }
            while (NativeMethods.BluetoothFindNextRadio(handle, out radio));

            return null;
        }
        finally
        {
            NativeMethods.BluetoothFindRadioClose(handle);
        }
    }

    /// <summary>
    /// SOCKADDR_BTH 在 ws2bth.h 里是用 pshpack1 打包的，不是自然对齐：
    /// family 在 0、address 在 2、serviceClassId 在 10、port 在 26，共 30 字节。
    /// 少了 Pack = 1，C# 会按 8 字节对齐把它撑到 40 字节，bind 读到的地址和频道全是错位的，
    /// 系统只会回 10049（WSAEADDRNOTAVAIL）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct SockAddrBth
    {
        public ushort AddressFamily;
        public ulong Address;
        public Guid ServiceClassId;
        public int Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BluetoothFindRadioParams
    {
        public int Size;
    }

    /// <summary>
    /// BLUETOOTH_RADIO_INFO：szName 是 WCHAR[248]，整结构 520 字节。
    /// Name 的 SizeConst 写小了 dwSize 就对不上，BluetoothGetRadioInfo 直接回 1306，本机地址读不出来。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct BluetoothRadioInfo
    {
        public int Size;
        public ulong Address;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string Name;

        public uint ClassOfDevice;
        public ushort LmpSubversion;
        public ushort Manufacturer;
    }

    internal static class NativeMethods
    {
        public static readonly IntPtr InvalidSocket = new(-1);
        public static readonly IntPtr InvalidHandle = new(-1);

        /// <summary>
        /// WSADATA。中间那个指针字段在 x86/x64 上都落在偏移 8，
        /// x86 多出的两个 USHORT 正好填在 x64 的对齐填充里，所以一份定义两头通用。
        /// </summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WsaData
        {
            public ushort Version;
            public ushort HighVersion;
            public ushort MaxSockets;
            public ushort MaxUdpDg;
            public IntPtr VendorInfo;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
            public string Description;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)]
            public string SystemStatus;
        }

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int WSAStartup(ushort versionRequested, ref WsaData data);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern IntPtr socket(int addressFamily, int type, int protocol);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int bind(IntPtr socket, ref SockAddrBth address, int addressLength);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int getsockname(IntPtr socket, ref SockAddrBth address, ref int addressLength);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int listen(IntPtr socket, int backlog);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern IntPtr accept(IntPtr socket, ref SockAddrBth address, ref int addressLength);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int connect(IntPtr socket, ref SockAddrBth address, int addressLength);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int send(IntPtr socket, IntPtr buffer, int length, int flags);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int recv(IntPtr socket, IntPtr buffer, int length, int flags);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int shutdown(IntPtr socket, int how);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int closesocket(IntPtr socket);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int setsockopt(IntPtr socket, int level, int option, ref int value, int length);

        [DllImport("ws2_32.dll", SetLastError = false)]
        public static extern int WSAGetLastError();

        [DllImport("bthprops.cpl", SetLastError = false)]
        public static extern IntPtr BluetoothFindFirstRadio(ref BluetoothFindRadioParams parameters, out IntPtr radio);

        [DllImport("bthprops.cpl", SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindNextRadio(IntPtr find, out IntPtr radio);

        [DllImport("bthprops.cpl", SetLastError = false)]
        public static extern int BluetoothGetRadioInfo(IntPtr radio, ref BluetoothRadioInfo info);

        [DllImport("bthprops.cpl", SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BluetoothFindRadioClose(IntPtr find);
    }
}

/// <summary>蓝牙服务端：在某个 RFCOMM 频道上监听，接受主控端的连接。</summary>
public sealed class BthListener : IDisposable
{
    private IntPtr _socket;
    private volatile bool _closed;

    public int Channel { get; private set; }
    public string LocalAddress { get; private set; } = string.Empty;

    public bool Start(int channel, out int actual, out string error)
    {
        actual = 0;

        string? local = Bluetooth.LocalAddress(out error);
        if (local == null)
            return false;

        if (!Bluetooth.EnsureStartup(out error))
            return false;

        LocalAddress = local;

        IntPtr socket = Bluetooth.NativeMethods.socket(Bluetooth.AddressFamilyBth, (int)SocketType.Stream, Bluetooth.ProtocolRfcomm);

        if (socket == Bluetooth.NativeMethods.InvalidSocket)
        {
            int code = Bluetooth.NativeMethods.WSAGetLastError();
            error = Loc.T($"创建蓝牙 socket 失败：{Bluetooth.Describe(code)}（错误码 {code}）", $"Failed to create Bluetooth socket: {Bluetooth.Describe(code)} (error code {code})");
            return false;
        }

        int size = Marshal.SizeOf<Bluetooth.SockAddrBth>();

        // 指定频道就只试那一个；没指定就从 5 往上找第一个空闲的
        foreach (int candidate in Channels(channel))
        {
            var address = new Bluetooth.SockAddrBth { AddressFamily = Bluetooth.AddressFamilyBth, Port = candidate };
            int code = Bluetooth.NativeMethods.bind(socket, ref address, size);

            if (code == 0)
            {
                if (Bluetooth.NativeMethods.listen(socket, 4) != 0)
                {
                    int listenCode = Bluetooth.NativeMethods.WSAGetLastError();
                    error = Loc.T($"监听失败：{Bluetooth.Describe(listenCode)}（错误码 {listenCode}）", $"Listen failed: {Bluetooth.Describe(listenCode)} (error code {listenCode})");
                    Bluetooth.NativeMethods.closesocket(socket);
                    return false;
                }

                _socket = socket;
                Channel = candidate;
                actual = candidate;
                return true;
            }

            int reason = Bluetooth.NativeMethods.WSAGetLastError();

            if (reason != 10048)
            {
                // 直接说人话，界面会把它拼在「蓝牙不可用：」后面
                error = Loc.T($"{Bluetooth.Describe(reason)}（错误码 {reason}）", $"{Bluetooth.Describe(reason)} (error code {reason})");
                Bluetooth.NativeMethods.closesocket(socket);
                return false;
            }
        }

        Bluetooth.NativeMethods.closesocket(socket);
        error = Loc.T("蓝牙频道 5~30 全被占用，没有可用频道", "Bluetooth channels 5–30 are all in use; no free channel");
        return false;
    }

    private static IEnumerable<int> Channels(int channel)
    {
        if (channel >= 1 && channel <= Bluetooth.LastChannel)
        {
            yield return channel;
            yield break;
        }

        for (int candidate = Bluetooth.FirstChannel; candidate <= Bluetooth.LastChannel; candidate++)
            yield return candidate;
    }

    /// <summary>阻塞等待连接。监听已停止时返回 null。</summary>
    public BthStream? Accept()
    {
        if (_closed)
            return null;

        var remote = new Bluetooth.SockAddrBth { AddressFamily = Bluetooth.AddressFamilyBth };
        int size = Marshal.SizeOf<Bluetooth.SockAddrBth>();

        IntPtr socket = Bluetooth.NativeMethods.accept(_socket, ref remote, ref size);

        if (socket == Bluetooth.NativeMethods.InvalidSocket)
            return null;

        return new BthStream(socket, Bluetooth.FormatAddress(remote.Address));
    }

    public void Stop()
    {
        _closed = true;

        // 先把句柄拿走再关：重复 Stop 时拿到的是 Zero，不会把已关闭的句柄再关一次
        IntPtr socket = Interlocked.Exchange(ref _socket, IntPtr.Zero);

        if (socket != IntPtr.Zero)
            Bluetooth.NativeMethods.closesocket(socket);
    }

    public void Dispose() => Stop();
}

/// <summary>
/// 把一个已连接的蓝牙 socket 包装成同步 Stream。只实现 Read / Write：
/// 握手和加密通道都是同步读写，正好对上。
///
/// 读 socket 设了 250ms 的超时并在循环里重试：这样 Dispose 时不会让读线程永远卡住，
/// 同时在 closesocket 之前先等读线程离开 recv，避免句柄被别的 socket 复用后误读。
/// </summary>
public sealed class BthStream : Stream
{
    private const int SocketErrorTimeout = 10060;
    private const int PollMs = 250;

    private IntPtr _socket;
    private volatile bool _disposed;
    private int _reading;
    private int _writing;
    private int _readTimeout = Timeout.Infinite;
    private int _writeTimeout = 10_000;

    internal BthStream(IntPtr socket, string remoteAddress)
    {
        _socket = socket;
        RemoteAddress = remoteAddress;
        SetSocketTimeout(SocketOptionLevel.Socket, SocketOptionName.ReceiveTimeout, PollMs);
        SetSocketTimeout(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, _writeTimeout);
    }

    public string RemoteAddress { get; }

    public bool IsDisposed => _disposed;

    /// <summary>
    /// 连接对方的 RFCOMM 频道。<paramref name="channel"/> 不在 1~30 内时从 <see cref="Bluetooth.FirstChannel"/> 起逐个尝试；
    /// 只有「频道上没有监听」才会继续试下一个，设备不可达之类的错误直接返回，免得每都等一轮超时。
    /// </summary>
    public static BthStream? Connect(string address, int channel, int timeoutMs, out string error, out int triedChannel)
    {
        error = string.Empty;
        triedChannel = 0;

        if (!Bluetooth.TryParseAddress(address, out string normalized, out ulong target))
        {
            error = Loc.T($"蓝牙地址格式不对：{address}。应该形如 AA:BB:CC:DD:EE:FF，在对方「被控端」界面上能看到。", $"Invalid Bluetooth address: {address}. It should look like AA:BB:CC:DD:EE:FF and is shown on the other PC in the Controlled view.");
            return null;
        }

        if (!Bluetooth.EnsureStartup(out error))
            return null;

        int[] channels = channel is >= 1 and <= Bluetooth.LastChannel
            ? new[] { channel }
            : Channels();

        foreach (int candidate in channels)
        {
            triedChannel = candidate;
            var result = ConnectChannel(target, candidate, timeoutMs, out error, out int code);

            if (result != null)
                return result;

            // 只有「对方这个频道上没人听」才值得试下一个；超时、拒绝访问等换个频道也一样
            if (code != 10061)
                return null;
        }

        error = Loc.T($"{normalized} 上没有找到监听（已试 {string.Join("、", channels)} 频道）。确认对方已点「开始监听」。", $"Nothing is listening on {normalized} (tried channels {string.Join(", ", channels)}). Make sure the other PC clicked \"Start listening\".");
        return null;
    }

    private static int[] Channels()
    {
        var list = new List<int>(Bluetooth.LastChannel - Bluetooth.FirstChannel + 1);
        for (int channel = Bluetooth.FirstChannel; channel <= Bluetooth.LastChannel; channel++)
            list.Add(channel);
        return list.ToArray();
    }

    private static BthStream? ConnectChannel(ulong target, int channel, int timeoutMs, out string error, out int code)
    {
        error = string.Empty;
        code = 0;

        IntPtr socket = Bluetooth.NativeMethods.socket(Bluetooth.AddressFamilyBth, (int)SocketType.Stream, Bluetooth.ProtocolRfcomm);

        if (socket == Bluetooth.NativeMethods.InvalidSocket)
        {
            code = Bluetooth.NativeMethods.WSAGetLastError();
            error = Loc.T("创建蓝牙 socket 失败：", "Failed to create Bluetooth socket: ") + Bluetooth.Describe(code);
            return null;
        }

        var address = new Bluetooth.SockAddrBth
        {
            AddressFamily = Bluetooth.AddressFamilyBth,
            Address = target,
            Port = channel,
        };

        int size = Marshal.SizeOf<Bluetooth.SockAddrBth>();
        int result = 0;

        // 蓝牙 connect 没有超时参数，放线程上等；超时就关掉 socket 中止这次尝试
        var attempt = Task.Run(() => result = Bluetooth.NativeMethods.connect(socket, ref address, size));

        if (!attempt.Wait(timeoutMs))
        {
            Bluetooth.NativeMethods.shutdown(socket, 2);
            Bluetooth.NativeMethods.closesocket(socket);
            code = 10060;
            error = Loc.T("连接蓝牙设备超时。确认对方蓝牙已打开、两台电脑已在 Windows 设置里配对，并且在范围内。", "Timed out connecting to the Bluetooth device. Make sure Bluetooth is on, the PCs are paired in Windows Settings, and both are in range.");
            return null;
        }

        if (result != 0)
        {
            code = Bluetooth.NativeMethods.WSAGetLastError();
            Bluetooth.NativeMethods.closesocket(socket);
            error = Bluetooth.Describe(code);
            return null;
        }

        return new BthStream(socket, Bluetooth.FormatAddress(target));
    }

    public override bool CanRead => !_disposed;

    public override bool CanWrite => !_disposed;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int ReadTimeout
    {
        get => _readTimeout;
        set
        {
            if (value < Timeout.Infinite)
                throw new ArgumentOutOfRangeException(nameof(value));

            _readTimeout = value;
        }
    }

    public override int WriteTimeout
    {
        get => _writeTimeout;
        set
        {
            if (value < Timeout.Infinite)
                throw new ArgumentOutOfRangeException(nameof(value));

            _writeTimeout = value;
            SetSocketTimeout(SocketOptionLevel.Socket, SocketOptionName.SendTimeout, value);
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        Validate(buffer, offset, count);
        ThrowIfDisposed();

        if (count == 0)
            return 0;

        long deadline = _readTimeout == Timeout.Infinite
            ? long.MaxValue
            : Environment.TickCount64 + _readTimeout;

        Interlocked.Exchange(ref _reading, 1);

        try
        {
            unsafe
            {
                fixed (byte* pointer = buffer)
                {
                    while (true)
                    {
                        int received = Bluetooth.NativeMethods.recv(_socket, (IntPtr)(pointer + offset), count, 0);

                        if (received >= 0)
                            return received;

                        int code = Bluetooth.NativeMethods.WSAGetLastError();

                        if (code == SocketErrorTimeout)
                        {
                            if (_disposed)
                                return 0;

                            if (Environment.TickCount64 >= deadline)
                                throw new IOException(Loc.T("读取超时", "Read timed out"), new SocketException(code));

                            continue;
                        }

                        if (_disposed)
                            return 0;

                        throw new IOException(Bluetooth.Describe(code), new SocketException(code));
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reading, 0);
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Validate(buffer, offset, count);
        ThrowIfDisposed();

        if (count == 0)
            return;

        long deadline = _writeTimeout == Timeout.Infinite
            ? long.MaxValue
            : Environment.TickCount64 + _writeTimeout;

        Interlocked.Exchange(ref _writing, 1);

        try
        {
            unsafe
            {
                fixed (byte* pointer = buffer)
                {
                    int sent = 0;

                    while (sent < count)
                    {
                        int written = Bluetooth.NativeMethods.send(_socket, (IntPtr)(pointer + offset + sent), count - sent, 0);

                        if (written > 0)
                        {
                            sent += written;

                            // send 的超时是「每次调用」的，大帧要按整体预算判断是否还来得及
                            if (sent < count && Environment.TickCount64 >= deadline)
                                throw new IOException(Loc.T("发送超时", "Send timed out"), new SocketException(SocketErrorTimeout));

                            continue;
                        }

                        int code = Bluetooth.NativeMethods.WSAGetLastError();
                        throw new IOException(Bluetooth.Describe(code), new SocketException(code));
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _writing, 0);
        }
    }

    /// <summary>
    /// 关闭连接。先标记、再 shutdown 唤醒阻塞中的读/写，等它们退出后才 closesocket——
    /// 过早关闭句柄，万一值被系统回收分配给别的 socket，还在 recv 里的线程就会读到别人的数据。
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        _disposed = true;
        IntPtr socket = Interlocked.Exchange(ref _socket, IntPtr.Zero);

        if (socket != IntPtr.Zero)
            Bluetooth.NativeMethods.shutdown(socket, 2);

        long limit = Environment.TickCount64 + 2 * PollMs + 300;

        while ((Volatile.Read(ref _reading) != 0 || Volatile.Read(ref _writing) != 0) &&
               Environment.TickCount64 < limit)
        {
            Thread.Sleep(5);
        }

        if (socket != IntPtr.Zero)
            Bluetooth.NativeMethods.closesocket(socket);

        base.Dispose(disposing);
    }

    private void SetSocketTimeout(SocketOptionLevel level, SocketOptionName name, int milliseconds)
    {
        int value = milliseconds == Timeout.Infinite ? 0 : Math.Max(1, milliseconds);

        Bluetooth.NativeMethods.setsockopt(_socket, (int)level, (int)name, ref value, sizeof(int));
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BthStream));
    }

    private static void Validate(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);

        if (offset < 0 || count < 0 || offset + count > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
    }
}
