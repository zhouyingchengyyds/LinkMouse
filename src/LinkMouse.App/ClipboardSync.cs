using System.Security.Cryptography;
using System.Text;
using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

public enum ClipboardKind
{
    Text,
    Files,
}

public sealed record ClipboardContent(ClipboardKind Kind, string? Text, IReadOnlyList<string>? Files);

/// <summary>
/// 剪贴板同步：轮询序列号（比钩子稳），写入时记录指纹避免来回弹。
/// 必须在 UI 线程（STA）上创建和调用。
/// </summary>
public sealed class ClipboardSync : IDisposable
{
    private readonly System.Windows.Forms.Timer _timer;
    private uint _lastSequence;
    private string _lastFingerprint = string.Empty;

    public bool Enabled { get; set; } = true;

    public event Action<ClipboardContent>? LocalChanged;
    public event Action<string>? Log;

    public ClipboardSync()
    {
        _lastSequence = ScreenInfo.ClipboardSequence;
        _timer = new System.Windows.Forms.Timer { Interval = 600 };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    public void Apply(ClipboardContent content)
    {
        try
        {
            bool ok = false;

            if (content.Kind == ClipboardKind.Text && content.Text != null)
            {
                for (int attempt = 0; attempt < 6 && !ok; attempt++)
                {
                    try
                    {
                        Clipboard.SetText(content.Text);
                        ok = true;
                    }
                    catch
                    {
                        Thread.Sleep(40);
                    }
                }
            }
            else if (content.Kind == ClipboardKind.Files && content.Files is { Count: > 0 })
            {
                var collection = new System.Collections.Specialized.StringCollection();
                foreach (string file in content.Files)
                {
                    if (File.Exists(file))
                        collection.Add(file);
                }

                for (int attempt = 0; attempt < 6 && collection.Count > 0 && !ok; attempt++)
                {
                    try
                    {
                        Clipboard.SetFileDropList(collection);
                        ok = true;
                    }
                    catch
                    {
                        Thread.Sleep(40);
                    }
                }
            }

            _lastSequence = ScreenInfo.ClipboardSequence;
            _lastFingerprint = Fingerprint(content);

            if (!ok)
                Log?.Invoke(Loc.T("写入本机剪贴板失败（可能被其他程序占用）", "Failed to write to the local clipboard (it may be in use by another program)"));
        }
        catch (Exception ex)
        {
            Log?.Invoke(Loc.T("写入剪贴板异常：", "Clipboard write error: ") + ex.Message);
        }
    }

    private void Poll()
    {
        if (!Enabled || !ClipboardSyncAllowed())
            return;

        uint sequence = ScreenInfo.ClipboardSequence;
        if (sequence == _lastSequence)
            return;

        _lastSequence = sequence;
        var content = Read();
        if (content == null)
            return;

        string fingerprint = Fingerprint(content);
        if (fingerprint == _lastFingerprint)
            return;

        _lastFingerprint = fingerprint;
        LocalChanged?.Invoke(content);
    }

    private static bool ClipboardSyncAllowed() => true;

    private static ClipboardContent? Read()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList()
                    .Cast<string>()
                    .Where(File.Exists)
                    .ToList();

                if (files.Count > 0)
                    return new ClipboardContent(ClipboardKind.Files, null, files);
            }

            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (!string.IsNullOrEmpty(text))
                    return new ClipboardContent(ClipboardKind.Text, text, null);
            }
        }
        catch
        {
            // 剪贴板正被别的程序占用
        }

        return null;
    }

    private static string Fingerprint(ClipboardContent content)
    {
        if (content.Kind == ClipboardKind.Text)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content.Text ?? string.Empty));
            return "T" + Convert.ToHexString(hash);
        }

        var builder = new StringBuilder("F");
        foreach (string file in content.Files ?? Array.Empty<string>())
        {
            try
            {
                var info = new FileInfo(file);
                builder.Append(info.FullName).Append('|').Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            catch
            {
                builder.Append(file).Append(';');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public void Dispose() => _timer.Dispose();
}
