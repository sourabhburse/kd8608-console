using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Kd8608.Core;

/// <summary>
/// A settings file for the modem's flash. PDT holds default values. MIP holds messages the modem runs by itself at every start.
/// Reads the vendor's text files (.pdtt, .ecft) and the converted ones (.pdt, .ecf), and gives the same bytes as the vendor's converter.
/// </summary>
public sealed partial record SettingsFile(int Type, string Path, byte[] Data, IReadOnlyList<MipFrame> Messages)
{
    public const int Mip = 2, Pdt = 6;
    public const int MaxSize = 2048;
    public string Name => NameOf(Type);
    public string FileName => System.IO.Path.GetFileName(Path);
    public static string NameOf(int type) => type == Mip ? "MIP" : "PDT";

    public static int TypeOf(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch { ".ecft" or ".ecf" => Mip, ".pdtt" or ".pdt" => Pdt, _ => -1 };
    static bool IsText(string path) => System.IO.Path.GetExtension(path).EndsWith('t') && System.IO.Path.GetExtension(path).Length == 5;

    /// <summary>Settings files in these folders. A converted file is left out when its text version is next to it.</summary>
    public static List<string> Find(params string[] folders)
    {
        var all = new List<string>();
        foreach (var f in folders.Distinct())
            try { all.AddRange(Directory.GetFiles(f).Where(p => TypeOf(p) > 0).Order(StringComparer.OrdinalIgnoreCase)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all.Where(p => IsText(p) || !all.Any(q => q.Equals(p + "t", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public static SettingsFile Load(string path)
    {
        var type = TypeOf(path); var name = System.IO.Path.GetFileName(path);
        if (type < 0) throw new ModemException($"{name} is not a MIP or PDT file.");
        byte[] raw;
        try
        {
            if (new FileInfo(path).Length > 1 << 20) throw new ModemException($"{name} is too large.");
            raw = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ModemException($"{name} cannot be read. {e.Message}"); }
        var messages = IsText(path) ? ParseText(name, System.Text.Encoding.Latin1.GetString(raw)) : Parse(type, raw, name);
        var data = IsText(path) ? Build(type, messages) : raw;
        if (messages.Count == 0) throw new ModemException($"{name} has no settings in it.");
        if (data.Length > MaxSize) throw new ModemException($"{name} is too large for the modem.");
        foreach (var m in messages)
        {
            if (m.Mid is >= 0x70 and <= 0x77) throw new ModemException($"{name} contains a message that writes flash. It is refused.");
            if (m.Mid == Core.Mid.SystemReset) throw new ModemException($"{name} restarts the modem at every start, so it would never stop restarting. It is refused.");
            if (m.Mid == 0x19 && (m.Handle & 1) != 0) throw new ModemException($"{name} silences every reply of the modem, so no app could reach it any more. It is refused.");
        }
        return new(type, path, data, messages);
    }

    /// <summary>One message per line, after the last "=". Lines that start with // are comments.</summary>
    static List<MipFrame> ParseText(string name, string text)
    {
        var all = new List<MipFrame>(); var n = 0;
        foreach (var raw in text.Split('\n'))
        {
            n++;
            var line = raw.Trim();
            if (line == "" || line.StartsWith("//")) continue;
            var hit = LinePattern().Match(line);
            if (!hit.Success) throw new ModemException($"{name}, line {n}: there is no message after the “=”.");
            var b = hit.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(x => byte.Parse(x, NumberStyles.HexNumber)).ToArray();
            var parser = new MipParser(); var found = parser.Feed(b);
            if (found.Count != 1 || parser.Skipped > 0 || found[0].ToBytes().Length != b.Length) throw new ModemException($"{name}, line {n}: the message has a wrong length or checksum.");
            all.Add(found[0]);
        }
        return all;
    }

    [GeneratedRegex(@"=\s*((?:[0-9a-fA-F]{2}\s+)*[0-9a-fA-F]{2})$")] private static partial Regex LinePattern();

    /// <summary>MIP keeps whole messages without the two sync bytes. PDT keeps only ID and body. Both end with padding and an XOR word.</summary>
    static byte[] Build(int type, List<MipFrame> messages)
    {
        var d = new List<byte>();
        foreach (var m in messages) { if (type == Mip) d.AddRange(m.ToBytes()[2..]); else { d.Add(m.Mid); d.AddRange(m.Body); } }
        while (d.Count % 4 != 0) d.Add(0);
        d.AddRange(Bytes.U32(FirmwareFolder.Xor(d.ToArray())));
        return d.ToArray();
    }

    /// <summary>Takes a converted file apart again. Throws when it is damaged or holds something this app does not know.</summary>
    public static List<MipFrame> Parse(int type, byte[] d, string name)
    {
        if (d.Length < 8 || d.Length % 4 != 0 || FirmwareFolder.Xor(d) != 0) throw new ModemException($"{name} is damaged: its checksum is wrong.");
        var all = new List<MipFrame>(); var end = d.Length - 4; var at = 0;
        while (at < end && d[at] != 0)
        {
            int size;
            MipFrame m;
            if (type == Mip)
            {
                var len = at + 5 <= end ? d[at + 2] | d[at + 3] << 8 : end;
                size = len == 0 ? 5 : len + 6;
                if (at + size > end) throw new ModemException($"{name} has an incomplete message.");
                m = new(d[at], d[at + 1], d[(at + 5)..(at + 5 + len)]);
                if (!m.ToBytes().AsSpan(2).SequenceEqual(d.AsSpan(at, size))) throw new ModemException($"{name} has a message with a wrong checksum.");
            }
            else
            {
                int At(int i) => at + i + 1 < end ? d[at + i] | d[at + i + 1] << 8 : end;
                var body = d[at] switch { 0x15 => 21, 0x1B => 8, 0x21 => 8 + At(7), 0x23 => 6 + At(5), 0x2A => 9 + At(8), 0x51 or 0xA8 => 1, 0x59 => 2, 0xA6 => 4, _ => throw new ModemException($"{name} has a setting of unknown kind 0x{d[at]:x2}. Use the .pdtt text file instead.") };
                size = body + 1;
                if (at + size > end) throw new ModemException($"{name} has an incomplete setting.");
                m = new(d[at], 0, d[(at + 1)..(at + size)]);
            }
            all.Add(m); at += size;
        }
        if (d[at..end].Any(x => x != 0) || end - at > 3) throw new ModemException($"{name} has unexpected bytes at its end.");
        return all;
    }

    public string? MacAddress => Messages.LastOrDefault(IsMac) is { } m ? Bytes.Mac(m.Body.AsSpan(8, 8)) : null;
    static bool IsMac(MipFrame m) => m.Mid == Core.Mid.SetPib && m.Body.Length == 16 && (uint)Bytes.Number(m.Body.AsSpan(0, 4)) == Registers.ExtendedAddress;
    public bool ChangesPort => Messages.Any(m => m.Mid == 0x1B);

    public IReadOnlyList<string> Contents => Describe(Messages);

    /// <summary>The main thing this file does, short enough for a list.</summary>
    public string Short
    {
        get
        {
            var all = Contents; string? With(string start) => all.FirstOrDefault(c => c.StartsWith(start));
            if (Type == Mip) return With("Starts network") is { } s ? "Coordinator, " + char.ToLowerInvariant(s[0]) + s[1..].Replace(" as coordinator", "") : With("Joins") is { } j ? "Node, " + char.ToLowerInvariant(j[0]) + j[1..].Replace(" by itself, after a random wait of up to", " within") + (MacAddress == null ? ", keeps its MAC address" : "") : all.FirstOrDefault() ?? "Only start commands";
            return string.Join(", ", new[] { With("Uses the")?[9..], With("Keeps the radio") != null ? "radio on one channel" : With("Lets the radio") != null ? "radio hops" : null }.OfType<string>()) is { Length: > 0 } t ? char.ToUpperInvariant(t[0]) + t[1..] : all.FirstOrDefault() ?? "Only start commands";
        }
    }

    /// <summary>What these settings do, in plain words. Keys are never shown.</summary>
    public static IReadOnlyList<string> Describe(IReadOnlyList<MipFrame> messages)
    {
        var say = new List<string>(); var other = 0;
        foreach (var m in messages)
        {
            var b = m.Body;
            switch (m.Mid)
            {
                case var _ when IsMac(m): say.Add($"Sets the MAC address to {Bytes.Mac(b.AsSpan(8, 8))}"); break;
                case Core.Mid.SetDeviceConfig when b.Length >= 21: say.Add($"Uses the {Names.Band(b[0])} band"); break;
                case Core.Mid.StartNetwork when b.Length >= 2: say.Add($"Starts network 0x{Bytes.U16(b, 0):X4} as coordinator"); break;
                case Core.Mid.AutoJoin when b.Length >= 11:
                    var pan = Bytes.U16(b, 2); var top = (1 << Math.Min(b[9], (byte)20)) * b[8] / 10.0;
                    say.Add($"Joins {(pan == 0xFFFF ? "any network" : $"network 0x{pan:X4}")} by itself, after a random wait of up to {(top < 120 ? $"{top:0} seconds" : $"{top / 60:0} minutes")}"); break;
                case Core.Mid.SetPib when b.Length >= 9 && Bytes.Number(b.AsSpan(0, 4)) == 0x022B:
                    say.Add(b[8] == 0 ? "Keeps the radio on one channel, without frequency hopping" : "Lets the radio hop between channels"); break;
                case 0x1B: say.Add("Changes the speed of the serial port"); break;
                case Core.Mid.SetPib when b.Length >= 4 && Bytes.Number(b.AsSpan(0, 4)) == 0x71: say.Add("Sets the network key"); break;
                case Core.Mid.Init or 0x19: break;
                default: other++; break;
            }
        }
        if (other > 0) say.Add($"Sets {other}{(say.Count > 0 ? " other" : "")} value{(other == 1 ? "" : "s")}");
        return say;
    }
}
