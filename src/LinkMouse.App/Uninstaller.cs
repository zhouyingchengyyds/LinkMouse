using System.Diagnostics;
using System.Text;
using LinkMouse.Core;

namespace LinkMouse.App;

/// <summary>
/// 卸载：清理自启项、配置、临时文件，再用一个批处理删掉正在运行的 exe。
/// 脚本内容保持纯 ASCII，目标目录通过环境变量传入，避免中文路径被编码搞坏。
/// </summary>
public static class Uninstaller
{
    public static void CleanArtifacts()
    {
        try
        {
            StartupHelper.Set(false);
        }
        catch
        {
            // ignore
        }

        DeleteDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LinkMouse"));

        DeleteDirectory(Path.Combine(Path.GetTempPath(), "LinkMouse"));
    }

    public static bool ScheduleFileRemoval(string exePath, out string error)
    {
        error = string.Empty;

        try
        {
            string directory = Path.GetDirectoryName(exePath) ?? string.Empty;
            string fileName = Path.GetFileName(exePath);
            string scriptPath = Path.Combine(Path.GetTempPath(), "linkmouse-uninstall.cmd");

            var script = new StringBuilder();
            script.AppendLine("@echo off");
            script.AppendLine("ping 127.0.0.1 -n 3 >nul");
            script.AppendLine($"del /f /q \"%LM_DIR%\\{fileName}\" >nul 2>nul");
            script.AppendLine("rd \"%LM_DIR%\" 2>nul");
            script.AppendLine("del /f /q \"%~f0\" >nul 2>nul");

            File.WriteAllText(scriptPath, script.ToString(), Encoding.ASCII);

            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/d /s /c \"\"" + scriptPath + "\"\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            // 目录里有中文，走环境变量比写进脚本更安全
            startInfo.Environment["LM_DIR"] = directory;

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>用假文件验证自删除脚本能跑通（不碰真实程序和配置）。</summary>
    public static int RunSelfTest()
    {
        var lines = new List<string>();
        int failures = 0;

        string directory = Path.Combine(Path.GetTempPath(), "lm-uninstall-test");
        string dummy = Path.Combine(directory, "LinkMouse.exe");
        string script = Path.Combine(Path.GetTempPath(), "linkmouse-uninstall.cmd");

        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);

            Directory.CreateDirectory(directory);
            File.WriteAllText(dummy, "dummy");

            if (!ScheduleFileRemoval(dummy, out string error))
            {
                lines.Add(Loc.T("[FAIL] 启动清理脚本：", "[FAIL] Start cleanup script: ") + error);
                failures++;
            }
            else
            {
                Thread.Sleep(3500);

                bool fileGone = !File.Exists(dummy);
                bool dirGone = !Directory.Exists(directory);
                bool scriptGone = !File.Exists(script);

                lines.Add(Loc.T($"[{(fileGone ? "PASS" : "FAIL")}] 删除 exe", $"[{(fileGone ? "PASS" : "FAIL")}] Delete exe"));
                lines.Add(Loc.T($"[{(dirGone ? "PASS" : "FAIL")}] 删除空目录", $"[{(dirGone ? "PASS" : "FAIL")}] Delete empty folder"));
                lines.Add(Loc.T($"[{(scriptGone ? "PASS" : "FAIL")}] 脚本自删除", $"[{(scriptGone ? "PASS" : "FAIL")}] Script self-delete"));

                if (!fileGone || !dirGone || !scriptGone)
                    failures++;
            }
        }
        catch (Exception ex)
        {
            lines.Add(Loc.T("[FAIL] 异常：", "[FAIL] Exception: ") + ex.Message);
            failures++;
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
            catch
            {
                // ignore
            }
        }

        string report = string.Join(Environment.NewLine, lines) + Environment.NewLine +
                        (failures == 0 ? Loc.T("结果：卸载脚本可用", "Result: uninstall script works") : Loc.T($"结果：{failures} 项失败", $"Result: {failures} failed"));

        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "uninstall-test.log"), report);
        }
        catch
        {
            // ignore
        }

        try
        {
            Console.WriteLine(report);
        }
        catch
        {
            // 没有控制台
        }

        return failures == 0 ? 0 : 1;
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            // 文件被占用就算了
        }
    }
}
