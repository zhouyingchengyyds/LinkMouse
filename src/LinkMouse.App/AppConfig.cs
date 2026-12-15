using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

public sealed class PeerPref
{
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; } = Protocol.DefaultPort;
    public int Side { get; set; }

    /// <summary>走局域网还是蓝牙。旧配置里没有这个字段，反序列化后就是 0（Tcp）。</summary>
    public Transport Transport { get; set; } = Transport.Tcp;

    /// <summary>对方机器标识（配对后才有）。对方换 IP 时靠它在局域网里找回来。</summary>
    public string MachineId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class PairedPeer
{
    public string MachineId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Secret { get; set; } = string.Empty;
}

public sealed class AppConfig
{
    public string MachineId { get; set; } = string.Empty;
    public string IdentityKey { get; set; } = string.Empty;
    public string LastIp { get; set; } = string.Empty;

    /// <summary>主控端上一次用的连接方式，下次启动沿用。</summary>
    public Transport LastTransport { get; set; } = Transport.Tcp;
    public int Port { get; set; } = Protocol.DefaultPort;
    public bool StartAsHost { get; set; }
    public bool ClipboardSync { get; set; } = true;
    public bool AutoStart { get; set; }

    /// <summary>界面语言：空 = 跟随系统；"zh" / "en" = 手动指定。</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>被控端：开始监听时同时开蓝牙监听（有蓝牙适配器时）。</summary>
    public bool BluetoothListen { get; set; } = true;

    /// <summary>被控端：上次退出前正在监听 → 下次启动自动开始监听（配对过的主控端不用再输配对码）。</summary>
    public bool AutoListen { get; set; }

    /// <summary>主控端：连过的设备，断了自动重连。</summary>
    public List<PeerPref> Peers { get; set; } = new();
    public List<PairedPeer> Paired { get; set; } = new();
}

public static class ConfigStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinkMouse");

    private static readonly string FilePath = Path.Combine(Folder, "config.json");

    public static AppConfig Load()
    {
        AppConfig? config = null;

        try
        {
            if (File.Exists(FilePath))
            {
                config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
                    File.ReadAllText(FilePath));
            }
        }
        catch
        {
            config = null;
        }

        config ??= new AppConfig();
        bool dirty = false;

        if (!Guid.TryParse(config.MachineId, out _))
        {
            config.MachineId = Guid.NewGuid().ToString();
            dirty = true;
        }

        if (string.IsNullOrWhiteSpace(config.IdentityKey))
        {
            using var identity = new Identity(null);
            config.IdentityKey = identity.ExportPrivateKey();
            dirty = true;
        }

        config.Peers ??= new List<PeerPref>();
        config.Paired ??= new List<PairedPeer>();

        if (dirty)
            Save(config);

        return config;
    }

    public static string LoadLanguagePreference()
    {
        try
        {
            if (!File.Exists(FilePath))
                return string.Empty;

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FilePath));

            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("Language", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return value.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // 配置损坏时按默认语言启动
        }

        return string.Empty;
    }

    public static void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath,
                System.Text.Json.JsonSerializer.Serialize(config,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 配置写失败不影响使用
        }
    }
}

/// <summary>
/// 开机自启。优先走任务计划程序：程序需要管理员权限（见 app.manifest），而需要提权的 exe
/// 放在注册表 Run 键里，每次登录都会弹 UAC 确认；计划任务设成「只在此用户登录时运行」+
/// 「使用最高权限运行」就能免提示地以管理员身份启动。计划任务建不了时退回 Run 键。
/// </summary>
public static class StartupHelper
{
    private const string TaskName = "LinkMouse";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LinkMouse";

    public static string CurrentExe => Environment.ProcessPath ?? Application.ExecutablePath;

    /// <summary>开机自启当前指向的 exe 路径；没有启动项时返回 null。先看计划任务，再看注册表。</summary>
    public static string? RegisteredExe
    {
        get
        {
            if (TaskStartup.TryGetCommand(TaskName, out string? command) && command != null)
                return ExtractPath(command);

            return ReadRunKey() is string run ? ExtractPath(run) : null;
        }
    }

    /// <summary>只有启动项指向当前这个 exe 时才算开启。</summary>
    public static bool IsEnabled
    {
        get
        {
            string? registered = RegisteredExe;
            return registered != null && PathEquals(registered, CurrentExe);
        }
    }

    /// <summary>
    /// 设置开机自启。返回值是要显示在日志里的说明；null 表示一切正常、不用多说。
    /// 关闭时会同时清掉计划任务和注册表项，不管是哪种机制留下的。
    /// </summary>
    public static string? Set(bool enabled)
    {
        if (!enabled)
        {
            TaskStartup.TryDelete(TaskName, out _);
            WriteRunKey(null);
            return null;
        }

        if (TaskStartup.TryRegister(TaskName, CurrentExe, "--minimized", out string error))
        {
            // 两种机制只留一种，免得登录时启动两份
            WriteRunKey(null);
            return null;
        }

        WriteRunKey($"\"{CurrentExe}\" --minimized");
        return Loc.T(
            $"开机自启已改用注册表启动项（计划任务创建失败：{error}）。" +
            "这种方式下每次登录会弹 UAC 确认，点「是」后才会以管理员权限启动。",
            $"Autostart fell back to the registry Run key (task creation failed: {error}). " +
            "Windows will ask for UAC confirmation at every logon; click Yes to start as administrator.");
    }

    /// <summary>
    /// 程序启动时整理启动项：被挪过位置就修正；旧版留下的 Run 键迁到计划任务。
    /// 返回 null 表示不用处理；返回文字表示需要告知用户的情况。
    /// </summary>
    public static string? Repair()
    {
        string current = CurrentExe;

        string? taskExe = TaskStartup.TryGetCommand(TaskName, out string? command) && command != null
            ? ExtractPath(command)
            : null;

        string? runExe = ReadRunKey() is string run ? ExtractPath(run) : null;

        if (taskExe != null && PathEquals(taskExe, current))
        {
            if (runExe != null)
                WriteRunKey(null);

            return null;
        }

        if (runExe != null && PathEquals(runExe, current))
        {
            // 只有注册表项且指向当前 exe。能提权才迁得动；标准账户下程序本来就是普通权限，Run 键够用
            if (!ScreenInfo.IsElevated)
                return null;

            string? note = Set(true);
            return note ?? Loc.T("开机自启已迁移到任务计划程序：登录后以管理员权限静默启动，不再弹 UAC。",
                "Autostart migrated to Task Scheduler: it starts silently as administrator after logon, with no UAC prompt.");
        }

        if (taskExe == null && runExe == null)
            return null;

        string other = taskExe ?? runExe!;

        if (File.Exists(other))
            return Loc.T($"开机自启当前指向另一份程序：{other}。要改用当前位置，取消再勾选一次「开机自启」。",
                $"Autostart currently points to another copy: {other}. To switch to this copy, uncheck and check \"Launch at startup\" again.");

        return Set(true) ?? Loc.T($"检测到程序位置变化，开机自启已更新为：{current}",
            $"Program location changed; autostart updated to: {current}");
    }

    private static string? ReadRunKey()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteRunKey(string? command)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (key == null)
                return;

            if (command != null)
                key.SetValue(ValueName, command);
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
            // 没有权限就算了
        }
    }

    private static string? ExtractPath(string command)
    {
        command = command.Trim();
        if (command.Length == 0)
            return null;

        if (command[0] == '"')
        {
            int end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }

        int space = command.IndexOf(' ');
        return space > 0 ? command[..space] : command;
    }

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\'),
                Path.GetFullPath(b).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>
/// 通过任务计划程序 2.0 的 COM 接口（Schedule.Service）管理自启任务。
/// 不用 schtasks.exe：不用解析本地化输出，也能把「电池供电时照常运行」「不限运行时长」这些
/// 笔记本电脑要命的默认值一起设好（默认 72 小时后任务会被强行结束）。
/// </summary>
internal static class TaskStartup
{
    private const int TaskActionExec = 0;
    private const int TaskTriggerLogon = 9;
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelHighest = 1;
    private const int TaskInstancesIgnoreNew = 2;

    /// <summary>读取任务里记录的命令行。任务不存在或读不到都返回 false。</summary>
    public static bool TryGetCommand(string name, out string? command)
    {
        try
        {
            dynamic service = Connect();
            dynamic task = service.GetFolder("\\").GetTask(name);
            dynamic actions = task.Definition.Actions;

            for (int i = 1; i <= (int)actions.Count; i++)
            {
                dynamic action = actions[i];

                if ((int)action.Type == TaskActionExec)
                {
                    command = (string?)action.Path;
                    return true;
                }
            }

            command = null;
            return true;
        }
        catch
        {
            command = null;
            return false;
        }
    }

    public static bool TryRegister(string name, string exePath, string arguments, out string error)
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            string sid = identity.User!.Value;

            dynamic service = Connect();
            dynamic task = service.NewTask(0);

            task.RegistrationInfo.Description = Loc.T(
                "LinkMouse 开机自启：登录后以管理员权限静默启动（程序需要管理员权限才能操作提权窗口）",
                "LinkMouse autostart: start silently as administrator at logon (administrator rights are needed to drive elevated windows)");

            task.Principal.UserId = sid;
            task.Principal.LogonType = TaskLogonInteractiveToken;
            task.Principal.RunLevel = TaskRunLevelHighest;

            dynamic trigger = task.Triggers.Create(TaskTriggerLogon);
            trigger.UserId = sid;
            trigger.Enabled = true;

            dynamic action = task.Actions.Create(TaskActionExec);
            action.Path = exePath;
            action.Arguments = arguments;

            task.Settings.Enabled = true;
            task.Settings.DisallowStartIfOnBatteries = false;
            task.Settings.StopIfGoingOnBatteries = false;
            task.Settings.ExecutionTimeLimit = "PT0S";
            task.Settings.MultipleInstances = TaskInstancesIgnoreNew;

            service.GetFolder("\\").RegisterTaskDefinition(
                name, task, TaskCreateOrUpdate, sid, null, TaskLogonInteractiveToken, null);

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
    }

    public static bool TryDelete(string name, out string error)
    {
        try
        {
            dynamic service = Connect();
            service.GetFolder("\\").DeleteTask(name, 0);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = Describe(ex);
            return false;
        }
    }

    private static dynamic Connect()
    {
        Type? type = Type.GetTypeFromProgID("Schedule.Service")
                     ?? throw new InvalidOperationException(Loc.T("系统里没有任务计划程序（Task Scheduler）", "Task Scheduler is not available on this system"));

        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static string Describe(Exception ex)
    {
        if (ex is System.Runtime.InteropServices.COMException com)
        {
            return com.ErrorCode switch
            {
                unchecked((int)0x80070005) => Loc.T("拒绝访问（需要管理员权限）", "Access denied (administrator rights required)"),
                unchecked((int)0x80070002) => Loc.T("任务不存在", "Task does not exist"),
                _ => Loc.T($"错误 0x{com.ErrorCode:X8}", $"Error 0x{com.ErrorCode:X8}"),
            };
        }

        return ex.Message;
    }
}
