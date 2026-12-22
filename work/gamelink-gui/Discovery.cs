using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace GameLink
{
    public sealed class PublicNode
    {
        public string address { get; set; }
        public string label { get; set; }
        public bool enabled { get; set; }
    }

    public sealed class PeerStatus
    {
        public string ipv4 { get; set; }
        public string hostname { get; set; }
        public string cost { get; set; }
        public string lat_ms { get; set; }
        public string loss_rate { get; set; }
        public string nat_type { get; set; }
        public string tunnel_proto { get; set; }
        public string id { get; set; }
    }

    internal sealed class LinkStatus
    {
        internal PeerStatus Local;
        internal PeerStatus[] Members = Array.Empty<PeerStatus>();
        internal PeerStatus[] Infrastructure = Array.Empty<PeerStatus>();
        internal PeerStatus[] Direct { get { return Members.Where(peer => IsDirect(peer)).ToArray(); } }

        internal bool HasConflict(PeerStatus peer, string localIp)
        {
            return peer.ipv4 == localIp || Members.Count(member => member.ipv4 == peer.ipv4) > 1;
        }

        internal PeerStatus[] Reachable(string localIp) { return Direct.Where(peer => !HasConflict(peer, localIp)).ToArray(); }

        internal static string GroupCode(Room room)
        {
            return Store.Hex(Store.Hash(Store.Utf8.GetBytes(room.name + "\n" + room.secret)).Take(6)).ToUpperInvariant();
        }

        internal static bool IsDirect(PeerStatus peer) { return String.Equals(peer.cost, "p2p", StringComparison.OrdinalIgnoreCase); }

        internal static LinkStatus Summarize(PeerStatus[] rows, string subnet)
        {
            var local = rows.FirstOrDefault(row => String.Equals(row.cost, "Local", StringComparison.OrdinalIgnoreCase));
            var others = rows.Where(row => row != local && (local == null || String.IsNullOrEmpty(local.id) || row.id != local.id)).ToArray();
            foreach (var row in others) row.ipv4 = (row.ipv4 ?? "").Split('/')[0];
            return new LinkStatus {
                Local = local,
                Members = others.Where(row => row.ipv4.StartsWith(subnet + ".", StringComparison.Ordinal) &&
                    System.Net.IPAddress.TryParse(row.ipv4, out var ip) && ip.ToString() == row.ipv4 &&
                    ip.GetAddressBytes()[3] > 0 && ip.GetAddressBytes()[3] < 255).ToArray(),
                Infrastructure = others.Where(row => row.ipv4.Length == 0 && IsDirect(row)).ToArray()
            };
        }
    }

    internal sealed class Discovery
    {
        internal const string DefaultAddress = "tcp://dreamlife.indevs.in:11010";
        private readonly string path;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        internal List<PublicNode> Nodes;

        internal Discovery(string root)
        {
            path = Path.Combine(root, "public-nodes.json");
            Nodes = File.Exists(path) ? json.Deserialize<List<PublicNode>>(File.ReadAllText(path, Store.Utf8))
                : new List<PublicNode> { new PublicNode { address = DefaultAddress, label = "DreamLife", enabled = true } };
            foreach (var entry in Nodes) { entry.address = Address(entry.address); entry.label = Store.Label(entry.label); }
            if (!File.Exists(path)) Save(Nodes);
        }

        internal static string Address(string value)
        {
            value = (value ?? "").Trim();
            if (value.Length > 270 || value.Contains("\"") || value.Any(ch => Char.IsControl(ch) || Char.IsWhiteSpace(ch)) ||
                !Uri.TryCreate(value, UriKind.Absolute, out Uri uri) || !new[] { "tcp", "udp", "ws", "wss", "quic" }.Contains(uri.Scheme) ||
                String.IsNullOrEmpty(uri.Host) || uri.Port <= 0 || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Query.Length > 0 ||
                ((uri.Scheme != "ws" && uri.Scheme != "wss") && uri.AbsolutePath != "" && uri.AbsolutePath != "/"))
                throw new InvalidDataException("请输入 EasyTier 公共节点地址，例如 tcp://example.com:11010。支持 TCP、UDP、WS、WSS 和 QUIC。");
            if (uri.Scheme == "ws" || uri.Scheme == "wss") return uri.AbsoluteUri;
            return uri.Scheme + "://" + uri.Host.ToLowerInvariant() + ":" + uri.Port;
        }

        internal void Set(string previous, string address, string label)
        {
            address = Address(address);
            label = String.IsNullOrWhiteSpace(label) ? address : Store.Label(label);
            if (label.Length > 48) label = new Uri(address).Host;
            if (label.Length > 48) label = label.Substring(0, 48);
            var existing = Nodes.FirstOrDefault(x => x.address == previous);
            if (Nodes.Any(x => x.address == address && x != existing)) throw new InvalidDataException("这个公共节点已存在。");
            if (existing == null && Nodes.Count >= 32) throw new InvalidDataException("最多保存 32 个公共节点。");
            var added = new PublicNode { address = address, label = label, enabled = existing == null || existing.enabled };
            Save(existing == null ? Nodes.Concat(new[] { added }) : Nodes.Select(x => x == existing ? added : x));
        }

        internal void Toggle(string address)
        {
            var node = Nodes.Single(x => x.address == address);
            Save(Nodes.Select(x => x == node ? new PublicNode { address = x.address, label = x.label, enabled = !x.enabled } : x));
        }

        internal void Remove(string address) { Save(Nodes.Where(x => x.address != address)); }

        private void Save(IEnumerable<PublicNode> updated)
        {
            var next = updated.ToList();
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(next), Store.Utf8);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                Nodes = next;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
