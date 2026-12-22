using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace GameLink
{
    internal enum PeerRole { Unknown, Host, Guest }

    internal sealed class PeerExchange : IDisposable
    {
        internal const int Port = 47832;
        private const int PacketSize = 49;
        private const int Attempts = 3;
        private const int MaxPorts = 128;
        private const int TagSize = 32;
        private const byte PortList = 3, PortAck = 4;
        private static long revisionSeed = DateTime.UtcNow.Ticks;
        private static readonly TimeSpan FastRetry = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan SlowRetry = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ReplyLifetime = TimeSpan.FromSeconds(25);
        private readonly UdpClient socket;
        private readonly byte[] key;
        private readonly Dictionary<string, Probe> peers = new Dictionary<string, Probe>();
        private readonly Func<TimeSpan> clock;
        private PeerRole localRole;
        private TimeSpan retryOpenAt;
        private long revision;
        private int[] published = Array.Empty<int>();
        internal string Error { get; private set; }
        internal bool CanRetry { get { return Error != null && clock() >= retryOpenAt; } }

        private sealed class Probe
        {
            internal string Id;
            internal byte[] Nonce;
            internal int Sent;
            internal TimeSpan? LastReply;
            internal bool Failed;
            internal TimeSpan RetryAt;
            internal PeerRole Role;
            internal long ReceivedRevision, AcknowledgedRevision;
            internal PortPlan[] Ports;
            internal TimeSpan NextPortPush;
        }

        internal PeerExchange(string ip, string secret, Action allow, Func<TimeSpan> clock = null)
        {
            var timer = Stopwatch.StartNew();
            this.clock = clock ?? (() => timer.Elapsed);
            key = Store.Utf8.GetBytes("GameLink peer exchange v1:" + secret);
            try
            {
                socket = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
                socket.Client.Bind(new IPEndPoint(IPAddress.Parse(ip), Port));
                socket.Client.Blocking = false;
                allow();
            }
            catch (Exception error)
            {
                Fail(error.GetBaseException().Message);
            }
        }

        internal string State(string ip)
        {
            if (Error != null) return "unavailable";
            if (!peers.TryGetValue(ip, out var peer)) return "waiting";
            var now = clock();
            if (peer.LastReply.HasValue && now - peer.LastReply.Value < ReplyLifetime) return "ok";
            return peer.Failed || peer.LastReply.HasValue || (peer.Sent >= Attempts && now >= peer.RetryAt) ? "noReply" : "waiting";
        }

        internal PeerRole RoleOf(string ip)
        {
            return peers.TryGetValue(ip, out var peer) ? peer.Role : PeerRole.Unknown;
        }

        internal PortPlan[] RemotePorts(string ip)
        {
            return localRole == PeerRole.Guest && State(ip) == "ok" &&
                peers.TryGetValue(ip, out var peer) && peer.Role == PeerRole.Host ? peer.Ports : null;
        }

        internal void PublishPorts(IEnumerable<PortPlan> ports)
        {
            if (Error != null || localRole != PeerRole.Host) return;
            var next = ports.Select(port => 2 * port.port + (port.protocol == "UDP" ? 1 : 0)).Distinct().OrderBy(value => value).Take(MaxPorts).ToArray();
            if (revision != 0 && published.SequenceEqual(next)) return;
            published = next;
            revision = Interlocked.Increment(ref revisionSeed);
            foreach (var peer in peers) PushPorts(peer.Key, peer.Value, true);
        }

        internal void Observe(IEnumerable<PeerStatus> direct, PeerRole role)
        {
            if (Error != null) return;
            if (role != localRole)
            {
                localRole = role;
                revision = 0;
                foreach (var peer in peers.Values)
                {
                    peer.Nonce = null;
                    peer.Sent = 0;
                    peer.LastReply = null;
                    peer.Failed = false;
                    peer.RetryAt = TimeSpan.Zero;
                    peer.Ports = null;
                    peer.AcknowledgedRevision = 0;
                    peer.ReceivedRevision = 0;
                }
            }
            var observed = direct.ToDictionary(peer => peer.ipv4);
            foreach (string ip in peers.Keys.Where(ip => !observed.ContainsKey(ip)).ToArray()) peers.Remove(ip);
            var now = clock();
            foreach (var member in observed.Values)
            {
                if (!peers.TryGetValue(member.ipv4, out var probe) || probe.Id != member.id)
                    peers[member.ipv4] = probe = new Probe { Id = member.id };
                PushPorts(member.ipv4, probe);
                if (now < probe.RetryAt) continue;
                if (probe.Sent >= Attempts)
                {
                    probe.Sent = 0;
                    probe.Failed = true;
                    probe.RetryAt = now + SlowRetry;
                    continue;
                }
                if (probe.Sent == 0) probe.Nonce = Store.RandomBytes(16);
                probe.Sent++;
                probe.RetryAt = now + FastRetry;
                Send(member.ipv4, 1, probe.Nonce, localRole);
                // Version 11 understands the original packet but does not advertise its role.
                if (probe.Sent == Attempts && localRole != PeerRole.Unknown && probe.Role == PeerRole.Unknown)
                    Send(member.ipv4, 1, probe.Nonce, PeerRole.Unknown);
            }
        }

        internal void Receive()
        {
            if (Error != null) return;
            try
            {
                for (int count = 0; count < 64 && socket.Client.Poll(0, SelectMode.SelectRead); count++)
                {
                    var endpoint = new IPEndPoint(IPAddress.Any, 0);
                    byte[] packet = socket.Receive(ref endpoint);
                    string ip = endpoint.Address.ToString();
                    if (endpoint.Port != Port || !peers.TryGetValue(ip, out var peer)) continue;
                    if (packet.Length >= 1 && (packet[0] == PortList || packet[0] == PortAck))
                    {
                        ReceivePorts(ip, peer, packet);
                        continue;
                    }
                    if (packet.Length != PacketSize) continue;
                    var nonce = packet.Skip(1).Take(16).ToArray();
                    if (!Matches(Packet(packet[0], nonce), packet)) continue;
                    int kind = packet[0] & 15;
                    var role = (PeerRole)(packet[0] >> 4);
                    if (role != PeerRole.Unknown && role != PeerRole.Host && role != PeerRole.Guest) continue;
                    if (kind == 1)
                    {
                        UpdateRole(peer, role);
                        Send(ip, 2, nonce, role == PeerRole.Unknown ? PeerRole.Unknown : localRole);
                    }
                    else if (kind == 2 && peer.Sent > 0 && Matches(peer.Nonce, nonce))
                    {
                        UpdateRole(peer, role);
                        peer.LastReply = clock();
                        peer.Failed = false;
                        peer.Sent = 0;
                        peer.RetryAt = peer.LastReply.Value + Heartbeat;
                        PushPorts(ip, peer);
                        if (localRole == PeerRole.Guest && peer.Role == PeerRole.Host && peer.Ports == null)
                            AcknowledgePorts(ip, 0);
                    }
                }
            }
            catch (SocketException error)
            {
                if (error.SocketErrorCode == SocketError.ConnectionReset || error.SocketErrorCode == SocketError.WouldBlock) return;
                Fail(error.Message);
            }
        }

        private void Fail(string message)
        {
            Error = message;
            DeferRetry();
            socket?.Dispose();
        }

        internal void DeferRetry() { retryOpenAt = clock() + TimeSpan.FromSeconds(30); }

        private static void UpdateRole(Probe peer, PeerRole role)
        {
            if (role == PeerRole.Unknown || peer.Role == role) return;
            peer.Role = role;
            peer.Ports = null;
            peer.ReceivedRevision = 0;
            peer.AcknowledgedRevision = 0;
            peer.NextPortPush = TimeSpan.Zero;
        }

        private void PushPorts(string ip, Probe peer, bool immediate = false)
        {
            if (localRole != PeerRole.Host || revision == 0 || peer.Role != PeerRole.Guest ||
                State(ip) != "ok" || peer.AcknowledgedRevision == revision ||
                (!immediate && clock() < peer.NextPortPush)) return;
            var body = new byte[9 + 3 * published.Length];
            body[0] = PortList;
            Buffer.BlockCopy(BitConverter.GetBytes(revision), 0, body, 1, 8);
            for (int index = 0; index < published.Length; index++)
            {
                int value = published[index];
                int offset = 9 + 3 * index;
                body[offset] = (byte)((value >> 1) >> 8);
                body[offset + 1] = (byte)(value >> 1);
                body[offset + 2] = (byte)(value & 1);
            }
            SendPacket(ip, Seal(body));
            peer.NextPortPush = clock() + FastRetry;
        }

        private void ReceivePorts(string ip, Probe peer, byte[] packet)
        {
            if (packet.Length < 9 + TagSize || packet.Length > 9 + TagSize + 3 * MaxPorts || !Matches(Seal(packet.Take(packet.Length - TagSize).ToArray()), packet)) return;
            long received = BitConverter.ToInt64(packet, 1);
            if (packet[0] == PortAck)
            {
                if (packet.Length != 9 + TagSize || localRole != PeerRole.Host || peer.Role != PeerRole.Guest) return;
                if (received == revision) peer.AcknowledgedRevision = received;
                else if (received == 0)
                {
                    peer.AcknowledgedRevision = 0;
                    PushPorts(ip, peer);
                }
                return;
            }
            int size = packet.Length - TagSize;
            if (localRole != PeerRole.Guest || peer.Role != PeerRole.Host || State(ip) != "ok" ||
                received <= 0 || received < peer.ReceivedRevision || (size - 9) % 3 != 0) return;
            if (received > peer.ReceivedRevision)
            {
                var ports = new List<PortPlan>();
                for (int offset = 9; offset < size; offset += 3)
                {
                    int port = (packet[offset] << 8) | packet[offset + 1];
                    if (port == 0 || packet[offset + 2] > 1) return;
                    ports.Add(new PortPlan { port = port, protocol = packet[offset + 2] == 0 ? "TCP" : "UDP" });
                }
                peer.Ports = ports.ToArray();
                peer.ReceivedRevision = received;
            }
            AcknowledgePorts(ip, received);
        }

        private void AcknowledgePorts(string ip, long received)
        {
            var ack = new byte[9];
            ack[0] = PortAck;
            Buffer.BlockCopy(BitConverter.GetBytes(received), 0, ack, 1, 8);
            SendPacket(ip, Seal(ack));
        }

        private void Send(string ip, byte kind, byte[] nonce, PeerRole role)
        {
            SendPacket(ip, Packet((byte)(kind | ((int)role << 4)), nonce));
        }

        private void SendPacket(string ip, byte[] packet)
        {
            try { socket.Send(packet, packet.Length, new IPEndPoint(IPAddress.Parse(ip), Port)); }
            catch (SocketException) { }
        }

        private byte[] Packet(byte kind, byte[] nonce)
        {
            var body = new byte[17];
            body[0] = kind;
            Buffer.BlockCopy(nonce, 0, body, 1, nonce.Length);
            return Seal(body);
        }

        private byte[] Seal(byte[] body)
        {
            var packet = new byte[body.Length + TagSize];
            Buffer.BlockCopy(body, 0, packet, 0, body.Length);
            using (var hmac = new HMACSHA256(key))
                Buffer.BlockCopy(hmac.ComputeHash(body), 0, packet, body.Length, TagSize);
            return packet;
        }

        private static bool Matches(byte[] first, byte[] second)
        {
            int difference = 0;
            for (int i = 0; i < first.Length; i++) difference |= first[i] ^ second[i];
            return difference == 0;
        }

        public void Dispose() { socket?.Dispose(); }
    }
}
