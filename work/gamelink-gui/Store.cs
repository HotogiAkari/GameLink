using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace GameLink
{
    public sealed class PortPlan
    {
        public int port { get; set; }
        public string protocol { get; set; }
    }

    public sealed class Room
    {
        public string name { get; set; }
        public string secret { get; set; }
        public string label { get; set; }
        public string sharedName { get; set; }
        public string note { get; set; }
        public bool? createdHere { get; set; }
        public string subnet { get; set; }
        public int seat { get; set; }
        public int rpcPort { get; set; }
        public int listenPort { get; set; }
        public bool isHost { get; set; }
        public List<PortPlan> ports { get; set; }
        public string Address { get { return subnet + "." + seat; } }
    }

    internal sealed class Store
    {
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        internal readonly string Root;
        internal readonly string Components;
        internal readonly string Runtime;
        private readonly string file;
        private readonly string backup;
        internal bool ConfigExists { get { return File.Exists(file); } }
        internal List<Room> Rooms;

        internal Store(string root, string components = null, string runtime = null)
        {
            Root = root;
            Components = components ?? root;
            Runtime = runtime ?? root;
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Runtime);
            file = Path.Combine(root, "rooms.json");
            string profile = Hex(Hash(Utf8.GetBytes(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant()))).Substring(0, 24);
            backup = Path.Combine(Runtime, "rooms-recovery-" + profile + ".json");
            Rooms = File.Exists(file) ? Json.Deserialize<List<Room>>(File.ReadAllText(file, Utf8)) : new List<Room>();
            foreach (var room in Rooms) Validate(room);
            if (!File.Exists(file)) WriteRooms(file, Rooms);
            else if (Rooms.Count > 0) UpdateBackup(Rooms);
        }

        internal static void Validate(Room room)
        {
            if (room == null || !Regex.IsMatch(room.name ?? "", @"^[a-zA-Z0-9][a-zA-Z0-9_-]{7,63}$") ||
                !Regex.IsMatch(room.secret ?? "", @"^[0-9a-f]{64}$") ||
                !Regex.IsMatch(room.subnet ?? "", @"^10\.(0|[1-9]\d{0,2})\.(0|[1-9]\d{0,2})$") ||
                room.subnet.Split('.').Any(part => int.Parse(part) > 255) || room.seat < 0 || room.seat > 254 ||
                room.rpcPort < 0 || room.rpcPort > 65535 || room.listenPort < 0 || room.listenPort > 65535)
                throw new InvalidDataException("联机组配置中的地址或密钥格式有误。");
            room.label = Label(room.label);
            room.sharedName = Label(String.IsNullOrWhiteSpace(room.sharedName) ? room.label : room.sharedName);
            room.note = Note(room.note);
            if (!room.createdHere.HasValue) room.createdHere = room.isHost;
            if (room.ports == null) room.ports = new List<PortPlan>();
            if (room.ports.Count > 128 || room.ports.Any(x => x == null || x.port < 1 || x.port > 65535 || (x.protocol != "TCP" && x.protocol != "UDP")))
                throw new InvalidDataException("端口配置有误。");
        }

        internal static string Label(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length < 1 || text.Length > 48 || text.Any(Char.IsControl))
                throw new InvalidDataException("组名须为 1 至 48 个可显示字符。");
            return text;
        }

        internal static string Note(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length > 120 || text.Any(Char.IsControl)) throw new InvalidDataException("备注最多 120 个字符，请使用单行文字。");
            return text;
        }

        internal static byte[] RandomBytes(int count)
        {
            byte[] bytes = new byte[count];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }

        internal static byte[] Hash(byte[] bytes) { using (var sha = SHA256.Create()) return sha.ComputeHash(bytes); }
        internal static string Hex(IEnumerable<byte> bytes) { return BitConverter.ToString(bytes.ToArray()).Replace("-", "").ToLowerInvariant(); }
        private static byte[] Unhex(string s) { return Enumerable.Range(0, s.Length / 2).Select(i => Convert.ToByte(s.Substring(i * 2, 2), 16)).ToArray(); }
        private static string DerivedId(byte[] key) { return "gamelink-" + Hex(Hash(key).Take(16)); }

        internal Room Create(string label, IEnumerable<string> occupied)
        {
            var unavailable = new HashSet<string>(Rooms.Select(r => r.subnet).Concat(occupied));
            for (int attempt = 0; attempt < 250; attempt++)
            {
                var prefix = RandomBytes(2);
                string subnet = String.Format("10.{0}.{1}", prefix[0], prefix[1]);
                if (unavailable.Contains(subnet)) continue;
                var key = RandomBytes(32);
                return Add(new Room { name = DerivedId(key), secret = Hex(key), subnet = subnet, label = Label(label), seat = 1, isHost = true });
            }
            throw new IOException("没有找到空闲虚拟网段。");
        }

        internal Room Add(Room room)
        {
            Validate(room);
            var existing = Rooms.Find(x => String.Equals(x.name, room.name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.secret != room.secret || existing.subnet != room.subnet)
                    throw new InvalidDataException("本机同 ID 联机组的密钥或网段与这份邀请不同。");
                return existing;
            }
            if (Rooms.Any(x => x.subnet == room.subnet)) throw new InvalidDataException("此邀请与本机已有联机组使用同一网段，请让对方新建一个组。");
            Save(Rooms.Concat(new[] { room }).ToList());
            return room;
        }

        internal void Save() { Save(Rooms); }

        internal void Remove(Room room)
        {
            var next = Rooms.Where(x => x.name != room.name).ToList();
            WriteRooms(file, next);
            Rooms = next;
            Forget(room.name);
        }

        internal List<Room> ReadBackup()
        {
            if (!File.Exists(backup)) return new List<Room>();
            var saved = Json.Deserialize<List<Room>>(File.ReadAllText(backup, Utf8));
            foreach (Room room in saved) Validate(room);
            return saved;
        }

        internal void Forget(string name)
        {
            WriteRooms(backup, ReadBackup().Where(room => room.name != name).ToList());
        }

        private void UpdateBackup(List<Room> current)
        {
            var byName = current.ToDictionary(room => room.name, StringComparer.OrdinalIgnoreCase);
            var combined = current.Concat(ReadBackup().Where(room => !byName.ContainsKey(room.name))).ToList();
            WriteRooms(backup, combined);
        }

        private void Save(List<Room> next)
        {
            UpdateBackup(next);
            WriteRooms(file, next);
            Rooms = next;
        }

        private static void WriteRooms(string destination, List<Room> rooms)
        {
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Json.Serialize(rooms), Utf8);
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static string Invite(Room room)
        {
            Validate(room);
            byte[] key = Unhex(room.secret);
            var address = room.subnet.Split('.');
            byte kind;
            byte[] extra;
            if (room.name == DerivedId(key)) { kind = 0; extra = new byte[0]; }
            else if (Regex.IsMatch(room.name, "^campus-game-[0-9a-f]{12}$")) { kind = 1; extra = Unhex(room.name.Substring(12)); }
            else if (Regex.IsMatch(room.name, "^gamelink-[0-9a-f]{32}$")) { kind = 2; extra = Unhex(room.name.Substring(9)); }
            else { kind = 3; extra = Encoding.ASCII.GetBytes(room.name); }
            var title = Utf8.GetBytes(room.sharedName);
            var body = new[] { kind, Byte.Parse(address[1]), Byte.Parse(address[2]) }.Concat(key).Concat(extra).Concat(title).Concat(new[] { checked((byte)title.Length) }).ToArray();
            return "GL2-" + Convert.ToBase64String(body.Concat(Hash(body).Take(3)).ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        internal static Room Decode(string text, string label)
        {
            text = Regex.Replace(text ?? "", "\\s+", "");
            if (!text.StartsWith("GL2-", StringComparison.Ordinal) || text.Length > 360) throw new InvalidDataException("请粘贴以 GL2- 开头的完整邀请码。");
            var encoded = text.Substring(4).Replace('-', '+').Replace('_', '/');
            if (encoded.Length % 4 == 1) throw new InvalidDataException("邀请码不完整。");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')); }
            catch (FormatException) { throw new InvalidDataException("邀请码含有无效字符。"); }
            if (bytes.Length < 38) throw new InvalidDataException("邀请码不完整。");
            byte[] body = bytes.Take(bytes.Length - 3).ToArray();
            if (!Hash(body).Take(3).SequenceEqual(bytes.Skip(body.Length))) throw new InvalidDataException("邀请码校验失败，请重新复制。");
            var key = body.Skip(3).Take(32).ToArray();
            int length = body[body.Length - 1];
            int extraEnd = body.Length - length - 1;
            if (length == 0 || extraEnd < 35) throw new InvalidDataException("邀请码中的组名不完整。");
            try { label = new UTF8Encoding(false, true).GetString(body, extraEnd, length); }
            catch (DecoderFallbackException) { throw new InvalidDataException("邀请码中的组名编码有误。"); }
            var extra = body.Skip(35).Take(extraEnd - 35).ToArray();
            string id;
            if (body[0] == 0 && extra.Length == 0) id = DerivedId(key);
            else if (body[0] == 1 && extra.Length == 6) id = "campus-game-" + Hex(extra);
            else if (body[0] == 2 && extra.Length == 16) id = "gamelink-" + Hex(extra);
            else if (body[0] == 3) id = Encoding.ASCII.GetString(extra);
            else throw new InvalidDataException("邀请码版本无效或内容不完整。");
            var room = new Room { name = id, secret = Hex(key), subnet = String.Format("10.{0}.{1}", body[1], body[2]), label = Label(label), seat = 2, createdHere = false };
            Validate(room);
            return room;
        }

        internal static Room OldJson(string path, bool defaultRoom)
        {
            var room = Json.Deserialize<Room>(File.ReadAllText(path, Utf8));
            if (defaultRoom && room != null && String.IsNullOrEmpty(room.subnet))
            {
                room.label = "原有联机组";
                room.subnet = "10.157.213";
                room.rpcPort = 41882;
                room.listenPort = 41182;
            }
            Validate(room);
            room.isHost = room.seat == 1;
            return room;
        }

        internal static IEnumerable<string> OldProfiles(string folder)
        {
            var state = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)).Equals(".game-link", StringComparison.OrdinalIgnoreCase)
                ? folder : Path.Combine(folder, ".game-link");
            var rooms = Path.Combine(state, "rooms");
            if (Directory.Exists(rooms)) return Directory.GetFiles(rooms, "*.json");
            string parent = Path.GetDirectoryName(state);
            string original = Path.Combine(parent, "room.json");
            return File.Exists(original) ? new[] { original } : new string[0];
        }
    }
}
