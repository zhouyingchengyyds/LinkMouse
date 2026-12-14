using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LinkMouse.Core;

/// <summary>本机长期 ECDH 身份，私钥保存在配置里，用来做免配对码重连。</summary>
public sealed class Identity : IDisposable
{
    public ECDiffieHellman Key { get; }
    public byte[] PublicKey { get; }

    public Identity(string? privateKeyBase64)
    {
        Key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        if (!string.IsNullOrWhiteSpace(privateKeyBase64))
        {
            try
            {
                Key.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
            }
            catch
            {
                // 私钥坏了就换新的，配对信息会失效但不影响启动
            }
        }

        PublicKey = Key.ExportSubjectPublicKeyInfo();
    }

    public string ExportPrivateKey() => Convert.ToBase64String(Key.ExportPkcs8PrivateKey());

    public void Dispose() => Key.Dispose();
}

public sealed class HandshakeResult
{
    public required HelloInfo Peer { get; init; }
    public required byte[] Key { get; init; }
    public required byte[] PeerNoncePrefix { get; init; }
    public byte[]? NewPairSecret { get; init; }
    public bool UsedPin { get; init; }
}

/// <summary>
/// 握手：交换 Hello → ECDH → 协商是否需要配对码 → 双向校验 → 派生会话密钥。
/// 配对码只用于首次配对，成功后两端各存一份 pair secret，下次直接走 ECDH。
/// </summary>
public static class Handshake
{
    public static HandshakeResult? Run(
        Stream stream,
        PeerRole role,
        Identity identity,
        HelloInfo self,
        string? targetPin,
        Func<HelloInfo, string?> requestPin,
        Func<Guid, byte[]?> lookupSecret,
        out string error)
    {
        error = string.Empty;

        try
        {
            stream.ReadTimeout = 120_000;
            stream.WriteTimeout = 10_000;

            var selfPayload = Protocol.EncodeHelloPayload(self);
            stream.Write(Frames.Build(MessageType.Hello, selfPayload));

            if (!Frames.TryRead(stream, out var type, out var payload) || type != MessageType.Hello)
            {
                error = Loc.T("对方没有响应握手", "The peer did not respond to the handshake");
                return null;
            }

            HelloInfo peer;
            try
            {
                peer = Protocol.DecodeHello(payload);
            }
            catch
            {
                error = Loc.T("握手包解析失败", "Failed to parse the handshake packet");
                return null;
            }

            if (peer.PublicKey.Length == 0 || peer.Desktop.IsEmpty)
            {
                error = Loc.T("对方信息不完整", "Incomplete peer information");
                return null;
            }

            if (peer.Version.Split('.')[0] != Protocol.Version.Split('.')[0])
            {
                error = Loc.T($"版本不兼容：对方 {peer.Version}，本机 {Protocol.Version}", $"Incompatible version: peer {peer.Version}, local {Protocol.Version}");
                return null;
            }

            byte[] controllerPayload = role == PeerRole.Controller ? selfPayload : payload;
            byte[] targetPayload = role == PeerRole.Controller ? payload : selfPayload;
            byte[] transcript = SHA256.HashData(Concat(controllerPayload, targetPayload));

            byte[] shared;
            try
            {
                using var peerEcdh = ECDiffieHellman.Create();
                peerEcdh.ImportSubjectPublicKeyInfo(peer.PublicKey, out _);
                shared = identity.Key.DeriveRawSecretAgreement(peerEcdh.PublicKey);
            }
            catch
            {
                error = Loc.T("密钥协商失败", "Key agreement failed");
                return null;
            }

            var stored = lookupSecret(peer.MachineId);

            stream.Write(Frames.Build(MessageType.PairMode, new[] { (byte)(stored != null ? 1 : 0) }));
            if (!Frames.TryRead(stream, out type, out payload) || type != MessageType.PairMode)
            {
                error = Loc.T("配对模式协商失败", "Pairing mode negotiation failed");
                return null;
            }

            bool peerPaired = payload.Length > 0 && payload[0] == 1;
            bool usePairedKey = stored != null && peerPaired;

            byte[] key;
            bool usedPin = !usePairedKey;

            if (usePairedKey)
            {
                key = HKDF.DeriveKey(
                    HashAlgorithmName.SHA256,
                    shared,
                    32,
                    Encoding.UTF8.GetBytes("lm-paired"),
                    Concat(transcript, stored!));
            }
            else
            {
                string? pin = role == PeerRole.Controller ? requestPin(peer) : targetPin;

                if (string.IsNullOrWhiteSpace(pin))
                {
                    error = Loc.T("已取消配对", "Pairing cancelled");
                    return null;
                }

                var salt = SHA256.HashData(Encoding.UTF8.GetBytes("lm-pin:" + pin.Trim()));
                key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, transcript);
            }

            byte[] proof = HMACSHA256.HashData(key, Concat(Encoding.UTF8.GetBytes("lm-auth"), transcript));
            stream.Write(Frames.Build(MessageType.AuthProof, proof));

            if (!Frames.TryRead(stream, out type, out payload) || type != MessageType.AuthProof || payload.Length != 32)
            {
                error = Loc.T("对方没有通过配对验证", "Peer failed pairing verification");
                return null;
            }

            if (!CryptographicOperations.FixedTimeEquals(proof, payload))
            {
                error = usedPin
                    ? Loc.T("配对码不正确，请核对对方屏幕上显示的 6 位数字", "Incorrect pairing code. Check the 6-digit number shown on the other PC.")
                    : Loc.T("两端保存的配对信息不一致，请在两端「清除配对」后重新连接", "Saved pairing data differs between the two PCs. Use \"Clear pairings\" on both sides and connect again.");
                return null;
            }

            byte[]? newSecret = usedPin
                ? HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("lm-pair"))
                : null;

            byte[] sessionKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                key,
                32,
                Encoding.UTF8.GetBytes("lm-data"),
                transcript);

            return new HandshakeResult
            {
                Peer = peer,
                Key = sessionKey,
                PeerNoncePrefix = peer.NoncePrefix,
                NewPairSecret = newSecret,
                UsedPin = usedPin,
            };
        }
        catch (Exception ex)
        {
            error = Loc.T("握手异常：", "Handshake error: ") + ex.Message;
            return null;
        }
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        var result = new byte[total];
        int offset = 0;

        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }
}

/// <summary>加密通道的发送方式。</summary>
public enum SendMode
{
    /// <summary>调用线程在锁内直接写 socket。局域网下写几乎瞬间返回，这样最简单也最省线程。</summary>
    Synchronous = 0,

    /// <summary>
    /// 后台线程写 socket，调用方只负责入队。给慢链路（蓝牙）用：
    /// 否则发送缓冲区一满，写操作就会在锁里阻塞，指针帧和心跳帧全堵在后面，最后被误判断线。
    /// </summary>
    Queued = 1,
}

/// <summary>握手完成后的加密通道：AES-256-GCM，每帧独立 nonce，类型作为 AAD。</summary>
public sealed class SecureChannel : IDisposable
{
    /// <summary>排队模式最多积压多少帧。超过后指针帧只留最新的，其他帧等队列腾出位置。</summary>
    public const int MaxQueuedFrames = 256;

    /// <summary>排队模式里最多积压多少个指针帧。指针是绝对坐标，旧的没送出去就可以不要，免得越积越滞后。</summary>
    public const int MaxQueuedPointers = 16;

    /// <summary>排队模式里文件分块最多占多少发送窗口，免得大文件把键鼠帧挤在后面。</summary>
    public const int FileWindowBytes = 32 * 1024;

    private readonly Stream _stream;
    private readonly AesGcm _aes;
    private readonly byte[] _sendNonce = new byte[12];
    private readonly byte[] _recvNonce = new byte[12];
    private readonly object _sendLock = new();

    private readonly LinkedList<(MessageType Type, byte[] Payload)>? _queue;
    private readonly Thread? _writer;

    private long _sendCounter;
    private long _recvCounter;
    private int _fileBytes;
    private int _pointers;
    private Exception? _failure;
    private bool _finish;
    private bool _disposed;

    public SecureChannel(Stream stream, byte[] key, byte[] sendPrefix, byte[] recvPrefix,
        SendMode mode = SendMode.Synchronous)
    {
        _stream = stream;
        _aes = new AesGcm(key, 16);
        Buffer.BlockCopy(sendPrefix, 0, _sendNonce, 0, 4);
        Buffer.BlockCopy(recvPrefix, 0, _recvNonce, 0, 4);

        if (mode == SendMode.Queued)
        {
            _queue = new LinkedList<(MessageType, byte[])>();
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "LinkMouse.Sender" };
            _writer.Start();
        }
    }

    public SendMode Mode => _queue == null ? SendMode.Synchronous : SendMode.Queued;

    /// <summary>排队模式：后台写线程已经出错（链路断了）。之后所有 Send 都会抛异常。</summary>
    public bool IsBroken
    {
        get
        {
            lock (_sendLock)
                return _failure != null;
        }
    }

    public void Send(MessageType type, ReadOnlySpan<byte> payload)
    {
        if (_queue == null)
        {
            // 计数器的读取、递增和写入必须在同一把锁内：
            // 指针流、心跳、文件分块会从不同线程同时调用 Send，锁外取号会出现两个帧共用一个 nonce，
            // 对端 AES-GCM 校验失败后会立刻断开连接。
            lock (_sendLock)
            {
                ThrowIfDisposed();

                var frame = new byte[5 + payload.Length + 16];
                Encrypt(frame, type, payload);
                _stream.Write(frame, 0, frame.Length);
                _sendCounter++;
            }

            return;
        }

        // 排队模式只入队、不加密。nonce 序号是按「实际发出去的顺序」由写线程取的，
        // 所以积压的指针帧可以在加密前丢掉——加密之后再丢，对端就会因为序号跳号而解密失败。
        lock (_sendLock)
        {
            ThrowIfDisposed();
            WaitForRoom(type, payload.Length + 21);
            ThrowIfDisposed();

            var copy = payload.ToArray();

            if (type == MessageType.FileChunk)
                _fileBytes += copy.Length + 21;
            else if (type == MessageType.PointerAbs)
                _pointers++;

            _queue.AddLast((type, copy));
            Monitor.Pulse(_sendLock);
        }
    }

    private void WaitForRoom(MessageType type, int frameLength)
    {
        long deadline = Environment.TickCount64 + (type == MessageType.FileChunk ? 60_000 : 5_000);

        while (true)
        {
            ThrowIfBroken();

            bool room = type == MessageType.FileChunk
                // 单块比窗口还大时，等前面的发完再单独送它，否则永远排不进去
                ? _fileBytes == 0 || _fileBytes + frameLength <= FileWindowBytes
                : _queue!.Count < MaxQueuedFrames && (type != MessageType.PointerAbs || _pointers < MaxQueuedPointers)
                  || (type == MessageType.PointerAbs && DropOldestPointer());

            if (room)
                return;

            int remaining = (int)Math.Min(int.MaxValue, deadline - Environment.TickCount64);

            if (remaining <= 0 || !Monitor.Wait(_sendLock, remaining))
                throw new IOException(Loc.T("发送队列拥塞，链路跟不上", "Send queue congested; the link cannot keep up"));
        }
    }

    /// <summary>丢掉队列里最早的那个指针帧。它还没加密，所以不影响 nonce 序号；位置也已被更新的帧覆盖。</summary>
    private bool DropOldestPointer()
    {
        for (var node = _queue!.First; node != null; node = node.Next)
        {
            if (node.Value.Type == MessageType.PointerAbs)
            {
                _queue.Remove(node);
                _pointers--;
                return true;
            }
        }

        return false;
    }

    private void Encrypt(byte[] frame, MessageType type, ReadOnlySpan<byte> payload)
    {
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(nonce, BinaryPrimitives.ReadInt32LittleEndian(_sendNonce));
        BinaryPrimitives.WriteInt64LittleEndian(nonce[4..], _sendCounter);

        Span<byte> aad = stackalloc byte[1];
        aad[0] = (byte)type;

        _aes.Encrypt(nonce, payload, frame.AsSpan(5, payload.Length),
            frame.AsSpan(5 + payload.Length, 16), aad);

        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length + 17);
        frame[4] = (byte)type;
    }

    private void WriteLoop()
    {
        while (true)
        {
            (MessageType Type, byte[] Payload) item;

            lock (_sendLock)
            {
                while (_queue!.Count == 0)
                {
                    if (_finish)
                        return;

                    Monitor.Wait(_sendLock);
                }

                item = _queue.First!.Value;
                _queue.RemoveFirst();

                if (item.Type == MessageType.FileChunk)
                    _fileBytes -= item.Payload.Length + 21;
                else if (item.Type == MessageType.PointerAbs)
                    _pointers--;

                Monitor.PulseAll(_sendLock);
            }

            try
            {
                // 排队模式里只有写线程取号，不存在并发；取出即发送，序号一定连续
                var frame = new byte[5 + item.Payload.Length + 16];
                Encrypt(frame, item.Type, item.Payload);
                _sendCounter++;
                _stream.Write(frame, 0, frame.Length);
            }
            catch (Exception ex)
            {
                // 写失败只记下来，由读线程那边发现断线后统一收尾；这里不能替它关连接
                lock (_sendLock)
                {
                    _failure = ex;
                    Monitor.PulseAll(_sendLock);
                }

                return;
            }
        }
    }

    private void ThrowIfBroken()
    {
        if (_failure != null)
            throw new IOException(Loc.T("连接已断开", "Connection closed"), _failure);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SecureChannel));
    }

    public bool Receive(out MessageType type, out byte[] payload)
    {
        type = default;
        payload = Array.Empty<byte>();

        Span<byte> header = stackalloc byte[5];
        if (!Frames.ReadExact(_stream, header))
            return false;

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 17 || length > Frames.MaxPayload + 17)
            throw new InvalidDataException(Loc.T($"非法加密帧长度 {length}", $"Invalid encrypted frame length {length}"));

        type = (MessageType)header[4];
        int cipherLength = length - 17;

        var cipher = new byte[cipherLength];
        var tag = new byte[16];

        if (!Frames.ReadExact(_stream, cipher) || !Frames.ReadExact(_stream, tag))
            return false;

        var nonce = new byte[12];
        Buffer.BlockCopy(_recvNonce, 0, nonce, 0, 4);
        BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4), Interlocked.Read(ref _recvCounter));

        Span<byte> aad = stackalloc byte[1];
        aad[0] = (byte)type;

        payload = new byte[cipherLength];
        _aes.Decrypt(nonce, cipher, tag, payload, aad);
        Interlocked.Increment(ref _recvCounter);
        return true;
    }

    public void Dispose()
    {
        if (_queue == null)
        {
            lock (_sendLock)
            {
                _disposed = true;
                _aes.Dispose();
            }

            return;
        }

        lock (_sendLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _finish = true;
            Monitor.PulseAll(_sendLock);
        }

        // Dispose 之前刚入队的 Bye 之类尽量送出去，但不无限等
        long limit = Environment.TickCount64 + 400;

        while (Environment.TickCount64 < limit)
        {
            lock (_sendLock)
            {
                if (_queue.Count == 0 || _failure != null)
                    break;
            }

            Thread.Sleep(5);
        }

        if (_writer != null && _writer.IsAlive && _writer.ManagedThreadId != Environment.CurrentManagedThreadId)
            _writer.Join(1500);

        lock (_sendLock)
            _aes.Dispose();
    }
}
