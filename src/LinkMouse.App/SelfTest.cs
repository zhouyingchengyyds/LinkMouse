using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

internal static class SelfTest
{
    public static int Run()
    {
        AttachConsole(-1);

        var lines = new List<string>();
        int failures = 0;

        void Check(string name, bool ok, string detail = "")
        {
            lines.Add($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? string.Empty : "  " + detail)}");
            if (!ok)
                failures++;
        }

        Check(Loc.T("进程架构", "Process architecture"), Environment.Is64BitProcess, Environment.Is64BitProcess ? "x64" : "x86");
        Check(Loc.T("INPUT 结构大小", "INPUT struct size"), Injector.StructSize == (Environment.Is64BitProcess ? 40 : 28),
            Injector.StructSize + Loc.T(" 字节", " bytes"));

        var desktop = ScreenInfo.GetVirtualDesktop();
        Check(Loc.T("虚拟桌面", "Virtual desktop"), !desktop.IsEmpty, desktop.ToString());

        var monitors = ScreenInfo.GetMonitors();
        Check(Loc.T("显示器枚举", "Monitor enumeration"), monitors.Count > 0,
            string.Join(" | ", monitors.Select(m => m.Bounds + (m.Primary ? Loc.T("(主)", "(primary)") : string.Empty))));

        using var identity = new Identity(null);
        var hello = new HelloInfo
        {
            MachineName = "TEST-PC",
            MachineId = Guid.NewGuid(),
            Role = PeerRole.Controller,
            Desktop = desktop,
            PublicKey = identity.PublicKey,
            NoncePrefix = new byte[] { 1, 2, 3, 4 },
        };

        HelloInfo? decoded = null;
        using (var ms = new MemoryStream(Protocol.EncodeHello(hello)))
        {
            if (Frames.TryRead(ms, out var type, out var payload) && type == MessageType.Hello)
                decoded = Protocol.DecodeHello(payload);
        }

        Check(Loc.T("Hello 编解码", "Hello encode/decode"),
            decoded != null && decoded.MachineName == "TEST-PC" && decoded.Desktop == desktop
            && decoded.PublicKey.Length == identity.PublicKey.Length,
            decoded == null ? Loc.T("解析失败", "decode failed") : decoded.Desktop.ToString());

        bool pointerOk = false;
        using (var ms = new MemoryStream(Protocol.EncodePointer(1234, 567)))
        {
            if (Frames.TryRead(ms, out var type, out var payload) && type == MessageType.PointerAbs)
                pointerOk = Protocol.TryDecodePointer(payload, out int x, out int y) && x == 1234 && y == 567;
        }

        Check(Loc.T("指针帧编解码", "Pointer frame encode/decode"), pointerOk);

        bool keyOk = false;
        using (var ms = new MemoryStream(Protocol.EncodeKey(0x1E, 0x41, false, true)))
        {
            if (Frames.TryRead(ms, out var type, out var payload) && type == MessageType.Key)
            {
                keyOk = BitConverter.ToUInt16(payload, 0) == 0x1E
                        && BitConverter.ToUInt16(payload, 2) == 0x41
                        && payload[4] == 0 && payload[5] == 1;
            }
        }

        Check(Loc.T("按键帧编解码", "Key frame encode/decode"), keyOk);

        var slices = LayoutMath.Slices(new[] { ("a", 1080.0), ("b", 1080.0) });
        bool layoutOk = slices.Count == 2
                        && slices["a"].Start == 0
                        && Math.Abs(slices["b"].End - 1) < 1e-9
                        && Math.Abs(slices["a"].End - 0.5) < 1e-9;
        Check(Loc.T("多设备分段布局", "Multi-device layout slices"), layoutOk);

        var (cryptoOk, cryptoDetail) = CryptoRoundtrip("123456");
        Check(Loc.T("配对握手与加密通道", "Pairing handshake and encrypted channel"), cryptoOk, cryptoDetail);

        var (wrongOk, wrongDetail) = WrongPinRejected();
        Check(Loc.T("错误配对码被拒绝", "Wrong pairing code rejected"), wrongOk, wrongDetail);

        var (concurrentOk, concurrentDetail) = ConcurrentSend();
        Check(Loc.T("多线程并发发送加密帧", "Concurrent encrypted sends from multiple threads"), concurrentOk, concurrentDetail);

        var (queuedOk, queuedDetail) = QueuedSend();
        Check(Loc.T("排队发送（蓝牙链路用）", "Queued send (used by Bluetooth)"), queuedOk, queuedDetail);

        string? bluetooth = Bluetooth.LocalAddress(out string bluetoothError);
        string bluetoothDetail;

        if (bluetooth == null)
        {
            bluetoothDetail = Loc.T("不可用：", "unavailable: ") + bluetoothError + Loc.T("（蓝牙功能需要适配器，局域网不受影响）", " (Bluetooth needs an adapter; LAN is unaffected)");
        }
        else if (!Bluetooth.CanListen(out string listenError))
        {
            bluetoothDetail = Loc.T($"适配器在（{bluetooth}）但无法监听：{listenError}", $"adapter present ({bluetooth}) but cannot listen: {listenError}");
        }
        else
        {
            bluetoothDetail = Loc.T($"可用，本机地址 {bluetooth}", $"available, local address {bluetooth}");
        }

        Check(Loc.T("蓝牙适配器", "Bluetooth adapter"), true, bluetoothDetail);

        var (engineOk, engineDetail) = EngineHandshake();
        Check(Loc.T("被控端引擎建立会话", "Controlled engine session"), engineOk, engineDetail);

        var (reconnectOk, reconnectDetail) = AutoReconnect();
        Check(Loc.T("断线后自动重连（免配对码）", "Auto-reconnect after disconnect (no pairing code)"), reconnectOk, reconnectDetail);

        var (heartbeatOk, heartbeatDetail) = HeartbeatTimeout();
        Check(Loc.T("心跳保活与超时回收", "Heartbeat keep-alive and timeout cleanup"), heartbeatOk, heartbeatDetail);

        Check(Loc.T("不计睡眠的时钟", "Sleep-proof clock"), SteadyClock.Now > 0 && Environment.TickCount64 >= SteadyClock.Now,
            Loc.T($"开机 {Environment.TickCount64 / 1000}s，其中未休眠 {SteadyClock.Now / 1000}s", $"uptime {Environment.TickCount64 / 1000}s, of which {SteadyClock.Now / 1000}s excluding sleep"));

        using (var hooks = new InputHooks())
        {
            bool started = hooks.Start(out string error);
            Thread.Sleep(120);
            Check(Loc.T("全局键鼠钩子", "Global keyboard/mouse hooks"), started && hooks.IsInstalled, started ? Loc.T("已安装并正常卸载", "installed and removed cleanly") : error);
        }

        Check(Loc.T("运行权限", "Privileges"), true,
            ScreenInfo.IsElevated ? Loc.T("管理员（可以操作提权窗口）", "Administrator (can drive elevated windows)") : Loc.T("普通权限（无法操作以管理员运行的窗口）", "Standard (cannot drive elevated windows)"));

        string report = string.Join(Environment.NewLine, lines) + Environment.NewLine +
                        (failures == 0 ? Loc.T("结果：全部通过", "Result: all passed") : Loc.T($"结果：{failures} 项失败", $"Result: {failures} failed"));

        try
        {
            Console.WriteLine(report);
        }
        catch
        {
            // 双击运行时没有控制台
        }

        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "selftest.log"), report + Environment.NewLine);
        }
        catch
        {
            // ignore
        }

        return failures == 0 ? 0 : 1;
    }

    private static (bool Ok, string Detail) CryptoRoundtrip(string pin)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var idA = new Identity(null);
            using var idB = new Identity(null);

            var helloA = new HelloInfo
            {
                MachineName = "A",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Controller,
                Desktop = new VirtualRect(0, 0, 1920, 1080),
                PublicKey = idA.PublicKey,
                NoncePrefix = new byte[] { 1, 2, 3, 4 },
            };

            var helloB = new HelloInfo
            {
                MachineName = "B",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Target,
                Desktop = new VirtualRect(0, 0, 2560, 1440),
                PublicKey = idB.PublicKey,
                NoncePrefix = new byte[] { 5, 6, 7, 8 },
            };

            HandshakeResult? serverResult = null;
            string serverError = string.Empty;
            string received = string.Empty;
            bool gotFrame = false;

            var server = new Thread(() =>
            {
                using var tcp = listener.AcceptTcpClient();
                using var stream = tcp.GetStream();

                serverResult = Handshake.Run(stream, PeerRole.Target, idB, helloB, pin, _ => null, _ => null,
                    out serverError);

                if (serverResult == null)
                    return;

                using var channel = new SecureChannel(stream, serverResult.Key, helloB.NoncePrefix,
                    serverResult.PeerNoncePrefix);

                if (channel.Receive(out var type, out var payload) && type == MessageType.ClipboardText)
                {
                    received = Payloads.DecodeText(payload);
                    gotFrame = true;
                }
            })
            {
                IsBackground = true,
            };

            server.Start();

            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var clientStream = client.GetStream();

            var clientResult = Handshake.Run(clientStream, PeerRole.Controller, idA, helloA, null,
                _ => pin, _ => null, out string clientError);

            if (clientResult == null)
                return (false, Loc.T("主控端握手失败：", "Controller handshake failed: ") + clientError);

            using (var channel = new SecureChannel(clientStream, clientResult.Key, helloA.NoncePrefix,
                       clientResult.PeerNoncePrefix))
            {
                channel.Send(MessageType.ClipboardText, Payloads.Text("hello-linkmouse"));
            }

            if (!server.Join(3000))
                return (false, Loc.T("对端握手超时", "Peer handshake timed out"));

            if (serverResult == null)
                return (false, Loc.T("被控端握手失败：", "Controlled-side handshake failed: ") + serverError);

            bool sameKey = clientResult.Key.SequenceEqual(serverResult.Key);
            return (sameKey && gotFrame && received == "hello-linkmouse",
                sameKey ? Loc.T("加密帧往返正常", "Encrypted round trip OK") : Loc.T("两端派生密钥不一致", "Derived keys on both sides differ"));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    private static (bool Ok, string Detail) WrongPinRejected()
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var idA = new Identity(null);
            using var idB = new Identity(null);

            var helloA = new HelloInfo
            {
                MachineName = "A",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Controller,
                Desktop = new VirtualRect(0, 0, 1920, 1080),
                PublicKey = idA.PublicKey,
                NoncePrefix = new byte[] { 1, 2, 3, 4 },
            };

            var helloB = new HelloInfo
            {
                MachineName = "B",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Target,
                Desktop = new VirtualRect(0, 0, 1920, 1080),
                PublicKey = idB.PublicKey,
                NoncePrefix = new byte[] { 5, 6, 7, 8 },
            };

            HandshakeResult? serverResult = null;

            var server = new Thread(() =>
            {
                using var tcp = listener.AcceptTcpClient();
                serverResult = Handshake.Run(tcp.GetStream(), PeerRole.Target, idB, helloB, "111111",
                    _ => null, _ => null, out _);
            })
            {
                IsBackground = true,
            };

            server.Start();

            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            var clientResult = Handshake.Run(client.GetStream(), PeerRole.Controller, idA, helloA, null,
                _ => "222222", _ => null, out _);

            server.Join(3000);

            return (clientResult == null && serverResult == null, Loc.T("两端都正确拒绝了错误配对码", "Both sides correctly rejected the wrong pairing code"));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    /// <summary>
    /// 模拟真实场景：指针流、心跳、文件分块同时往同一个通道写。
    /// 如果发送端 nonce 分配有竞态，接收端会出现解密失败。
    /// </summary>
    private static (bool Ok, string Detail) ConcurrentSend()
    {
        const int Threads = 4;
        const int FramesPerThread = 4000;

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var key = new byte[32];
            RandomNumberGenerator.Fill(key);
            var prefixA = new byte[] { 1, 2, 3, 4 };
            var prefixB = new byte[] { 5, 6, 7, 8 };

            string? receiverError = null;
            string? senderError = null;
            int received = 0;
            bool payloadOk = true;

            var server = new Thread(() =>
            {
                try
                {
                    using var tcp = listener.AcceptTcpClient();
                    using var stream = tcp.GetStream();
                    using var channel = new SecureChannel(stream, key, prefixB, prefixA);

                    while (channel.Receive(out _, out var payload))
                    {
                        Interlocked.Increment(ref received);
                        if (payload.Length != 8)
                            payloadOk = false;
                    }
                }
                catch (Exception ex)
                {
                    receiverError = ex.GetType().Name + ": " + ex.Message;
                }
            })
            {
                IsBackground = true,
            };

            server.Start();

            using var client = new TcpClient { NoDelay = true };
            client.Connect(IPAddress.Loopback, port);
            using var sendChannel = new SecureChannel(client.GetStream(), key, prefixA, prefixB);

            var workers = Enumerable.Range(0, Threads).Select(t => new Thread(() =>
            {
                var buffer = new byte[8];

                try
                {
                    for (int i = 0; i < FramesPerThread; i++)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), t);
                        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), i);
                        sendChannel.Send(MessageType.PointerAbs, buffer);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref senderError, ex.GetType().Name + ": " + ex.Message, null);
                }
            })
            { IsBackground = true }).ToArray();

            foreach (var worker in workers)
                worker.Start();

            foreach (var worker in workers)
                worker.Join(10000);

            int expected = Threads * FramesPerThread;
            client.Dispose();
            server.Join(5000);

            bool ok = receiverError == null && senderError == null && received == expected && payloadOk;
            return (ok, ok
                ? Loc.T($"{expected} 帧全部正确解密", $"All {expected} frames decrypted correctly")
                : Loc.T($"收到 {received}/{expected} 帧", $"Received {received}/{expected} frames") +
                  (receiverError == null ? string.Empty : Loc.T("，接收端报错：", ", receiver error: ") + receiverError) +
                  (senderError == null ? string.Empty : Loc.T("，发送端报错：", ", sender error: ") + senderError));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>
    /// 排队发送模式（蓝牙链路用）：接收端故意读得很慢，制造积压；三个线程同时发指针、按键、文件块。
    /// 验证的是：积压时指针帧可以被丢（它们是绝对坐标，旧的没用），但按键和文件一帧都不能少，
    /// 且丢帧不能让 nonce 序号断掉——接收端解密失败就会断线。
    /// 最后再把接收端关掉，确认写线程能感知断线、之后 Send 会抛异常。
    /// </summary>
    private static (bool Ok, string Detail) QueuedSend()
    {
        const int Keys = 300;
        const int Pointers = 3000;
        const int Chunks = 40;

        try
        {
            var key = new byte[32];
            RandomNumberGenerator.Fill(key);
            var prefixA = new byte[] { 1, 2, 3, 4 };
            var prefixB = new byte[] { 5, 6, 7, 8 };

            // 不走 TCP：回环太快、内核缓冲太大，制造不出积压。用一对容量只有 4 块的内存管道，接收端每读一次歇 2ms
            var (senderSide, receiverSide) = PipeStream.CreatePair(capacity: 4, receiverDelayMs: 2);

            string? receiverError = null;
            string? senderError = null;
            int keysSeen = 0;
            int pointersSeen = 0;
            int chunksSeen = 0;
            bool keysInOrder = true;
            bool chunksIntact = true;

            var server = new Thread(() =>
            {
                try
                {
                    using var channel = new SecureChannel(receiverSide, key, prefixB, prefixA);

                    while (channel.Receive(out var type, out var payload))
                    {
                        if (type == MessageType.Key)
                        {
                            int index = BinaryPrimitives.ReadInt32LittleEndian(payload);
                            keysInOrder &= index == keysSeen;
                            keysSeen++;
                        }
                        else if (type == MessageType.PointerAbs)
                        {
                            pointersSeen++;
                        }
                        else if (type == MessageType.FileChunk)
                        {
                            byte fill = payload.Length > 0 ? payload[0] : (byte)0xFF;
                            chunksIntact &= payload.Length == 8 * 1024;
                            chunksIntact &= payload.All(b => b == fill);
                            chunksSeen++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    receiverError = ex.GetType().Name + ": " + ex.Message;
                }
            })
            {
                IsBackground = true,
            };

            server.Start();

            using var sendChannel = new SecureChannel(senderSide, key, prefixA, prefixB, SendMode.Queued);

            var workers = new[]
            {
                new Thread(() =>
                {
                    var buffer = new byte[8];
                    for (int i = 0; i < Keys; i++)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(buffer, i);
                        sendChannel.Send(MessageType.Key, buffer);
                    }
                }),
                new Thread(() =>
                {
                    var buffer = new byte[8];
                    for (int i = 0; i < Pointers; i++)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(buffer, i);
                        sendChannel.Send(MessageType.PointerAbs, buffer);
                    }
                }),
                new Thread(() =>
                {
                    var buffer = new byte[8 * 1024];
                    for (int i = 0; i < Chunks; i++)
                    {
                        Array.Fill(buffer, (byte)i);
                        sendChannel.Send(MessageType.FileChunk, buffer);
                    }
                }),
            };

            foreach (var worker in workers)
            {
                worker.IsBackground = true;
                worker.Start();
            }

            foreach (var worker in workers)
                worker.Join(60000);

            sendChannel.Send(MessageType.Bye, ReadOnlySpan<byte>.Empty);
            sendChannel.Dispose();
            senderSide.Dispose();
            server.Join(10000);

            bool keysComplete = keysSeen == Keys && keysInOrder;
            bool chunksComplete = chunksSeen == Chunks && chunksIntact;

            bool ok = receiverError == null && senderError == null && keysComplete && chunksComplete
                      && pointersSeen >= 1 && pointersSeen <= Pointers;

            string detail = ok
                ? Loc.T($"按键 {keysSeen} 文件 {chunksSeen} 全部送达，指针 {pointersSeen}/{Pointers}", $"Keys {keysSeen} and files {chunksSeen} all delivered, pointers {pointersSeen}/{Pointers}") +
                  (pointersSeen < Pointers ? Loc.T("（积压时已合并）", " (coalesced under backlog)") : string.Empty)
                : Loc.T($"按键 {keysSeen}/{Keys}（有序 {keysInOrder}）文件 {chunksSeen}/{Chunks}（完整 {chunksIntact}）指针 {pointersSeen}", $"Keys {keysSeen}/{Keys} (in order {keysInOrder}) files {chunksSeen}/{Chunks} (intact {chunksIntact}) pointers {pointersSeen}") +
                  (receiverError == null ? string.Empty : Loc.T("，接收端报错：", ", receiver error: ") + receiverError) +
                  (senderError == null ? string.Empty : Loc.T("，发送端：", ", sender error: ") + senderError);

            if (!ok)
                return (false, detail);

            // 第二段：接收端收下连接就关，发送端要能感知到并停止接受 Send
            var (brokenOk, brokenDetail) = QueuedSendDetectsBreak();
            return (brokenOk, brokenOk ? detail + Loc.T("；断线后 ", "; after disconnect: ") + brokenDetail : detail + Loc.T("；断线检测失败：", "; disconnect detection failed: ") + brokenDetail);
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    private static (bool Ok, string Detail) QueuedSendDetectsBreak()
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var ready = new ManualResetEventSlim(false);

            var server = new Thread(() =>
            {
                try
                {
                    using var tcp = listener.AcceptTcpClient();
                    // 不读，直接关：发送端继续写就会收到复位
                    tcp.Client.LingerState = new LingerOption(true, 0);
                    tcp.Close();
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    ready.Set();
                }
            })
            { IsBackground = true };

            server.Start();

            using var client = new TcpClient { NoDelay = true };
            client.Connect(IPAddress.Loopback, port);
            using var channel = new SecureChannel(client.GetStream(), new byte[32], new byte[4], new byte[4], SendMode.Queued);

            server.Join(5000);
            ready.Wait(5000);

            // 8KB 是蓝牙模式实际用的分块大小；发送窗口 32KB，一次最多 4 块在途
            var chunk = new byte[8 * 1024];
            string? sendError = null;
            long deadline = Environment.TickCount64 + 15000;

            while (!channel.IsBroken && Environment.TickCount64 < deadline)
            {
                try
                {
                    channel.Send(MessageType.FileChunk, chunk);
                }
                catch (Exception ex)
                {
                    sendError = ex.GetType().Name;
                    break;
                }

                Thread.Sleep(1);
            }

            // Send 抛异常可能正是「感知到断线」的表现，所以以通道状态为准，而不是看循环怎么退出的
            bool broken = channel.IsBroken;
            string detail = broken ? Loc.T("写线程已标记链路断开", "writer thread marked the link broken") : Loc.T("15s 内没有感知到断线", "disconnect not detected within 15s");

            // 断了之后 Send 必须立刻失败，不能悄悄往队列里塞
            bool sendStillWorks = false;
            string afterBreak = string.Empty;

            try
            {
                channel.Send(MessageType.Heartbeat, ReadOnlySpan<byte>.Empty);
                sendStillWorks = true;
                afterBreak = Loc.T("仍然成功", "succeeded");
            }
            catch (Exception ex)
            {
                afterBreak = ex.GetType().Name;
            }

            bool ok = broken && !sendStillWorks;
            return (ok, ok
                ? Loc.T($"{detail}，之后 Send 抛出 {afterBreak}", $"{detail}; subsequent Send threw {afterBreak}")
                : detail + Loc.T("，之后 Send：", "; subsequent Send: ") + afterBreak);
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;

            Thread.Sleep(50);
        }

        return condition();
    }

    /// <summary>
    /// 主控端 + 被控端在本机回环上跑一遍：首次配对连接 → 被控端断开 → 自动重连；
    /// 被控端重启监听（配对码变了）→ 再次自动重连，全程不需要配对码，之后数据照常通。
    /// </summary>
    private static (bool Ok, string Detail) AutoReconnect()
    {
        try
        {
            int port = FreePort();
            var pairs = new Dictionary<Guid, byte[]>();
            var gate = new object();

            Func<Guid, byte[]?> lookup = id =>
            {
                lock (gate)
                    return pairs.TryGetValue(id, out var secret) ? secret : null;
            };

            Action<Guid, string, byte[]> save = (id, _, secret) =>
            {
                lock (gate)
                    pairs[id] = secret;
            };

            using var hostIdentity = new Identity(null);
            using var targetIdentity = new Identity(null);
            string targetMachineId = Guid.NewGuid().ToString();

            using var target = new ClientEngine(targetIdentity, targetMachineId, lookup, save);
            target.DiscoveryEnabled = false;

            if (!target.Start(port, "123456", out string startError))
                return (false, startError);

            using var host = new HostEngine(hostIdentity, Guid.NewGuid().ToString(), lookup, save, installHooks: false)
            {
                DiscoveryEnabled = false,
            };

            var logs = new List<string>();
            host.Log += message =>
            {
                lock (logs)
                    logs.Add(message);
            };

            if (!host.Start(out string hostError))
                return (false, hostError);

            // 1. 首次连接：输配对码
            var first = host.Connect("127.0.0.1", port, Side.Right, _ => "123456", out string connectError);

            if (first == null)
                return (false, Loc.T("首次连接失败：", "First connection failed: ") + connectError);

            host.Want(new PeerTarget(first.Address, port, Side.Right, first.Id, first.Name));

            if (!WaitUntil(() => target.Sessions.Count == 1, 3000))
                return (false, Loc.T("被控端没看到会话", "Controlled side did not see a session"));

            // 2. 被控端主动断开 → 主控端要自己连回来，且不会再要配对码
            foreach (var session in target.Sessions)
                session.Stop();

            bool reconnected = WaitUntil(() =>
                host.Peers.Count == 1 && host.Peers[0].Alive && !ReferenceEquals(host.Peers[0], first), 10000);

            if (!reconnected)
            {
                string tail;
                lock (logs)
                    tail = string.Join(" / ", logs.TakeLast(6));

                return (false, Loc.T("被控端断开后 10 秒内没有自动重连；日志：", "No auto-reconnect within 10 s after the controlled side disconnected; log: ") + tail);
            }

            if (!WaitUntil(() => target.Sessions.Count == 1, 3000))
                return (false, Loc.T("重连后被控端会话数不是 1", "Controlled-side session count is not 1 after reconnect"));

            // 3. 被控端整个重启（停止监听，再以新配对码启动）→ 主控端要再连回来
            target.Stop();

            if (!WaitUntil(() => host.Peers.Count == 0, 8000))
                return (false, Loc.T("被控端停止监听后主控端没有察觉断开", "Host did not notice the disconnect after the controlled side stopped listening"));

            using var target2 = new ClientEngine(targetIdentity, targetMachineId, lookup, save);
            target2.DiscoveryEnabled = false;

            if (!target2.Start(port, "654321", out string restartError))
                return (false, Loc.T("被控端重启失败：", "Controlled-side restart failed: ") + restartError);

            bool restarted = WaitUntil(() => host.Peers.Count == 1 && host.Peers[0].Alive, 20000);

            if (!restarted)
            {
                string tail;
                lock (logs)
                    tail = string.Join(" / ", logs.TakeLast(6));

                return (false, Loc.T("被控端重启后 20 秒内没有自动重连；日志：", "No auto-reconnect within 20 s after the controlled side restarted; log: ") + tail);
            }

            // 4. 重连之后数据要走通
            string? received = null;
            target2.ClipboardReceived += content => received = content.Text;

            host.BroadcastClipboard(new ClipboardContent(ClipboardKind.Text, "reconnected-ok", null));

            if (!WaitUntil(() => received == "reconnected-ok", 4000))
                return (false, Loc.T("重连后数据没有送达被控端", "Data did not reach the controlled side after reconnect"));

            var wanted = host.Wanted;
            bool saved = wanted.Count == 1 && wanted[0].Peer?.Address == "127.0.0.1";

            return (saved, Loc.T("断开 → 自动重连；被控端重启 → 再次自动重连（新配对码未用到）；数据正常", "Disconnect → auto-reconnect; controlled side restarted → auto-reconnect again (new pairing code unused); data flows"));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>被控端：对端持续发心跳就保持会话；对端沉默超过阈值就回收会话。</summary>
    private static (bool Ok, string Detail) HeartbeatTimeout()
    {
        try
        {
            int port = FreePort();

            using var targetIdentity = new Identity(null);
            using var controllerIdentity = new Identity(null);

            using var engine = new ClientEngine(targetIdentity, Guid.NewGuid().ToString(), _ => null, (_, _, _) => { })
            {
                HeartbeatTimeoutMs = 1500,
            };

            if (!engine.Start(port, "123456", out string startError))
                return (false, startError);

            using var tcp = new TcpClient();
            tcp.Connect(IPAddress.Loopback, port);

            var hello = new HelloInfo
            {
                MachineName = "HB-TEST",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Controller,
                Desktop = new VirtualRect(0, 0, 1920, 1080),
                PublicKey = controllerIdentity.PublicKey,
                NoncePrefix = new byte[] { 3, 3, 3, 3 },
            };

            var result = Handshake.Run(tcp.GetStream(), PeerRole.Controller, controllerIdentity,
                hello, null, _ => "123456", _ => null, out string handshakeError);

            if (result == null)
                return (false, Loc.T("握手失败：", "Handshake failed: ") + handshakeError);

            using var channel = new SecureChannel(tcp.GetStream(), result.Key, hello.NoncePrefix, result.PeerNoncePrefix);

            // 每 500ms 发一次心跳，持续 3.2 秒（超过 1.5 秒阈值两倍），会话必须还在
            long until = Environment.TickCount64 + 3200;
            while (Environment.TickCount64 < until)
            {
                channel.Send(MessageType.Heartbeat, ReadOnlySpan<byte>.Empty);
                Thread.Sleep(500);
            }

            bool alive = engine.Sessions.Count == 1;

            if (!alive)
                return (false, Loc.T("对端一直在发心跳，会话却被回收了", "Session was dropped while the peer kept sending heartbeats"));

            // 停止发送，保持 TCP 不断，会话应在超时后被回收
            bool dropped = WaitUntil(() => engine.Sessions.Count == 0, 8000);

            return (dropped, dropped
                ? Loc.T("持续心跳 3 秒保持在线；沉默后超时回收正常", "Session stayed alive during 3 s of heartbeats; timeout cleanup worked after silence")
                : Loc.T("对端沉默 8 秒后会话仍未回收", "Session was not dropped 8 s after the peer went silent"));
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static (bool Ok, string Detail) EngineHandshake()
    {
        try
        {
            int port;

            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            using var targetIdentity = new Identity(null);
            using var controllerIdentity = new Identity(null);

            using var engine = new ClientEngine(targetIdentity, Guid.NewGuid().ToString(),
                _ => null, (_, _, _) => { });

            var logs = new List<string>();
            engine.Log += message =>
            {
                lock (logs)
                    logs.Add(message);
            };

            if (!engine.Start(port, "123456", out string startError))
                return (false, startError);

            using var tcp = new TcpClient();
            tcp.Connect(IPAddress.Loopback, port);

            var hello = new HelloInfo
            {
                MachineName = "SELFTEST",
                MachineId = Guid.NewGuid(),
                Role = PeerRole.Controller,
                Desktop = new VirtualRect(0, 0, 1920, 1080),
                PublicKey = controllerIdentity.PublicKey,
                NoncePrefix = new byte[] { 9, 9, 9, 9 },
            };

            var result = Handshake.Run(tcp.GetStream(), PeerRole.Controller, controllerIdentity,
                hello, null, _ => "123456", _ => null, out string handshakeError);

            if (result == null)
                return (false, Loc.T("握手失败：", "Handshake failed: ") + handshakeError);

            using (var channel = new SecureChannel(tcp.GetStream(), result.Key,
                       hello.NoncePrefix, result.PeerNoncePrefix))
            {
                channel.Send(MessageType.Heartbeat, ReadOnlySpan<byte>.Empty);
            }

            Thread.Sleep(400);

            bool ok = engine.Sessions.Count == 1;
            string detail;

            if (ok)
            {
                detail = Loc.T("配对握手 + 会话建立正常", "Pairing handshake and session setup OK");
            }
            else
            {
                lock (logs)
                    detail = Loc.T("会话没有建立；日志：", "Session was not established; log: ") + string.Join(" / ", logs.TakeLast(4));
            }

            return (ok, detail);
        }
        catch (Exception ex)
        {
            return (false, Loc.T("异常：", "Exception: ") + ex.Message);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);
}

/// <summary>
/// 自检用的一对内存管道：A 写的 B 读，B 写的 A 读。容量只有几块，写满就阻塞——
/// 这样才能在回环上模拟出「对方读得慢、发送端积压」的局面，TCP 回环做不到。
/// </summary>
internal sealed class PipeStream : Stream
{
    private readonly BlockingCollection<byte[]> _read;
    private readonly BlockingCollection<byte[]> _write;
    private readonly int _delay;
    private byte[]? _leftover;
    private int _leftoverOffset;

    private PipeStream(BlockingCollection<byte[]> read, BlockingCollection<byte[]> write, int delay)
    {
        _read = read;
        _write = write;
        _delay = delay;
    }

    /// <summary>一对相连的流。发送端不延迟，接收端每次读之前歇 delay——读写都由同一个线程在循环里驱动。</summary>
    public static (PipeStream Sender, PipeStream Receiver) CreatePair(int capacity, int receiverDelayMs)
    {
        var toReceiver = new BlockingCollection<byte[]>(capacity);
        var toSender = new BlockingCollection<byte[]>(capacity);

        return (new PipeStream(toSender, toReceiver, 0), new PipeStream(toReceiver, toSender, receiverDelayMs));
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_delay > 0)
            Thread.Sleep(_delay);

        if (_leftover == null)
        {
            try
            {
                _leftover = _read.Take();
                _leftoverOffset = 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }

        int n = Math.Min(count, _leftover.Length - _leftoverOffset);
        Buffer.BlockCopy(_leftover, _leftoverOffset, buffer, offset, n);
        _leftoverOffset += n;

        if (_leftoverOffset >= _leftover.Length)
        {
            _leftover = null;
            _leftoverOffset = 0;
        }

        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var copy = new byte[count];
        Buffer.BlockCopy(buffer, offset, copy, 0, count);

        try
        {
            _write.Add(copy);
        }
        catch (InvalidOperationException)
        {
            throw new IOException(Loc.T("管道已关闭", "Pipe closed"));
        }
    }

    protected override void Dispose(bool disposing)
    {
        _write.CompleteAdding();

        // 让对端阻塞中的 Take 退出
        _read.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
