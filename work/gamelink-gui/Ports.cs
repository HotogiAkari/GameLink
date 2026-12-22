using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace GameLink
{
    internal static class Ports
    {
        internal static string Name(PortPlan port) { return "GameLink " + port.protocol + " " + port.port; }

        internal static void Merge(Room room, IEnumerable<string> rules)
        {
            foreach (string rule in rules)
            {
                var match = Regex.Match(rule, @"^GameLink (TCP|UDP) (\d+)$");
                if (match.Success && Int32.TryParse(match.Groups[2].Value, out int port) && port > 0 && port <= 65535 && room.ports.Count < 128)
                {
                    string protocol = match.Groups[1].Value;
                    if (!room.ports.Any(entry => entry.port == port && entry.protocol == protocol)) room.ports.Add(new PortPlan { port = port, protocol = protocol });
                }
            }
        }

        internal static void Add(Room room, string values, string protocol)
        {
            var numbers = Engine.ParsePorts(values);
            if (protocol != "TCP" && protocol != "UDP" && protocol != "BOTH") throw new InvalidDataException("请选择 TCP、UDP 或两者。");
            var protocols = protocol == "BOTH" ? new[] { "TCP", "UDP" } : new[] { protocol };
            var merged = room.ports.Concat(numbers.SelectMany(port => protocols.Select(kind => new PortPlan { port = port, protocol = kind })))
                .GroupBy(x => Name(x)).Select(x => x.First()).OrderBy(x => x.port).ThenBy(x => x.protocol).ToList();
            if (merged.Count > 128) throw new InvalidDataException("一个联机组最多可保存 128 条端口规则。");
            room.ports = merged;
        }

        internal static void Apply(Engine engine, Room room)
        {
            if (!room.isHost) return;
            foreach (var plan in room.ports.GroupBy(port => port.protocol))
            {
                int[] ports = plan.Select(port => port.port).ToArray();
                for (int offset = 0; offset < ports.Length; offset += 6)
                    engine.Open(room, ports.Skip(offset).Take(6).ToArray(), new[] { plan.Key });
            }
        }
    }
}
