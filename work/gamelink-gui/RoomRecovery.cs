using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GameLink
{
    internal sealed class RecoveryEntry
    {
        internal Room Room;
        internal bool Running;
        internal string Source;
    }

    internal sealed class RoomRecovery
    {
        private readonly Store store;
        private readonly Engine engine;

        internal RoomRecovery(Store store, Engine engine)
        {
            this.store = store;
            this.engine = engine;
        }

        internal RecoveryEntry[] Find()
        {
            var current = store.ConfigExists ? new HashSet<string>(store.Rooms.Select(room => room.name), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, RecoveryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (Room room in store.ReadBackup().Where(room => !current.Contains(room.name)))
                found[room.name] = new RecoveryEntry { Room = room, Source = "配置备份" };

            foreach (string file in Directory.EnumerateFiles(store.Runtime, "*.toml"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (current.Contains(name) || name.StartsWith("gamelink-diag-", StringComparison.OrdinalIgnoreCase)) continue;
                Room room;
                try { room = ParseRuntime(file); }
                catch (InvalidDataException) { continue; }
                catch (IOException) { continue; }
                if (found.TryGetValue(room.name, out RecoveryEntry saved))
                {
                    if (saved.Room.secret != room.secret || saved.Room.subnet != room.subnet) continue;
                    saved.Room.seat = room.seat;
                    saved.Room.listenPort = room.listenPort;
                }
                else found[room.name] = new RecoveryEntry { Room = room, Source = "EasyTier 运行配置" };
            }

            foreach (RecoveryEntry entry in found.Values)
            {
                int? rpc = engine.RunningRpcPort(entry.Room.name);
                entry.Running = rpc.HasValue;
                if (rpc.HasValue) entry.Room.rpcPort = rpc.Value;
            }
            return found.Values.OrderBy(entry => entry.Room.label).ToArray();
        }

        internal Room Restore(RecoveryEntry entry)
        {
            Room room = entry.Room;
            string[] rules = engine.Rules(room);
            Ports.Merge(room, rules);
            if (entry.Source == "EasyTier 运行配置" && rules.Length > 0) room.isHost = true;
            Room restored = store.Add(room);
            if (entry.Running) restored.rpcPort = room.rpcPort;
            Ports.Merge(restored, rules);
            store.Save();
            return restored;
        }

        internal void Release(RecoveryEntry entry)
        {
            if (store.Rooms.Any(room => room.name == entry.Room.name)) engine.Delete(entry.Room);
            else { engine.Delete(entry.Room, false); store.Forget(entry.Room.name); }
        }

        private static Room ParseRuntime(string file)
        {
            string text = File.ReadAllText(file, Store.Utf8);
            string Field(string name) { return Regex.Match(text, "(?m)^" + name + "\\s*=\\s*\"([^\"\\r\\n]+)\"").Groups[1].Value; }
            string id = Field("network_name");
            if (id != Path.GetFileNameWithoutExtension(file) || !Regex.IsMatch(id, @"^[a-zA-Z0-9][a-zA-Z0-9_-]{7,63}$"))
                throw new InvalidDataException("运行配置不属于 GameLink 联机组。");
            var address = Regex.Match(Field("ipv4"), @"^(10\.\d{1,3}\.\d{1,3})\.(\d{1,3})/24$");
            var transport = Regex.Match(text, @"(?m)^listeners\s*=\s*\[""udp://0\.0\.0\.0:(\d{1,5})""");
            if (!address.Success || !transport.Success) throw new InvalidDataException("运行配置缺少虚拟地址或侦听端口。");
            var room = new Room { name = id, label = "已找回 · " + address.Groups[1].Value, secret = Field("network_secret"),
                subnet = address.Groups[1].Value, seat = Int32.Parse(address.Groups[2].Value), listenPort = Int32.Parse(transport.Groups[1].Value), createdHere = false };
            Store.Validate(room);
            return room;
        }
    }
}
