using System.Drawing;

namespace LinkMouse.App;

public sealed class TrayContext : ApplicationContext
{
    private readonly MainForm _form;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _clipboardItem;
    private bool _exiting;

    public TrayContext(MainForm form, bool startHidden = false)
    {
        _form = form;

        var menu = new ContextMenuStrip();
        menu.Font = new Font("Microsoft YaHei UI", 9F);

        var openItem = new ToolStripMenuItem("打开窗口");
        openItem.Click += (_, _) => ShowForm();
        menu.Items.Add(openItem);

        _toggleItem = new ToolStripMenuItem("切换控制权");
        _toggleItem.Click += (_, _) =>
        {
            ShowForm();
            _form.ToggleRemote();
        };
        menu.Items.Add(_toggleItem);

        // 不依赖 IsRemote、也不弹窗抢焦点：状态万一不一致导致键盘卡死时，这是可靠的逃生口。
        var forceLocalItem = new ToolStripMenuItem("强制收回控制权（键盘卡死时用）");
        forceLocalItem.Click += (_, _) => _form.ForceReturnLocal();
        menu.Items.Add(forceLocalItem);

        _clipboardItem = new ToolStripMenuItem("同步剪贴板") { CheckOnClick = true };
        _clipboardItem.Click += (_, _) => _form.SetClipboardSync(_clipboardItem.Checked);
        menu.Items.Add(_clipboardItem);

        menu.Items.Add(new ToolStripSeparator());

        var clearItem = new ToolStripMenuItem("清除配对记录");
        clearItem.Click += (_, _) =>
        {
            if (MessageBox.Show("清除后，下次连接需要重新输入配对码。继续？", "LinkMouse",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                _form.ClearPairings();
            }
        };
        menu.Items.Add(clearItem);

        var uninstallItem = new ToolStripMenuItem("卸载 LinkMouse…");
        uninstallItem.Click += (_, _) =>
        {
            ShowForm();
            _form.Uninstall();
        };
        menu.Items.Add(uninstallItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Exit();
        menu.Items.Add(exitItem);

        menu.Opening += (_, _) =>
        {
            _toggleItem.Enabled = _form.CanToggle;
            _clipboardItem.Checked = _form.IsClipboardSyncEnabled;
        };

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Create(),
            Text = "LinkMouse 跨屏键鼠",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowForm();

        _form.FormClosed += (_, _) =>
        {
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        };

        _form.Show();

        if (startHidden)
            _form.Hide();
    }

    private void ShowForm()
    {
        if (_form.WindowState == FormWindowState.Minimized)
            _form.WindowState = FormWindowState.Normal;

        _form.Show();
        _form.Activate();
        _form.BringToFront();
    }

    private void Exit()
    {
        if (_exiting)
            return;

        _exiting = true;
        _form.RequestExit();
    }
}
