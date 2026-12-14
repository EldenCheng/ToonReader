// ToonReader 便携版启动器（.NET Framework 4.8，Windows 自带，用系统 csc.exe 编译，见 tools\build_portable.ps1）。
// 作用只有两件：
//   1) 把数据目录（settings.json / library.db）定在自己所在目录，程序本体收在 app\ 里也不会把数据写进 app\；
//   2) 转交命令行参数并等待子进程，退出码原样返回（自动化测试 / 脚本调用都照常）。
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("ToonReader 条漫阅读器")]
[assembly: AssemblyDescription("ToonReader 条漫阅读器（便携版启动器）")]
[assembly: AssemblyProduct("ToonReader")]
[assembly: AssemblyCompany("EldenCheng")]
[assembly: AssemblyCopyright("Copyright (c) 2026 EldenCheng")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ToonReaderLauncher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string appExe = Path.Combine(baseDir, "app", "ToonReader.exe");

            if (!File.Exists(appExe))
            {
                MessageBox.Show(
                    "找不到 app\\ToonReader.exe。\n\n请把整个文件夹一起拷贝（压缩包要整体解压），不要只拿 ToonReader.exe。",
                    "ToonReader", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            var psi = new ProcessStartInfo(appExe)
            {
                WorkingDirectory = baseDir,
                UseShellExecute = false,
                // 数据放启动器旁边（用户看得见的根目录）
                Arguments = BuildArgs(args)
            };
            psi.EnvironmentVariables["TOONREADER_DATA_DIR"] = baseDir;

            try
            {
                using (Process p = Process.Start(psi))
                {
                    if (p == null)
                    {
                        MessageBox.Show("启动失败：没能创建进程。", "ToonReader",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 1;
                    }
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动失败：" + ex.Message, "ToonReader",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>按 Windows 命令行规则拼参数（.NET Framework 的 ProcessStartInfo 没有 ArgumentList）。</summary>
        private static string BuildArgs(string[] args)
        {
            if (args == null || args.Length == 0) return string.Empty;
            var parts = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
                parts[i] = Quote(args[i] ?? string.Empty);
            return string.Join(" ", parts);
        }

        private static string Quote(string s)
        {
            if (s.Length != 0 && s.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return s;
            var sb = new System.Text.StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in s)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
