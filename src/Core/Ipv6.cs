using System.Net;

namespace Kd8608.Core;

/// <summary>The IPv6 packets carried in 6LoWPAN data messages. Everything here is in network byte order.</summary>
public static class Ipv6
{
    public const byte Udp = 17, Icmp = 58;
    public const ushort Broadcast = 0xFFFF;
    public const int MaxUdpPayload = 1280 - 48;

    /// <summary>fe80::PAN:00ff:fe00:short, as used throughout PG-KD01.</summary>
    public static byte[] LinkLocal(int pan, int shortAddress) =>
        [0xFE, 0x80, 0, 0, 0, 0, 0, 0, (byte)(pan >> 8), (byte)pan, 0, 0xFF, 0xFE, 0, (byte)(shortAddress >> 8), (byte)shortAddress];

    /// <summary>Addresses outside packets come least significant byte first from real modems, but the guide also prints them the other way round.</summary>
    public static byte[] Normalize(ReadOnlySpan<byte> a)
    {
        var b = a.ToArray();
        if (!(b[0] == 0xFE && b[1] == 0x80)) Array.Reverse(b);
        return b;
    }

    static readonly byte[] AllNodes = [0xFF, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01];

    public static string Text(byte[] address) => new IPAddress(address).ToString();

    public static byte[] Build(int pan, int from, int to, byte next, byte[] payload)
    {
        var src = LinkLocal(pan, from);
        var dst = to == Broadcast ? AllNodes : LinkLocal(pan, to);
        var sum = Checksum(src, dst, next, payload);
        var at = next == Udp ? 6 : 2;
        payload[at] = (byte)(sum >> 8); payload[at + 1] = (byte)sum;
        return [0x60, 0, 0, 0, (byte)(payload.Length >> 8), (byte)payload.Length, next, 0x0F, .. src, .. dst, .. payload];
    }

    public static byte[] UdpPacket(int pan, int from, int to, int srcPort, int dstPort, byte[] data)
    {
        if (data.Length > MaxUdpPayload) throw new ModemException($"At most {MaxUdpPayload} bytes fit in one message.");
        var len = data.Length + 8;
        return Build(pan, from, to, Udp, [(byte)(srcPort >> 8), (byte)srcPort, (byte)(dstPort >> 8), (byte)dstPort, (byte)(len >> 8), (byte)len, 0, 0, .. data]);
    }

    public static byte[] EchoRequest(int pan, int from, int to, int id, int seq, byte[] data) =>
        Build(pan, from, to, Icmp, [128, 0, 0, 0, (byte)(id >> 8), (byte)id, (byte)(seq >> 8), (byte)seq, .. data]);

    public static ushort Checksum(byte[] src, byte[] dst, byte next, byte[] payload)
    {
        uint sum = 0;
        void Add(ReadOnlySpan<byte> b) { for (var i = 0; i < b.Length; i += 2) sum += (uint)(b[i] << 8 | (i + 1 < b.Length ? b[i + 1] : 0)); }
        Add(src); Add(dst); sum += (uint)payload.Length; sum += next; Add(payload);
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        var r = (ushort)~sum;
        return next == Udp && r == 0 ? (ushort)0xFFFF : r;
    }

    public sealed record Packet(byte Next, byte[] Source, byte[] Destination, byte[] Payload)
    {
        public int SourceShort => Source[14] << 8 | Source[15];
        public int DestinationShort => Destination[14] << 8 | Destination[15];
        public bool IsEchoReply => Next == Icmp && Payload.Length >= 8 && Payload[0] == 129;
        public bool IsEchoRequest => Next == Icmp && Payload.Length >= 8 && Payload[0] == 128;
        public int EchoSeq => Payload[6] << 8 | Payload[7];
        public int EchoId => Payload[4] << 8 | Payload[5];
        public byte[] UdpData => Next == Udp && Payload.Length >= 8 ? Payload[8..] : [];
    }

    public static Packet? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < 40 || b[0] >> 4 != 6) return null;
        var len = Math.Min(b[4] << 8 | b[5], b.Length - 40);
        return new(b[6], b.Slice(8, 16).ToArray(), b.Slice(24, 16).ToArray(), b.Slice(40, len).ToArray());
    }

    /// <summary>Body of 6LoWPAN data send: look for a route when there is none, normal priority, encrypted.</summary>
    public static byte[] SendBody(byte[] packet) => [0x09, .. packet];

    /// <summary>Body of 6LoWPAN data received. A hybrid modem adds one media byte when bit 1 of the control byte is set.</summary>
    public static (int Lqi, Packet? Packet) ReceivedBody(byte[] body)
    {
        if (body.Length < 2) return (0, null);
        var start = (body[1] & 0x02) != 0 ? 3 : 2;
        return (body[0], body.Length <= start ? null : Parse(body.AsSpan(start)));
    }
}
