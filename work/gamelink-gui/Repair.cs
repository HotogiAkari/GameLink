using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;

namespace GameLink
{
    internal static class Repair
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int processId);

        private sealed class ConsoleProgress : IProgress<DownloadUpdate>
        {
            private readonly Action<string> log;
            private string previous;
            internal ConsoleProgress(Action<string> log) { this.log = log; }
            public void Report(DownloadUpdate update)
            {
                int percent = update.Total > 0 ? (int)(100 * update.Bytes / update.Total) : 0;
                string line = update.Stage + (update.Total > 0 ? " · " + (percent / 10 * 10) + "%" : "");
                if (line != previous) { previous = line; log(line); }
            }
        }

        internal static async Task<string> OpenConsole(Store store)
        {
            string log = Path.Combine(store.Runtime, "repair-" + Guid.NewGuid().ToString("N") + ".log");
            try
            {
                var launch = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/d /v:off /c \"\"%GAMELINK_REPAIR_EXE%\" --repair-components\"") {
                    UseShellExecute = false, CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Normal
                };
                launch.EnvironmentVariables["GAMELINK_REPAIR_EXE"] = System.Windows.Forms.Application.ExecutablePath;
                launch.EnvironmentVariables["GAMELINK_REPAIR_LOG"] = log;
                using (var process = Process.Start(launch))
                {
                    await Task.Run(() => process.WaitForExit());
                    string details = File.Exists(log) ? File.ReadAllText(log, Store.Utf8) : "修复进程未留下日志，窗口可能已提前关闭。";
                    return "退出码 " + process.ExitCode + "\n" + details;
                }
            }
            finally { if (File.Exists(log)) File.Delete(log); }
        }

        internal static int Worker(string root, string components, string runtime)
        {
            AttachConsole(-1);
            string log = Environment.GetEnvironmentVariable("GAMELINK_REPAIR_LOG");
            if (String.IsNullOrEmpty(log) || !String.Equals(Path.GetDirectoryName(Path.GetFullPath(log)), runtime, StringComparison.OrdinalIgnoreCase) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(log), @"^repair-[0-9a-f]{32}\.log$")) return 2;
            using (var file = new StreamWriter(new FileStream(log, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Store.Utf8) { AutoFlush = true })
            {
                try
                {
                    Console.OutputEncoding = Encoding.UTF8;
                    Console.Title = "GameLink 管理员环境修复";
                }
                catch (IOException) { }
                void Write(string line) { file.WriteLine(line); Console.WriteLine(line); }
                using (var identity = WindowsIdentity.GetCurrent())
                    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) { Write("当前窗口没有管理员权限，请重新启动 GameLink 并同意权限提示。"); return 1; }

                var store = new Store(root, components, runtime);
                var progress = new ConsoleProgress(Write);
                bool failed = false;
                void Step(string name, Action action)
                {
                    Write("正在配置 " + name);
                    try { action(); Write("[完成] " + name); }
                    catch (Exception error) { failed = true; Write("[失败] " + name + " · " + error.GetBaseException().Message); }
                }
                Step("WebView2 组件及渲染权限", () => OfflineRuntime.Repair(components, progress).GetAwaiter().GetResult());
                Step("EasyTier 程序和驱动文件", () => new Engine(store).Repair(progress).GetAwaiter().GetResult());
                Step("Windows 筛选平台服务", () => EnsureService("BFE"));
                Step("Windows Defender 防火墙服务", () => EnsureService("MpsSvc"));
                Write(failed ? "环境配置有失败项，GameLink 将继续进行完整诊断。" : "环境配置完成，GameLink 将继续进行完整诊断。");
                return failed ? 1 : 0;
            }
        }

        private static void EnsureService(string name)
        {
            using (var service = new ServiceController(name))
            {
                if (service.Status == ServiceControllerStatus.Running) return;
                if (service.Status == ServiceControllerStatus.Stopped) service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12));
            }
        }
    }
}
