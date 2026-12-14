using System.Buffers.Binary;
using System.Text;

namespace LinkMouse.Core;

public enum MessageType : byte
{
    Hello = 0x01,
    PairMode = 0x04,
    AuthProof = 0x05,
    PointerAbs = 0x10,
    Button = 0x12,
    Wheel = 0x13,
    Key = 0x14,
    ClipboardText = 0x20,
    FileStart = 0x21,
    FileChunk = 0x22,
    FileEnd = 0x23,
    Heartbeat = 0x30,
    Bye = 0x31,
}

public enum PeerRole : byte
{
    Controller = 1,
    Target = 2,
}

/// <summary>物理像素坐标下的矩形（多显示器时为整个虚拟桌面）。</summary>
public readonly record struct VirtualRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static VirtualRect FromBounds(int left, int top, int right, int bottom)
        => new(left, top, right - left, bottom - top);

    public double NormX(int x) => Width <= 1 ? 0 : (x - Left) / (double)(Width - 1);
    public double NormY(int y) => Height <= 1 ? 0 : (y - Top) / (double)(Height - 1);

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;

    public int DenormX(double nx) => Left + (int)Math.Round(Math.Clamp(nx, 0, 1) * (Width - 1));
    public int DenormY(double ny) => Top + (int)Math.Round(Math.Clamp(ny, 0, 1) * (Height - 1));

    public int ClampX(double x) => (int)Math.Clamp(x, Left, Math.Max(Left, Right - 1));
    public int ClampY(double y) => (int)Math.Clamp(y, Top, Math.Max(Top, Bottom - 1));

    public override string ToString() => $"{Left},{Top} {Width}x{Height}";
}

public sealed class HelloInfo
{
    public string Version { get; set; } = Protocol.Version;
    public string MachineName { get; set; } = "PC";
    public Guid MachineId { get; set; }
    public PeerRole Role { get; set; }
    public VirtualRect Desktop { get; set; }
    public byte[] PublicKey { get; set; } = Array.Empty<byte>();
    public byte[] NoncePrefix { get; set; } = new byte[4];

    public override string ToString() => $"{MachineName} ({Desktop})";
}

/// <summary>帧格式：[int32 长度][byte 类型][payload]，长度为 1 + payload 长度。</summary>
public static class Frames
{
    public const int HeaderSize = 5;
    public const int MaxPayload = 1 << 20;

    public static byte[] Build(MessageType type, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length + 1);
        buffer[4] = (byte)type;
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static byte[] Build(MessageType type) => Build(type, ReadOnlySpan<byte>.Empty);

    public static bool TryRead(Stream stream, out MessageType type, out byte[] payload)
    {
        type = default;
        payload = Array.Empty<byte>();

        Span<byte> header = stackalloc byte[HeaderSize];
        if (!ReadExact(stream, header))
            return false;

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > MaxPayload)
            throw new InvalidDataException(Loc.T($"非法帧长度 {length}", $"Invalid frame length {length}"));

        type = (MessageType)header[4];
        payload = new byte[length - 1];
        return ReadExact(stream, payload);
    }

    public static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer[read..]);
            if (n <= 0)
                return false;

            read += n;
        }

        return true;
    }
}

public static class Protocol
{
    public const int DefaultPort = 47823;
    public const int DiscoveryPort = 47824;
    public const uint EventTag = 0x4C4D4F55;
    public const string Version = "0.2.0";
    public const string DiscoveryMagic = "LINKMOUSE_DISCOVER_V1";
    public const string OfferMagic = "LINKMOUSE_OFFER_V1";

    public static byte[] EncodeHello(HelloInfo info)
        => Frames.Build(MessageType.Hello, EncodeHelloPayload(info));

    public static byte[] EncodeHelloPayload(HelloInfo info)
    {
        using var ms = new MemoryStream(160);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        var version = Encoding.UTF8.GetBytes(info.Version);
        w.Write((byte)Math.Min(255, version.Length));
        w.Write(version);

        var name = Encoding.UTF8.GetBytes(info.MachineName);
        if (name.Length > 60)
        {
            Array.Resize(ref name, 60);
            name = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(name).TrimEnd('\uFFFD'));
        }

        w.Write((byte)name.Length);
        w.Write(name);
        w.Write(info.MachineId.ToByteArray());
        w.Write((byte)info.Role);
        w.Write(info.Desktop.Left);
        w.Write(info.Desktop.Top);
        w.Write(info.Desktop.Width);
        w.Write(info.Desktop.Height);
        w.Write((ushort)info.PublicKey.Length);
        w.Write(info.PublicKey);

        var nonce = info.NoncePrefix.Length == 4 ? info.NoncePrefix : new byte[4];
        w.Write(nonce, 0, 4);
        w.Flush();
        return ms.ToArray();
    }

    public static HelloInfo DecodeHello(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        int versionLength = r.ReadByte();
        string version = Encoding.UTF8.GetString(r.ReadBytes(versionLength));
        int nameLength = r.ReadByte();
        string name = Encoding.UTF8.GetString(r.ReadBytes(nameLength));
        Guid machineId = new(r.ReadBytes(16));
        var role = (PeerRole)r.ReadByte();
        int left = r.ReadInt32();
        int top = r.ReadInt32();
        int width = r.ReadInt32();
        int height = r.ReadInt32();
        int keyLength = r.ReadUInt16();
        byte[] publicKey = r.ReadBytes(keyLength);
        byte[] nonce = r.ReadBytes(4);

        return new HelloInfo
        {
            Version = version,
            MachineName = name,
            MachineId = machineId,
            Role = role,
            Desktop = new VirtualRect(left, top, width, height),
            PublicKey = publicKey,
            NoncePrefix = nonce,
        };
    }

    public static byte[] EncodePointer(int x, int y)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), y);
        return Frames.Build(MessageType.PointerAbs, payload);
    }

    public static bool TryDecodePointer(byte[] payload, out int x, out int y)
    {
        if (payload.Length < 8)
        {
            x = y = 0;
            return false;
        }

        x = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        y = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
        return true;
    }

    public static byte[] EncodeButton(int button, bool down)
        => Frames.Build(MessageType.Button, new[] { (byte)button, (byte)(down ? 1 : 0) });

    public static byte[] EncodeWheel(int delta, bool horizontal)
    {
        var payload = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), delta);
        payload[4] = (byte)(horizontal ? 1 : 0);
        return Frames.Build(MessageType.Wheel, payload);
    }

    public static byte[] EncodeKey(ushort scan, ushort vk, bool extended, bool down)
    {
        var payload = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), scan);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2, 2), vk);
        payload[4] = (byte)(extended ? 1 : 0);
        payload[5] = (byte)(down ? 1 : 0);
        return Frames.Build(MessageType.Key, payload);
    }

    public static byte[] Heartbeat() => Frames.Build(MessageType.Heartbeat);

    public static byte[] Bye() => Frames.Build(MessageType.Bye);
}

public static class Payloads
{
    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    public static string DecodeText(byte[] payload) => Encoding.UTF8.GetString(payload);

    public static byte[] FileStart(int index, int count, string name, long size)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(index);
        w.Write(count);
        w.Write(size);
        var bytes = Encoding.UTF8.GetBytes(Path.GetFileName(name));
        w.Write((ushort)Math.Min(ushort.MaxValue, bytes.Length));
        w.Write(bytes);
        w.Flush();
        return ms.ToArray();
    }

    public static (int Index, int Count, string Name, long Size) DecodeFileStart(byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        int index = r.ReadInt32();
        int count = r.ReadInt32();
        long size = r.ReadInt64();
        int nameLength = r.ReadUInt16();
        string name = Encoding.UTF8.GetString(r.ReadBytes(nameLength));
        return (index, count, name, size);
    }
}

public static class LayoutMath
{
    /// <summary>把同一条边上的多台设备按尺寸比例切成若干段，返回每台设备占用的 [start,end)（0~1）。</summary>
    public static Dictionary<string, (double Start, double End)> Slices(IEnumerable<(string Id, double Weight)> items)
    {
        var list = items.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, (double, double)>();
        if (list.Count == 0)
            return result;

        double total = list.Sum(i => Math.Max(1, i.Weight));
        double acc = 0;

        foreach (var item in list)
        {
            double start = acc / total;
            acc += Math.Max(1, item.Weight);
            result[item.Id] = (start, acc / total);
        }

        return result;
    }

    public const int ParkInset = 6;
    public const int CrossThreshold = 22;
}

public enum Side
{
    Right = 0,
    Left = 1,
    Top = 2,
    Bottom = 3,
}

/// <summary>连到对方走哪条链路。局域网是 TCP，蓝牙是 RFCOMM；两条链路上跑的是同一套协议。</summary>
public enum Transport
{
    Tcp = 0,
    Bluetooth = 1,
}
