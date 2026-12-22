using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace GameLink
{
    internal static class WebSmoke
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { internal int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
        [STAThread]
        private static void Main(string[] args)
        {
            Desktop.ConfigureResources();
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE gamelink.local\" --no-proxy-server");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Run(args[0], args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Run(string path, string archive, string lan)
        {
            var store = new Store(path);
            Room alpha = store.Create("联机组 A · 服务器", Array.Empty<string>());
            Room beta = store.Create("联机组 B", Array.Empty<string>());
            for (int i=0;i<15;i++) store.Create("联机组 Z" + i, Array.Empty<string>());
            using (var app = new Workbench(store))
            {
                app.StartPosition = FormStartPosition.Manual;
                app.Location = new Point(-22000, -22000);
                app.Shown += async (_, __) => {
                    string result;
                    try
                    {
                        for (int i=0; i<1000 && app.Browser == null; i++) await Task.Delay(200);
                        Check(app.Browser != null, "The fixed WebView2 runtime did not start.");
                        var browser = Process.GetProcessById((int)app.Browser.BrowserProcessId);
                        string expectedPrefix = Path.Combine(path, "webview2-fixed-" + OfflineRuntime.Version + "-x64") + Path.DirectorySeparatorChar;
                        Check(browser.MainModule.FileName.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase), "WebView2 started from another installation.");
                        Check(new Engine(store).Installed, "EasyTier was not extracted from the sidecar archive.");
                        await Task.Run(() => TestPeerExchange(store));
                        await Task.Run(TestLatePeerAndRecovery);
                        await Task.Run(TestPortUpdates);
                        TestPublicVerification();
                        await TestResourceFallback(path);
                        await Task.Run(() => TestRoomRecovery(path));
                        await Wait(app, "$('roomName').textContent.includes('服务器') && !$('savePort').disabled");
                        await Wait(app, "Array.from(document.querySelector('.connect-row').children).map(x=>Math.round(x.getBoundingClientRect().top)).filter((x,i,a)=>a.indexOf(x)===i).length===3");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=rename]').click(); $('nameInput').value='光铄与46 🌤'; $('submitDialog').click();");
                        await Wait(app, "$('roomName').textContent.includes('光铄与46') && !$('savePort').disabled");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=note]').click(); $('nameInput').value='私有备注'; $('submitDialog').click();");
                        await Wait(app, "$('groupNote').textContent==='私有备注' && !$('savePort').disabled");
                        var original = new Store(path).Rooms.Single(r => r.name == alpha.name);
                        var clone = Store.Decode(Store.Invite(original), "unused");
                        Check(clone.label == original.label && clone.note.Length == 0, "Invitation did not preserve the creator name or exposed a private note.");
                        clone.label = "客机自定义";
                        Check(Store.Decode(Store.Invite(clone), "unused").label == original.label, "A guest rename changed the creator's published name.");
                        await app.Browser.ExecuteScriptAsync("$('diagnosticsNav').click();");
                        await Wait(app, "!$('diagnosticsPage').hidden && $('diagChecks').querySelectorAll('.check-dot.waiting').length >= 10 && !$('diagnosticsNav').disabled");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=diagnosticBasic]').click();");
                        await Wait(app, "$('diagnosticReport').textContent.includes('EasyTier 主程序和管理客户端') && $('diagnosticReport').textContent.includes('邀请码可往返解析') && !$('diagSave').disabled");
                        await Wait(app, "$('diagProgress').value===100 && $('diagChecks').querySelector('.check-dot.ok') && $('diagChecks').querySelector('.check-dot.waiting')");
                        await app.Browser.ExecuteScriptAsync("$('recoveryNav').click();");
                        await Wait(app, "!$('recoveryPage').hidden && $('recoveryList').textContent.includes('没有找到可恢复的组')");
                        await app.Browser.ExecuteScriptAsync("$('roomsNav').click();");
                        await Wait(app, "!$('workspace').hidden && !$('savePort').disabled");
                        await app.Browser.ExecuteScriptAsync(@"{
                            let original = session.room;
                            const fixture = {...original, ip:'10.54.31.1',link:{code:'ABC123',nat:'Symmetric',discovery:['Test discovery'],listenPort:42001,members:[
                                {ip:'10.54.31.2',direct:false,name:'Found',nat:'Symmetric'},
                                {ip:'10.54.31.3',direct:true,name:'Direct',rtt:'5.1 ms',probe:'ok',role:'guest'},
                                {ip:'10.54.31.1',direct:true,conflict:true,name:'Conflict'}]}};
                            window.linkFixture=fixture;
                            window.makeLinkFixture=(host, ingress, members, ports) => render({...session,room:{...fixture,host,
                                link:{...fixture.link,members,ingress},ports:ports||[]}});
                            makeLinkFixture(true,null,[],[{port:6567,protocol:'TCP',applied:true}]);
                            window.restoreLinkFixture = () => render({...session,room:original});
                        }");
                        await Wait(app, "$('stateText').textContent==='等待客机' && $('roleHint').textContent.includes('稍后上线') && $('portList').textContent.includes('已放行')");
                        await app.Browser.ExecuteScriptAsync("$('verifyIngress').click()");
                        await Wait(app, "$('dialog').open && !$('ingressFields').hidden && $('ingressPort').value==='42001'");
                        await app.Browser.ExecuteScriptAsync("$('dialog').close(); makeLinkFixture(true,{endpoint:'8.8.8.8:42001',checkedAt:'12:00'},[]);");
                        await Wait(app, "$('stateText').textContent==='已创建连接' && $('ingressDetail').textContent.includes('8.8.8.8:42001')");
                        await app.Browser.ExecuteScriptAsync("makeLinkFixture(false,null,[{ip:'10.54.31.3',direct:true,probe:'ok',role:'guest'}]);");
                        await Wait(app, "$('stateText').textContent==='等待主机' && $('verifyIngress').hidden");
                        await app.Browser.ExecuteScriptAsync("makeLinkFixture(false,null,[{ip:'10.54.31.3',direct:true,probe:'ok',role:'host',ports:[{port:25565,protocol:'TCP'},{port:25565,protocol:'UDP'}]}]);");
                        await Wait(app, "$('stateText').textContent==='已连接' && $('hostPorts').textContent.includes('10.54.31.3:25565') && $('hostPorts').textContent.includes('TCP + UDP') && $('hostPorts').querySelectorAll('[data-action=copyHostEndpoint]').length===1");
                        await app.Browser.ExecuteScriptAsync("makeLinkFixture(false,null,[{ip:'10.54.31.3',direct:true,probe:'noReply',role:'host'}]);");
                        await Wait(app, "$('stateText').textContent==='等待主机' && $('peerList').textContent.includes('自动重试') && !$('hostPorts').querySelector('[data-action=copyHostEndpoint]')");
                        await app.Browser.ExecuteScriptAsync("render({...session,room:linkFixture});");
                        await Wait(app, "$('stateText').textContent==='已连接' && $('peerList').textContent.includes('已发现，未直连') && $('peerList').textContent.includes('互测通过') && $('peerList').textContent.includes('编号冲突') && $('peerList').querySelectorAll('[data-action=testGameTcp]').length===1");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=testGameTcp]').click()");
                        await Wait(app, "$('dialog').open && $('nameInput').type==='number' && $('dialogMessage').textContent.includes('10.54.31.3')");
                        await app.Browser.ExecuteScriptAsync("$('dialog').close(); restoreLinkFixture()");
                        Check(GetWindowRect(app.Handle, out WindowRect outer) && Math.Abs(app.PointToScreen(Point.Empty).Y - outer.Top) <= 1,
                            "The native caption still occupies the top of the client area.");
                        await Wait(app, "getComputedStyle(document.querySelector('.windowbar')).getPropertyValue('app-region').trim()==='drag' && getComputedStyle($('maximizeWindow')).getPropertyValue('app-region').trim()==='no-drag'");
                        await Wait(app, "getComputedStyle(document.body).backgroundColor==='rgb(241, 247, 254)'");
                        await Wait(app, "!$('notice').classList.contains('error')");
                        await app.Browser.ExecuteScriptAsync("$('portEntry').value='54312,54313'; $('protocol').value='UDP'; $('savePort').click();");
                        await Wait(app, "$('portList').textContent.includes('54312') && $('portList').textContent.includes('54313') && $('portList').textContent.includes('待放行') && !$('savePort').disabled");
                        var persisted = new Store(path).Rooms.Single(r => r.name == alpha.name).ports;
                        Check(persisted.Count == 2 && persisted.All(p => p.protocol == "UDP"), "Disconnected port plans did not persist.");

                        await app.Browser.ExecuteScriptAsync("$('guestRole').click();");
                        await Wait(app, "$('guestRole').getAttribute('aria-pressed')==='true' && !$('savePort').disabled");
                        await app.Browser.ExecuteScriptAsync("$('portEntry').value='54314'; $('protocol').value='TCP'; $('savePort').click();");
                        await Wait(app, "$('portList').textContent.includes('54314') && $('portList').textContent.includes('待切换主机') && !$('savePort').disabled");
                        await app.Browser.ExecuteScriptAsync("$('hostRole').click();");
                        await Wait(app, "$('hostRole').getAttribute('aria-pressed')==='true' && !$('savePort').disabled");

                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-port=\"54314\"]').click(); $('submitDialog').click();");
                        await Wait(app, "!$('portList').textContent.includes('54314') && !$('savePort').disabled");
                        Check(new Store(path).Rooms.Single(r => r.name == beta.name).ports.Count == 0, "Port plans changed another room.");
                        await app.Browser.ExecuteScriptAsync("const list=$('portList').querySelector('ul'); for(let i=0;i<15;i++){const row=list.firstElementChild.cloneNode(true);row.classList.add('scroll-fixture');row.querySelector('.port-number').textContent=54330+i;list.append(row);}");
                        await Wait(app,"document.querySelector('main').scrollHeight > document.querySelector('main').clientHeight && document.scrollingElement.scrollHeight === document.scrollingElement.clientHeight && document.querySelector('main').getBoundingClientRect().right <= innerWidth - 8");
                        await Wait(app,"getComputedStyle(document.querySelector('main'),'::-webkit-scrollbar').width==='7px' && getComputedStyle(document.querySelector('main'),'::-webkit-scrollbar-track').backgroundColor==='rgba(0, 0, 0, 0)' && getComputedStyle(document.querySelector('main'),'::-webkit-scrollbar-thumb').backgroundColor==='rgb(152, 189, 219)'");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('main').scrollTop=125");
                        await Wait(app,"document.querySelector('main').scrollTop===125 && document.querySelector('.shell').scrollTop===0 && document.querySelector('.windowbar').getBoundingClientRect().top===0");
                        await Capture(app,Path.Combine(path,"scroll-wide.png"));
                        app.ClientSize=new Size(440,700);
                        await Wait(app,"document.querySelector('.shell').scrollHeight > document.querySelector('.shell').clientHeight && getComputedStyle(document.querySelector('main')).overflowY==='visible' && document.querySelector('.shell').getBoundingClientRect().right <= innerWidth - 6");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('.shell').scrollTop=260");
                        await Wait(app,"document.querySelector('.shell').scrollTop===260 && document.querySelector('.windowbar').getBoundingClientRect().top===0 && document.scrollingElement.scrollHeight===document.scrollingElement.clientHeight");
                        await Capture(app,Path.Combine(path,"scroll-narrow.png"));
                        await app.Browser.ExecuteScriptAsync("document.querySelectorAll('.scroll-fixture').forEach(row=>row.remove()); document.querySelector('.shell').scrollTop=0; document.querySelector('main').scrollTop=0;");
                        foreach (var dimensions in new[] { new Size(1160,760), new Size(780,760), new Size(440,700) })
                        {
                            app.ClientSize = dimensions;
                            await Task.Delay(250);
                            await Wait(app,"document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1");
                            await Wait(app,"document.querySelector('.rail').scrollHeight <= document.querySelector('.rail').clientHeight + 1 && $('groups').options.length === 17");
                            await Capture(app,Path.Combine(path,"viewport-" + dimensions.Width + ".png"));
                        }
                        app.ClientSize = new Size(900,740);
                        app.PageZoom=1.5;
                        await Task.Delay(400);
                        await Wait(app,"innerWidth < 760 && document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1");
                        await Capture(app, Path.Combine(path,"zoom150.png"));
                        app.PageZoom=1; app.ClientSize = new Size(1160,760);
                        await app.Browser.ExecuteScriptAsync("$('nodesNav').click();");
                        await Wait(app,"!$('nodesPage').hidden && $('nodeList').textContent.includes('DreamLife')");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=nodeAdd]').click(); $('nodeAddress').value='udp://127.0.0.1:9'; $('nodeLabel').value='本地测试'; $('submitDialog').click();");
                        await Wait(app,"$('nodeList').textContent.includes('本地测试') && !$('nodesNav').disabled");
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=nodeToggle][data-value=\"udp://127.0.0.1:9\"]').click();");
                        await Wait(app,"$('nodeList').textContent.includes('已停用') && !$('nodesNav').disabled");
                        Check(new Discovery(path).Nodes.Single(x => x.label=="本地测试").enabled==false,"Node toggle did not persist.");
                        await Capture(app, Path.Combine(path,"nodes.png"));
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=nodeRemove][data-value=\"udp://127.0.0.1:9\"]').click(); $('submitDialog').click();");
                        await Wait(app,"!$('nodeList').textContent.includes('本地测试') && !$('nodesNav').disabled");
                        if (archive != null)
                        {
                            File.Copy(archive,Path.Combine(path,Engine.ArchiveName),true);
                            await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=nodeTest]').click();");
                            await Wait(app,"$('nodeList').textContent.includes('握手成功') && !$('nodesNav').disabled");
                            await Task.Run(() => TestLatency(store, alpha, lan));
                        }
                        app.Hide();
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=windowMinimize]').click()");
                        await CheckWindowState(app, FormWindowState.Minimized);
                        app.WindowState = FormWindowState.Normal;
                        await app.Browser.ExecuteScriptAsync("$('maximizeWindow').click()");
                        await CheckWindowState(app, FormWindowState.Maximized);
                        await app.Browser.ExecuteScriptAsync("$('maximizeWindow').click()");
                        await CheckWindowState(app, FormWindowState.Normal);
                        await Wait(app, "document.querySelector('.windowbar').getBoundingClientRect().height===30");
                        app.Show();
                        await app.Browser.ExecuteScriptAsync("document.querySelector('[data-action=windowClose]').click()");
                        for (int i = 0; i < 30 && !app.TrayVisible; i++) await Task.Delay(50);
                        Check(app.TrayVisible && !app.Visible && !app.IsDisposed, "Closing the window did not keep GameLink running in the tray.");
                        app.RestoreFromTray();
                        Check(!app.TrayVisible && app.Visible, "Restoring GameLink did not reopen the same window.");
                        result = "PASS: live port sync, domain copy controls, link recovery, 30 px title bar, tray hide and restore, diagnostics and UI.";
                    }
                    catch (Exception e) { result="FAIL: "+e; }
                    File.WriteAllText(Path.Combine(path,"result.txt"),result,Store.Utf8);
                    app.ExitApplication();
                };
                Application.Run(app);
            }
        }

        private static async Task Capture(Workbench app, string path)
        {
            using (var output = File.Create(path)) await app.Browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, output);
        }

        private static async Task Wait(Workbench app, string test)
        {
            Check(app.Browser != null,"WebView2 failed to initialize.");
            for (int i=0;i<110;i++)
            {
                string answer = await app.Browser.ExecuteScriptAsync("Boolean(" + test + ")");
                if (answer == "true") return;
                await Task.Delay(200);
            }
            string notice = await app.Browser.ExecuteScriptAsync("document.querySelector('#notice')?.textContent");
            throw new Exception("Waiting for " + test + "; notice was " + notice);
        }

        private static void Check(bool result, string issue) { if (!result) throw new Exception(issue); }

        private static async Task CheckWindowState(Workbench app, FormWindowState expected)
        {
            for (int i=0; i<25 && app.WindowState != expected; i++) await Task.Delay(50);
            Check(app.WindowState == expected, "Title-bar command did not set " + expected + ".");
        }

        private static int Port()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try { listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        private static void TestRoomRecovery(string path)
        {
            string config = Path.Combine(path, "recovery-test-config");
            string runtime = Path.Combine(path, "recovery-test-runtime");
            var initial = new Store(config, path, runtime);
            var saved = initial.Create("恢复样例", Array.Empty<string>());
            saved.note = "持久备注";
            initial.Save();
            File.Delete(Path.Combine(config, "rooms.json"));
            var reopened = new Store(config, path, runtime);
            var engine = new Engine(reopened);
            var recovery = new RoomRecovery(reopened, engine);
            var restored = recovery.Restore(recovery.Find().Single());
            Check(restored.name == saved.name && restored.note == "持久备注", "Room backup did not survive deleting rooms.json.");

            var orphan = new Room { name = "gamelink-" + Guid.NewGuid().ToString("N"), label = "遗留组", subnet = "10.143.212",
                secret = Store.Hex(Store.RandomBytes(32)), seat = 1, rpcPort = Port(), listenPort = Port(), isHost = true };
            string toml = Path.Combine(runtime, orphan.name + ".toml");
            File.WriteAllText(toml, Engine.Toml(orphan, Array.Empty<string>()), Store.Utf8);
            string binary = Path.Combine(path, "easytier-windows-x86_64", "easytier-core.exe");
            var setup = new ProcessStartInfo(binary, "--config-file \"" + toml + "\" --rpc-portal 127.0.0.1:" + orphan.rpcPort + " --no-tun --no-listener") {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var child = Process.Start(setup))
            {
                child.OutputDataReceived += (_, __) => { }; child.ErrorDataReceived += (_, __) => { };
                child.BeginOutputReadLine(); child.BeginErrorReadLine();
                try
                {
                    bool Listening() => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == orphan.rpcPort);
                    for (int attempt = 0; attempt < 30 && !Listening(); attempt++) System.Threading.Thread.Sleep(200);
                    Check(Listening(), "Orphan fixture did not acquire its port.");
                    var hit = recovery.Find().Single(item => item.Room.name == orphan.name);
                    Check(hit.Running && hit.Room.rpcPort == orphan.rpcPort, "Recovery did not identify an orphan worker.");
                    recovery.Release(hit);
                    Check(child.WaitForExit(5000) && !Listening() && !File.Exists(toml), "Recovery did not stop the owned process and release its port.");
                    Check(recovery.Find().All(item => item.Room.name != orphan.name), "Released room returned in a subsequent scan.");
                }
                finally { if (!child.HasExited) child.Kill(); }
            }
        }

        private static void TestPeerExchange(Store store)
        {
            var local = new PeerStatus { ipv4 = "127.0.0.1", id = "a", cost = "Local" };
            var remote = new PeerStatus { ipv4 = "127.0.0.2/24", id = "b", cost = "relay(2)" };
            var infrastructure = new PeerStatus { ipv4 = "", id = "discovery", cost = "p2p" };
            var status = LinkStatus.Summarize(new[] { local, remote, infrastructure }, "127.0.0");
            Check(status.Local == local && status.Members.Single() == remote && status.Infrastructure.Single() == infrastructure &&
                status.Reachable("127.0.0.1").Length == 0, "A discovered member was hidden or mistaken for a direct connection.");
            remote.cost = "p2p";
            Check(status.Reachable(local.ipv4).Single() == remote, "The direct member was not recognized.");
            var duplicate = new PeerStatus { ipv4 = remote.ipv4, id = "duplicate", cost = "p2p" };
            Check(LinkStatus.Summarize(new[] { local, remote, duplicate }, "127.0.0").Reachable(local.ipv4).Length == 0,
                "Conflicting virtual IP addresses were treated as reachable.");
            using (var first = new PeerExchange(local.ipv4, "test-network", () => { }))
            using (var second = new PeerExchange(remote.ipv4, "test-network", () => { }))
            {
                Check(first.Error == null && second.Error == null, "Failed to bind test UDP addresses: " + first.Error + " / " + second.Error);
                first.Observe(status.Reachable(local.ipv4), PeerRole.Host);
                second.Observe(new[] { local }, PeerRole.Guest);
                for (int i = 0; i < 15 && (first.State(remote.ipv4) != "ok" || second.State(local.ipv4) != "ok"); i++)
                {
                    first.Receive();
                    second.Receive();
                    System.Threading.Thread.Sleep(50);
                }
                Check(first.State(remote.ipv4) == "ok" && second.State(local.ipv4) == "ok", "Both directions must receive matching acknowledgement packets.");
                Check(first.RoleOf(remote.ipv4) == PeerRole.Guest && second.RoleOf(local.ipv4) == PeerRole.Host, "Both devices must learn the other device's advertised role.");
                first.Observe(Array.Empty<PeerStatus>(), PeerRole.Host);
                Check(first.State(remote.ipv4) == "waiting", "A departed peer retained its previous result.");
            }
            using (var first = new PeerExchange(local.ipv4, "one-room", () => { }))
            using (var second = new PeerExchange(remote.ipv4, "another-room", () => { }))
            {
                first.Observe(new[] { remote }, PeerRole.Host);
                second.Observe(new[] { local }, PeerRole.Guest);
                first.Receive(); second.Receive(); first.Receive();
                Check(first.State(remote.ipv4) != "ok" && second.State(local.ipv4) != "ok", "An announcement from another room was accepted.");
            }
            var engine = new Engine(store);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Check(engine.CheckGameBinding("127.0.0.2", port, "TCP").Contains("127.0.0.1"), "Wrong address should be reported.");
                Check(engine.CheckGameBinding("127.0.0.1", port, "TCP") == "正在监听组内 IPv4", "The correct bind address was not recognized.");
            }
            finally { listener.Stop(); }
        }

        private static void TestPublicVerification()
        {
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            string Observed(string source) => new PublicReachability("8.8.8.8", 42001)
                .SuccessfulNode((System.Collections.Generic.Dictionary<string, object>)json.DeserializeObject(source));
            Check(Observed("{\"probe\":[{\"address\":\"8.8.8.8\",\"time\":0.021}]}") == "probe", "Valid outside TCP connection was rejected.");
            Check(Observed("{\"probe\":[{\"address\":\"8.8.8.8\",\"error\":\"Timeout\"}]}") == null &&
                Observed("{\"probe\":[{\"address\":\"1.1.1.1\",\"time\":0.021}]}") == null &&
                Observed("{\"probe\":null}") == null, "An unverified or unrelated public TCP result was accepted.");
            foreach (string address in new[] { "127.0.0.1", "192.168.1.1", "100.64.0.1", "fe80::2", "fc00::1", "2001:db8::1" })
            {
                bool rejected = false;
                try { new PublicReachability(address, 42001); }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected, "An address without a public route was accepted: " + address);
            }
        }

        private static void TestPortUpdates()
        {
            var first = new PeerStatus { ipv4 = "127.0.0.1", id = "port-host" };
            var second = new PeerStatus { ipv4 = "127.0.0.2", id = "port-guest" };
            TimeSpan time = TimeSpan.Zero;
            using (var host = new PeerExchange(first.ipv4, "ports-test", () => { }, () => time))
            using (var guest = new PeerExchange(second.ipv4, "ports-test", () => { }, () => time))
            {
                void Pump(Func<bool> done, bool poll)
                {
                    for (int i = 0; i < 50 && !done(); i++)
                    {
                        host.Receive();
                        guest.Receive();
                        if (poll)
                        {
                            time += TimeSpan.FromMilliseconds(300);
                            guest.Observe(new[] { first }, PeerRole.Guest);
                            host.Observe(new[] { second }, PeerRole.Host);
                        }
                        System.Threading.Thread.Sleep(20);
                    }
                    Check(done(), "The expected port snapshot was not received.");
                }
                var a = new PortPlan { port = 25565, protocol = "TCP" };
                var b = new PortPlan { port = 19132, protocol = "UDP" };
                host.Observe(new[] { second }, PeerRole.Host);
                host.PublishPorts(new[] { a });
                guest.Observe(new[] { first }, PeerRole.Guest);
                Pump(() => guest.RemotePorts(first.ipv4)?.SingleOrDefault()?.port == a.port, true);
                host.PublishPorts(new[] { b });
                Pump(() => guest.RemotePorts(first.ipv4)?.SingleOrDefault()?.protocol == "UDP", false);
                host.PublishPorts(Array.Empty<PortPlan>());
                Pump(() => guest.RemotePorts(first.ipv4)?.Length == 0, false);

                guest.Observe(Array.Empty<PeerStatus>(), PeerRole.Guest);
                Check(guest.RemotePorts(first.ipv4) == null, "A departed host's port list was retained.");
                guest.Observe(new[] { first }, PeerRole.Guest);
                Pump(() => guest.RemotePorts(first.ipv4)?.Length == 0, true);
            }
        }

        private static void TestLatePeerAndRecovery()
        {
            var local = new PeerStatus { ipv4 = "127.0.0.1", id = "a" };
            var remote = new PeerStatus { ipv4 = "127.0.0.2", id = "b" };
            TimeSpan now = TimeSpan.Zero;
            using (var host = new PeerExchange(local.ipv4, "late-peer-test", () => { }, () => now))
            {
                host.Observe(Array.Empty<PeerStatus>(), PeerRole.Host);
                now += TimeSpan.FromHours(6);
                host.Observe(Array.Empty<PeerStatus>(), PeerRole.Host);
                host.Observe(new[] { remote }, PeerRole.Host);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    now += TimeSpan.FromSeconds(3);
                    host.Receive();
                    host.Observe(new[] { remote }, PeerRole.Host);
                }
                Check(host.State(remote.ipv4) == "noReply", "The initial unanswered probe was not reported.");
                using (var guest = new PeerExchange(remote.ipv4, "late-peer-test", () => { }, () => now))
                {
                    Check(guest.Error == null, "The delayed guest could not open its probe socket.");
                    now += TimeSpan.FromSeconds(20);
                    host.Observe(new[] { remote }, PeerRole.Host);
                    guest.Observe(new[] { local }, PeerRole.Guest);
                    void ExchangeReplies()
                    {
                        for (int i = 0; i < 20; i++)
                        {
                            host.Receive();
                            guest.Receive();
                            if (host.State(remote.ipv4) == "ok" && guest.State(local.ipv4) == "ok") break;
                            System.Threading.Thread.Sleep(50);
                        }
                    }
                    ExchangeReplies();
                    Check(host.State(remote.ipv4) == "ok" && guest.State(local.ipv4) == "ok", "The late guest did not recover after the initial retry burst.");

                    now += TimeSpan.FromSeconds(26);
                    host.Observe(new[] { remote }, PeerRole.Host);
                    Check(host.State(remote.ipv4) == "noReply", "A stale probe incorrectly remained connected.");
                    guest.Observe(new[] { local }, PeerRole.Guest);
                    ExchangeReplies();
                    Check(host.State(remote.ipv4) == "ok" && guest.State(local.ipv4) == "ok", "Direct connectivity did not recover after an interruption.");
                }
            }
        }

        private static async Task TestResourceFallback(string path)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string name = "test-" + Guid.NewGuid().ToString("N") + ".dat";
            string sidecar = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "resources", name);
            string destination = Path.Combine(path, name);
            byte[] payload = System.Text.Encoding.ASCII.GetBytes("GameLink resource fallback regression test");
            File.WriteAllText(sidecar, "invalid companion file");
            var server = Task.Run(async () => {
                using (var peer = await listener.AcceptTcpClientAsync())
                using (var stream = peer.GetStream())
                {
                    var request = new byte[4096];
                    await stream.ReadAsync(request, 0, request.Length);
                    var header = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, 0, header.Length);
                    await stream.WriteAsync(payload, 0, payload.Length);
                }
            });
            try
            {
                string address = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/resource";
                using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    await OfflineRuntime.Acquire(name, address, destination, "测试资源", Store.Hex(Store.Hash(payload)), new Progress<DownloadUpdate>(), timeout.Token);
                await server;
                Check(File.ReadAllBytes(destination).SequenceEqual(payload), "Verified fallback did not replace a corrupt companion file.");
            }
            finally { listener.Stop(); File.Delete(sidecar); if (File.Exists(destination)) File.Delete(destination); }
        }

        private static Process Core(Store store, Room room, string ip, int management, string transport)
        {
            string binary = Path.Combine(store.Root,"easytier-windows-x86_64","easytier-core.exe");
            var process=Process.Start(new ProcessStartInfo(binary, "--no-tun --ipv4 " + ip + "/24 --hostname TestPeer" + management + " --network-name " + room.name + " --network-secret " + room.secret +
                " --p2p-only --disable-upnp --rpc-portal 127.0.0.1:" + management + " " + transport) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true });
            process.OutputDataReceived+=(_,e)=>{}; process.ErrorDataReceived+=(_,e)=>{};
            process.BeginOutputReadLine(); process.BeginErrorReadLine(); return process;
        }

        private static void TestLatency(Store store, Room room, string lan)
        {
            Check(Engine.IsStarting(new IOException("Rust error: Instance not found or API service not available")),"Transient startup errors are not recognized.");
            int link=Port(), rpc1=Port(), rpc2=Port();
            string endpoint="tcp://" + lan + ":" + link;
            using(var first=Core(store, room, room.subnet+".1",rpc1,"--listeners tcp://0.0.0.0:"+link))
            using(var second=Core(store, room, room.subnet+".2",rpc2,"--no-listener --peers "+endpoint))
            {
                var engine=new Engine(store);
                var peerConfig = new Room { rpcPort=rpc1, subnet=room.subnet };
                try
                {
                    for (int i=0;i<20;i++)
                    {
                        if (engine.Peers(peerConfig).Any(peer=>peer[0]==room.subnet+".2")) break;
                        System.Threading.Thread.Sleep(350);
                    }
                    string summary=engine.Latency(peerConfig,room.subnet+".2");
                    Check(summary.Contains("ms")&&summary.Contains("采样"),"No measured EasyTier peer RTT.");
                }
                finally { if (!first.HasExited) first.Kill(); if(!second.HasExited)second.Kill(); }
            }
        }
    }
}
