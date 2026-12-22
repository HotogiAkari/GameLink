using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace GameLink
{
    internal sealed class Diagnostics
    {
        private readonly Store store;
        private readonly Engine engine;
        private readonly Discovery discovery;

        internal Diagnostics(Store store, Engine engine, Discovery discovery)
        {
            this.store = store;
            this.engine = engine;
            this.discovery = discovery;
        }

        internal string[] CheckNames()
        {
            string[] names = { "管理员权限", "组件目录可写", "WebView2", "EasyTier 主程序和管理客户端", "联机组配置与邀请码",
                "Windows 防火墙规则读取", "当前组网卡与管理接口", "主机公网 TCP 入口", "当前组设备发现", "当前组直连路径", "当前组双向互测",
                "主机游戏端口监听", "临时虚拟网卡、管理接口及防火墙写入" };
            var publicNodes = discovery.Nodes.Where(node => node.enabled).ToArray();
            return names.Concat(publicNodes.Length == 0 ? new[] { "公共节点握手" } : publicNodes.Select(node => "公共节点 " + node.address)).ToArray();
        }

        internal string Run(Room room, bool full, string browser, Exception startup = null,
            Action<string[], string[], int> progress = null, string repairLog = null, Func<string, string> probeState = null, string ingress = null)
        {
            string[] names = CheckNames();
            var publicNodes = discovery.Nodes.Where(node => node.enabled).ToArray();
            var states = Enumerable.Repeat("waiting", names.Length).ToArray();
            var report = new StringBuilder("GameLink 14 诊断报告\n");
            report.AppendLine(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
            if (!String.IsNullOrWhiteSpace(repairLog)) report.AppendLine("管理员命令提示符修复日志：").AppendLine(repairLog).AppendLine();
            int finished = 0;
            void Publish() { progress?.Invoke(names, (string[])states.Clone(), finished * 100 / names.Length); }
            void Result(string name, string state, string detail)
            {
                int index = Array.IndexOf(names, name);
                if (index >= 0) states[index] = state;
                finished++;
                report.AppendLine((state == "ok" ? "[通过] " : state == "fail" ? "[失败] " : "[未检查] ") + name + "｜" + detail);
                Publish();
            }
            void Check(string name, Func<string> action, string help)
            {
                states[Array.IndexOf(names, name)] = "running";
                Publish();
                try { Result(name, "ok", action()); }
                catch (Exception error) { Result(name, "fail", error.GetBaseException().Message + "\n       处理建议：" + help); }
            }
            void Skip(string name, string reason) { Result(name, "waiting", reason); }
            Publish();

            report.AppendLine("Windows " + Environment.OSVersion.Version + " · " + (Environment.Is64BitOperatingSystem ? "64 位" : "32 位") + " · CLR " + Environment.Version);
            Check("管理员权限", () => {
                using (var identity = WindowsIdentity.GetCurrent())
                    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new IOException("当前进程未提升权限。");
                return "已提升";
            }, "关闭程序后重新打开，并同意 Windows 管理员提示。");
            Check("组件目录可写", () => {
                Directory.CreateDirectory(store.Components);
                string test = Path.Combine(store.Components, ".write-test-" + Guid.NewGuid().ToString("N"));
                try { File.WriteAllText(test, "test"); }
                finally { if (File.Exists(test)) File.Delete(test); }
                return new DriveInfo(Path.GetPathRoot(store.Components)).AvailableFreeSpace / (1024L * 1024) + " MiB 可用";
            }, "检查系统盘空间，以及 GameLink 组件目录的写入权限。");
            if (browser != null) Result("WebView2", "ok", browser);
            else if (startup != null) Result("WebView2", "fail", startup.ToString());
            else Skip("WebView2", "界面尚未加载。");
            foreach (string file in new[] { OfflineRuntime.CabinetName, Engine.ArchiveName })
            {
                string local = OfflineRuntime.LocalPackage(file);
                report.AppendLine("[信息] 同目录资源｜" + file + " · " + (local == null ? "未找到，缺件时会尝试官方下载" : "已找到，使用前校验 SHA-256"));
            }
            Check("EasyTier 主程序和管理客户端", engine.VerifyBinaries, "检查组件初始化结果及 Windows 安全中心的拦截记录。");
            Check("联机组配置与邀请码", () => {
                foreach (Room entry in store.Rooms)
                {
                    Store.Validate(entry);
                    var imported = Store.Decode(Store.Invite(entry), "联机组");
                    if (imported.name != entry.name || imported.sharedName != entry.sharedName) throw new IOException("邀请码往返检查失败。");
                }
                return store.Rooms.Count + " 个联机组可读取，邀请码可往返解析";
            }, "检查联机组名称及配置文件格式。");
            Check("Windows 防火墙规则读取", () => engine.Rules(room ?? new Room { name = "gamelink-diagnostics-readonly" }).Length + " 条规则", "检查 Windows 防火墙服务及管理权限。");
            Node active = null;
            if (room != null)
            {
                try
                {
                    active = engine.Live(room);
                    if (active != null) Result("当前组网卡与管理接口", "ok", active.Adapter + " · " + active.IP);
                    else Skip("当前组网卡与管理接口", "当前组未连接。");
                }
                catch (Exception error) { Result("当前组网卡与管理接口", "fail", error.GetBaseException().Message); }
            }
            else Skip("当前组网卡与管理接口", "未选中联机组。");
            if (active != null && room.isHost && !String.IsNullOrEmpty(ingress)) Result("主机公网 TCP 入口", "ok", ingress);
            else Skip("主机公网 TCP 入口", "当前没有有效的外网成功记录。主机可在联机组页面执行公网验证。");
            LinkStatus links = null;
            if (active != null)
            {
                Check("当前组设备发现", () => {
                    links = engine.Links(room);
                    var detail = "组校验码 " + LinkStatus.GroupCode(room) + " · 本机 NAT " + (links.Local?.nat_type ?? "未知") +
                        " · 发现节点 " + links.Infrastructure.Length + " 个 · 组内设备 " + links.Members.Length + " 个";
                    if (links.Infrastructure.Length == 0 && links.Members.Length == 0) throw new IOException(detail);
                    return detail;
                }, "核对双方的组校验码和本机编号，确认能连通同一个发现节点，或指定可达的 EasyTier 对端地址。");
            }
            else Skip("当前组设备发现", "连接当前组后检查。");
            if (links != null && links.Members.Length > 0)
            {
                Check("当前组直连路径", () => {
                    var detail = String.Join("\n       ", links.Members.Select(peer => peer.ipv4 + " · " +
                        (links.HasConflict(peer, active.IP) ? "编号冲突" : LinkStatus.IsDirect(peer) ? "已直连" : "已发现，未直连") +
                        " · NAT " + (peer.nat_type ?? "未知") + " · 路径 " + peer.cost));
                    if (links.Reachable(active.IP).Length != links.Members.Length) throw new IOException(detail);
                    return detail;
                }, "重复编号需断开后修改。如果双方持续不能打洞，尝试让一端换网络，或指定可达的 EasyTier 对端地址。");
            }
            else Skip("当前组直连路径", "发现组内其他设备后检查。");
            var reachable = links?.Reachable(active.IP) ?? Array.Empty<PeerStatus>();
            var probes = reachable.Select(peer => new { peer.ipv4, state = probeState?.Invoke(peer.ipv4) ?? "waiting" }).ToArray();
            if (probes.Any(peer => peer.state == "noReply" || peer.state == "unavailable"))
                Result("当前组双向互测", "fail", String.Join(" · ", probes.Select(peer => peer.ipv4 + " " + ProbeLabel(peer.state))) +
                    "\n       程序将自动重试。核对双方是否保持新版 GameLink 在线，并检查组内探测防火墙规则。");
            else if (probes.Length > 0 && probes.All(peer => peer.state == "ok"))
                Result("当前组双向互测", "ok", String.Join(" · ", probes.Select(peer => peer.ipv4 + " 往返通过")));
            else Skip("当前组双向互测", "直连建立并收到组内探测回复后可验证。");
            if (active != null && room.isHost && room.ports.Count > 0)
            {
                Check("主机游戏端口监听", () => {
                    var rules = engine.Rules(room);
                    var ports = room.ports.Select(entry => new { entry, binding = engine.CheckGameBinding(active.IP, entry.port, entry.protocol),
                        allowed = rules.Contains(Ports.Name(entry)) }).ToArray();
                    string detail = String.Join("\n       ", ports.Select(port => port.entry.protocol + " " + port.entry.port + " · " +
                        port.binding + " · " + (port.allowed ? "已放行" : "未放行")));
                    if (ports.Any(port => !port.allowed || port.binding != "正在监听组内 IPv4")) throw new IOException(detail);
                    return detail;
                }, "先启动游戏主机，核对真实端口和协议，并确认游戏监听本机组内 IPv4 或所有 IPv4 地址。");
            }
            else Skip("主机游戏端口监听", "选中已连接的主机并添加游戏端口后检查。");
            report.AppendLine("[信息] 最近启动阶段｜" + engine.StartupDetail);
            if (!String.IsNullOrWhiteSpace(engine.LastStartupReport)) report.AppendLine("最近 EasyTier 日志：").AppendLine(engine.LastStartupReport.Trim());
            else if (room != null)
            {
                string savedLog = engine.SavedStartupReport(room);
                if (!String.IsNullOrWhiteSpace(savedLog)) report.AppendLine("本组保存的 EasyTier 启动日志：").AppendLine(savedLog);
            }
            if (full) Check("临时虚拟网卡、管理接口及防火墙写入", TestAdapter, "查看下方驱动日志。检查设备管理器的网络适配器和 Windows 安全中心的拦截记录。");
            else Skip("临时虚拟网卡、管理接口及防火墙写入", "可运行完整检查。");
            if (publicNodes.Length == 0) Skip("公共节点握手", "没有启用公共节点。");
            foreach (var node in publicNodes)
            {
                string name = "公共节点 " + node.address;
                if (full) Check(name, () => engine.TestNode(node.address), "确认地址、协议、网络连通性及代理设置。");
                else Skip(name, "可运行完整检查。");
            }
            string text = report.ToString();
            if (!String.IsNullOrWhiteSpace(engine.LastStartupReport) && !text.Contains(engine.LastStartupReport.Trim()))
                text += "\n完整检查 EasyTier 日志：\n" + engine.LastStartupReport.Trim();
            foreach (Room entry in store.Rooms) text = text.Replace(entry.secret, "[已隐藏]");
            return Regex.Replace(text, @"GL[12]-[A-Za-z0-9_-]{25,}", "[邀请码已隐藏]");
        }

        private static string ProbeLabel(string state)
        {
            switch (state)
            {
                case "ok": return "往返通过";
                case "noReply": return "未收到回复";
                case "unavailable": return "本机探测不可用";
                default: return "等待回复";
            }
        }

        private string TestAdapter()
        {
            string key = Store.Hex(Store.RandomBytes(32));
            var occupied = new HashSet<string>(engine.OccupiedSubnets().Concat(store.Rooms.Select(x => x.subnet)));
            string subnet = Enumerable.Range(0, 256).Select(n => "10.254." + n).First(prefix => !occupied.Contains(prefix));
            var sample = new Room { name = "gamelink-diag-" + Guid.NewGuid().ToString("N"), label = "临时诊断", subnet = subnet, secret = key };
            try
            {
                var node = engine.Connect(sample, 1, Array.Empty<string>(), timeoutSeconds: 55, saveRoom: false);
                engine.Open(sample, new[] { 49671 }, new[] { "TCP" });
                if (!engine.Rules(sample).Any()) throw new IOException("临时规则写入后未能读回。");
                return node.Adapter + " · " + node.IP + " · 临时 TCP 规则写入和读取成功";
            }
            finally { engine.Delete(sample, false); }
        }

        internal static void Save(IWin32Window owner, string report)
        {
            using (var picker = new SaveFileDialog { Title = "导出 GameLink 诊断报告", Filter = "文本报告 (*.txt)|*.txt", FileName = "GameLink-diagnostics.txt", OverwritePrompt = true })
                if (picker.ShowDialog(owner) == DialogResult.OK) File.WriteAllText(picker.FileName, report, new UTF8Encoding(true));
        }

        internal static void ShowNative(IWin32Window owner, string report, Func<System.Threading.Tasks.Task<string>> repair = null)
        {
            using (var window = new Form { Text = "GameLink 初始化诊断", Width = 730, Height = 510, StartPosition = FormStartPosition.CenterParent })
            {
                var body = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Text = report.Replace("\n", "\r\n") };
                var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 45, Padding = new Padding(6) };
                var copy = new Button { Text = "复制报告", AutoSize = true };
                var save = new Button { Text = "导出报告", AutoSize = true };
                var close = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.OK };
                if (repair != null)
                {
                    var fix = new Button { Text = "修复环境", AutoSize = true };
                    fix.Click += async (_, __) => {
                        fix.Enabled = close.Enabled = false;
                        try { report = await repair(); body.Text = report.Replace("\n", "\r\n"); }
                        catch (Exception error) { body.AppendText("\r\n" + error.GetBaseException().Message); }
                        finally { fix.Enabled = close.Enabled = true; }
                    };
                    actions.Controls.Add(fix);
                }
                copy.Click += (_, __) => Clipboard.SetText(report);
                save.Click += (_, __) => Save(window, report);
                actions.Controls.AddRange(new Control[] { copy, save, close });
                window.Controls.Add(body);
                window.Controls.Add(actions);
                window.ShowDialog(owner);
            }
        }
    }
}
