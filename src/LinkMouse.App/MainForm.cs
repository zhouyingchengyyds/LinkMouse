using System.Drawing;
using System.Security.Cryptography;
using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

public sealed class MainForm : Form
{
    private static readonly Color Accent = Color.FromArgb(37, 99, 235);
    private static readonly Color AccentDark = Color.FromArgb(29, 78, 216);
    private static readonly Color Ink = Color.FromArgb(17, 24, 39);
    private static readonly Color Muted = Color.FromArgb(107, 114, 128);
    private static readonly Color Line = Color.FromArgb(226, 232, 240);
    private static readonly Color Page = Color.FromArgb(246, 247, 249);
    private static readonly Color Success = Color.FromArgb(22, 163, 74);
    private static readonly Color Danger = Color.FromArgb(220, 38, 38);

    private readonly AppConfig _config = ConfigStore.Load();
    private readonly Identity _identity;
    private readonly ClipboardSync _clipboard;
    private readonly bool _preview;

    private HostEngine? _host;
    private ClientEngine? _client;
    private bool _hostMode;
    private bool _allowClose;
    private bool _busy;
    private int _lastSessionCount;

    /// <summary>局域网模式下用的端口。切到蓝牙时端口框会变成频道，切回来要还原。</summary>
    private int _tcpPort = Protocol.DefaultPort;

    /// <summary>正在程序化设置「本机地址」下拉框，别把它当成用户手动选择。</summary>
    private bool _syncingLocalIp;

    /// <summary>蓝牙还没监听起来时，「本机地址」里的占位文字。</summary>
    private static readonly string BluetoothPlaceholder = Loc.T("（未开启）", "(not enabled)");

    private Label _statusLabel = null!;
    private Label _detailLabel = null!;
    private Button _clientModeButton = null!;
    private Button _hostModeButton = null!;
    private Panel _clientPanel = null!;
    private Panel _hostPanel = null!;
    private NumericUpDown _clientPort = null!;
    private NumericUpDown _hostPort = null!;
    private ComboBox _localIpBox = null!;
    private Button _listenButton = null!;
    private Label _pinLabel = null!;
    private Label _hostsLabel = null!;
    private Label _localIpLabel = null!;
    private Label _btLabel = null!;
    private Label _addressHint = null!;
    private Label _addressLabel = null!;
    private Label _portLabel = null!;
    private ComboBox _transportBox = null!;
    private ComboBox _clientTransportBox = null!;
    private TextBox _hostIpBox = null!;
    private Button _connectButton = null!;
    private Button _scanButton = null!;
    private FlowLayoutPanel _peerList = null!;
    private Button _toggleButton = null!;
    private CheckBox _clipboardCheck = null!;
    private CheckBox _startupCheck = null!;
    private TextBox _logBox = null!;

    /// <param name="preview">仅供截图/预览：不启动引擎、不自动重连、不改注册表。</param>
    public MainForm(bool preview = false)
    {
        _preview = preview;
        _identity = new Identity(_config.IdentityKey);
        _clipboard = new ClipboardSync { Enabled = _config.ClipboardSync };
        _clipboard.LocalChanged += OnLocalClipboard;
        _clipboard.Log += AppendLog;

        // 程序被挪过位置时，先把启动项修好，界面上的勾选状态才准确
        string? startupNote = preview ? null : StartupHelper.Repair();

        BuildUi();
        LoadConfigIntoUi();
        RefreshLocalIps();

        AppendLog(Loc.T("LinkMouse 已启动", "LinkMouse started"));

        if (startupNote != null)
            AppendLog(startupNote);
        AppendLog(Loc.T("被控端：点「开始监听」并记住配对码；主控端：填 IP 或点「扫描」连接。", "Controlled side: click \"Start listening\" and note the pairing code; host side: enter the IP or click \"Scan\" to connect."));

        if (ScreenInfo.IsElevated)
            AppendLog(Loc.T("当前以管理员权限运行：可以操作以管理员身份运行的窗口（如应用商店、任务管理器）。", "Running as administrator: elevated windows (such as Microsoft Store and Task Manager) accept input."));
        else
            AppendLog(Loc.T("当前为普通权限：以管理员身份运行的窗口不会接受输入（右键 → 以管理员身份运行可解决）。", "Running with standard privileges: elevated windows will not accept input (right-click and choose Run as administrator to fix)."));

        if (_hostMode && !preview)
            StartHostEngine();

        bool autoListen = !preview && !_hostMode && _config.AutoListen;

        Shown += (_, _) =>
        {
            RefreshLocalIps();
            RebuildPeers();
            UpdateUi();

            if (autoListen && _client == null)
            {
                AppendLog(Loc.T("上次退出前正在监听，已自动开始监听", "Was listening before exit; started listening automatically"));
                StartListening((int)_clientPort.Value);
            }
        };

        UpdateUi();
    }

    /// <summary>仅供截图/预览用：切到主控端界面但不启动引擎、不改配置。</summary>
    public void PreviewHostMode()
    {
        _hostMode = true;
        RebuildPeers();
        UpdateUi();
    }

    /// <summary>仅供截图/预览用：切到被控端界面但不启动引擎、不改配置。</summary>
    public void PreviewClientMode()
    {
        _hostMode = false;
        RebuildPeers();
        UpdateUi();
    }

    public bool CanToggle => _host is { Peers.Count: > 0 };

    public bool IsClipboardSyncEnabled => _config.ClipboardSync;

    public void ToggleRemote()
    {
        if (_host == null)
            return;

        if (_host.IsRemote)
        {
            _host.ReturnLocal();
            return;
        }

        var peer = _host.Peers.FirstOrDefault(p => p.Alive);
        if (peer != null)
            _host.SendTo(peer);
    }

    /// <summary>托盘「强制收回」：不依赖当前状态，一定把控制权抢回本机。键盘万一卡死时的逃生口。</summary>
    public void ForceReturnLocal()
    {
        _host?.ForceLocal();
    }

    public void RequestExit()
    {
        _allowClose = true;
        Close();
    }

    public bool RestartRequested { get; private set; }

    private void SwitchLanguage()
    {
        if (_preview)
            return;

        _config.Language = Loc.IsEnglish ? "zh" : "en";
        ConfigStore.Save(_config);
        RestartRequested = true;
        RequestExit();
    }

    public void ClearPairings()
    {
        _config.Paired.Clear();
        ConfigStore.Save(_config);
        AppendLog(Loc.T("已清除所有配对记录，下次连接需要重新输入配对码。", "All pairings cleared. The pairing code will be required again on the next connection."));
    }

    public void Uninstall()
    {
        if (MessageBox.Show(this,
                Loc.T(
                    "卸载会删除：\r\n\r\n" +
                    "  · 开机自启项\r\n" +
                    "  · 配对记录与设置（%APPDATA%\\LinkMouse）\r\n" +
                    "  · 程序文件 LinkMouse.exe\r\n\r\n" +
                    "Windows 防火墙里的放行规则会保留，可在「允许应用通过防火墙」里手动删除。\r\n\r\n" +
                    "确定卸载？",
                    "Uninstall will remove:\r\n\r\n" +
                    "  · Autostart entry\r\n" +
                    "  · Pairings and settings (%APPDATA%\\LinkMouse)\r\n" +
                    "  · Program file LinkMouse.exe\r\n\r\n" +
                    "Windows Firewall rules will be kept; remove them manually in \"Allow an app through Windows Firewall\".\r\n\r\n" +
                    "Uninstall now?"),
                Loc.T("卸载 LinkMouse", "Uninstall LinkMouse"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        Uninstaller.CleanArtifacts();

        string exe = Environment.ProcessPath ?? Application.ExecutablePath;

        if (!Uninstaller.ScheduleFileRemoval(exe, out string error))
        {
            MessageBox.Show(this,
                Loc.T("自动删除程序文件失败：" + error + "\r\n其余数据已清理，请手动删除 LinkMouse.exe。",
                    "Could not schedule deletion of the program file: " + error + "\r\nOther data has been removed; please delete LinkMouse.exe manually."),
                "LinkMouse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        _allowClose = true;
        Close();
    }

    public void SetClipboardSync(bool enabled)
    {
        _config.ClipboardSync = enabled;
        _clipboard.Enabled = enabled;
        _clipboardCheck.Checked = enabled;
        ConfigStore.Save(_config);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        try
        {
            _host?.Dispose();
            _client?.Dispose();
            _clipboard.Dispose();
        }
        catch
        {
            // ignore
        }

        base.OnFormClosing(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);

        if (WindowState == FormWindowState.Minimized)
            Hide();
    }

    private void BuildUi()
    {
        SuspendLayout();

        Text = Loc.T("LinkMouse 跨屏键鼠", "LinkMouse — Keyboard & Mouse Sharing");
        ClientSize = new Size(760, 628);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Page;
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Create();

        // 这里的尺寸都按 96 DPI 写；在 125%/150% 缩放的电脑上让 WinForms 整体等比放大，
        // 否则字体按 DPI 变大、控件还是原尺寸，文字就会被裁掉一截。
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = Color.White };
        header.Paint += (_, e) => DrawBottomLine(header, e);

        header.Controls.Add(new Label
        {
            Text = "LinkMouse",
            Location = new Point(24, 12),
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 17F, FontStyle.Bold),
            ForeColor = Ink,
        });

        header.Controls.Add(new Label
        {
            Text = Loc.T("一套键鼠，多台电脑 · 鼠标滑过屏幕边缘即切换", "One keyboard and mouse · slide between PCs"),
            Location = new Point(26, 47),
            AutoSize = true,
            ForeColor = Muted,
        });

        _statusLabel = new Label
        {
            Text = Loc.T("● 未连接", "● Not connected"),
            Location = new Point(500, 20),
            Size = new Size(236, 24),
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Muted,
        };
        header.Controls.Add(_statusLabel);

        _detailLabel = new Label
        {
            Text = string.Empty,
            Location = new Point(360, 46),
            Size = new Size(376, 18),
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(148, 163, 184),
            Font = new Font("Microsoft YaHei UI", 8.5F),
        };
        header.Controls.Add(_detailLabel);

        var languageLink = new LinkLabel
        {
            Text = Loc.T("English", "中文"),
            Location = new Point(430, 21),
            AutoSize = true,
            LinkColor = Accent,
            ActiveLinkColor = AccentDark,
            VisitedLinkColor = Accent,
            LinkBehavior = LinkBehavior.AlwaysUnderline,
            Cursor = Cursors.Hand,
        };
        languageLink.LinkClicked += (_, _) => SwitchLanguage();
        header.Controls.Add(languageLink);
        Controls.Add(header);

        _clientModeButton = MakeModeButton(Loc.T("被控端 · 接收", "Controlled · Receive"), 24);
        _hostModeButton = MakeModeButton(Loc.T("主控端 · 操作", "Host · Control"), 182);
        Controls.Add(_clientModeButton);
        Controls.Add(_hostModeButton);

        var card = new Panel
        {
            Location = new Point(24, 142),
            Size = new Size(712, 276),
            BackColor = Color.White,
        };
        card.Paint += (_, e) => DrawBorder(card, e);
        Controls.Add(card);

        _clientPanel = new Panel { Location = new Point(0, 0), Size = card.Size, BackColor = Color.White };
        _hostPanel = new Panel { Location = new Point(0, 0), Size = card.Size, BackColor = Color.White, Visible = false };
        card.Controls.Add(_clientPanel);
        card.Controls.Add(_hostPanel);

        BuildClientPanel();
        BuildHostPanel();

        _toggleButton = FlatButton(Loc.T("切换控制权", "Switch control"), 24, 430, 232, 40, true);
        _toggleButton.Enabled = false;
        _toggleButton.Click += (_, _) => ToggleRemote();
        Controls.Add(_toggleButton);

        _clipboardCheck = new CheckBox
        {
            Text = Loc.T("同步剪贴板（文字 / 文件）", "Sync clipboard (text / files)"),
            Location = new Point(274, 438),
            AutoSize = true,
            Checked = _config.ClipboardSync,
            ForeColor = Ink,
        };
        _clipboardCheck.CheckedChanged += (_, _) =>
        {
            _config.ClipboardSync = _clipboardCheck.Checked;
            _clipboard.Enabled = _clipboardCheck.Checked;
            ConfigStore.Save(_config);
        };
        Controls.Add(_clipboardCheck);

        _startupCheck = new CheckBox
        {
            Text = Loc.T("开机自启", "Launch at startup"),
            Location = new Point(524, 438),
            AutoSize = true,
            Checked = StartupHelper.IsEnabled,
            ForeColor = Ink,
        };
        _startupCheck.CheckedChanged += (_, _) =>
        {
            string? note = StartupHelper.Set(_startupCheck.Checked);
            _config.AutoStart = _startupCheck.Checked;
            ConfigStore.Save(_config);

            if (note != null)
                AppendLog(note);
            else if (_startupCheck.Checked)
                AppendLog(Loc.T("已开启开机自启（任务计划程序：登录后以管理员权限静默启动）", "Autostart enabled (Task Scheduler: silent elevated start at logon)"));
            else
                AppendLog(Loc.T("已关闭开机自启", "Autostart disabled"));
        };
        Controls.Add(_startupCheck);

        var logCard = new Panel
        {
            Location = new Point(24, 480),
            Size = new Size(712, 124),
            BackColor = Color.White,
            Padding = new Padding(12),
        };
        logCard.Paint += (_, e) => DrawBorder(logCard, e);

        _logBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(55, 65, 81),
            Font = new Font("Consolas", 8.5F),
            ScrollBars = ScrollBars.Vertical,
        };
        logCard.Controls.Add(_logBox);
        Controls.Add(logCard);

        Controls.Add(TextLabel(Loc.T("v0.2.7 · 仅 Windows · 局域网 / 蓝牙直连 · AES-256-GCM", "v0.2.7 · Windows only · LAN / Bluetooth direct · AES-256-GCM"), 24, 612,
            Color.FromArgb(148, 163, 184), 8.5F));

        ResumeLayout(false);
    }

    private void BuildClientPanel()
    {
        _clientPanel.Controls.Add(TextLabel(Loc.T("监听端口", "Listen port"), 20, 26, Ink));

        _clientPort = new NumericUpDown
        {
            Location = new Point(96, 22),
            Size = new Size(72, 26),
            Minimum = 1024,
            Maximum = 65535,
            Value = 47823,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _clientPanel.Controls.Add(_clientPort);

        _listenButton = FlatButton(Loc.T("开始监听", "Start listening"), 180, 20, 118, 32, true);
        _listenButton.Click += OnListenClicked;
        _clientPanel.Controls.Add(_listenButton);

        _clientPanel.Controls.Add(TextLabel(Loc.T("配对码", "Pairing code"), 20, 72, Ink));
        _pinLabel = new Label
        {
            Text = "------",
            Location = new Point(96, 62),
            AutoSize = true,
            Font = new Font("Consolas", 20F, FontStyle.Bold),
            ForeColor = Accent,
        };
        _clientPanel.Controls.Add(_pinLabel);

        _clientPanel.Controls.Add(TextLabel(Loc.T("本机地址", "Local address"), 20, 112, Ink));
        _localIpBox = new ComboBox
        {
            Location = new Point(96, 108),
            Size = new Size(222, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        _localIpBox.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingLocalIp)
                UpdateAddressHint();
        };
        _clientPanel.Controls.Add(_localIpBox);

        var refreshButton = FlatButton(Loc.T("刷新", "Refresh"), 326, 106, 56, 30, false);
        refreshButton.Click += (_, _) => RefreshLocalIps();
        _clientPanel.Controls.Add(refreshButton);

        var copyButton = FlatButton(Loc.T("复制", "Copy"), 390, 106, 56, 30, false);
        copyButton.Click += (_, _) =>
        {
            string address = CurrentLocalIp();

            if (address == BluetoothPlaceholder)
            {
                AppendLog(Loc.T("蓝牙还没开启，没有可复制的地址；点下面「蓝牙」那一行重试", "Bluetooth is not enabled yet, so there is no address to copy. Click the Bluetooth line below to retry."));
                return;
            }

            CopyText(address, Loc.T("本机地址", "local address"));
        };
        _clientPanel.Controls.Add(copyButton);

        // 被控端两条链路是同时监听的，这里只是选「给主控端看哪个地址」，不影响实际监听
        _clientPanel.Controls.Add(TextLabel(Loc.T("连接方式", "Transport"), 452, 112, Ink));

        _clientTransportBox = new ComboBox
        {
            Location = new Point(512, 106),
            Size = new Size(124, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
        };
        _clientTransportBox.Items.AddRange(new object[] { Loc.T("局域网", "LAN"), Loc.T("蓝牙", "Bluetooth") });
        _clientTransportBox.SelectedIndex = 0;
        _clientTransportBox.SelectedIndexChanged += (_, _) => RefreshLocalIps();
        _clientPanel.Controls.Add(_clientTransportBox);

        _hostsLabel = new Label
        {
            Text = Loc.T("已连接：无", "Connected: none"),
            Location = new Point(20, 152),
            Size = new Size(660, 22),
            ForeColor = Muted,
        };
        _clientPanel.Controls.Add(_hostsLabel);

        // 开始监听后显示「蓝牙 AA:BB:CC:DD:EE:FF · 频道 5」，对方主控端切到「蓝牙」填这个地址；
        // 蓝牙没开成时显示具体原因，点一下可以重试（用户可能刚把蓝牙开关打开）
        _btLabel = new Label
        {
            Text = string.Empty,
            Location = new Point(20, 178),
            Size = new Size(660, 18),
            AutoEllipsis = true,
            ForeColor = Ink,
            Cursor = Cursors.Hand,
        };
        _btLabel.Click += (_, _) =>
        {
            if (_client == null)
                return;

            if (_client.BluetoothAddress is string address)
            {
                CopyText(address, Loc.T("蓝牙地址", "Bluetooth address"));
                return;
            }

            _client.RetryBluetooth(out string error);

            if (_client.BluetoothAddress == null)
                AppendLog(Loc.T("蓝牙仍然不可用：", "Bluetooth is still unavailable: ") + (error.Length > 0 ? error : _client.BluetoothError));

            RefreshLocalIps();
            UpdateUi();
        };
        _clientPanel.Controls.Add(_btLabel);

        // 选中的是蓝牙地址时，这行提示要跟着改成「填 MAC」
        _addressHint = HintLabel(
            Loc.T("主控端填上面的 IP（或点「扫描」自动发现），首次连接输入配对码，之后自动识别。", "Enter the IP above on the host (or click Scan). A pairing code is needed only on the first connection."),
            20, 202, 660);
        _clientPanel.Controls.Add(_addressHint);

        _clientPanel.Controls.Add(HintLabel(
            Loc.T("配对码每次「开始监听」都会重新生成；同一台主控端配对过一次就不用再输。", "A new pairing code is generated each time listening starts; paired hosts do not need it again."),
            20, 226, 660));
    }

    /// <summary>按当前连接方式调整输入框：蓝牙填 MAC、端口变频道（0 = 自动）、没有广播扫描可用。</summary>
    private void ApplyTransportToUi()
    {
        if (_transportBox == null || _hostPort == null)
            return;

        bool bluetooth = CurrentTransport == Transport.Bluetooth;

        // 先记下切换前的值：改范围时控件会把它夹进新范围，之后再读就不是原值了
        int port = (int)_hostPort.Value;

        SetHostPortRange(bluetooth);

        if (bluetooth)
        {
            if (port >= 1024)
                _tcpPort = port;

            _hostPort.Value = port is >= 1 and <= Bluetooth.LastChannel ? port : 0;
        }
        else
        {
            _hostPort.Value = _tcpPort;
        }

        ApplyTransportLabels(bluetooth);
    }

    /// <summary>
    /// 主控端端口框的取值范围随连接方式变：局域网 1024–65535，蓝牙频道 0–30（0 = 自动）。
    /// 必须先定范围再赋值——给最低 1024 的框赋 0 会直接抛 ArgumentOutOfRangeException。
    /// </summary>
    private void SetHostPortRange(bool bluetooth)
    {
        _hostPort.Minimum = bluetooth ? 0 : 1024;
        _hostPort.Maximum = bluetooth ? Bluetooth.LastChannel : 65535;
    }

    /// <summary>标签和「扫描」按钮跟连接方式走：蓝牙填的是 MAC、没有广播扫描可用。</summary>
    private void ApplyTransportLabels(bool bluetooth)
    {
        _addressLabel.Text = bluetooth ? Loc.T("蓝牙地址", "BT address") : Loc.T("对方 IP", "Remote IP");
        _portLabel.Text = bluetooth ? Loc.T("频道", "Channel") : Loc.T("端口", "Port");
        _scanButton.Enabled = !bluetooth && !_busy;
    }

    private Transport CurrentTransport
        => _transportBox?.SelectedIndex == (int)Transport.Bluetooth ? Transport.Bluetooth : Transport.Tcp;

    private void BuildHostPanel()
    {
        bool english = Loc.IsEnglish;

        _addressLabel = TextLabel(Loc.T("对方 IP", "Remote IP"), 20, 26, Ink);
        _hostPanel.Controls.Add(_addressLabel);

        _hostIpBox = new TextBox
        {
            Location = new Point(english ? 104 : 96, 22),
            Size = new Size(english ? 140 : 128, 26),
            BorderStyle = BorderStyle.FixedSingle,
        };
        _hostPanel.Controls.Add(_hostIpBox);

        _portLabel = TextLabel(Loc.T("端口", "Port"), english ? 258 : 232, 26, Ink);
        _hostPanel.Controls.Add(_portLabel);

        _hostPort = new NumericUpDown
        {
            Location = new Point(english ? 320 : 272, 22),
            Size = new Size(english ? 62 : 72, 26),
            Minimum = 1024,
            Maximum = 65535,
            Value = 47823,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _hostPanel.Controls.Add(_hostPort);

        _scanButton = FlatButton(Loc.T("扫描", "Scan"), english ? 392 : 356, 20, english ? 64 : 70, 32, false);
        _scanButton.Click += OnScanClicked;
        _hostPanel.Controls.Add(_scanButton);

        _connectButton = FlatButton(Loc.T("连接", "Connect"), english ? 466 : 436, 20, english ? 112 : 118, 32, true);
        _connectButton.Click += OnConnectClicked;
        _hostPanel.Controls.Add(_connectButton);

        // 局域网填 IP，蓝牙填对方界面上的蓝牙地址。两条链路跑的是同一套协议，只是「地址」的含义不同
        _transportBox = new ComboBox
        {
            Location = new Point(english ? 590 : 562, 21),
            Size = new Size(english ? 108 : 118, 26),
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
        };
        _transportBox.Items.AddRange(new object[] { Loc.T("局域网", "LAN"), Loc.T("蓝牙", "Bluetooth") });
        _transportBox.SelectedIndex = _config.LastTransport == Transport.Bluetooth ? 1 : 0;
        _transportBox.SelectedIndexChanged += (_, _) => ApplyTransportToUi();
        _hostPanel.Controls.Add(_transportBox);

        _localIpLabel = new Label
        {
            Text = Loc.T("本机 …", "This PC …"),
            Location = new Point(392, 70),
            Size = new Size(300, 22),
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Muted,
            Font = new Font("Microsoft YaHei UI", 8.5F),
            Cursor = Cursors.Hand,
        };
        // 这一块是主控端面板里的「本机 IP」，跟被控端选中的地址无关，固定用首选局域网地址
        _localIpLabel.Click += (_, _) => CopyText(NetworkInfo.Primary, Loc.T("本机地址", "local address"));
        _hostPanel.Controls.Add(_localIpLabel);

        _hostPanel.Controls.Add(TextLabel(Loc.T("已连接设备", "Devices"), 20, 72, Ink));

        _peerList = new FlowLayoutPanel
        {
            Location = new Point(16, 94),
            Size = new Size(680, 146),
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Color.White,
        };
        _hostPanel.Controls.Add(_peerList);

        _hostPanel.Controls.Add(HintLabel(
            Loc.T("连过的设备会留在列表里，断线后自动重连。蓝牙方式：先在 Windows 设置里配对两台电脑，再填对方显示的蓝牙地址（频道 0 = 自动）。", "Saved devices reconnect automatically. Bluetooth: pair both PCs in Windows Settings first."),
            20, 246, 660));
    }

    private void LoadConfigIntoUi()
    {
        _hostIpBox.Text = _config.LastIp;

        // Port 字段在蓝牙模式下存的是频道号（5 这种），不能当 TCP 端口用，超出范围就回落到默认端口
        int port = _config.Port is >= 1024 and <= 65535 ? _config.Port : Protocol.DefaultPort;
        _tcpPort = port;

        _transportBox.SelectedIndex = _config.LastTransport == Transport.Bluetooth ? 1 : 0;
        bool bluetooth = CurrentTransport == Transport.Bluetooth;

        // BuildHostPanel 已经按同一份配置选好了连接方式，这里的 SelectedIndex 往往没有变化、
        // SelectedIndexChanged 不会触发，所以范围、数值、标签都得在这里自己设一遍。
        // 顺序不能反：范围是 1024 起步的框赋不了 0。
        SetHostPortRange(bluetooth);
        _hostPort.Value = bluetooth ? 0 : port;
        ApplyTransportLabels(bluetooth);

        _clientPort.Value = port;

        _hostMode = _config.StartAsHost;
        _clientPanel.Visible = !_hostMode;
        _hostPanel.Visible = _hostMode;
    }

    private Button MakeModeButton(string text, int x)
    {
        var button = new Button
        {
            Text = text,
            Location = new Point(x, 94),
            Size = new Size(148, 36),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 9F),
            Cursor = Cursors.Hand,
            BackColor = Color.White,
            ForeColor = Muted,
            TabStop = false,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = Line;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(248, 250, 252);
        button.Click += (_, _) => SetHostMode(button == _hostModeButton);
        return button;
    }

    private static Button FlatButton(string text, int x, int y, int width, int height, bool primary)
    {
        var button = new Button
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 9.5F),
            Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Color.White,
            ForeColor = primary ? Color.White : Ink,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = primary ? Accent : Line;
        button.FlatAppearance.MouseOverBackColor = primary ? AccentDark : Color.FromArgb(243, 244, 246);
        return button;
    }

    private static Label TextLabel(string text, int x, int y, Color color, float size = 9F)
        => new()
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            ForeColor = color,
            Font = new Font("Microsoft YaHei UI", size),
        };

    private static Label HintLabel(string text, int x, int y, int width)
        => new()
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, 22),
            AutoSize = false,
            ForeColor = Muted,
        };

    private static void DrawBorder(Control control, PaintEventArgs e)
    {
        using var pen = new Pen(Line);
        e.Graphics.DrawRectangle(pen, 0, 0, control.Width - 1, control.Height - 1);
    }

    private static void DrawBottomLine(Control control, PaintEventArgs e)
    {
        using var pen = new Pen(Line);
        e.Graphics.DrawLine(pen, 0, control.Height - 1, control.Width, control.Height - 1);
    }

    private void SetHostMode(bool hostMode)
    {
        if (_hostMode == hostMode)
            return;

        StopHost();
        StopClient();

        _hostMode = hostMode;
        _config.StartAsHost = hostMode;
        ConfigStore.Save(_config);

        if (hostMode)
            StartHostEngine();
        else if (_config.AutoListen)
            StartListening((int)_clientPort.Value);

        AppendLog(hostMode ? Loc.T("已切换为「主控端」", "Switched to Host") : Loc.T("已切换为「被控端」", "Switched to Controlled"));
        RebuildPeers();
        UpdateUi();
    }

    private void StartHostEngine()
    {
        if (_host != null)
            return;

        var engine = new HostEngine(_identity, _config.MachineId, LookupSecret, SavePairing);
        engine.Log += AppendLog;
        engine.StateChanged += OnEngineStateChanged;
        engine.PeersChanged += OnPeersChanged;
        engine.ClipboardReceived += OnClipboardReceived;
        engine.TargetResolved += OnTargetResolved;

        if (!engine.Start(out string error))
        {
            engine.Dispose();
            MessageBox.Show(this, error, Loc.T("无法启动键盘鼠标监听", "Cannot start keyboard and mouse capture"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _host = engine;

        // 上次连过的设备：启动就自动重连。局域网和蓝牙各按各的地址连
        foreach (var pref in _config.Peers.Where(p => !string.IsNullOrWhiteSpace(p.Address)))
        {
            engine.Want(new PeerTarget(pref.Address, pref.Port, (Side)pref.Side,
                string.IsNullOrEmpty(pref.MachineId) ? null : pref.MachineId,
                string.IsNullOrEmpty(pref.Name) ? "对方电脑" : pref.Name,
                pref.Transport));
        }

        RebuildPeers();
    }

    private void OnListenClicked(object? sender, EventArgs e)
    {
        if (_client != null)
        {
            StopClient();
            _pinLabel.Text = "------";
            _config.AutoListen = false;
            ConfigStore.Save(_config);
            AppendLog(Loc.T("已停止监听", "Stopped listening"));
            RefreshLocalIps();
            UpdateUi();
            return;
        }

        StartListening((int)_clientPort.Value);
    }

    private void StartListening(int port)
    {
        if (_client != null || _hostMode)
            return;

        string pin = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

        var engine = new ClientEngine(_identity, _config.MachineId, LookupSecret, SavePairing);
        engine.Log += AppendLog;
        engine.StateChanged += OnEngineStateChanged;
        engine.ClipboardReceived += OnClipboardReceived;

        // 蓝牙监听开不了不影响局域网，所以即使没有蓝牙适配器也照样启动
        if (!engine.Start(port, pin, out string error, _config.BluetoothListen))
        {
            engine.Dispose();
            MessageBox.Show(this, error, Loc.T("无法开始监听", "Cannot start listening"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _client = engine;
        _pinLabel.Text = pin;
        _config.Port = port;
        _config.AutoListen = true;
        ConfigStore.Save(_config);

        // 两条地址都摆着：本机地址按「连接方式」显示，蓝牙那行始终显示蓝牙地址和频道
        RefreshLocalIps();

        AppendLog(_clientTransportBox.SelectedIndex == 1
            ? Loc.T($"本机地址 {CurrentLocalIp()}（蓝牙），让对方把连接方式切到「蓝牙」填这个地址", $"Local address {CurrentLocalIp()} (Bluetooth). Set the transport to \"Bluetooth\" on the host and enter this address.")
            : Loc.T($"本机地址 {CurrentLocalIp()}，让对方在「主控端」填这个 IP，或点「扫描」自动发现", $"Local address {CurrentLocalIp()}. Enter this IP on the host, or click \"Scan\" to discover it automatically."));
        AppendLog(Loc.T("下次启动会自动开始监听；配对过的主控端重新连上来不需要配对码", "Listening will start automatically on next launch; a paired host does not need the pairing code again"));

        if (engine.BluetoothAddress != null)
            AppendLog(Loc.T($"蓝牙方式：对方主控端把连接方式切到「蓝牙」，填 {engine.BluetoothAddress}（频道 {engine.BluetoothChannel}）", $"Bluetooth: on the host, set the transport to \"Bluetooth\" and enter {engine.BluetoothAddress} (channel {engine.BluetoothChannel})"));
        else
            AppendLog(Loc.T("蓝牙不可用：", "Bluetooth unavailable: ") + engine.BluetoothError + Loc.T("。局域网连接不受影响", ". LAN connections are unaffected"));

        UpdateUi();
    }

    private void OnConnectClicked(object? sender, EventArgs e)
    {
        if (_host == null || _busy)
            return;

        Transport transport = CurrentTransport;
        bool bluetooth = transport == Transport.Bluetooth;
        string address = _hostIpBox.Text.Trim();

        if (address.Length == 0)
        {
            MessageBox.Show(this, bluetooth
                    ? Loc.T("先填对方电脑的蓝牙地址（在对方「被控端」界面上，形如 AA:BB:CC:DD:EE:FF）。", "Enter the other PC's Bluetooth address first (shown on its Controlled screen, e.g. AA:BB:CC:DD:EE:FF).")
                    : Loc.T("先填对方电脑的 IP，或者点「扫描」自动发现。", "Enter the other PC's IP first, or click \"Scan\" to discover it."),
                "LinkMouse", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _hostIpBox.Focus();
            return;
        }

        if (bluetooth && !Bluetooth.TryParseAddress(address, out string mac, out _))
        {
            MessageBox.Show(this, Loc.T($"蓝牙地址格式不对：{address}。应该形如 AA:BB:CC:DD:EE:FF。", $"Invalid Bluetooth address: {address}. Expected format: AA:BB:CC:DD:EE:FF."),
                "LinkMouse", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _hostIpBox.Focus();
            return;
        }

        // 地址统一成带冒号的大写形式，保存和显示都用这一种
        if (bluetooth)
            address = Bluetooth.TryParseAddress(address, out string normalized, out _) ? normalized : address;

        int port = (int)_hostPort.Value;
        Side side = SideOf(address, transport);

        SetBusy(true);
        var thread = new Thread(() =>
        {
            PeerLink? peer;
            string error;
            int channel = port;

            try
            {
                peer = bluetooth
                    ? _host!.ConnectBluetooth(address, port, side, AskPin, out error, out channel)
                    : _host!.Connect(address, port, side, AskPin, out error);
            }
            catch (Exception ex)
            {
                peer = null;
                error = Loc.T("连接异常：", "Connection error: ") + ex.Message;
            }

            try
            {
                BeginInvoke(new Action(() =>
                {
                    SetBusy(false);

                    if (peer == null)
                    {
                        AppendLog(Loc.T("连接失败：", "Connection failed: ") + error);
                        MessageBox.Show(this, error, Loc.T("连接失败", "Connection failed"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    // 地址框不清空：断了想手动再连时不用重新输
                    _config.LastIp = address;
                    _config.LastTransport = transport;

                    if (!bluetooth)
                    {
                        _config.Port = port;
                        _tcpPort = port;
                    }

                    // 蓝牙频道以实际连上的为准，下次直接连这个频道
                    SavePeerPref(peer.Address, channel, peer.Side, peer.Id, peer.Name, transport);
                    _host!.Want(new PeerTarget(peer.Address, channel, peer.Side, peer.Id, peer.Name, transport));
                    RebuildPeers();
                    UpdateUi();
                }));
            }
            catch
            {
                // 窗口已关闭
            }
        })
        {
            IsBackground = true,
            Name = "LinkMouse.Connect",
        };

        thread.Start();
    }

    private void OnScanClicked(object? sender, EventArgs e)
    {
        if (_busy)
            return;

        _scanButton.Enabled = false;
        AppendLog(Loc.T("正在扫描局域网…", "Scanning the LAN…"));

        var thread = new Thread(() =>
        {
            var devices = Discovery.Scan(TimeSpan.FromSeconds(1.8));

            try
            {
                BeginInvoke(new Action(() =>
                {
                    _scanButton.Enabled = true;

                    if (devices.Count == 0)
                    {
                        AppendLog(Loc.T("没有发现设备。确认两台电脑在同一网段、对方已点「开始监听」。", "No devices found. Make sure both PCs are on the same subnet and the other side clicked \"Start listening\"."));
                        return;
                    }

                    AppendLog(Loc.T($"发现 {devices.Count} 台设备：", $"Found {devices.Count} device(s): ") +
                              string.Join(Loc.T("、", ", "), devices.Select(d => $"{d.Name}({d.Address})")));

                    if (devices.Count == 1)
                    {
                        ApplyDiscovered(devices[0]);
                        return;
                    }

                    using var picker = new DevicePickerForm(devices);
                    if (picker.ShowDialog(this) == DialogResult.OK && picker.Selected != null)
                        ApplyDiscovered(picker.Selected);
                }));
            }
            catch
            {
                // 窗口已关闭
            }
        })
        {
            IsBackground = true,
            Name = "LinkMouse.Scan",
        };

        thread.Start();
    }

    private void ApplyDiscovered(DiscoveredPeer device)
    {
        // 局域网扫描出来的设备一定是走 IP 的
        _transportBox.SelectedIndex = 0;
        _hostIpBox.Text = device.Address;
        _hostPort.Value = Math.Clamp(device.Port, 1024, 65535);
        AppendLog(Loc.T($"已填入 {device.Name}（{device.Address}:{device.Port}），点「连接」继续。", $"Filled in {device.Name} ({device.Address}:{device.Port}). Click \"Connect\" to continue."));
    }

    private string? AskPin(string peerName)
    {
        if (InvokeRequired)
            return (string?)Invoke(new Func<string, string?>(AskPin), peerName);

        using var dialog = new PinDialog(peerName);
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.Pin : null;
    }

    private void OnLocalClipboard(ClipboardContent content)
    {
        _host?.BroadcastClipboard(content);
        _client?.BroadcastClipboard(content);
    }

    private void OnClipboardReceived(ClipboardContent content)
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        if (!_config.ClipboardSync)
            return;

        try
        {
            BeginInvoke(new Action(() =>
            {
                _clipboard.Apply(content);

                if (content.Kind == ClipboardKind.Text)
                {
                    AppendLog(Loc.T("已同步对方剪贴板文本", "Synced clipboard text from the other PC"));
                }
                else
                {
                    AppendLog(Loc.T($"已接收 {content.Files?.Count ?? 0} 个文件，可直接在资源管理器里粘贴", $"Received {content.Files?.Count ?? 0} file(s). Paste them in File Explorer."));
                }
            }));
        }
        catch
        {
            // 窗口已关闭
        }
    }

    private void OnPeersChanged()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        try
        {
            BeginInvoke(new Action(() =>
            {
                RebuildPeers();
                UpdateUi();
            }));
        }
        catch
        {
            // 窗口已关闭
        }
    }

    private void OnEngineStateChanged()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        try
        {
            BeginInvoke(new Action(UpdateUi));
        }
        catch
        {
            // 窗口已关闭
        }
    }

    private void RebuildPeers()
    {
        if (_peerList == null || _peerList.IsDisposed)
            return;

        _peerList.SuspendLayout();

        var oldControls = _peerList.Controls.Cast<Control>().ToArray();
        _peerList.Controls.Clear();

        foreach (Control control in oldControls)
            control.Dispose();

        var states = _host?.Wanted ?? (_preview && _hostMode ? PreviewStates() : Array.Empty<WantedState>());

        if (states.Count == 0)
        {
            _peerList.Controls.Add(new Label
            {
                Text = Loc.T("还没有设备。填对方 IP 点「连接」，或点「扫描」自动发现。连过一次后会留在列表里自动重连。", "No devices yet. Enter the other PC's IP and click \"Connect\", or click \"Scan\". A device you connect to once stays in the list and reconnects automatically."),
                AutoSize = true,
                MaximumSize = new Size(Px(640), 0),
                ForeColor = Muted,
                Margin = new Padding(Px(8), Px(10), 0, 0),
            });
        }
        else
        {
            foreach (var state in states)
                _peerList.Controls.Add(BuildPeerRow(state));
        }

        _peerList.ResumeLayout();
    }

    /// <summary>动态创建的控件不会跟着 AutoScale 缩放，尺寸要按当前 DPI 换算。</summary>
    private int Px(int value) => LogicalToDeviceUnits(value);

    /// <summary>截图预览用：按配置里的设备造几行假状态，看排版。</summary>
    private IReadOnlyList<WantedState> PreviewStates()
    {
        var prefs = _config.Peers.Take(3).ToList();

        if (prefs.Count == 0)
        {
            prefs = new List<PeerPref>
            {
                new() { Address = "192.168.31.190", Name = "DESKTOP-OFFICE", Side = 0 },
                new() { Address = "192.168.31.57", Name = Loc.T("小明的笔记本", "Alex's laptop"), Side = 1 },
                new() { Address = "192.168.31.88", Name = Loc.T("客厅主机", "Living room PC"), Side = 3 },
            };
        }

        var list = new List<WantedState>();

        for (int i = 0; i < prefs.Count; i++)
        {
            var pref = prefs[i];
            var target = new PeerTarget(pref.Address, pref.Port, (Side)pref.Side, pref.MachineId,
                string.IsNullOrEmpty(pref.Name) ? "对方电脑" : pref.Name, pref.Transport);
            string displayName = string.IsNullOrEmpty(pref.Name) ? "WORKSTATION" : pref.Name;

            PeerLink? peer = i == 0
                ? new PeerLink
                {
                    Id = pref.MachineId,
                    Address = pref.Address,
                    Desktop = new VirtualRect(0, 0, 2560, 1440),
                    Name = displayName,
                    Side = (Side)pref.Side,
                    Alive = true,
                }
                : null;

            list.Add(new WantedState(target, Paused: i == 2, NeedsPairing: i == 3, peer));
        }

        return list;
    }

    private Panel BuildPeerRow(WantedState state)
    {
        var peer = state.Peer;
        bool connected = peer != null;
        var target = state.Target;

        string address = connected ? peer!.Address : target.Address;
        int port = connected ? target.Port : target.Port;
        Side side = connected ? peer!.Side : target.Side;
        string machineId = connected ? peer!.Id : (target.MachineId ?? string.Empty);
        Transport transport = connected ? peer!.Transport : target.Transport;
        bool bluetooth = transport == Transport.Bluetooth;

        // 蓝牙地址去掉冒号才塞得进 100px 的格子；连接时会自动补回来
        string shownAddress = bluetooth ? address.Replace(":", string.Empty) : address;
        string name = connected
            ? peer!.Name
            : target.Name == "对方电脑" || string.IsNullOrEmpty(target.Name) ? target.Address : target.Name;

        var row = new Panel
        {
            Width = Px(650),
            Height = Px(42),
            BackColor = Color.FromArgb(250, 251, 252),
            Margin = new Padding(Px(2), Px(3), Px(2), 0),
        };

        row.Paint += (_, e) =>
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawRectangle(pen, 0, 0, row.Width - 1, row.Height - 1);
        };

        // 英文文案更长，列宽单独排一套；中文布局保持原样
        bool english = Loc.IsEnglish;
        int nameX = english ? 8 : 10;
        int nameW = english ? 92 : 130;
        int addressX = english ? 102 : 144;
        int addressW = english ? 96 : 100;
        int sideX = english ? 200 : 248;
        int sideW = english ? 72 : 80;
        int takeX = english ? 274 : 334;
        int takeW = english ? 80 : 54;
        int toggleX = english ? 356 : 392;
        int toggleW = english ? 86 : 54;
        int removeX = english ? 444 : 450;
        int removeW = english ? 72 : 46;
        int statusX = english ? 520 : 502;
        int statusW = english ? 124 : 140;

        row.Controls.Add(new Label
        {
            Text = name,
            Location = new Point(Px(nameX), Px(12)),
            Size = new Size(Px(nameW), Px(20)),
            AutoEllipsis = true,
            ForeColor = Ink,
        });

        row.Controls.Add(new Label
        {
            Text = shownAddress,
            Location = new Point(Px(addressX), Px(12)),
            Size = new Size(Px(addressW), Px(20)),
            AutoEllipsis = true,
            ForeColor = bluetooth ? Accent : Muted,
            Font = bluetooth ? new Font("Consolas", 9F) : Font,
        });

        var sideBox = new ComboBox
        {
            Location = new Point(Px(sideX), Px(9)),
            Size = new Size(Px(sideW), Px(24)),
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
        };
        sideBox.Items.AddRange(new object[] { Loc.T("右侧", "Right"), Loc.T("左侧", "Left"), Loc.T("上方", "Top"), Loc.T("下方", "Bottom") });
        sideBox.SelectedIndex = (int)side;
        sideBox.SelectedIndexChanged += (_, _) =>
        {
            if (_host == null)
                return;

            var newSide = (Side)sideBox.SelectedIndex;

            if (connected)
                _host.SetSide(peer!, newSide);
            else
                _host.UpdateSide(address, newSide);

            SavePeerPref(address, port, newSide, machineId, name, transport);
            AppendLog(Loc.T($"{name} 放在{sideBox.Text}", $"{name} placed on the {sideBox.Text.ToLowerInvariant()} side"));
        };
        row.Controls.Add(sideBox);

        var takeButton = FlatButton(Loc.T("接管", "Take over"), Px(takeX), Px(7), Px(takeW), Px(28), true);
        takeButton.Enabled = connected;
        takeButton.Click += (_, _) =>
        {
            if (peer != null)
                _host?.SendTo(peer);
            UpdateUi();
        };
        row.Controls.Add(takeButton);

        var toggleButton = FlatButton(connected ? Loc.T("断开", "Disconnect") : Loc.T("连接", "Connect"), Px(toggleX), Px(7), Px(toggleW), Px(28), false);
        toggleButton.Click += (_, _) =>
        {
            if (_host == null)
                return;

            if (connected)
            {
                // 手动断开就不再自动重连，直到再点「连接」
                _host.Pause(address);
                _host.Disconnect(peer!);
            }
            else
            {
                // 先切到这台设备用的连接方式，再填地址：端口和频道的数值范围不同
                _transportBox.SelectedIndex = bluetooth ? 1 : 0;
                _hostIpBox.Text = address;
                _hostPort.Value = bluetooth
                    ? Math.Clamp(port, 0, Bluetooth.LastChannel)
                    : Math.Clamp(port, 1024, 65535);
                OnConnectClicked(null, EventArgs.Empty);
            }

            RebuildPeers();
            UpdateUi();
        };
        row.Controls.Add(toggleButton);

        var removeButton = FlatButton(Loc.T("移除", "Remove"), Px(removeX), Px(7), Px(removeW), Px(28), false);
        removeButton.Click += (_, _) =>
        {
            _host?.Unwant(address);
            RemovePeerPref(address);
            AppendLog(Loc.T($"已移除 {name}，不再自动重连", $"Removed {name}; it will no longer reconnect automatically."));
            RebuildPeers();
            UpdateUi();
        };
        row.Controls.Add(removeButton);

        string status;
        Color statusColor;

        if (connected)
        {
            status = bluetooth ? Loc.T("已连接（蓝牙）", "Connected (Bluetooth)") : Loc.T("已连接", "Connected");
            statusColor = Success;
        }
        else if (state.NeedsPairing)
        {
            status = Loc.T("需要配对", "Pairing required");
            statusColor = Danger;
        }
        else if (state.Paused)
        {
            status = Loc.T("已断开", "Disconnected");
            statusColor = Muted;
        }
        else
        {
            status = Loc.T("自动重连中…", "Reconnecting…");
            statusColor = Color.FromArgb(180, 83, 9);
        }

        row.Controls.Add(new Label
        {
            Text = status,
            Location = new Point(Px(statusX), Px(12)),
            Size = new Size(Px(statusW), Px(20)),
            AutoEllipsis = true,
            ForeColor = statusColor,
        });

        return row;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        _connectButton.Enabled = !busy;
        _scanButton.Enabled = !busy && CurrentTransport == Transport.Tcp;
        UpdateUi();
    }

    private void StopClient()
    {
        var client = _client;
        _client = null;

        if (client == null)
            return;

        client.StateChanged -= OnEngineStateChanged;
        client.Log -= AppendLog;
        client.ClipboardReceived -= OnClipboardReceived;
        client.Dispose();
    }

    private void StopHost()
    {
        var host = _host;
        _host = null;

        if (host == null)
            return;

        host.StateChanged -= OnEngineStateChanged;
        host.PeersChanged -= OnPeersChanged;
        host.Log -= AppendLog;
        host.ClipboardReceived -= OnClipboardReceived;
        host.TargetResolved -= OnTargetResolved;
        host.Dispose();
    }

    private void UpdateUi()
    {
        if (!IsHandleCreated || IsDisposed)
            return;

        IReadOnlyList<PeerLink> peers = _host?.Peers ?? Array.Empty<PeerLink>();
        var wanted = _host?.Wanted ?? Array.Empty<WantedState>();
        bool listening = _client is { IsListening: true };
        bool remote = _host?.IsRemote == true;
        var active = _host?.Active;

        _clientModeButton.BackColor = _hostMode ? Color.White : Accent;
        _clientModeButton.ForeColor = _hostMode ? Muted : Color.White;
        _clientModeButton.FlatAppearance.BorderColor = _hostMode ? Line : Accent;
        _hostModeButton.BackColor = _hostMode ? Accent : Color.White;
        _hostModeButton.ForeColor = _hostMode ? Color.White : Muted;
        _hostModeButton.FlatAppearance.BorderColor = _hostMode ? Accent : Line;

        _clientPanel.Visible = !_hostMode;
        _hostPanel.Visible = _hostMode;

        _listenButton.Text = listening ? Loc.T("停止监听", "Stop listening") : Loc.T("开始监听", "Start listening");
        _clientPort.Enabled = !listening;
        _localIpBox.Enabled = !listening;

        if (_client == null)
        {
            _btLabel.Text = string.Empty;
        }
        else if (_client.BluetoothAddress is string bluetoothAddress)
        {
            _btLabel.Text = Loc.T($"蓝牙 {bluetoothAddress} · 频道 {_client.BluetoothChannel}（点这里复制地址）", $"Bluetooth {bluetoothAddress} · channel {_client.BluetoothChannel} (click to copy)");
            _btLabel.ForeColor = Ink;
        }
        else
        {
            _btLabel.Text = Loc.T("蓝牙不可用：", "Bluetooth unavailable: ") + _client.BluetoothError + Loc.T(" · 打开蓝牙后点这行重试", " · turn on Bluetooth, then click here to retry");
            _btLabel.ForeColor = Muted;
        }

        if (_client != null)
        {
            var sessions = _client.Sessions;
            _hostsLabel.Text = sessions.Count == 0
                ? Loc.T("已连接：无", "Connected: none")
                : Loc.T("已连接：", "Connected: ") + string.Join(Loc.T("、", ", "), sessions.Select(s => $"{s.PeerName}({s.Address})"));

            // 有新主控端接入时把窗口收进托盘，否则远端键盘会打进本窗口的输入框
            if (sessions.Count > _lastSessionCount && ContainsFocus && Visible)
            {
                Hide();
                AppendLog(Loc.T("已有主控端接入，窗口收进托盘（避免抢占键盘焦点）", "A host connected; hiding the window to the tray so it does not steal keyboard focus"));
            }

            _lastSessionCount = sessions.Count;
        }
        else
        {
            _hostsLabel.Text = Loc.T("已连接：无", "Connected: none");
            _lastSessionCount = 0;
        }

        bool canToggle = peers.Count > 0 && !_busy;
        _toggleButton.Enabled = canToggle;
        _toggleButton.Text = remote ? Loc.T("收回控制权", "Return control") : Loc.T("切换控制权", "Switch control");

        if (!canToggle)
        {
            _toggleButton.BackColor = Color.FromArgb(233, 236, 241);
            _toggleButton.ForeColor = Color.FromArgb(156, 163, 175);
            _toggleButton.FlatAppearance.BorderColor = Color.FromArgb(226, 232, 240);
        }
        else
        {
            _toggleButton.BackColor = remote ? Danger : Accent;
            _toggleButton.ForeColor = Color.White;
            _toggleButton.FlatAppearance.BorderColor = remote ? Danger : Accent;
            _toggleButton.FlatAppearance.MouseOverBackColor = remote
                ? Color.FromArgb(185, 28, 28)
                : AccentDark;
        }

        if (remote && active != null)
        {
            _statusLabel.Text = Loc.T($"● 正在控制「{active.Name}」", $"● Controlling \"{active.Name}\"");
            _statusLabel.ForeColor = Accent;
            _detailLabel.Text = Loc.T($"目标 {active.Desktop} · 鼠标滑回本机边缘即可收回", $"Target {active.Desktop} · push back past the edge to return");
        }
        else if (peers.Count > 0)
        {
            _statusLabel.Text = Loc.T($"● 已连接 {peers.Count} 台", $"● {peers.Count} connected");
            _statusLabel.ForeColor = Success;
            _detailLabel.Text = Loc.T("鼠标从本机屏幕边缘继续往外推即可切换", "Push the mouse past this screen's edge to switch");
        }
        else if (wanted.Count > 0)
        {
            _statusLabel.Text = Loc.T("● 自动重连中", "● Reconnecting");
            _statusLabel.ForeColor = Color.FromArgb(180, 83, 9);
            _detailLabel.Text = wanted.Any(w => w.NeedsPairing)
                ? Loc.T("有设备需要重新配对：点设备行的「连接」", "A device needs pairing again: click Connect on its row")
                : Loc.T("对方上线后自动恢复，不用重新输 IP", "Reconnects automatically when the other PC is back");
        }
        else if (listening)
        {
            _statusLabel.Text = Loc.T("● 等待连接", "● Waiting for connection");
            _statusLabel.ForeColor = Success;
            _detailLabel.Text = Loc.T($"{CurrentLocalIp()}:{(int)_clientPort.Value} · 配对码 {_pinLabel.Text}", $"{CurrentLocalIp()}:{(int)_clientPort.Value} · code {_pinLabel.Text}");
        }
        else
        {
            _statusLabel.Text = Loc.T("● 未连接", "● Not connected");
            _statusLabel.ForeColor = Muted;
            _detailLabel.Text = _hostMode ? Loc.T("填 IP 连接设备", "Enter an IP to connect") : Loc.T("点「开始监听」等待主控端", "Click \"Start listening\" to wait for the host");
        }
    }

    private Side SideOf(string address, Transport transport)
    {
        var pref = _config.Peers.FirstOrDefault(p =>
            p.Transport == transport &&
            string.Equals(p.Address, address, StringComparison.OrdinalIgnoreCase));

        return pref == null ? Side.Right : (Side)pref.Side;
    }

    private void SavePeerPref(string address, int port, Side side, string machineId, string name,
        Transport transport = Transport.Tcp)
    {
        lock (_config)
        {
            // 同一台机器换了 IP 时，按机器标识找到旧记录改成新地址，不留两条
            PeerPref? pref = !string.IsNullOrEmpty(machineId)
                ? _config.Peers.FirstOrDefault(p => !string.IsNullOrEmpty(p.MachineId) && p.MachineId == machineId)
                  ?? _config.Peers.FirstOrDefault(p => SamePeer(p, address, transport))
                : _config.Peers.FirstOrDefault(p => SamePeer(p, address, transport));

            if (pref == null)
            {
                pref = new PeerPref { Address = address };
                _config.Peers.Add(pref);
            }

            pref.Address = address;
            pref.Port = port;
            pref.Side = (int)side;
            pref.Transport = transport;

            if (!string.IsNullOrEmpty(machineId))
                pref.MachineId = machineId;

            if (!string.IsNullOrEmpty(name))
                pref.Name = name;

            ConfigStore.Save(_config);
        }
    }

    private static bool SamePeer(PeerPref pref, string address, Transport transport)
        => pref.Transport == transport && string.Equals(pref.Address, address, StringComparison.OrdinalIgnoreCase);

    private void RemovePeerPref(string address)
    {
        lock (_config)
        {
            _config.Peers.RemoveAll(p => string.Equals(p.Address, address, StringComparison.OrdinalIgnoreCase));
            ConfigStore.Save(_config);
        }
    }

    private void OnTargetResolved(string oldAddress, PeerTarget target)
    {
        lock (_config)
        {
            var pref = _config.Peers.FirstOrDefault(p =>
                (!string.IsNullOrEmpty(p.MachineId) && !string.IsNullOrEmpty(target.MachineId) && p.MachineId == target.MachineId)
                || p.Address == oldAddress);

            if (pref == null)
                return;

            pref.Address = target.Address;
            pref.Port = target.Port;
            ConfigStore.Save(_config);
        }
    }

    private byte[]? LookupSecret(Guid machineId)
    {
        string key = machineId.ToString("N");

        lock (_config)
        {
            var paired = _config.Paired.FirstOrDefault(p => p.MachineId == key);
            if (paired == null)
                return null;

            try
            {
                return Convert.FromBase64String(paired.Secret);
            }
            catch
            {
                return null;
            }
        }
    }

    private void SavePairing(Guid machineId, string name, byte[] secret)
    {
        string key = machineId.ToString("N");

        lock (_config)
        {
            _config.Paired.RemoveAll(p => p.MachineId == key);
            _config.Paired.Add(new PairedPeer
            {
                MachineId = key,
                Name = name,
                Secret = Convert.ToBase64String(secret),
            });
            ConfigStore.Save(_config);
        }

        AppendLog(Loc.T($"已记住「{name}」，下次连接不用再输配对码", $"Saved \"{name}\". The pairing code is not needed next time."));
    }

    public void AppendLog(string message)
    {
        if (IsDisposed)
            return;

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action<string>(AppendLog), message);
            }
            catch
            {
                // 窗口已销毁
            }

            return;
        }

        try
        {
            if (_logBox.Lines.Length > 500)
                _logBox.Clear();

            _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// 按「连接方式」重建「本机地址」：局域网列 IP，蓝牙只列 MAC（没开起来就给个占位）。
    /// 两条链路其实一直在监听，这里只决定给主控端看哪个地址。
    /// </summary>
    private void RefreshLocalIps()
    {
        bool bluetoothMode = _clientTransportBox?.SelectedIndex == 1;
        string? previous = (_localIpBox.SelectedItem as LocalAddress)?.Address;
        string? bluetooth = _client?.BluetoothAddress;

        var list = new List<LocalAddress>();

        if (bluetoothMode)
        {
            list.Add(bluetooth != null
                ? new LocalAddress(bluetooth, "蓝牙", "蓝牙", false)
                : new LocalAddress(BluetoothPlaceholder, "蓝牙", "蓝牙", false));
        }
        else
        {
            list.AddRange(NetworkInfo.GetLocalAddresses());
        }

        _syncingLocalIp = true;

        try
        {
            _localIpBox.BeginUpdate();
            _localIpBox.Items.Clear();

            foreach (var address in list)
                _localIpBox.Items.Add(address);

            int index = previous == null ? -1 : list.FindIndex(a => a.Address == previous);
            _localIpBox.SelectedIndex = list.Count > 0 ? Math.Clamp(index < 0 ? 0 : index, 0, list.Count - 1) : -1;
        }
        finally
        {
            _localIpBox.EndUpdate();
            _syncingLocalIp = false;
        }

        _localIpLabel.Text = Loc.T("本机 ", "This PC ") + NetworkInfo.Primary;
        UpdateAddressHint();
    }

    /// <summary>「本机地址」下面那行提示跟着连接方式变：局域网填 IP，蓝牙填 MAC。</summary>
    private void UpdateAddressHint()
    {
        if (_addressHint == null)
            return;

        bool bluetoothMode = _clientTransportBox?.SelectedIndex == 1;
        string? bluetooth = _client?.BluetoothAddress;

        _addressHint.Text = !bluetoothMode
            ? Loc.T("主控端填上面的 IP（或点「扫描」自动发现），首次连接输入配对码，之后自动识别。", "Enter the IP above on the host (or click Scan). A pairing code is needed only on the first connection.")
            : bluetooth == null
                ? Loc.T("蓝牙还没开启：点下面「蓝牙」那一行重试（打开蓝牙开关后再点）。", "Bluetooth is not enabled yet: click the \"Bluetooth\" line below to retry after turning Bluetooth on.")
                : Loc.T($"主控端把连接方式切到「蓝牙」，填上面的 MAC（频道 {_client?.BluetoothChannel ?? Bluetooth.FirstChannel}，或 0 自动），首次连接输入配对码。", $"Host: choose \"Bluetooth\" and enter the MAC above (channel {_client?.BluetoothChannel ?? Bluetooth.FirstChannel}, or 0 = auto). Code needed only once.");
    }

    private string CurrentLocalIp()
        => (_localIpBox.SelectedItem as LocalAddress)?.Address ?? NetworkInfo.Primary;

    private void CopyText(string text, string what)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                AppendLog(Loc.T($"已复制{what}：{text}", $"Copied {what}: {text}"));
                return;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }

        MessageBox.Show(this, Loc.T("复制失败，剪贴板可能被其他程序占用，稍后再试。", "Copy failed; the clipboard may be in use by another program. Try again later."), "LinkMouse",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
