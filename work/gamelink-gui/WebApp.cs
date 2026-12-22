using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace GameLink
{
    internal static class Desktop
    {
        private static readonly string RuntimePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameLinkDesktop");
        private static readonly string ComponentsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GameLink", "OfflineComponents");

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--repair-components")
            {
                try { return Repair.Worker(AppDomain.CurrentDomain.BaseDirectory, ComponentsPath, RuntimePath); }
                catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); return 1; }
            }
            ConfigureResources();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var windowLock = new Mutex(true, "Local\\GameLinkDesktopOneWindow", out bool first))
            {
                if (!first) { MessageBox.Show("请先关闭已打开的 GameLink 窗口。现有联机连接可以保留。", "联机工具"); return 1; }
                try { RunApp(); }
                catch (Exception error) { Diagnostics.ShowNative(null, "GameLink 无法读取同目录配置。\n请检查 EXE 所在目录的权限，或检查 rooms.json 和 public-nodes.json 的格式。\n\n" + error.GetBaseException().Message); }
                finally { windowLock.ReleaseMutex(); }
            }
            return 0;
        }

        internal static void ConfigureResources()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, eventArgs) => {
                string name = new AssemblyName(eventArgs.Name).Name;
                if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
                return Assembly.Load(Resource(name + ".dll"));
            };
        }

        internal static byte[] Resource(string name)
        {
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var copy = new MemoryStream())
            {
                if (resource == null) throw new IOException("程序组件缺失：" + name);
                resource.CopyTo(copy);
                return copy.ToArray();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RunApp()
        {
            Application.Run(new Workbench(new Store(AppDomain.CurrentDomain.BaseDirectory, ComponentsPath, RuntimePath)));
        }
    }

    internal sealed class Workbench : Form
    {
        private const string Home = "https://gamelink.local/index.html";
        private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084, HtClient = 1, HtTop = 12, HtTopLeft = 13, HtTopRight = 14;
        private const int DwmBorderColor = 34;

        [StructLayout(LayoutKind.Sequential)]
        private struct FrameRect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);
        private readonly Store store;
        private readonly Engine engine;
        private readonly Discovery discovery;
        private readonly Diagnostics diagnostics;
        private readonly RoomRecovery recovery;
        private RecoveryEntry[] recoverable = new RecoveryEntry[0];
        private string diagnosticReport = "";
        private readonly WebView2 web;
        private readonly Panel bootstrap;
        private readonly Label bootstrapStatus;
        private readonly ProgressBar bootstrapProgress;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Dictionary<string, string> publicTests = new Dictionary<string, string>();
        private readonly Dictionary<string, string> measurements = new Dictionary<string, string>();
        private string page = "rooms";
        private Room current;
        private Node node;
        private LinkStatus links;
        private string linkError = "";
        private bool polling;
        private readonly Dictionary<Room, PeerExchange> exchanges = new Dictionary<Room, PeerExchange>();
        private readonly Dictionary<Room, DateTime> missingManagement = new Dictionary<Room, DateTime>();
        private readonly Dictionary<Room, PublicVerification> verifiedIngress = new Dictionary<Room, PublicVerification>();
        private int networkRevision;
        private readonly System.Windows.Forms.Timer peerTimer = new System.Windows.Forms.Timer { Interval = 500 };
        private DateTime nextPoll;
        private string[] applied = new string[0];
        private CancellationTokenSource download;
        private bool busy;
        private bool exitRequested;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip trayMenu;
        internal CoreWebView2 Browser { get { return web.CoreWebView2; } }
        internal bool TrayVisible { get { return tray.Visible; } }
        internal double PageZoom { set { web.ZoomFactor = value; } }

        private sealed class PublicVerification
        {
            internal string Endpoint, Observer;
            internal DateTimeOffset Checked;
            internal int NetworkRevision, LocalPort;
        }

        private void NetworkAddressChanged(object sender, EventArgs args)
        {
            Interlocked.Increment(ref networkRevision);
        }

        internal Workbench(Store store)
        {
            this.store = store;
            engine = new Engine(store);
            discovery = new Discovery(store.Root);
            diagnostics = new Diagnostics(store, engine, discovery);
            recovery = new RoomRecovery(store, engine);
            current = store.Rooms.OrderBy(x => x.label).FirstOrDefault();
            Text = "GameLink 联机工具";
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1160, 760);
            MinimumSize = new Size(392, 510);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(239, 247, 255);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("打开 GameLink", null, (_, __) => RestoreFromTray());
            trayMenu.Items.Add("退出 GameLink", null, (_, __) => ExitApplication());
            tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "GameLink 联机工具", ContextMenuStrip = trayMenu };
            tray.MouseDoubleClick += (_, args) => { if (args.Button == MouseButtons.Left) RestoreFromTray(); };
            web = new WebView2 { Dock = DockStyle.Fill, AllowExternalDrop = false, DefaultBackgroundColor = BackColor };
            Controls.Add(web);
            bootstrap = new Panel { Dock = DockStyle.Fill, BackColor = BackColor };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 5, BackColor = BackColor };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 18));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 18));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
            layout.Controls.Add(new Label { Text = "GameLink 联机工具", AutoSize = true, Font = new Font("Microsoft YaHei UI", 24, FontStyle.Bold), ForeColor = Color.FromArgb(24, 62, 92) }, 1, 1);
            bootstrapStatus = new Label { Text = "正在准备运行组件…", AutoSize = true, Font = new Font("Microsoft YaHei UI", 10), ForeColor = Color.FromArgb(63, 101, 129), Margin = new Padding(4, 12, 0, 10) };
            layout.Controls.Add(bootstrapStatus, 1, 2);
            bootstrapProgress = new ProgressBar { Dock = DockStyle.Top, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 25 };
            layout.Controls.Add(bootstrapProgress, 1, 3);
            bootstrap.Controls.Add(layout);
            Controls.Add(bootstrap);
            bootstrap.BringToFront();
            Shown += async (sender, eventArgs) => {
                busy = true;
                try { await Initialize(); }
                catch (Exception error)
                {
                    busy = false;
                    Diagnostics.ShowNative(this, await Task.Run(() => diagnostics.Run(null, false, null, error)), async () => {
                        string log = await RepairLog();
                        return await Task.Run(() => diagnostics.Run(null, true, null, repairLog: "修复前界面错误：" + error.GetBaseException().Message + "\n" + log));
                    });
                    ExitApplication();
                }
                finally { busy = false; }
            };
            FormClosing += (_, args) => {
                if (args.CloseReason != CloseReason.UserClosing || exitRequested) return;
                args.Cancel = true;
                tray.Visible = true;
                Hide();
            };
            Resize += (sender, eventArgs) => SendWindowState();
            peerTimer.Tick += async (_, __) => await PollPeers();
            NetworkChange.NetworkAddressChanged += NetworkAddressChanged;
            FormClosed += (_, __) => {
                NetworkChange.NetworkAddressChanged -= NetworkAddressChanged;
                tray.Visible = false;
                tray.Dispose();
                trayMenu.Dispose();
                peerTimer.Dispose();
                foreach (var exchange in exchanges.Values) exchange.Dispose();
            };
        }

        internal void RestoreFromTray()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            tray.Visible = false;
            Activate();
        }

        internal void ExitApplication()
        {
            if (busy)
            {
                RestoreFromTray();
                Notice("操作正在进行，请等本次操作完成后退出。", true);
                return;
            }
            exitRequested = true;
            Close();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Leave the Windows sizing frame in place while removing its visible border on supported versions.
            uint none = 0xFFFFFFFE;
            DwmSetWindowAttribute(Handle, DwmBorderColor, ref none, sizeof(uint));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcCalcSize && m.WParam != IntPtr.Zero && m.LParam != IntPtr.Zero)
            {
                var frame = Marshal.PtrToStructure<FrameRect>(m.LParam);
                base.WndProc(ref m);
                var client = Marshal.PtrToStructure<FrameRect>(m.LParam);
                // Keep the native side/bottom resize insets, but give the WebView the caption area.
                client.Top = IsZoomed(m.HWnd) ? Math.Max(frame.Top, Screen.FromHandle(m.HWnd).WorkingArea.Top) : frame.Top;
                Marshal.StructureToPtr(client, m.LParam, false);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WmNcHitTest && m.Result.ToInt64() == HtClient && WindowState == FormWindowState.Normal)
            {
                long position = m.LParam.ToInt64();
                var pointer = PointToClient(new Point(unchecked((short)position), unchecked((short)(position >> 16))));
                int grip = Math.Max(4, (int)Math.Round(5 * DeviceDpi / 96.0));
                if (pointer.Y >= 0 && pointer.Y < grip)
                    m.Result = new IntPtr(pointer.X < grip ? HtTopLeft : pointer.X >= ClientSize.Width - grip ? HtTopRight : HtTop);
            }
        }

        private async Task Initialize()
        {
            var progress = new Progress<DownloadUpdate>(ShowBootstrapProgress);
            string fixedPath = await OfflineRuntime.Prepare(store.Components, progress);
            await engine.Install(progress, CancellationToken.None);
            ShowBootstrapProgress(new DownloadUpdate { Stage = "正在打开联机工具" });
            string loader = Path.Combine(store.Components, "webview-sdk-1.0.2903.40");
            Directory.CreateDirectory(loader);
            string path = Path.Combine(loader, "WebView2Loader.dll");
            byte[] bytes = Desktop.Resource("WebView2Loader.dll");
            if (!File.Exists(path) || !Store.Hash(File.ReadAllBytes(path)).SequenceEqual(Store.Hash(bytes))) File.WriteAllBytes(path, bytes);
            CoreWebView2Environment.SetLoaderDllFolderPath(loader);
            var options = new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update --disable-sync");
            var environment = await CoreWebView2Environment.CreateAsync(fixedPath, Path.Combine(store.Runtime, "webview-fixed-" + OfflineRuntime.Version), options);
            await web.EnsureCoreWebView2Async(environment);
            var browser = Browser;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsZoomControlEnabled = true;
            browser.Settings.IsNonClientRegionSupportEnabled = true;
            browser.NavigationStarting += (sender, e) => e.Cancel = e.Uri != Home;
            browser.NewWindowRequested += (sender, e) => e.Handled = true;
            browser.PermissionRequested += (sender, e) => e.State = CoreWebView2PermissionState.Deny;
            browser.NavigationCompleted += (sender, e) => { if (e.IsSuccess) bootstrap.Visible = false; };
            browser.AddWebResourceRequestedFilter(Home, CoreWebView2WebResourceContext.Document, CoreWebView2WebResourceRequestSourceKinds.Document);
            browser.WebResourceRequested += (sender, e) => {
                if (e.Request.Uri == Home) e.Response = environment.CreateWebResourceResponse(
                    new MemoryStream(Desktop.Resource("Workbench.html")), 200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            browser.WebMessageReceived += async (sender, e) => {
                if (!String.Equals(e.Source, Home, StringComparison.Ordinal) || e.WebMessageAsJson.Length > 4096) return;
                try { await Receive(json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson)); }
                catch (Exception error) { Notice(error.GetBaseException().Message, true); }
            };
            browser.Navigate(Home);
        }

        private void ShowBootstrapProgress(DownloadUpdate item)
        {
            if (IsDisposed) return;
            if (item.Total > 0)
            {
                int percent = (int)Math.Min(100, item.Bytes * 100 / item.Total);
                bootstrapProgress.Style = ProgressBarStyle.Continuous;
                bootstrapProgress.Value = percent;
                bootstrapStatus.Text = String.Format("{0}  {1:F0} / {2:F0} MiB  ·  {3}%", item.Stage, item.Bytes / 1048576.0, item.Total / 1048576.0, percent);
            }
            else
            {
                bootstrapProgress.Style = ProgressBarStyle.Marquee;
                bootstrapStatus.Text = item.Stage;
            }
        }

        private static string Read(IDictionary<string, object> fields, string key)
        {
            return fields.TryGetValue(key, out object value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
        }

        private void Emit(object value)
        {
            if (!IsDisposed && Browser != null) Browser.PostWebMessageAsJson(json.Serialize(value));
        }

        private void Notice(string message = "", bool error = false)
        {
            Emit(new { type = "notice", message, error });
        }

        private void SendWindowState()
        {
            if (web != null) Emit(new { type = "window", maximized = WindowState == FormWindowState.Maximized });
        }

        private void Render()
        {
            var selected = current;
            object room = selected == null ? null : (object)new {
                selected.name, selected.label, selected.note, selected.sharedName, selected.subnet, selected.seat, host = selected.isHost, ip = node?.IP, link = LinkView(),
                ports = selected.ports.OrderBy(x => x.port).ThenBy(x => x.protocol).Select(x => new { x.port, x.protocol, applied = applied.Contains(Ports.Name(x)) }).ToArray()
            };
            Emit(new { type = "state", value = new { groups = store.Rooms.OrderBy(x => x.label).Select(x => new { x.name, x.label, x.note, x.subnet }).ToArray(), room, busy, page, diagnosticReport,
                recoverable = recoverable.Select(entry => new { entry.Room.name, entry.Room.label, entry.Room.subnet, entry.Running, entry.Source }).ToArray(),
                nodes = discovery.Nodes.Select(entry => new { entry.address, entry.label, entry.enabled, test = publicTests.TryGetValue(entry.address, out string test) ? test : "" }).ToArray(),
                measurements } });
        }

        private void Select(Room room)
        {
            current = room;
            node = null;
            links = null;
            linkError = "";
            applied = new string[0];
            measurements.Clear();
        }

        private object LinkView()
        {
            var exchange = current != null && exchanges.TryGetValue(current, out var active) ? active : null;
            var ingress = VerifiedIngress();
            return new {
                error = linkError, nat = links?.Local?.nat_type ?? "",
                ingress = ingress == null ? null : new { endpoint = ingress.Endpoint, checkedAt = ingress.Checked.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) },
                code = current == null ? "" : LinkStatus.GroupCode(current),
                probeError = exchange?.Error ?? "",
                listenPort = node == null ? 0 : current.listenPort,
                discovery = (links?.Infrastructure ?? Array.Empty<PeerStatus>()).Select(peer => peer.hostname).ToArray(),
                members = (links?.Members ?? Array.Empty<PeerStatus>()).Select(peer => new { ip = peer.ipv4, name = peer.hostname,
                    direct = LinkStatus.IsDirect(peer), conflict = links.HasConflict(peer, node?.IP),
                    nat = peer.nat_type, rtt = Engine.FormatLatency(peer.lat_ms), probe = exchange?.State(peer.ipv4) ?? "waiting",
                    role = exchange?.RoleOf(peer.ipv4).ToString().ToLowerInvariant() ?? "unknown",
                    ports = LinkStatus.IsDirect(peer) && !links.HasConflict(peer, node?.IP) ? exchange?.RemotePorts(peer.ipv4) : null }).ToArray()
            };
        }

        private void PublishPorts(Room room, string[] rules)
        {
            if (room.isHost && exchanges.TryGetValue(room, out var exchange))
                exchange.PublishPorts(room.ports.Where(port => rules.Contains(Ports.Name(port))));
        }

        private async Task CopyHostEndpoint(string ip, int port, bool useDomain)
        {
            var peer = links?.Reachable(node?.IP).FirstOrDefault(item => item.ipv4 == ip);
            if (node == null || current.isHost || peer == null || !exchanges.TryGetValue(current, out var exchange) ||
                exchange.RemotePorts(ip)?.Any(entry => entry.port == port) != true)
                throw new IOException("该主机端口已不可用。请等待端口清单更新。");
            string address = ip;
            string hostname = peer.hostname ?? "";
            if (useDomain && Regex.IsMatch(hostname, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
            {
                string domain = hostname.ToLowerInvariant() + ".et.net";
                try
                {
                    var lookup = Dns.GetHostAddressesAsync(domain);
                    if (await Task.WhenAny(lookup, Task.Delay(2000)) == lookup)
                    {
                        var resolved = await lookup;
                        if (resolved.Length > 0 && resolved.All(value => value.Equals(IPAddress.Parse(ip)))) address = domain;
                    }
                }
                catch (System.Net.Sockets.SocketException) { }
            }
            if (exchange.RemotePorts(ip)?.Any(entry => entry.port == port) != true)
                throw new IOException("该主机端口已不可用。请等待端口清单更新。");
            Clipboard.SetText(address + ":" + port.ToString(CultureInfo.InvariantCulture));
            Notice(useDomain && address == ip ? "组内域名暂未解析，已复制 IP 和端口。" : "已复制主机连接地址。");
        }

        private PublicVerification VerifiedIngress()
        {
            if (current == null || node == null || !current.isHost || !verifiedIngress.TryGetValue(current, out var result)) return null;
            if (result.LocalPort == current.listenPort && result.NetworkRevision == Volatile.Read(ref networkRevision) &&
                DateTimeOffset.UtcNow - result.Checked < TimeSpan.FromMinutes(5)) return result;
            verifiedIngress.Remove(current);
            return null;
        }

        private async Task CheckIngress(string address, int port)
        {
            var room = current;
            var active = node;
            if (active == null || !room.isHost) throw new IOException("请先以主机身份连接联机组。");
            var endpoint = new PublicReachability(address, port);
            verifiedIngress.Remove(room);
            Render();
            int revision = Volatile.Read(ref networkRevision);
            if (!await Task.Run(() => engine.HasIngressTcpListener(room, active, endpoint.Address.AddressFamily)))
                throw new IOException("本机 EasyTier 端口没有监听所选公网地址类型的 TCP 连接。");
            Notice("正在从外网连接 " + endpoint.Endpoint + "…");
            string observer = await endpoint.Check();
            if (!await Task.Run(() => engine.Live(room) != null && engine.HasIngressTcpListener(room, active, endpoint.Address.AddressFamily)) ||
                revision != Volatile.Read(ref networkRevision))
                throw new IOException("检查期间本机网络或监听状态发生变化，请重新验证。");
            verifiedIngress[room] = new PublicVerification {
                Endpoint = endpoint.Endpoint, Observer = observer, Checked = DateTimeOffset.UtcNow,
                NetworkRevision = revision, LocalPort = room.listenPort
            };
            Notice("外网已连通 " + endpoint.Endpoint + "。");
        }

        private void RemoveExchange(Room room)
        {
            missingManagement.Remove(room);
            if (!exchanges.TryGetValue(room, out var previous)) return;
            exchanges.Remove(room);
            previous.Dispose();
        }

        private async Task StartExchange(Room room, Node active)
        {
            if (exchanges.TryGetValue(room, out var existing) && existing.Error == null) return;
            RemoveExchange(room);
            exchanges[room] = await Task.Run(() => new PeerExchange(active.IP, room.name + "\n" + room.secret, () => engine.AllowPeerExchange(room, active)));
        }

        private async Task PollPeers()
        {
            foreach (var exchange in exchanges.Values) exchange.Receive();
            if (busy || polling || exchanges.Count == 0 || DateTime.UtcNow < nextPoll) return;
            nextPoll = DateTime.UtcNow.AddSeconds(2.5);
            polling = true;
            try { await Task.WhenAll(exchanges.ToArray().Select(item => PollGroup(item.Key, item.Value))); }
            finally { polling = false; }
        }

        private async Task PollGroup(Room room, PeerExchange exchange)
        {
            LinkStatus result = null;
            string error = "";
            bool running = true;
            try
            {
                result = await Task.Run(() => engine.HasManagementListener(room) ? engine.Links(room) : null);
                running = result != null;
            }
            catch (Exception failure) { error = failure.GetBaseException().Message; }
            if (IsDisposed || !exchanges.TryGetValue(room, out var latest) || latest != exchange) return;
            if (!running)
            {
                verifiedIngress.Remove(room);
                var now = DateTime.UtcNow;
                if (!missingManagement.TryGetValue(room, out var since)) missingManagement[room] = since = now;
                if (now - since < TimeSpan.FromSeconds(12))
                {
                    running = true;
                    error = "本机管理接口暂时不可用，正在等待恢复。";
                }
            }
            else missingManagement.Remove(room);
            if (result != null)
            {
                if (exchange.CanRetry && !busy) exchange = await RecoverExchange(room, exchange);
                if (exchange == null || IsDisposed || !exchanges.TryGetValue(room, out latest) || latest != exchange) return;
                exchange.Observe(result.Reachable(room.Address), room.isHost ? PeerRole.Host : PeerRole.Guest);
                if (current == room && !busy) PublishPorts(room, applied);
            }
            if (!running && (current != room || !busy))
            {
                RemoveExchange(room);
                verifiedIngress.Remove(room);
            }
            if (current != room || busy || node == null) return;
            links = result;
            linkError = error;
            if (running) Emit(new { type = "link", name = room.name, value = LinkView() });
            else { node = null; applied = Array.Empty<string>(); Render(); Notice("联机组进程已停止。请重新连接。", true); }
        }

        private async Task<PeerExchange> RecoverExchange(Room room, PeerExchange previous)
        {
            previous.DeferRetry();
            PeerExchange replacement;
            try
            {
                var active = await Task.Run(() => engine.Live(room));
                if (active == null || busy || IsDisposed) return previous;
                var rules = room.isHost ? await Task.Run(() => engine.Rules(room)) : Array.Empty<string>();
                replacement = await Task.Run(() => new PeerExchange(active.IP, room.name + "\n" + room.secret, () => engine.AllowPeerExchange(room, active)));
                replacement.Observe(Array.Empty<PeerStatus>(), room.isHost ? PeerRole.Host : PeerRole.Guest);
                replacement.PublishPorts(room.ports.Where(port => rules.Contains(Ports.Name(port))));
            }
            catch (Exception) { return previous; }
            if (IsDisposed || busy || !exchanges.TryGetValue(room, out var latest) || latest != previous)
            {
                replacement.Dispose();
                return null;
            }
            exchanges[room] = replacement;
            previous.Dispose();
            return replacement;
        }

        private async Task Refresh(bool readOldRules)
        {
            var room = current;
            if (room == null) return;
            var currentNode = await Task.Run(() => engine.Live(room));
            node = currentNode;
            links = null;
            linkError = "";
            if (currentNode != null)
            {
                try { links = await Task.Run(() => engine.Links(room)); }
                catch (Exception error) { linkError = error.GetBaseException().Message; }
                await StartExchange(room, currentNode);
                if (links != null) exchanges[room].Observe(links.Reachable(currentNode.IP), room.isHost ? PeerRole.Host : PeerRole.Guest);
            }
            else
            {
                RemoveExchange(room);
                verifiedIngress.Remove(room);
            }
            applied = readOldRules || currentNode != null ? await Task.Run(() => engine.Rules(room)) : new string[0];
            int before = room.ports.Count;
            Ports.Merge(room, applied);
            if (before != room.ports.Count) store.Save();
            PublishPorts(room, applied);
        }

        private async Task Connect(int seat)
        {
            var room = current;
            if (node != null)
            {
                await Task.Run(() => engine.Stop(room));
                await Refresh(false);
                Notice("本组已断开，端口设置已保留。");
                return;
            }
            if (seat < 1 || seat > 254) throw new InvalidDataException("本机编号须为 1 至 254。");
            string[] enabled = discovery.Nodes.Where(entry => entry.enabled).Select(entry => entry.address).ToArray();
            await PrepareEngine();
            Notice("正在等待 EasyTier 和虚拟网卡就绪…");
            var progress = new Progress<string>(stage => Notice(stage));
            node = await Task.Run(() => engine.Connect(room, seat, enabled, progress));
            try { await Refresh(true); await ApplyPorts(); }
            catch (Exception error) { Notice("虚拟网卡已就绪，组状态刷新或端口放行失败：" + error.GetBaseException().Message, true); return; }
            Notice("本机虚拟网卡已就绪，正在确认主机与客机的连接。");
        }

        private async Task PrepareEngine()
        {
            if (engine.Installed) return;
            download = new CancellationTokenSource();
            try
            {
                await engine.Install(new Progress<DownloadUpdate>(item => {
                    int percent = item.Total > 0 ? (int)Math.Min(100, item.Bytes * 100 / item.Total) : 100;
                    string stats = item.Total <= 0 ? "" : String.Format(" · {0:F1}/{1:F1} MiB · {2}%", item.Bytes / 1048576.0, item.Total / 1048576.0, percent);
                    Emit(new { type = "transfer", visible = true, text = item.Stage + stats, percent });
                }), download.Token);
            }
            finally { download.Dispose(); download = null; Emit(new { type = "transfer", visible = false }); }
        }

        private async Task ApplyPorts()
        {
            if (node == null || !current.isHost || current.ports.Count == 0) return;
            await Task.Run(() => Ports.Apply(engine, current));
            applied = await Task.Run(() => engine.Rules(current));
            PublishPorts(current, applied);
        }

        private async Task SavePorts(string ports, string protocol)
        {
            var before = current.ports;
            try { Ports.Add(current, ports, protocol); store.Save(); }
            catch { current.ports = before; throw; }
            Emit(new { type = "savedPorts" });
            if (!current.isHost) { Notice("端口已保存。当前是客机，切换到主机后可放行。"); return; }
            if (node == null) { Notice("端口已保存。该组连接后会自动放行。"); return; }
            try { await ApplyPorts(); Notice("端口已放行，仅作用于这个联机组。"); }
            catch (Exception error) { Notice("端口已保存，Windows 防火墙暂未放行：" + error.GetBaseException().Message, true); }
        }

        private async Task Role(bool host)
        {
            var room = current;
            bool before = room.isHost;
            room.isHost = host;
            try { store.Save(); } catch { room.isHost = before; throw; }
            if (!host) verifiedIngress.Remove(room);
            if (exchanges.TryGetValue(room, out var exchange))
                exchange.Observe(links?.Reachable(node?.IP) ?? Array.Empty<PeerStatus>(), host ? PeerRole.Host : PeerRole.Guest);
            if (host) await ApplyPorts();
            else if (applied.Length != 0) { await Task.Run(() => engine.RemoveGameRules(room)); applied = new string[0]; }
            Notice(host ? "已设为主机。开游戏后使用本组端口。" : "已设为客机。已保存的端口配置可在切回主机时恢复。");
        }

        private async Task Probe(string address)
        {
            var targets = address.Length > 0 ? discovery.Nodes.Where(entry => entry.address == address).ToArray() : discovery.Nodes.Where(entry => entry.enabled).ToArray();
            if (targets.Length == 0) throw new IOException("请选择一个节点，或先启用要批量测试的节点。");
            await PrepareEngine();
            foreach (var target in targets) publicTests[target.address] = "正在测试 EasyTier 握手…";
            Render();
            using (var slots = new SemaphoreSlim(4))
            {
                await Task.WhenAll(targets.Select(async target => {
                    await slots.WaitAsync();
                    try { publicTests[target.address] = await Task.Run(() => engine.TestNode(target.address)); }
                    catch (Exception error) { publicTests[target.address] = error.GetBaseException().Message; }
                    finally { slots.Release(); Render(); }
                }));
            }
            Notice("公共节点测试完成。设备直连延迟可以在联机组内测试。");
        }

        private async Task Receive(Dictionary<string, object> data)
        {
            if (data == null) return;
            string action = Read(data, "action");
            switch (action)
            {
                case "windowMinimize": WindowState = FormWindowState.Minimized; return;
                case "windowMaximize": WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; SendWindowState(); return;
                case "windowClose": Close(); return;
            }
            if (action == "cancel") { download?.Cancel(); return; }
            if (busy) return;
            if (action == "clipboard") { Emit(new { type = "clipboard", value = Clipboard.ContainsText() ? Clipboard.GetText() : "" }); return; }
            string value = Read(data, "value");
            bool independent = new[] { "ready", "new", "paste", "select", "showRooms", "showNodes", "showDiagnostics", "diagnosticBasic", "diagnosticFull", "diagnosticRepair", "diagnosticCopy", "diagnosticSave", "showRecovery", "recoverRoom", "releaseRoom", "nodeSave", "nodeCopy", "nodeToggle", "nodeRemove", "nodeTest", "nodeTestAll" }.Contains(action);
            if (!independent && current == null) return;

            busy = true;
            Notice();
            Render();
            try
            {
                switch (action)
                {
                    case "ready":
                        SendWindowState();
                        peerTimer.Start();
                        await Refresh(true);
                        foreach (var room in store.Rooms.Where(entry => entry != current && entry.rpcPort != 0))
                        {
                            var live = await Task.Run(() => engine.Live(room));
                            if (live != null)
                            {
                                await StartExchange(room, live);
                                if (room.isHost)
                                {
                                    var rules = await Task.Run(() => engine.Rules(room));
                                    var exchange = exchanges[room];
                                    exchange.Observe(Array.Empty<PeerStatus>(), PeerRole.Host);
                                    PublishPorts(room, rules);
                                }
                            }
                        }
                        break;
                    case "showNodes": page = "nodes"; break;
                    case "showDiagnostics":
                        page = "diagnostics";
                        if (diagnosticReport.Length == 0)
                        {
                            string[] names = diagnostics.CheckNames();
                            Emit(new { type = "diagnostics", names, states = Enumerable.Repeat("waiting", names.Length).ToArray(), percent = 0 });
                        }
                        break;
                    case "diagnosticBasic":
                    case "diagnosticFull":
                    case "diagnosticRepair":
                        await RunDiagnostics(action != "diagnosticBasic", action == "diagnosticRepair"); break;
                    case "diagnosticCopy": if (diagnosticReport.Length > 0) { Clipboard.SetText(diagnosticReport); Notice("诊断报告已复制。"); } break;
                    case "diagnosticSave": if (diagnosticReport.Length > 0) Diagnostics.Save(this, diagnosticReport); break;
                    case "showRecovery": page = "recovery"; recoverable = await Task.Run(() => recovery.Find()); break;
                    case "recoverRoom":
                    case "releaseRoom":
                        var entry = recoverable.SingleOrDefault(item => item.Room.name == value);
                        if (entry == null) break;
                        if (action == "recoverRoom")
                        {
                            Select(await Task.Run(() => recovery.Restore(entry)));
                            await Refresh(true);
                            page = "rooms";
                            Notice("已恢复「" + current.label + "」。");
                        }
                        else
                        {
                            await Task.Run(() => recovery.Release(entry));
                            recoverable = await Task.Run(() => recovery.Find());
                            Notice("已清理该组的连接和防火墙规则。");
                        }
                        break;
                    case "showRooms": page = "rooms"; break;
                    case "select":
                        var target = store.Rooms.FirstOrDefault(x => x.name == value);
                        if (target != null) { page = "rooms"; Select(target); await Refresh(true); }
                        break;
                    case "new": page = "rooms"; Select(store.Create(value, engine.OccupiedSubnets())); Notice("联机组已创建。"); break;
                    case "paste":
                        var invitation = Store.Decode(value, "联机组");
                        page = "rooms"; Select(store.Add(invitation)); await Refresh(true); Notice("邀请码已导入，本机默认为客机。"); break;
                    case "nodeSave":
                        string previous = Read(data, "previous");
                        discovery.Set(previous, Read(data, "address"), Read(data, "label"));
                        publicTests.Remove(previous); Notice("已保存公共节点。联机组下次连接时会使用更新后的节点列表。"); break;
                    case "nodeToggle": discovery.Toggle(value); Notice("已更新启用状态。下次连接联机组时生效。"); break;
                    case "nodeCopy": if (discovery.Nodes.Any(x => x.address == value)) { Clipboard.SetText(value); Notice("公共节点地址已复制。"); } break;
                    case "nodeRemove": discovery.Remove(value); publicTests.Remove(value); Notice("已移除公共节点。"); break;
                    case "nodeTest": await Probe(value); break;
                    case "nodeTestAll": await Probe(""); break;
                    case "latency":
                        if (links == null || !links.Reachable(node?.IP).Any(peer => peer.ipv4 == value)) throw new IOException("请先建立直连，再测试该设备的延迟。");
                        measurements[value] = "正在采样…"; Render();
                        try { measurements[value] = await Task.Run(() => engine.Latency(current, value)); }
                        catch { measurements.Remove(value); throw; }
                        break;
                    case "copyPeer":
                        if (links != null && links.Reachable(node?.IP).Any(peer => peer.ipv4 == value))
                        { Clipboard.SetText(value); Notice("已复制对端的组内 IP。"); }
                        break;
                    case "copyHostEndpoint":
                    case "copyHostIpPort":
                        if (!Int32.TryParse(Read(data, "port"), out int connectionPort)) throw new InvalidDataException("端口无效。");
                        await CopyHostEndpoint(value, connectionPort, action == "copyHostEndpoint");
                        break;
                    case "directEndpoint":
                        await Task.Run(() => engine.AddDirectPeer(current, value));
                        await Refresh(false);
                        Notice("已添加对端地址，正在尝试直连。请查看对端状态。"); break;
                    case "testGameTcp":
                        if (!Int32.TryParse(Read(data, "port"), out int targetPort)) throw new InvalidDataException("请输入有效的 TCP 端口。");
                        Notice("正在尝试连接游戏 TCP 端口…");
                        await Task.Run(() => engine.TestGameTcp(current, value, targetPort));
                        Notice("TCP 端口可连接：" + value + ":" + targetPort + "。可以继续在游戏内测试加入。"); break;
                    case "checkIngress":
                        if (!Int32.TryParse(Read(data, "port"), out int publicPort)) throw new InvalidDataException("请输入公网 TCP 端口。");
                        await CheckIngress(value, publicPort);
                        break;
                    case "invite": Clipboard.SetText(Store.Invite(current)); Notice("邀请码已复制。它包含本组的入组密钥，请仅发给需要入组的设备。"); break;
                    case "address": if (node != null) { Clipboard.SetText(node.IP); Notice("本机联机地址已复制。"); } break;
                    case "rename":
                        var old = current.label;
                        var oldShared = current.sharedName;
                        current.label = Store.Label(value);
                        if (current.createdHere == true) current.sharedName = current.label;
                        try { store.Save(); } catch { current.label = old; current.sharedName = oldShared; throw; }
                        Notice("组名已更新。"); break;
                    case "note":
                        var oldNote = current.note;
                        current.note = Store.Note(value);
                        try { store.Save(); } catch { current.note = oldNote; throw; }
                        Notice("本机备注已更新。"); break;
                    case "delete":
                        await Task.Run(() => engine.Delete(current)); RemoveExchange(current); verifiedIngress.Remove(current); Select(store.Rooms.FirstOrDefault()); await Refresh(true); Notice("联机组已删除。"); break;
                    case "connect":
                        if (!Int32.TryParse(Read(data, "seat"), out int seat)) throw new InvalidDataException("请输入本机编号。");
                        await Connect(seat); break;
                    case "host": await Role(true); break;
                    case "guest": await Role(false); break;
                    case "refresh": await Refresh(true); await ApplyPorts(); Notice("已刷新对端设备和端口状态。"); break;
                    case "ports": await SavePorts(value, Read(data, "protocol")); break;
                    case "remove":
                        var protocol = Read(data, "protocol");
                        if (!Int32.TryParse(Read(data, "port"), out int port)) break;
                        var plan = current.ports.FirstOrDefault(x => x.port == port && x.protocol == protocol);
                        if (plan == null) break;
                        string name = Ports.Name(plan);
                        await Task.Run(() => engine.RemoveRule(current, name));
                        current.ports.Remove(plan);
                        try { store.Save(); } catch { current.ports.Add(plan); throw; }
                        applied = applied.Where(x => x != name).ToArray();
                        PublishPorts(current, applied);
                        Notice("端口已移除。"); break;
                }
            }
            catch (OperationCanceledException) { Notice("组件准备已取消。", true); }
            catch (Exception error) { if (action == "connect") Notice(error.GetBaseException().Message + " 可在左侧诊断查看详情。", true); else Notice(error.GetBaseException().Message, true); }
            finally { busy = false; Render(); }
        }

        private async Task<string> RepairLog()
        {
            try { return await Repair.OpenConsole(store); }
            catch (Exception error) { return "修复未能完成：" + error.GetBaseException().Message; }
        }

        private async Task RunDiagnostics(bool full, bool repair)
        {
            string log = null;
            diagnosticReport = "";
            string browser = Browser.Environment.BrowserVersionString;
            if (repair)
            {
                string[] names = diagnostics.CheckNames();
                Emit(new { type = "diagnostics", names, states = Enumerable.Repeat("waiting", names.Length).ToArray(), percent = -1 });
                Notice("管理员命令提示符正在配置环境。结束后将自动运行完整诊断。");
                log = await RepairLog();
            }
            Notice(full ? "正在检查网卡、防火墙和公共节点…" : "正在检查本机环境…");
            IProgress<object> updates = new Progress<object>(Emit);
            var probeResults = new Dictionary<string, string>();
            var publicResult = VerifiedIngress();
            string outside = publicResult == null ? null : publicResult.Endpoint + " · " + publicResult.Observer +
                " · " + publicResult.Checked.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            if (current != null && exchanges.TryGetValue(current, out var exchange))
                foreach (var peer in links?.Reachable(node?.IP) ?? Array.Empty<PeerStatus>()) probeResults[peer.ipv4] = exchange.State(peer.ipv4);
            diagnosticReport = await Task.Run(() => diagnostics.Run(current, full, browser,
                progress: (names, states, percent) => updates.Report(new { type = "diagnostics", names, states, percent }), repairLog: log,
                probeState: ip => probeResults.TryGetValue(ip, out string state) ? state : "waiting", ingress: outside));
            Notice("诊断完成，可以复制或导出报告。");
        }
    }
}
