using System.Diagnostics;
using LinkMouse.Core;
using LinkMouse.Win32;

namespace LinkMouse.App;

internal static class Program
{
    private const string MutexName = @"Global\LinkMouse.SingleInstance.v1";

    [STAThread]
    private static void Main(string[] args)
    {
        Loc.ApplySavedPreference(ConfigStore.LoadLanguagePreference());
        Loc.ApplyArgs(args);

        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = SelfTest.Run();
            return;
        }

        if (args.Any(a => a.Equals("--uninstall-test", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Uninstaller.RunSelfTest();
            return;
        }

        if (args.Length >= 1 && args[0].Equals("--shot", StringComparison.OrdinalIgnoreCase))
        {
            Environment.ExitCode = UiShot.Run(args.Length > 1 ? args[1] : "ui.png");
            return;
        }

        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(Loc.T("LinkMouse 已经在运行了，请看任务栏托盘图标。", "LinkMouse is already running. Look for its icon in the taskbar tray."), "LinkMouse",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Application.ThreadException += (_, e) => ShowError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShowError(e.ExceptionObject as Exception);

        bool startHidden = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var form = new MainForm();
        Application.Run(new TrayContext(form, startHidden));

        if (form.RestartRequested)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch
            {
                // ignore
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath ?? Application.ExecutablePath,
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory,
                });
            }
            catch
            {
                // ignore
            }
        }
    }

    private static void ShowError(Exception? ex)
    {
        try
        {
            MessageBox.Show(ex?.ToString() ?? Loc.T("未知错误", "Unknown error"), Loc.T("LinkMouse 出错", "LinkMouse Error"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch
        {
            // 已经没救了
        }
    }
}
