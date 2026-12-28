namespace Kd8608.Core;

/// <summary>Message IDs of the KD8K Message Interface Protocol (PG-KD01) that this app uses.</summary>
public static class Mid
{
    public const byte PanDataSend = 0x08, PanDataConfirm = 0x09, PanDataReceived = 0x0A;
    public const byte PanReset = 0x12, PanResetConfirm = 0x13;
    public const byte SystemInfo = 0x14, SetDeviceConfig = 0x15, Init = 0x16, InitConfirm = 0x17, GetDeviceConfig = 0x18;
    public const byte SystemReset = 0x1A, ExtendedInfo = 0x1F;
    public const byte GetPib = 0x20, SetPib = 0x21, GetIb = 0x22, SetIb = 0x23;
    public const byte RouteError = 0x2F, StartNetwork = 0x35, StartNetworkConfirm = 0x36;
    public const byte JoinIndication = 0x3B, Leave = 0x3C, LeaveConfirm = 0x3D, LeaveIndication = 0x3E, NetworkStatus = 0x3F;
    public const byte PathDiscovery = 0x42, PathDiscoveryConfirm = 0x43, AutoJoin = 0x44, AutoJoinConfirm = 0x45;
    public const byte ModemStatus = 0x46, Event = 0x4C;
    public const byte FlashStart = 0x70, FlashMiddle = 0x71, FlashEnd = 0x72, FlashPartitionRead = 0x73, FlashPartitionControl = 0x74, FlashRead = 0x75;
    public const byte FlashAclControl = 0x77;

    /// <summary>
    /// Messages that write, erase, switch or lock flash. <see cref="ModemClient.SendAsync"/> refuses them, whoever asks.
    /// Firmware update has its own way out, <see cref="ModemClient.WriteFlashAsync"/>, which lets only <see cref="IsPlainUpdate"/> messages through.
    /// </summary>
    public static bool WritesFlash(byte mid) => mid is FlashStart or FlashMiddle or FlashEnd or FlashPartitionControl or FlashAclControl;

    /// <summary>
    /// True for a step that writes a MAC or PHY image, a MIP or PDT file, or the activation record, and leaves write protection alone. The control byte must be 0: bit 6 locks the flash, bit 7 unlocks it.
    /// Boot loader, device table and access list are other partition types and are refused.
    /// </summary>
    public static bool IsPlainUpdate(MipFrame f) => f.Body.Length >= 2 && f.Mid switch
    {
        FlashStart => f.Body[0] is 0 or 2 or 4 or 5 or 6 && f.Body[1] == 0,
        FlashMiddle => f.Body[0] is 4 or 5,
        FlashEnd => f.Body[0] is 2 or 4 or 5 or 6 && f.Body[1] == 0,
        _ => false,
    };
}

/// <summary>One message: sync 16 02, header (ID, handle, length LSB first, XOR checksum), body, XOR checksum when there is a body.</summary>
public sealed record MipFrame(byte Mid, byte Handle, byte[] Body)
{
    public byte[] ToBytes()
    {
        var b = new byte[Body.Length == 0 ? 7 : Body.Length + 8];
        b[0] = 0x16; b[1] = 0x02; b[2] = Mid; b[3] = Handle;
        b[4] = (byte)Body.Length; b[5] = (byte)(Body.Length >> 8);
        b[6] = Xor(b.AsSpan(2, 4));
        if (Body.Length > 0)
        {
            Body.CopyTo(b, 7);
            b[^1] = Xor(Body);
        }
        return b;
    }

    public static byte Xor(ReadOnlySpan<byte> data)
    {
        byte x = 0;
        foreach (var d in data) x ^= d;
        return x;
    }

    public string Hex => Convert.ToHexString(ToBytes()).ToLowerInvariant().SpaceOut();
}

/// <summary>Turns a byte stream into messages. Copes with split reads, joined reads, stray text and damaged messages.</summary>
public sealed class MipParser
{
    public const int MaxBody = 4096;
    readonly List<byte> _buf = new();

    /// <summary>Bytes that belonged to no valid message.</summary>
    public long Skipped { get; private set; }

    public List<MipFrame> Feed(ReadOnlySpan<byte> data)
    {
        foreach (var d in data) _buf.Add(d);
        var found = new List<MipFrame>();
        var pos = 0;
        while (true)
        {
            while (pos < _buf.Count && !(_buf[pos] == 0x16 && (pos + 1 >= _buf.Count || _buf[pos + 1] == 0x02))) { pos++; Skipped++; }
            var left = _buf.Count - pos;
            if (left < 7) break;
            var head = (byte)(_buf[pos + 2] ^ _buf[pos + 3] ^ _buf[pos + 4] ^ _buf[pos + 5]);
            var len = _buf[pos + 4] | _buf[pos + 5] << 8;
            if (head != _buf[pos + 6] || len > MaxBody) { pos++; Skipped++; continue; }
            var total = len == 0 ? 7 : len + 8;
            if (left < total) break;
            var body = _buf.GetRange(pos + 7, len).ToArray();
            if (len > 0 && MipFrame.Xor(body) != _buf[pos + total - 1]) { pos++; Skipped++; continue; }
            found.Add(new MipFrame(_buf[pos + 2], _buf[pos + 3], body));
            pos += total;
        }
        _buf.RemoveRange(0, pos);
        return found;
    }
}

public static class Bytes
{
    public static string SpaceOut(this string hex) => string.Join(' ', hex.Chunk(2).Select(c => new string(c)));
    public static string ToHex(this IEnumerable<byte> b) => string.Join(' ', b.Select(x => x.ToString("x2")));

    public static byte[] FromHex(string text)
    {
        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != ':' && c != ',').ToArray());
        if (clean.Length % 2 != 0 || clean.Any(c => !Uri.IsHexDigit(c))) throw new ModemException("Enter whole hex bytes, such as 1a 00.");
        return Convert.FromHexString(clean);
    }

    public static byte[] U16(int v) => [(byte)v, (byte)(v >> 8)];
    public static byte[] U32(long v) => [(byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24)];
    public static int U16(ReadOnlySpan<byte> b, int at) => b[at] | b[at + 1] << 8;

    /// <summary>Little endian number of any length up to 8 bytes.</summary>
    public static long Number(ReadOnlySpan<byte> b)
    {
        long v = 0;
        for (var i = Math.Min(b.Length, 8) - 1; i >= 0; i--) v = v << 8 | b[i];
        return v;
    }

    /// <summary>A 64-bit address arrives least significant byte first and is written most significant first.</summary>
    public static string Mac(ReadOnlySpan<byte> lsbFirst)
    {
        var a = lsbFirst.ToArray();
        Array.Reverse(a);
        return string.Join(':', a.Select(x => x.ToString("x2")));
    }

    public static byte[] MacBytes(string mac)
    {
        var a = FromHex(mac);
        if (a.Length != 8) throw new ModemException("A MAC address has 8 bytes.");
        Array.Reverse(a);
        return a;
    }
}

/// <summary>A problem with a message the person can act on.</summary>
public class ModemException(string message) : Exception(message);
