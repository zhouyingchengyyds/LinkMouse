using System.Collections.Concurrent;
using LinkMouse.Core;

namespace LinkMouse.App;

public static class FileTransfer
{
    public const int ChunkSize = 48 * 1024;

    /// <summary>蓝牙链路用的分块：RFCOMM 一帧只有 1KB 左右，整块太大会长时间占住发送端。</summary>
    public const int BluetoothChunkSize = 8 * 1024;
    public const long MaxFileSize = 256L * 1024 * 1024;

    /// <summary>逐块发送。同步模式下每帧独立加锁、写几乎瞬间返回，指针事件可以插队；排队模式下有文件窗口限制，同样不会卡住鼠标。</summary>
    public static void Send(SecureChannel channel, IReadOnlyList<string> files, Action<string> log)
    {
        int count = files.Count;
        int chunkSize = channel.Mode == SendMode.Queued ? BluetoothChunkSize : ChunkSize;

        for (int i = 0; i < count; i++)
        {
            string path = files[i];
            FileInfo info;

            try
            {
                info = new FileInfo(path);
            }
            catch
            {
                continue;
            }

            if (!info.Exists)
                continue;

            if (info.Length > MaxFileSize)
            {
                log(Loc.T($"{info.Name} 超过 256MB，已跳过", $"{info.Name} exceeds 256 MB; skipped"));
                continue;
            }

            channel.Send(MessageType.FileStart, Payloads.FileStart(i, count, info.Name, info.Length));

            using (var stream = info.OpenRead())
            {
                var buffer = new byte[chunkSize];
                int read;

                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    channel.Send(MessageType.FileChunk, buffer.AsSpan(0, read));
            }

            channel.Send(MessageType.FileEnd, BitConverter.GetBytes(i));
            log(Loc.T($"已发送 {info.Name}", $"Sent {info.Name}"));
        }
    }
}

/// <summary>
/// 接收文件到临时目录，全部收完后通过 <see cref="Completed"/> 交出去设置剪贴板。
/// 写盘放在独立线程，避免大文件把会话线程堵死、导致远端鼠标卡顿。
/// </summary>
public sealed class FileReceiver : IDisposable
{
    private readonly BlockingCollection<(MessageType Type, byte[] Payload)> _queue = new(256);
    private readonly Dictionary<int, string> _done = new();
    private readonly Thread _worker;

    private string? _folder;
    private string? _currentPath;
    private FileStream? _stream;
    private int _index;
    private int _expected;
    private volatile bool _disposed;

    public event Action<IReadOnlyList<string>>? Completed;
    public event Action<string>? Log;

    public FileReceiver()
    {
        _worker = new Thread(Process) { IsBackground = true, Name = "LinkMouse.FileRx" };
        _worker.Start();
    }

    public bool Handle(MessageType type, byte[] payload)
    {
        if (type is not (MessageType.FileStart or MessageType.FileChunk or MessageType.FileEnd))
            return false;

        if (_disposed)
            return true;

        try
        {
            _queue.Add((type, payload));
        }
        catch (InvalidOperationException)
        {
            // 队列已关闭
        }

        return true;
    }

    private void Process()
    {
        foreach (var item in _queue.GetConsumingEnumerable())
        {
            try
            {
                switch (item.Type)
                {
                    case MessageType.FileStart:
                        OnStart(item.Payload);
                        break;
                    case MessageType.FileChunk:
                        _stream?.Write(item.Payload, 0, item.Payload.Length);
                        break;
                    case MessageType.FileEnd:
                        OnEnd();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke(Loc.T("写入文件失败：", "Failed to write file: ") + ex.Message);
                CloseStream();
            }
        }
    }

    private void OnStart(byte[] payload)
    {
        var (index, count, name, _) = Payloads.DecodeFileStart(payload);
        CloseStream();

        _index = index;
        _expected = count;
        _folder ??= Path.Combine(Path.GetTempPath(), "LinkMouse", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);

        _currentPath = Path.Combine(_folder, $"{index:D2}_{Sanitize(name)}");
        _stream = File.Create(_currentPath);
    }

    private void OnEnd()
    {
        CloseStream();

        if (_currentPath != null)
        {
            _done[_index] = _currentPath;
            _currentPath = null;
        }

        if (_expected <= 0 || _done.Count < _expected)
            return;

        var files = _done.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
        _done.Clear();
        _expected = 0;

        if (files.Count > 0)
            Completed?.Invoke(files);
    }

    private void CloseStream()
    {
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // ignore
        }

        _stream = null;
    }

    private static string Sanitize(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');

        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _queue.CompleteAdding();

        if (_worker.IsAlive && _worker.ManagedThreadId != Environment.CurrentManagedThreadId)
            _worker.Join(1500);

        CloseStream();
        _queue.Dispose();
    }
}
