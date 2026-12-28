using System.Text;

namespace Kd8608.Core;

public sealed record Part(string Hex, string Label, string Value, string Kind);   // kind: frame | head | body

/// <summary>Puts messages and status codes into words.</summary>
public static class Names
{
    static readonly Dictionary<byte, string> Map = new()
    {
        [0x00] = "MAC Data Send", [0x01] = "MAC Data Confirm", [0x02] = "MAC Data Received", [0x08] = "Data Send", [0x09] = "Data Confirm", [0x0A] = "Data Received",
        [0x0B] = "LBP Send", [0x0C] = "LBP Confirm", [0x0D] = "LBP Received", [0x0F] = "Buffer Status", [0x10] = "MAC Reset", [0x11] = "MAC Reset Confirm",
        [0x12] = "6LoWPAN Reset", [0x13] = "6LoWPAN Reset Confirm", [0x14] = "Get System Info", [0x15] = "Set Device Configuration", [0x16] = "Initialize", [0x17] = "Initialize Confirm",
        [0x18] = "Get Device Configuration", [0x19] = "Response Suppress", [0x1A] = "System Reset", [0x1B] = "COM Port Settings", [0x1C] = "Access Control", [0x1E] = "Config Script Control",
        [0x1F] = "Get Extended System Info", [0x20] = "Read MAC Register", [0x21] = "Write MAC Register", [0x22] = "Read 6LoWPAN Register", [0x23] = "Write 6LoWPAN Register",
        [0x28] = "Authentication Mode", [0x2F] = "Route Error", [0x30] = "Scan", [0x31] = "Scan Confirm", [0x32] = "Beacon Seen", [0x33] = "Start MAC PAN", [0x34] = "Start MAC PAN Confirm",
        [0x35] = "Start Network", [0x36] = "Start Network Confirm", [0x37] = "Discover Networks", [0x38] = "Discover Networks Confirm", [0x39] = "Join", [0x3A] = "Join Confirm", [0x3B] = "Node Joined",
        [0x3C] = "Leave or Remove", [0x3D] = "Leave Confirm", [0x3E] = "Node Left", [0x3F] = "Network Status", [0x40] = "Find Route", [0x41] = "Find Route Confirm", [0x42] = "Find Path", [0x43] = "Find Path Confirm",
        [0x44] = "Auto Join", [0x45] = "Auto Join Confirm", [0x46] = "Modem Status", [0x47] = "Link Test", [0x4C] = "Event", [0x4D] = "Rekey", [0x4E] = "Rekey Confirm", [0x4F] = "Rekey Received",
        [0x50] = "Preamble Threshold", [0x51] = "Transmit Power Back-off", [0x52] = "Pre-emphasis", [0x53] = "Frequency Offset", [0x54] = "Link Adaptation Margin", [0x59] = "Transmit Power Control",
        [0x70] = "Flash Write Start", [0x71] = "Flash Write Middle", [0x72] = "Flash Write End", [0x73] = "Read Flash Partitions", [0x74] = "Flash Partition Control", [0x75] = "Read Flash File", [0x76] = "Flash File Status", [0x77] = "Access List Control",
        [0x80] = "Sniffer Filter", [0xA0] = "Debug Print", [0xA1] = "Modem Error", [0xA6] = "TFTP Port", [0xA7] = "TFTP Session", [0xA8] = "Ping Answering", [0xA9] = "Health Monitor", [0xAA] = "Sleep Control",
        [0xB4] = "Transmit Statistics", [0xB5] = "Receive Statistics", [0xB6] = "Error Statistics", [0xB8] = "Throughput Statistics",
    };

    public static string Of(byte mid) => Map.GetValueOrDefault(mid, $"Message 0x{mid:x2}");

    public static string ModemState(int s) => s switch { 0 => "Reset", 1 => "Ready", 2 => "Scanning", 3 => "Joining", 4 => "Connected", _ => $"State {s}" };

    /// <summary>Status byte of data, join, leave and path messages.</summary>
    public static string Status(int s) => s switch
    {
        0 => "Success",
        1 or 0x86 or 0x91 or 0x93 or 0xA1 or 14 => "The modem is out of buffers. Wait a moment.",
        2 or 0x90 => "It took too long.",
        3 => "The power line was too busy.",
        4 or 11 or 0x80 => "The modem rejected the request.",
        6 => "The next node did not acknowledge.",
        8 or 0xA2 => "The message is too long.",
        9 or 10 or 0x82 or 0x83 => "The network key does not match.",
        12 => "The modem is not in a network.",
        0x81 => "The modem cannot do that in its present state.",
        0x84 => "There is no route to that node.",
        0x8D => "The modem reported a failure.",
        0x8E => "Not permitted.",
        0x8F => "Joining failed at sign-in. Check the join key and the access list.",
        0x9A or 0xAE => "A search for a route is already running.",
        0x9B => "No node answered the route search.",
        0x9C or 0x9E => "The routing table is full.",
        0xA0 => "No path was found.",
        0xAD => "The coordinator is busy. Try again.",
        >= 0xAF and <= 0xC0 => "Joining failed at sign-in. Check the join key and the access list.",
        0xC1 => "The coordinator turned the node away.",
        0xFF => "In progress",
        _ => $"The modem answered with status 0x{s:x2}.",
    };

    public static string Band(byte config) => (config & 0x08) != 0
        ? ((config >> 4) & 7) switch { 0 => "CENELEC-A", 1 => "FCC", 3 => "ARIB", _ => "Unknown band" }
        : (config & 1) == 1 ? "FCC" : "CENELEC-A";

    public static string Version(ReadOnlySpan<byte> b) => $"{b[2]:x}.{b[1]:x}.{b[0]:x}";
    static readonly string[] Modulations = ["ROBO", "DBPSK", "DQPSK", "D8PSK", "16QAM", "Super ROBO"];
    public static string Modulation(int m) => (m & 7) < Modulations.Length ? Modulations[m & 7] : "Unknown";

    public static string Printable(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        foreach (var b in data) { if (b is >= 32 and < 127) sb.Append((char)b); else return ""; }
        return sb.ToString();
    }

    static readonly HashSet<byte> StatusFirst = [0x09, 0x11, 0x13, 0x15, 0x17, 0x21, 0x23, 0x31, 0x34, 0x36, 0x3D, 0x3F, 0x41, 0x45];

    /// <summary>One line for the message list.</summary>
    public static string Summary(MipFrame f, bool sent)
    {
        var b = f.Body;
        try
        {
            switch (f.Mid)
            {
                case Mid.ModemStatus: return sent ? "Request" : ModemState(f.Handle);
                case Mid.SystemInfo when !sent && b.Length >= 6: return $"MAC {Version(b)}, PHY {Version(b.AsSpan(3))}";
                case Mid.ExtendedInfo when !sent && b.Length >= 3: return $"Boot {Version(b)}";
                case Mid.GetDeviceConfig when !sent && b.Length >= 2 && b[0] == 0: return $"{Band(b[1])}, {((b[1] & 2) == 0 ? "6LoWPAN" : "MAC only")}";
                case Mid.GetPib or Mid.GetIb or Mid.SetPib or Mid.SetIb when sent: return RegisterName(f);
                case Mid.GetPib or Mid.GetIb when !sent:
                    var (st, data) = Registers.ParseRead(b);
                    return st != 0 ? Registers.StatusText(f.Mid == Mid.GetPib, st) : data.Length <= 4 ? Bytes.Number(data).ToString() : data.ToHex();
                case Mid.PanDataReceived when !sent: return Describe(Ipv6.ReceivedBody(b).Packet, false);
                case Mid.PanDataSend when sent && b.Length > 1: return Describe(Ipv6.Parse(b.AsSpan((b[0] & 0x10) != 0 ? 2 : 1)), true);
                case Mid.JoinIndication when b.Length >= 24: { var ip = Ipv6.Normalize(b.AsSpan(0, 16)); return $"0x{ip[14]:X2}{ip[15]:X2}, {Bytes.Mac(b.AsSpan(16, 8))}"; }
                case Mid.StartNetwork when sent && b.Length >= 2: return $"PAN 0x{Bytes.U16(b, 0):X4}";
                case Mid.Event: return EventName(f.Handle);
            }
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { return "Shorter than expected"; }
        if (sent) return "Request";
        if (StatusFirst.Contains(f.Mid) && b.Length > 0) return Status(b[0]);
        return b.Length == 0 ? "" : $"{b.Length} bytes";
    }

    public static string EventName(int e) => e switch { 0 => "Another network is nearby", 0x18 => "Message with a wrong key", 0x19 => "Encrypted message, no key", 0x80 => "Node turned away", _ => $"Event 0x{e:x2}" };

    static string Describe(Ipv6.Packet? p, bool sent)
    {
        if (p == null) return "Not an IPv6 packet";
        var who = sent ? $"to {(p.Destination[0] == 0xFF ? "all nodes" : $"0x{p.DestinationShort:X4}")}" : $"from 0x{p.SourceShort:X4}";
        return p.IsEchoRequest ? $"Ping {who}" : p.IsEchoReply ? $"Ping answer {who}" : p.Next == Ipv6.Udp ? $"{p.UdpData.Length} bytes {who}" : $"Packet {who}";
    }

    static string RegisterName(MipFrame f)
    {
        var mac = f.Mid is Mid.GetPib or Mid.SetPib;
        if (f.Body.Length < (mac ? 4 : 2)) return "Request";
        var id = mac ? (uint)Bytes.Number(f.Body.AsSpan(0, 4)) : (uint)Bytes.U16(f.Body, 0);
        return Registers.All.FirstOrDefault(r => r.Mac == mac && r.Id == id)?.Name ?? id switch
        {
            Registers.PanId when mac => "macPanId", Registers.ShortAddress when mac => "macShortAddress", Registers.NeighbourTable when mac => "macNeighbourTable",
            Registers.LineNeighbours when mac => "macPOSTable", Registers.RadioNeighbours when mac => "macPOSTable_RF",
            Registers.RoutingTable when !mac => "adpRoutingTable", Registers.KeyControl when !mac => "GMKControl", _ => $"Register 0x{id:x}",
        };
    }

    /// <summary>Splits a message into its parts with a meaning for each, for the Console.</summary>
    public static List<Part> Explain(MipFrame f, bool sent)
    {
        var all = f.ToBytes();
        var parts = new List<Part>
        {
            new(all[..2].ToHex(), "Sync", "Start of message", "frame"),
            new(all[2..3].ToHex(), "Message ID", Of(f.Mid), "head"),
            new(all[3..4].ToHex(), "Handle", f.Mid == Mid.ModemStatus && !sent ? "Status: " + ModemState(f.Handle) : f.Mid == Mid.Event ? EventName(f.Handle) : f.Handle.ToString(), "head"),
            new(all[4..6].ToHex(), "Body length", $"{f.Body.Length} bytes", "head"),
            new(all[6..7].ToHex(), "Header checksum", "Correct", "frame"),
        };
        if (f.Body.Length == 0) return parts;
        var at = 0;
        void Take(int n, string label, Func<byte[], string> value)
        {
            if (at >= f.Body.Length || n <= 0) return;
            var piece = f.Body[at..Math.Min(f.Body.Length, at + n)];
            at += piece.Length;
            string v;
            try { v = value(piece); } catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { v = "Shorter than expected"; }
            parts.Add(new(piece.ToHex(), label, v, "body"));
        }
        void Text(string label)
        {
            var end = Array.IndexOf(f.Body, (byte)0, at);
            Take((end < 0 ? f.Body.Length : end + 1) - at, label, p => Encoding.ASCII.GetString(p).TrimEnd('\0'));
        }
        static string Num(byte[] p) => Bytes.Number(p).ToString();
        static string Hex4(byte[] p) => $"0x{Bytes.U16(p, 0):X4}";

        switch (f.Mid)
        {
            case Mid.SystemInfo when !sent:
                Take(3, "MAC firmware", p => Version(p)); Take(3, "PHY firmware", p => Version(p));
                Text("MAC build date"); Text("MAC build time"); Text("PHY build date"); Text("PHY build time");
                break;
            case Mid.ExtendedInfo when !sent:
                Take(3, "Boot firmware", p => Version(p)); Take(1, "Boot type", p => p[0] == 0 ? "SP boot" : "DSP boot"); Take(1, "MAC variant", p => $"0x{p[0]:x2}"); Take(8, "Tag", p => p.All(x => x == 0) ? "Empty" : p.ToHex()); Take(1, "Boot status", Num);
                break;
            case Mid.GetDeviceConfig when !sent:
                Take(1, "Result", p => p[0] == 0 ? "Success" : "Error"); Config();
                break;
            case Mid.SetDeviceConfig when sent: Config(); break;
            case Mid.GetPib or Mid.SetPib when sent: Take(4, "Register", _ => RegisterName(f)); Take(2, "Index", Num); Take(2, "Data length", Num); Take(int.MaxValue - 8192, "Value", p => p.Length <= 4 ? Num(p) : "Data"); break;
            case Mid.GetIb or Mid.SetIb when sent: Take(2, "Register", _ => RegisterName(f)); Take(2, "Index", Num); Take(2, "Data length", Num); Take(int.MaxValue - 8192, "Value", p => p.Length <= 4 ? Num(p) : "Data"); break;
            case Mid.GetPib or Mid.GetIb: Take(1, "Result", p => Registers.StatusText(f.Mid == Mid.GetPib, p[0])); Take(2, "Data length", Num); Take(int.MaxValue - 8192, "Value", p => p.Length <= 4 ? Num(p) : "Data"); break;
            case Mid.SetPib or Mid.SetIb: Take(1, "Result", p => Registers.StatusText(f.Mid == Mid.SetPib, p[0])); break;
            case Mid.StartNetwork when sent: Take(2, "PAN ID", Hex4); break;
            case Mid.StartNetworkConfirm: Take(1, "Result", p => Status(p[0])); Take(16, "Own IPv6", p => Ipv6.Text(Ipv6.Normalize(p))); break;
            case Mid.AutoJoin when sent: Take(2, "Tries", p => (p[1] & 0x80) != 0 ? "Keeps trying" : Num(p)); Take(2, "PAN ID", p => Hex4(p) == "0xFFFF" ? "Any" : Hex4(p)); Take(2, "Through node", p => Hex4(p) == "0xFFFF" ? "Any" : Hex4(p)); Take(2, "Fixed delay", p => $"{Bytes.Number(p) * 100} ms"); Take(1, "Random delay step", Num); Take(1, "Random delay range", Num);
                var rests = f.Body.Length > 10 ? f.Body[10] >> 1 & 7 : 0;
                Take(1, "Control", p => ((p[0] & 1) == 1 ? "Blacklisting off" : "Blacklisting on") + (rests is > 0 and < 5 ? $", {rests} rest step{(rests == 1 ? "" : "s")}" : ""));
                for (var i = 0; i < rests && rests < 5; i++) { Take(1, "Repeat rest", p => p[0] == 0 ? "For ever" : $"{p[0]} times"); Take(1, "Tries before rest", Num); Take(2, "Rest", p => $"{Bytes.Number(p)} s"); }
                break;
            case Mid.AutoJoinConfirm: Take(1, "Result", p => Status(p[0])); Take(2, "Own short address", Hex4); Take(2, "PAN ID", Hex4); break;
            case Mid.PanDataReceived: Take(1, "Link quality", Num); Take(1, "Control", p => (p[0] & 1) == 1 ? "Encrypted" : "Not encrypted"); if (f.Body.Length > 1 && (f.Body[1] & 2) != 0) Take(1, "Media", p => (p[0] & 3) switch { 1 => "Power line", 2 => "Radio", _ => "Automatic" }); Packet(); break;
            case Mid.PanDataSend when sent: Take(1, "Control", p => $"{((p[0] & 1) == 1 ? "Find a route, " : "")}{((p[0] & 8) != 0 ? "encrypted" : "not encrypted")}"); Packet(); break;
            default: if (!sent && StatusFirst.Contains(f.Mid)) Take(1, "Result", p => Status(p[0])); break;
        }
        Take(f.Body.Length - at, "Rest of body", p => $"{p.Length} bytes");
        parts.Add(new(all[^1..].ToHex(), "Body checksum", "Correct", "frame"));
        return parts;

        void Config()
        {
            Take(1, "Configuration", p => $"{((p[0] & 0x80) != 0 ? "IEEE 1901.2" : "G3")}, {Band(p[0])}, {((p[0] & 2) == 0 ? "6LoWPAN" : "MAC only")}");
            Take(1, "Tone offset", Num); Take(4, "Tone mask", p => $"0x{Bytes.Number(p):X8}"); Take(12, "Notched tones", p => p.All(x => x == 0) ? "None" : "Some");
            Take(1, "Power back-off", p => $"{(sbyte)p[0]} dB"); Take(1, "Modulation", p => Modulation(p[0])); Take(1, "Control flags", p => (p[0] & 1) == 0 ? "Adapts to the line" : "Fixed modulation");
        }
        void Packet()
        {
            Take(8, "IPv6 header", _ => ""); Take(16, "From", p => Ipv6.Text(p)); Take(16, "To", p => Ipv6.Text(p)); Take(int.MaxValue - 8192, "Content", p => $"{p.Length} bytes");
        }
    }
}
