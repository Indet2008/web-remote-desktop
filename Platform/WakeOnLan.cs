using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Remote;

internal sealed record PcNet(string Mac, string Ip, bool Wired);

internal static class WakeOnLan
{
    public static byte[] Packet(string mac)
    {
        byte[] address = Convert.FromHexString((mac ?? "").Replace("-", "").Replace(":", ""));
        if (address.Length != 6)
            throw new FormatException("MAC 주소가 올바르지 않습니다.");
        byte[] packet = new byte[102];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (int i = 0; i < 16; i++)
            address.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    public static bool ValidMac(string mac)
    {
        try { return Packet(mac).AsSpan(6, 6).IndexOfAnyExcept((byte)0) >= 0; }
        catch { return false; }
    }

    public static IPAddress Broadcast(IPAddress ip, IPAddress mask)
    {
        byte[] a = ip.GetAddressBytes(), m = mask.GetAddressBytes();
        for (int i = 0; i < 4; i++)
            a[i] |= (byte)~m[i];
        return new IPAddress(a);
    }

    public static bool SameNetwork(IPAddress a, IPAddress b, IPAddress mask) => Broadcast(a, mask).Equals(Broadcast(b, mask));

    private static List<(IPAddress Ip, IPAddress Mask, NetworkInterface Nic)> Local() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null)
                .Select(a => (a.Address, a.IPv4Mask, n)))
            .ToList();

    public static PcNet[] Mine() =>
        Local()
            .OrderByDescending(l => l.Nic.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .ThenByDescending(l => l.Nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            .Select(l => new PcNet(BitConverter.ToString(l.Nic.GetPhysicalAddress().GetAddressBytes()), l.Ip.ToString(), l.Nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet))
            .Where(n => ValidMac(n.Mac))
            .DistinctBy(n => n.Mac)
            .Take(6)
            .ToArray();

    public static bool OnMyLan(IEnumerable<PcNet> nets)
    {
        var local = Local();
        return nets.Any(n => IPAddress.TryParse(n.Ip, out IPAddress ip) && ip.AddressFamily == AddressFamily.InterNetwork && local.Any(l => SameNetwork(l.Ip, ip, l.Mask)));
    }

    public static async Task<int> Send(IEnumerable<PcNet> nets)
    {
        var local = Local();
        List<byte[]> packets = nets.Where(n => ValidMac(n.Mac)).Select(n => Packet(n.Mac)).ToList();
        int sent = 0;
        for (int round = 0; round < 3; round++)
        {
            foreach (var l in local)
            {
                try
                {
                    using UdpClient udp = new(new IPEndPoint(l.Ip, 0)) { EnableBroadcast = true };
                    foreach (byte[] packet in packets)
                        foreach (IPAddress to in new[] { Broadcast(l.Ip, l.Mask), IPAddress.Broadcast })
                            foreach (int port in new[] { 9, 7 })
                            {
                                await udp.SendAsync(packet, new IPEndPoint(to, port));
                                sent++;
                            }
                }
                catch (SocketException)
                {
                }
            }
            await Task.Delay(200);
        }
        return sent;
    }
}
