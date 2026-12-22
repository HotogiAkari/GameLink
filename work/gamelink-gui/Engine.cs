using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace GameLink
{
    internal sealed class DownloadUpdate
    {
        internal long Bytes, Total;
        internal string Stage;
    }

    internal sealed class Node
    {
        internal string IP, Adapter;
    }

    internal sealed class Engine
    {
        internal const string ArchiveName = "easytier-windows-x86_64-v2.6.4.zip";
        private const string ExpectedHash = "27af91e270e554709b048bd32327fefd2dfce5062ae1e8701af7550c6f525f84";
        private static readonly Dictionary<string, string> ComponentHashes = new Dictionary<string, string> {
            ["easytier-core.exe"] = "da7eb2d24b5416f3d3407636949e964a0750e3f9dc53a828cb6799a57ead445d",
            ["easytier-cli.exe"] = "d8783e851e944b44a9b71b39fd02f227ec0a2a82b3165c55ead5dd32dcde53a1",
            ["wintun.dll"] = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce",
            ["Packet.dll"] = "c7c03a87eac7243ccbe331554624b18803010b740e311fc8cfddb573096eacac",
            ["WinDivert64.sys"] = "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2"
        };
        private static readonly HashSet<int> ProbingPorts = new HashSet<int>();
        private readonly Store store;
        private readonly string bin, core, cli;
        internal string StartupDetail { get; private set; } = "尚未尝试连接。";
        internal string LastStartupReport { get; private set; } = "";

        internal Engine(Store store)
        {
            this.store = store;
            bin = Path.Combine(store.Components, "easytier-windows-x86_64");
            core = Path.Combine(bin, "easytier-core.exe");
            cli = Path.Combine(bin, "easytier-cli.exe");
        }

        internal bool Installed { get { return File.Exists(core) && File.Exists(cli) && File.Exists(Path.Combine(bin, "wintun.dll")) && File.Exists(Path.Combine(bin, ".gamelink-ready-2.6.4")); } }

        internal async Task Install(IProgress<DownloadUpdate> progress, CancellationToken cancel)
        {
            if (Installed) return;
            if (!Environment.Is64BitOperatingSystem) throw new PlatformNotSupportedException("此版本需要 Windows x64。");
            Directory.CreateDirectory(store.Components);
            string archive = Path.Combine(store.Components, "easytier-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                await OfflineRuntime.Acquire(ArchiveName, "https://github.com/EasyTier/EasyTier/releases/download/v2.6.4/" + ArchiveName, archive, "EasyTier", ExpectedHash, progress, cancel);
                cancel.ThrowIfCancellationRequested();
                progress.Report(new DownloadUpdate { Stage = "正在解压 EasyTier" });
                await Task.Run(() => Extract(archive));
            }
            finally { if (File.Exists(archive)) File.Delete(archive); }
        }

        private void Extract(string zip)
        {
            Directory.CreateDirectory(bin);
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (string name in ComponentHashes.Keys)
                {
                    var entry = archive.GetEntry("easytier-windows-x86_64/" + name);
                    if (entry == null) throw new InvalidDataException("官方下载包缺少组件：" + name);
                    entry.ExtractToFile(Path.Combine(bin, name), true);
                }
            }
            File.WriteAllText(Path.Combine(bin, ".gamelink-ready-2.6.4"), ExpectedHash, Store.Utf8);
        }

        private static string PsQuoted(string value) { return "'" + value.Replace("'", "''") + "'"; }
        private static string Arg(string value) { return "\"" + value + "\""; }

        private static ProcessStartInfo Command(string program, string args, bool capture)
        {
            return new ProcessStartInfo(program, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = capture, RedirectStandardError = capture,
                StandardOutputEncoding = capture ? Encoding.UTF8 : null, StandardErrorEncoding = capture ? Encoding.UTF8 : null
            };
        }

        private static string Run(string program, string args, int milliseconds)
        {
            using (var process = Process.Start(Command(program, args, true)))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(milliseconds)) { process.Kill(); throw new TimeoutException("系统组件响应超时，请重试。"); }
                Task.WaitAll(stdout, stderr);
                if (process.ExitCode != 0) throw new IOException((stderr.Result.Length > 0 ? stderr.Result : stdout.Result).Trim());
                return stdout.Result;
            }
        }

        private static string PsArguments(string code)
        {
            return "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(code));
        }

        private static string PowerShell(string code)
        {
            const string setup = "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                "function Read-GameLinkRule($group) { try { Get-NetFirewallRule -Group $group -ErrorAction Stop } " +
                "catch { if ($_.FullyQualifiedErrorId -notlike 'CmdletizationQuery_NotFound_RuleGroup,*') { throw } } }; ";
            return Run("powershell.exe", PsArguments(setup + "try { " + code + " ; exit 0 } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }"), 20000);
        }

        internal IEnumerable<string> OccupiedSubnets()
        {
            return NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address.ToString()).Where(ip => Regex.IsMatch(ip, @"^10\.\d+\.\d+\.\d+$"))
                .Select(ip => ip.Substring(0, ip.LastIndexOf('.'))).Distinct();
        }

        private static string Rpc(Room room) { return "127.0.0.1:" + room.rpcPort; }

        private string Query(Room room, string action, int milliseconds = 4500)
        {
            return Run(cli, "--rpc-portal " + Rpc(room) + " " + action, milliseconds);
        }

        internal static bool IsStarting(Exception error)
        {
            return error is TimeoutException || (error is IOException && new[] {
                "Instance not found", "API service not available", "failed to get manage client", "failed to connect to server", "10061"
            }.Any(value => error.Message.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        internal Node Live(Room room) { return Inspect(room, out _); }

        internal bool HasManagementListener(Room room)
        {
            return room.rpcPort != 0 && IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(endpoint => endpoint.Address.Equals(System.Net.IPAddress.Loopback) && endpoint.Port == room.rpcPort);
        }

        private Node Inspect(Room room, out string reason)
        {
            reason = "管理端口尚未监听";
            if (!Installed || !HasManagementListener(room)) return null;
            string config;
            try { config = Query(room, "node config", 3500); }
            catch (Exception error) when (IsStarting(error)) { reason = "管理端口已监听，接口尚未响应：" + error.Message; return null; }
            reason = "管理接口已响应，但联机组或仅直连设置未确认";
            if (!config.Split('\n').Select(line => line.Trim()).Contains("network_name = \"" + room.name + "\"") ||
                !config.Split('\n').Any(line => line.Trim() == "p2p_only = true")) return null;
            var address = Regex.Match(config, "(?m)^ipv4 = \"(" + Regex.Escape(room.subnet) + @"\.\d{1,3})/24""\r?$");
            if (!address.Success) return null;
            string ip = address.Groups[1].Value;
            reason = "管理接口已就绪，Windows 尚未在虚拟网卡上分配 " + ip;
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => x.GetIPProperties().UnicastAddresses.Any(y => y.Address.ToString() == ip));
            if (adapter != null) reason = "管理接口与虚拟网卡已就绪，地址 " + ip;
            return adapter == null ? null : new Node { IP = ip, Adapter = adapter.Name };
        }

        private static PeerStatus[] ParsePeers(string result)
        {
            return new JavaScriptSerializer().Deserialize<PeerStatus[]>(result) ?? new PeerStatus[0];
        }

        internal LinkStatus Links(Room room)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    return LinkStatus.Summarize(ParsePeers(Query(room, "--output json peer list", 2200)), room.subnet);
                }
                catch (Exception error) when (IsStarting(error)) { if (attempt < 3) Thread.Sleep(300 + 150 * attempt); }
            }
            throw new TimeoutException("暂时无法读取 EasyTier 的对端状态。请稍后刷新。");
        }

        internal string[][] Peers(Room room)
        {
            return Links(room).Reachable(room.Address).Select(peer => new[] { peer.ipv4, peer.hostname, FormatLatency(peer.lat_ms) }).ToArray();
        }

        internal static string FormatLatency(string value)
        {
            return Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) ? ms.ToString("F1", CultureInfo.InvariantCulture) + " ms" : "—";
        }

        internal string Latency(Room room, string ip)
        {
            if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                !ip.StartsWith(room.subnet + ".", StringComparison.Ordinal) || room.rpcPort == 0)
                throw new IOException("请选择当前联机组里已直连的设备。");
            var samples = new List<double>();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var peer = Links(room).Reachable(room.Address).FirstOrDefault(x => x.ipv4 == ip);
                if (peer != null && Double.TryParse(peer.lat_ms, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) samples.Add(ms);
                if (attempt < 4) Thread.Sleep(900);
            }
            if (samples.Count == 0) throw new IOException("没有读到该设备的直连延迟。请确认设备仍在组内并已打洞成功。");
            return String.Format(CultureInfo.InvariantCulture, "平均 {0:F1} ms · 最低 {1:F1} · 最高 {2:F1} · {3}/5 次采样", samples.Average(), samples.Min(), samples.Max(), samples.Count);
        }

        internal void AddDirectPeer(Room room, string address)
        {
            string endpoint = Discovery.Address(address);
            if (!endpoint.StartsWith("tcp://", StringComparison.Ordinal) && !endpoint.StartsWith("udp://", StringComparison.Ordinal))
                throw new InvalidDataException("请输入对端的 tcp://地址:端口 或 udp://地址:端口。");
            if (Live(room) == null) throw new IOException("请先启动本机的联机组连接。");
            Query(room, "connector add " + Arg(endpoint), 5000);
        }

        internal string CheckGameBinding(string virtualIp, int port, string protocol)
        {
            var network = IPGlobalProperties.GetIPGlobalProperties();
            var bindings = (protocol == "TCP" ? network.GetActiveTcpListeners() : network.GetActiveUdpListeners())
                .Where(endpoint => endpoint.Port == port).Select(endpoint => endpoint.Address.ToString()).Distinct().ToArray();
            if (bindings.Contains("0.0.0.0") || bindings.Contains(virtualIp)) return "正在监听组内 IPv4";
            if (bindings.Length == 0) return "未检测到监听";
            if (bindings.Contains("::")) return "有 IPv6 监听，IPv4 状态待确认";
            return "监听在其他地址：" + String.Join(", ", bindings);
        }

        internal bool HasIngressTcpListener(Room room, Node active, System.Net.Sockets.AddressFamily family)
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint =>
                endpoint.Port == room.listenPort && endpoint.AddressFamily == family &&
                !System.Net.IPAddress.IsLoopback(endpoint.Address) && endpoint.Address.ToString() != active.IP);
        }

        internal void TestGameTcp(Room room, string ip, int port)
        {
            if (port < 1 || port > 65535 || !Links(room).Reachable(room.Address).Any(peer => peer.ipv4 == ip))
                throw new IOException("请选择已经直连的设备和有效的 TCP 游戏端口。");
            using (var client = new System.Net.Sockets.TcpClient())
            {
                client.Client.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Parse(room.Address), 0));
                var task = client.ConnectAsync(System.Net.IPAddress.Parse(ip), port);
                if (Task.WhenAny(task, Task.Delay(3500)).GetAwaiter().GetResult() != task)
                    throw new IOException("TCP 连接超时。请核对游戏监听地址和主机防火墙规则。");
                try { task.GetAwaiter().GetResult(); }
                catch (System.Net.Sockets.SocketException error) { throw new IOException("TCP 连接失败：" + error.Message, error); }
            }
        }

        internal string TestNode(string address)
        {
            address = Discovery.Address(address);
            int port;
            lock (ProbingPorts)
            {
                var net = IPGlobalProperties.GetIPGlobalProperties();
                port = FreePort(0, new HashSet<int>(net.GetActiveTcpListeners().Concat(net.GetActiveUdpListeners()).Select(x => x.Port).Concat(ProbingPorts)));
                ProbingPorts.Add(port);
            }
            try { return ProbeAt(address, port); }
            finally { lock (ProbingPorts) ProbingPorts.Remove(port); }
        }

        private string ProbeAt(string address, int port)
        {
            string rpc = "127.0.0.1:" + port;
            string tempName = "gamelink-check-" + Guid.NewGuid().ToString("N");
            string args = "--no-tun --no-listener --p2p-only --disable-upnp --rpc-portal " + rpc + " --network-name " + tempName +
                " --network-secret " + Store.Hex(Store.RandomBytes(12)) + " --peers " + Arg(address);
            using (var probe = Process.Start(Command(core, args, true)))
            {
                probe.OutputDataReceived += (_, __) => { }; probe.ErrorDataReceived += (_, __) => { };
                probe.BeginOutputReadLine(); probe.BeginErrorReadLine();
                try
                {
                    var watch = Stopwatch.StartNew();
                    while (watch.Elapsed.TotalSeconds < 10)
                    {
                        if (probe.HasExited) throw new IOException("EasyTier 未能启动该协议的测试连接。");
                        try
                        {
                            var peer = ParsePeers(Run(cli, "--rpc-portal " + rpc + " --output json peer list", 1500))
                                .FirstOrDefault(x => String.Equals(x.cost, "p2p", StringComparison.OrdinalIgnoreCase));
                            if (peer != null)
                            {
                                string rtt = FormatLatency(peer.lat_ms);
                                return rtt == "—" ? "握手成功" : "握手成功 · " + rtt;
                            }
                        }
                        catch (Exception error) when (IsStarting(error)) { }
                        Thread.Sleep(400);
                    }
                    throw new IOException("10 秒内未与该公共节点完成 EasyTier 握手。");
                }
                finally { if (!probe.HasExited) probe.Kill(); }
            }
        }

        internal static string Toml(Room room, IEnumerable<string> publicNodes = null)
        {
            Store.Validate(room);
            string adapter = "GL-" + room.name.Substring(room.name.Length - Math.Min(12, room.name.Length)) + "-" + room.seat;
            string discovery = String.Join("\n", (publicNodes ?? new[] { Discovery.DefaultAddress }).Select(node => "[[peer]]\nuri = \"" + Discovery.Address(node) + "\""));
            return String.Join("\n", new[] {
                "instance_name = \"" + adapter + "\"", "hostname = \"" + adapter + "\"", "ipv4 = \"" + room.Address + "/24\"", "dhcp = false",
                "listeners = [\"udp://0.0.0.0:" + room.listenPort + "\", \"tcp://0.0.0.0:" + room.listenPort + "\"]", "",
                "[network_identity]", "network_name = \"" + room.name + "\"", "network_secret = \"" + room.secret + "\"", "",
                discovery, "", "[flags]", "dev_name = \"" + adapter + "\"", "p2p_only = true",
                "need_p2p = true", "disable_upnp = true", "disable_relay_data = true", "enable_exit_node = false", "accept_dns = true", ""
            });
        }

        private static int FreePort(int preferred, HashSet<int> used)
        {
            if (preferred >= 1024 && !used.Contains(preferred)) return preferred;
            int port = Enumerable.Range(42000, 3000).FirstOrDefault(x => !used.Contains(x));
            if (port == 0) throw new IOException("找不到空闲的本机管理端口。");
            return port;
        }

        internal Node Connect(Room room, int seat, IEnumerable<string> publicNodes = null, IProgress<string> progress = null, int timeoutSeconds = 90, bool saveRoom = true)
        {
            var active = Live(room);
            if (active != null) return active;
            if (OccupiedSubnets().Contains(room.subnet)) throw new IOException("本机已有网络使用 " + room.subnet + ".0/24，请先断开冲突网络。");
            room.seat = seat;
            var properties = IPGlobalProperties.GetIPGlobalProperties();
            var used = new HashSet<int>(properties.GetActiveTcpListeners().Concat(properties.GetActiveUdpListeners()).Select(x => x.Port));
            room.rpcPort = FreePort(room.rpcPort, used);
            used.Add(room.rpcPort);
            room.listenPort = FreePort(room.listenPort, used);
            string file = Path.Combine(store.Runtime, room.name + ".toml");
            File.WriteAllText(file, Toml(room, publicNodes), Store.Utf8);
            string args = "--config-file " + Arg(file) + " --rpc-portal " + Rpc(room);
            try { Run(core, args + " --check-config", 10000); }
            catch { throw new IOException("EasyTier 配置未通过校验。"); }
            if (saveRoom) store.Save();
            string log = Path.Combine(store.Runtime, "startup-" + room.name + ".log");
            string launcher = "$ErrorActionPreference='Continue'; $script:lines=0; " +
                "& " + PsQuoted(core) + " --config-file " + PsQuoted(file) + " --rpc-portal " + PsQuoted(Rpc(room)) +
                " --console-log-level info 2>&1 | ForEach-Object { $line=$_.ToString(); if ($line -match '(?i)warn|error|fail|wintun|driver|adapter|rpc|tun device' -and $line -notmatch '(?i)secret|password|token|GL[12]-' -and $script:lines -lt 160) { $script:lines++; $line } } | Set-Content -Encoding UTF8 -LiteralPath " + PsQuoted(log) + "; exit $LASTEXITCODE";
            LastStartupReport = "";
            StartupDetail = "正在启动 EasyTier";
            using (var worker = Process.Start(Command("powershell.exe", PsArguments(launcher), false)))
            {
                var time = Stopwatch.StartNew();
                bool started = false;
                try
                {
                    while (time.Elapsed.TotalSeconds < timeoutSeconds)
                    {
                        if (worker.HasExited) throw new IOException("EasyTier 提前退出（退出码 " + worker.ExitCode + "）。请打开诊断查看日志。");
                        active = Inspect(room, out string reason);
                        if (reason != StartupDetail) { StartupDetail = reason; progress?.Report(reason); }
                        if (active != null) { started = true; return active; }
                        Thread.Sleep(400);
                    }
                    throw new IOException("等待 " + timeoutSeconds + " 秒后仍未就绪：" + StartupDetail + "。请打开诊断查看报告。");
                }
                finally
                {
                    if (!started && !worker.HasExited)
                    {
                        try { Stop(room); worker.WaitForExit(2500); }
                        catch (Exception cleanup) { LastStartupReport = "停止启动进程时出错：" + cleanup.Message; }
                    }
                    if (!started && File.Exists(log))
                    {
                        try { LastStartupReport += "\n" + String.Join("\n", File.ReadLines(log).Take(40)).Replace(room.secret, "[已隐藏]"); }
                        catch (IOException) { }
                    }
                }
            }
        }

        internal void Stop(Room room)
        {
            PowerShell(OwnedWorkers(room.name) + " | ForEach-Object { $p = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue; " +
                "if ($null -ne $p -and $p.ProcessName -eq 'easytier-core') { Stop-Process -InputObject $p; Wait-Process -InputObject $p -Timeout 8 } }; " +
                "Read-GameLinkRule " + PsQuoted(Group(room)) + " | Where-Object Name -eq " + PsQuoted(Group(room) + "-peer-exchange") + " | Remove-NetFirewallRule");
        }

        private string OwnedWorkers(string name)
        {
            if (!Regex.IsMatch(name, @"^[a-zA-Z0-9][a-zA-Z0-9_-]{7,63}$")) throw new InvalidDataException("联机组 ID 无效。");
            string path = Regex.Escape(Path.Combine(store.Runtime, name + ".toml"));
            string match = "(?:^|\\s)--config-file\\s+(?:\"" + path + "\"|" + path + ")(?=\\s|$)";
            return "Get-CimInstance Win32_Process -Filter \"Name='easytier-core.exe'\" | Where-Object { $_.CommandLine -match " + PsQuoted(match) + " }";
        }

        internal int? RunningRpcPort(string name)
        {
            string result = PowerShell(OwnedWorkers(name) + " | Select-Object -ExpandProperty CommandLine");
            var match = Regex.Match(result, @"--rpc-portal\s+""?127\.0\.0\.1:(\d{1,5})\b", RegexOptions.IgnoreCase);
            return match.Success && Int32.TryParse(match.Groups[1].Value, out int port) && port > 0 && port <= 65535 ? (int?)port : null;
        }

        private static string Group(Room room) { return "GameLink - " + room.name; }

        internal string VerifyBinaries()
        {
            foreach (string file in new[] { "wintun.dll", "Packet.dll", "WinDivert64.sys" })
                if (!File.Exists(Path.Combine(bin, file))) throw new IOException("组件目录缺少 " + file);
            return Run(core, "--version", 7000).Trim() + " / " + Run(cli, "--version", 7000).Trim() + " · 驱动文件齐全";
        }

        internal async Task Repair(IProgress<DownloadUpdate> progress)
        {
            if (Installed)
            {
                try
                {
                    using (var hash = System.Security.Cryptography.SHA256.Create())
                    {
                        foreach (var component in ComponentHashes)
                        using (var file = File.OpenRead(Path.Combine(bin, component.Key)))
                            if (Store.Hex(hash.ComputeHash(file)) != component.Value) throw new IOException("组件校验失败：" + component.Key);
                    }
                    VerifyBinaries();
                    return;
                }
                catch (Exception) when (Directory.Exists(bin)) { File.Delete(Path.Combine(bin, ".gamelink-ready-2.6.4")); }
            }
            await Install(progress, CancellationToken.None).ConfigureAwait(false);
            VerifyBinaries();
        }

        internal string SavedStartupReport(Room room)
        {
            string file = Path.Combine(store.Runtime, "startup-" + room.name + ".log");
            if (!File.Exists(file)) return "";
            try { return String.Join("\n", File.ReadLines(file).Take(40)).Replace(room.secret, "[已隐藏]"); }
            catch (IOException) { return "启动日志正在写入，稍后重新检查。"; }
        }

        internal static int[] ParsePorts(string input)
        {
            return input.Split(',', '，').Select(part => {
                int n;
                if (!Int32.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out n) || n < 1 || n > 65535) throw new InvalidDataException("端口须为 1 至 65535 的数字，多个端口可用逗号分隔。");
                return n;
            }).Distinct().ToArray();
        }

        internal void Open(Room room, int[] ports, string[] protocols)
        {
            var active = Live(room);
            if (active == null) throw new IOException("请先连接当前联机组。");
            string group = Group(room);
            var script = new StringBuilder();
            foreach (int port in ports)
            foreach (string proto in protocols)
            {
                if (proto != "TCP" && proto != "UDP") throw new InvalidDataException("无效的端口协议。");
                string name = PsQuoted(group + "-" + proto + "-" + port);
                string filters = " -InterfaceAlias " + PsQuoted(active.Adapter) + " -LocalAddress " + PsQuoted(active.IP) + " -RemoteAddress " + PsQuoted(room.subnet + ".0/24");
                script.Append("if (Get-NetFirewallRule -Name " + name + " -ErrorAction SilentlyContinue) { Set-NetFirewallRule -Name " + name + " -Enabled True" + filters + " } else { New-NetFirewallRule -Name " + name + " -Group " + PsQuoted(group) + " -DisplayName 'GameLink " + proto + " " + port + "' -Direction Inbound -Action Allow -Protocol " + proto + " -LocalPort " + port + filters + " }; ");
            }
            PowerShell("& { " + script + " } | Out-Null");
        }

        internal string[] Rules(Room room)
        {
            return PowerShell("Read-GameLinkRule " + PsQuoted(Group(room)) + " | Sort-Object DisplayName | Select-Object -ExpandProperty DisplayName")
                .Split('\n').Select(line => line.Trim()).Where(line => Regex.IsMatch(line, @"^GameLink (TCP|UDP) \d+$")).ToArray();
        }

        internal void AllowPeerExchange(Room room, Node active)
        {
            string group = Group(room);
            string name = PsQuoted(group + "-peer-exchange");
            string filters = " -Program " + PsQuoted(System.Windows.Forms.Application.ExecutablePath) + " -InterfaceAlias " + PsQuoted(active.Adapter) +
                " -LocalAddress " + PsQuoted(active.IP) + " -RemoteAddress " + PsQuoted(room.subnet + ".0/24");
            PowerShell("if (Get-NetFirewallRule -Name " + name + " -ErrorAction SilentlyContinue) { " +
                "Set-NetFirewallRule -Name " + name + " -Enabled True" + filters +
                " } else { New-NetFirewallRule -Name " + name + " -Group " + PsQuoted(group) +
                " -DisplayName 'GameLink Peer Exchange' -Direction Inbound -Action Allow -Protocol UDP -LocalPort " + PeerExchange.Port + filters + " }");
        }

        internal void RemoveGameRules(Room room)
        {
            PowerShell("Read-GameLinkRule " + PsQuoted(Group(room)) +
                " | Where-Object DisplayName -match '^GameLink (TCP|UDP) \\d+$' | Remove-NetFirewallRule");
        }

        internal void RemoveRule(Room room, string displayName)
        {
            PowerShell("$rules = @(Read-GameLinkRule " + PsQuoted(Group(room)) + "); " +
                (displayName == null ? "" : "$rules = @($rules | Where-Object DisplayName -eq " + PsQuoted(displayName) + "); ") +
                "if ($rules.Count -gt 0) { $rules | Remove-NetFirewallRule -ErrorAction Stop }");
        }

        internal void Delete(Room room, bool saveRoom = true)
        {
            Stop(room);
            RemoveRule(room, null);
            string config = Path.Combine(store.Runtime, room.name + ".toml");
            if (File.Exists(config)) File.Delete(config);
            if (saveRoom) store.Remove(room);
        }
    }
}
