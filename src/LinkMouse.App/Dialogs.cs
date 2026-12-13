using System.Drawing;

namespace LinkMouse.App;

public sealed class PinDialog : Form
{
    private readonly TextBox _box;

    public string Pin => _box.Text.Trim();

    public PinDialog(string peerName)
    {
        Text = "输入配对码";
        ClientSize = new Size(380, 190);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Controls.Add(new Label
        {
            Text = $"「{peerName}」请求配对",
            Location = new Point(24, 18),
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
            ForeColor = Color.FromArgb(17, 24, 39),
        });

        Controls.Add(new Label
        {
            Text = "请在对方电脑上查看 6 位配对码：",
            Location = new Point(24, 50),
            AutoSize = true,
            ForeColor = Color.FromArgb(107, 114, 128),
        });

        _box = new TextBox
        {
            Location = new Point(24, 78),
            Size = new Size(332, 40),
            Font = new Font("Consolas", 20F, FontStyle.Bold),
            MaxLength = 6,
            TextAlign = HorizontalAlignment.Center,
            BorderStyle = BorderStyle.FixedSingle,
        };
        _box.KeyPress += (_, e) =>
        {
            if (!char.IsDigit(e.KeyChar) && !char.IsControl(e.KeyChar))
                e.Handled = true;
        };
        Controls.Add(_box);

        var ok = new Button
        {
            Text = "确定",
            DialogResult = DialogResult.OK,
            Location = new Point(166, 140),
            Size = new Size(90, 32),
        };

        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(266, 140),
            Size = new Size(90, 32),
        };

        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        FormClosing += (_, e) =>
        {
            if (DialogResult == DialogResult.OK && Pin.Length != 6)
            {
                e.Cancel = true;
                MessageBox.Show(this, "配对码是 6 位数字。", "LinkMouse",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                _box.Focus();
            }
        };
    }
}

public sealed class DevicePickerForm : Form
{
    public DiscoveredPeer? Selected { get; private set; }

    public DevicePickerForm(IReadOnlyList<DiscoveredPeer> devices)
    {
        Text = "发现这些设备";
        ClientSize = new Size(430, 320);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        Controls.Add(new Label
        {
            Text = "选择要连接的电脑：",
            Location = new Point(20, 18),
            AutoSize = true,
            ForeColor = Color.FromArgb(17, 24, 39),
        });

        var list = new ListBox
        {
            Location = new Point(20, 46),
            Size = new Size(390, 200),
            IntegralHeight = false,
            BorderStyle = BorderStyle.FixedSingle,
        };

        foreach (var device in devices)
            list.Items.Add($"{device.Name}    {device.Address}:{device.Port}");

        if (list.Items.Count > 0)
            list.SelectedIndex = 0;

        Controls.Add(list);

        var ok = new Button
        {
            Text = "使用这台",
            DialogResult = DialogResult.OK,
            Location = new Point(236, 262),
            Size = new Size(100, 34),
        };

        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Location = new Point(346, 262),
            Size = new Size(64, 34),
        };

        ok.Click += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < devices.Count)
                Selected = devices[list.SelectedIndex];
        };

        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
