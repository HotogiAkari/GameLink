using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace GameLink
{
    internal sealed class PublicReachability
    {
        internal readonly IPAddress Address;
        internal readonly int Port;
        internal string Endpoint => (Address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + Address + "]" : Address.ToString()) + ":" + Port;
        private const string Server = "https://check-host.net/";

        internal PublicReachability(string address, int port)
        {
            if (!IPAddress.TryParse((address ?? "").Trim().TrimStart('[').TrimEnd(']'), out var ip) || !IsPublic(ip))
                throw new InvalidDataException("请输入用于接收外网连接的公网 IPv4 或 IPv6 地址。");
            if (port < 1 || port > 65535) throw new InvalidDataException("公网 TCP 端口须为 1 至 65535。");
            Address = ip;
            Port = port;
        }

        private static bool IsPublic(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return address.ScopeId == 0 && (bytes[0] & 0xe0) == 0x20 &&
                    !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8);
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            int a = bytes[0], b = bytes[1], c = bytes[2];
            return a > 0 && a < 224 && a != 10 && a != 127 &&
                !(a == 100 && b >= 64 && b <= 127) && !(a == 169 && b == 254) && !(a == 172 && b >= 16 && b <= 31) &&
                !(a == 192 && (b == 168 || (b == 0 && (c == 0 || c == 2)))) &&
                !(a == 198 && (b == 18 || b == 19 || (b == 51 && c == 100))) && !(a == 203 && b == 0 && c == 113);
        }

        internal async Task<string> Check()
        {
            using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
            using (var client = new HttpClient(handler))
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                var json = new JavaScriptSerializer();
                string query = "check-tcp?host=" + Uri.EscapeDataString(Endpoint) + "&max_nodes=2";
                try
                {
                    var started = json.DeserializeObject(await Read(client, query, limit.Token)) as Dictionary<string, object>;
                    if (started == null || !started.TryGetValue("nodes", out var source) ||
                        !(source is Dictionary<string, object> observers) || observers.Count == 0 ||
                        !started.TryGetValue("request_id", out var field) || !(field is string request) ||
                        !Regex.IsMatch(request, @"\A[a-zA-Z0-9_-]{1,64}\z"))
                        throw new IOException("外网探测服务未受理，这次没有得出可达结论。");

                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        await Task.Delay(1500, limit.Token);
                        var results = json.DeserializeObject(await Read(client, "check-result/" + request, limit.Token)) as Dictionary<string, object>;
                        string success = SuccessfulNode(results?.Where(entry => observers.ContainsKey(entry.Key))
                            .ToDictionary(entry => entry.Key, entry => entry.Value));
                        if (success != null) return success;
                        if (results != null && observers.Keys.All(name => results.TryGetValue(name, out var result) && result is object[]))
                            throw new IOException("探测节点未能连接该公网 TCP 端口。请检查公网地址、路由器端口映射和入站防火墙。");
                    }
                    throw new IOException("外网探测没有及时返回完整结果。");
                }
                catch (OperationCanceledException) { throw new TimeoutException("外网探测服务响应超时。"); }
                catch (HttpRequestException error) { throw new IOException("无法联系外网探测服务。", error); }
            }
        }

        internal string SuccessfulNode(Dictionary<string, object> results)
        {
            if (results == null) return null;
            foreach (var entry in results)
            {
                if (!(entry.Value is object[] rows)) continue;
                foreach (var row in rows.OfType<Dictionary<string, object>>())
                    if (!row.ContainsKey("error") && row.TryGetValue("address", out var rawAddress) &&
                        IPAddress.TryParse(rawAddress as string, out var reached) && reached.Equals(Address) &&
                        row.TryGetValue("time", out var rawTime) && Double.TryParse(Convert.ToString(rawTime, CultureInfo.InvariantCulture),
                            NumberStyles.Float, CultureInfo.InvariantCulture, out double time) && time >= 0)
                        return entry.Key;
            }
            return null;
        }

        private static async Task<string> Read(HttpClient client, string path, CancellationToken cancel)
        {
            using (var response = await client.GetAsync(Server + path, cancel))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
        }
    }
}
