using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace RePlays.Classes.Utils {
    /// <summary>
    /// Answers mdns queries for replays.local with this machine's address, so that devices on the
    /// network can open the interface by name.
    /// </summary>
    public static class MdnsResponder {
        public const string HostName = "replays.local";
        static readonly IPEndPoint group = new(IPAddress.Parse("224.0.0.251"), 5353);
        static readonly byte[] encodedName = [7, .. "replays"u8, 5, .. "local"u8, 0];
        static readonly object thisLock = new();
        static UdpClient client;
        static bool enabled;

        public static void Start() {
            lock (thisLock) {
                if (!enabled) NetworkChange.NetworkAddressChanged += OnAddressChanged;
                enabled = true;
                Listen();
            }
        }

        public static void Stop() {
            lock (thisLock) {
                if (enabled) NetworkChange.NetworkAddressChanged -= OnAddressChanged;
                enabled = false;
                client?.Dispose();
                client = null;
            }
        }

        // the group is joined on one interface, so a new address means joining again
        static void OnAddressChanged(object sender, EventArgs e) {
            lock (thisLock) {
                if (enabled) Listen();
            }
        }

        static void Listen() {
            client?.Dispose();
            client = null;
            try {
                if (!IPAddress.TryParse(WebServer.GetLanAddress(), out var local)) return;
                var udp = new UdpClient(AddressFamily.InterNetwork);
                // the system's own mdns resolver is usually on this port already
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, group.Port));
                udp.JoinMulticastGroup(group.Address, local);
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                client = udp;
                _ = Task.Run(() => Respond(udp, local));
                Logger.WriteLine($"Answering for {HostName} as {local}");
            }
            catch (SocketException e) {
                Logger.WriteLine($"Could not answer for {HostName}: {e.Message}");
            }
        }

        static async Task Respond(UdpClient udp, IPAddress local) {
            while (true) {
                try {
                    var query = await udp.ReceiveAsync();
                    // only a resolver on another port expects its question and id back (rfc 6762 6.7)
                    var legacy = query.RemoteEndPoint.Port != group.Port;
                    var answer = Answer(query.Buffer, local, legacy, out var unicast);
                    if (answer != null) await udp.SendAsync(answer, answer.Length, legacy || unicast ? query.RemoteEndPoint : group);
                }
                catch (ObjectDisposedException) {
                    return;
                }
                catch (SocketException) {
                    if (client != udp) return;
                }
            }
        }

        static byte[] Answer(byte[] query, IPAddress local, bool legacy, out bool unicast) {
            unicast = false;
            if (query.Length < 12 || (query[2] & 0x80) != 0) return null; // too short, or itself a response

            bool address = false, noIpv6 = false;
            int questionType = 0, position = 12;
            for (int i = (query[4] << 8) | query[5]; i > 0; i--) {
                var name = ReadName(query, ref position);
                if (name == null || position + 4 > query.Length) return null;
                int type = (query[position] << 8) | query[position + 1];
                int cls = (query[position + 2] << 8) | query[position + 3];
                position += 4;
                if (!name.Equals(HostName, StringComparison.OrdinalIgnoreCase)) continue;
                if (type is 1 or 255) address = true; // A, ANY
                else if (type == 28) noIpv6 = true; // AAAA
                else continue;
                if (questionType == 0) questionType = type;
                if ((cls & 0x8000) != 0) unicast = true;
            }
            if (!address && !noIpv6) return null;

            byte classHigh = (byte)(legacy ? 0 : 0x80); // cache flush, which legacy resolvers do not know
            byte ttl = (byte)(legacy ? 10 : 120);
            List<byte> answer = [
                legacy ? query[0] : (byte)0, legacy ? query[1] : (byte)0, 0x84, 0,
                0, (byte)(legacy ? 1 : 0), 0, (byte)((address ? 1 : 0) + (noIpv6 ? 1 : 0)), 0, 0, 0, 0
            ];
            if (legacy) answer.AddRange([.. encodedName, 0, (byte)questionType, 0, 1]);
            if (address) answer.AddRange([.. encodedName, 0, 1, classHigh, 1, 0, 0, 0, ttl, 0, 4, .. local.GetAddressBytes()]);
            // an NSEC record listing A as the only type, so nobody waits for an ipv6 address
            if (noIpv6) answer.AddRange([.. encodedName, 0, 47, classHigh, 1, 0, 0, 0, ttl, 0, (byte)(encodedName.Length + 3), .. encodedName, 0, 1, 0x40]);
            return [.. answer];
        }

        // Reads a (possibly compressed) name, leaving position behind it
        static string ReadName(byte[] packet, ref int position) {
            var name = new StringBuilder();
            int cursor = position, jumps = 0;
            while (true) {
                if (cursor >= packet.Length) return null;
                int length = packet[cursor++];
                if (length == 0) break;
                if ((length & 0xC0) == 0xC0) {
                    if (cursor >= packet.Length || ++jumps > 8) return null;
                    int target = ((length & 0x3F) << 8) | packet[cursor++];
                    if (jumps == 1) position = cursor;
                    cursor = target;
                    continue;
                }
                if (cursor + length > packet.Length) return null;
                if (name.Length > 0) name.Append('.');
                name.Append(Encoding.ASCII.GetString(packet, cursor, length));
                cursor += length;
            }
            if (jumps == 0) position = cursor;
            return name.ToString();
        }
    }
}
