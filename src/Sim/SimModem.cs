using System.Net;
using System.Net.Sockets;
using Kd8608.Core;

namespace Kd8608.Sim;

/// <summary>
/// A pretend KD8608 that speaks MIP over TCP, like a modem behind ser2net. Identity and register values were read from a real board.
/// It exists so nothing risky has to be tried on hardware first. It records every message it gets.
/// </summary>
public sealed class SimModem : IAsyncDisposable
{
    readonly TcpListener _listener;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _write = new(1, 1);
    TcpClient? _client;
    public List<MipFrame> Seen { get; } = new();
    public bool Mute { get; set; }
    /// <summary>Flash faults to try out: write protection, a refused section, a lost reply, a pulled cable, a failed start.</summary>
    public bool Locked { get; set; }
    public int RefuseAt { get; set; } = -1;
    public int LoseReplyAt { get; set; } = -1;
    public int PullCableAt { get; set; } = -1;
    public bool KeepOldOnRestart { get; set; }
    public TimeSpan SectionTime { get; init; } = TimeSpan.Zero;
    /// <summary>Finished files by type, as they arrived.</summary>
    public Dictionary<int, byte[]> Flashed { get; } = new();
    readonly Dictionary<int, byte[][]> _slots = new()
    {
        [4] = [Slot("261217", "155200", "4000050000BE9E001400000054BE9B00"), Slot("261218", "111600", "42000500007A9E0014000000567A9B00")],
        [5] = [Slot("261217", "155100", "010005021049FF00180000000949FA02"), Slot("261218", "111500", "460005003081F500170000006181F000")],
    };
    /// <summary>MIP (2) and PDT (6) have one copy each. This is the vendor's fast join MIP, as found on real nodes.</summary>
    public Dictionary<int, byte[]> Settings { get; } = new() { [2] = Convert.FromHexString("1600000016190000001944000B004F00C0FFFFFFFF0000640101A40035FE509B") };
    public bool SettingsUnreadable { get; set; }
    public bool CorruptSettings { get; set; }
    bool _settingsDone = true;
    readonly Dictionary<int, int> _running = new() { [4] = 1, [5] = 1 };
    Dictionary<int, int>? _next;
    int _fileType, _section, _messages;
    uint _fileSize;
    readonly List<byte> _file = new();

    static byte[] Slot(string date, string time, string header)
    {
        var d = Convert.FromHexString(date); var t = Convert.FromHexString(time);
        return [0x50, 0xFF, 0xFF, 0xFF, d[0], 0x20, d[1], d[2], t[2], t[1], t[0], 0, 0, 0, 0, 0, 0x80, 0xFF, 0xFF, 0xFF, .. Convert.FromHexString(header)];
    }
    public TimeSpan JoinGap { get; init; } = TimeSpan.FromMilliseconds(300);
    public int Port { get; }
    public int Status { get; private set; } = 2;
    int _pan = 0xFFFF, _short = 0xFFFF;
    byte[] _config = Convert.FromHexString("1921FFFFFF00000000000000000000000000" + "04000C");

    /// <summary>Real KD8608 boards have radio too. Their radio values are 2 bytes long.</summary>
    public bool HasRadio { get; init; } = true;
    static bool IsRadio(Register r) => r.Group is Registers.Radio or Registers.RadioTiming;
    readonly Dictionary<(bool, uint), byte[]> _reg = new(), _afterInit = new();
    /// <summary>Address, next hop, hops, link quality, and whether radio carries the last hop.</summary>
    static readonly (int At, int Via, int Hops, int Lqi, bool Radio)[] Plan = [(1, 1, 1, 120, false), (2, 2, 1, 96, true), (3, 2, 2, 0, false), (4, 2, 2, 0, true), (5, 5, 1, 44, false)];
    bool FirstByRadio(int via) => HasRadio && Plan.First(n => n.At == via).Radio;
    readonly List<int> _joined = new();

    public SimModem(int port = 0)
    {
        foreach (var r in Registers.All.Where(r => r.Editable)) _afterInit[(r.Mac, r.Id)] = r.Mac && !IsRadio(r) || r.Id == 0x12 ? Bytes.U32(r.Default!.Value) : Bytes.U16((int)r.Default!.Value);
        foreach (var (k, v) in _afterInit) _reg[k] = v;
        // Values found on the real board, set there by its startup commands.
        foreach (var (name, v) in new[] { ("adpNetTraversalTime", 6), ("adpRREPWait", 7), ("adpMaxJoinWaitTime", 120), ("adpBroadcastLogTableEntryTTL", 120), ("adpRoutingTableEntryTTL", 86400), ("adpLowLQIValue", 40), ("adpHighLQIValue", 120), ("macMaxBE", 8), ("macBeaconRandomizationWindowLength", 20),
            (Registers.Hopping, 1), (Registers.RadioBeacons, 50), ("macAdaptivePowerLowBound_RF", 74), ("macMinInterTxInterval_RF", 130), ("macMinGuardTime_RF", 3) })
        {
            var r = Registers.Find(name);
            _reg[(r.Mac, r.Id)] = Bytes.U32(v)[.._reg[(r.Mac, r.Id)].Length];
        }
        _reg[(true, 0x0220)] = Bytes.U16(4);
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop();
    }

    async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var c = await _listener.AcceptTcpClientAsync(_stop.Token);
                c.NoDelay = true;
                _client = c;
                _ = Serve(c);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    async Task Serve(TcpClient c)
    {
        var p = new MipParser(); var buf = new byte[2048];
        try
        {
            var s = c.GetStream();
            int n;
            while ((n = await s.ReadAsync(buf, _stop.Token)) > 0)
                foreach (var f in p.Feed(buf.AsSpan(0, n))) { lock (Seen) Seen.Add(f); if (!Mute) await Handle(f); }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void DropLink() => _client?.Close();
    public MipFrame[] SeenCopy() { lock (Seen) return Seen.ToArray(); }

    public async Task Say(byte mid, byte handle, byte[] body)
    {
        var c = _client; if (c is not { Connected: true }) return;
        var b = new MipFrame(mid, handle, body).ToBytes();
        await _write.WaitAsync();
        try
        {
            // Split now and then, as a real serial line does.
            var cut = b.Length > 12 ? 9 : b.Length;
            await c.GetStream().WriteAsync(b.AsMemory(0, cut));
            if (cut < b.Length) await c.GetStream().WriteAsync(b.AsMemory(cut));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { _write.Release(); }
    }

    Task SetStatus(int s) { Status = s; return Say(Mid.ModemStatus, (byte)s, []); }

    static byte[] Data(byte[] d) => [0, .. Bytes.U16(d.Length), .. d];

    async Task Handle(MipFrame f)
    {
        var b = f.Body;
        switch (f.Mid)
        {
            case Mid.SystemInfo: await Say(f.Mid, 0, [.. _slots[5][_running[5]][20..23], .. _slots[4][_running[4]][20..23], .. Convert.FromHexString("446563202034203230323600" + "30393A32333A353900" + "4E6F7620323720323032360031353A35393A343000")]); break;
            case Mid.ExtendedInfo: await Say(f.Mid, 0, Convert.FromHexString("0103020132000000000000000000")); break;
            case Mid.GetDeviceConfig: await Say(f.Mid, 0, [0, .. _config]); break;
            case Mid.ModemStatus: await Say(f.Mid, (byte)Status, []); break;
            case Mid.GetPib: await Say(f.Mid, f.Handle, ReadMac((uint)Bytes.Number(b.AsSpan(0, 4)), Bytes.U16(b, 4))); break;
            case Mid.GetIb: await Say(f.Mid, f.Handle, ReadPan((uint)Bytes.U16(b, 0), Bytes.U16(b, 2))); break;
            case Mid.SetPib: _reg[(true, (uint)Bytes.Number(b.AsSpan(0, 4)))] = b[8..]; await Say(f.Mid, f.Handle, [0]); break;
            case Mid.SetIb: _reg[(false, (uint)Bytes.U16(b, 0))] = b[6..]; await Say(f.Mid, f.Handle, [0]); break;
            case Mid.SystemReset: _joined.Clear(); _pan = _short = 0xFFFF; await Task.Delay(100); if (_next != null && !KeepOldOnRestart) foreach (var (k, v) in _next) _running[k] = v; _next = null; await SetStatus(0); break;
            case Mid.PanReset: _joined.Clear(); _pan = _short = 0xFFFF; await Say(Mid.PanResetConfirm, 0, [0]); break;
            case Mid.SetDeviceConfig: _config = b; await Say(f.Mid, f.Handle, [0]); break;
            case Mid.Init:
                foreach (var (k, v) in _afterInit) _reg[k] = v;   // as the guide warns: INIT wipes what was set before
                await Say(Mid.InitConfirm, 0, [0]); await SetStatus(1); break;
            case Mid.StartNetwork:
                _pan = Bytes.U16(b, 0); _short = 0;
                await Say(Mid.StartNetworkConfirm, 0, [0, .. Ipv6.LinkLocal(_pan, 0).Reverse()]); await SetStatus(4);
                _ = Joins(); break;
            case Mid.AutoJoin:
                await SetStatus(3); _pan = Bytes.U16(b, 2) == 0xFFFF ? 0x4400 : Bytes.U16(b, 2); _short = 7;
                await Say(Mid.AutoJoinConfirm, 0, [0, 7, 0, .. Bytes.U16(_pan), .. new byte[42]]); await SetStatus(4); break;
            case Mid.PanDataSend: await Data(f); break;
            case Mid.PathDiscovery:
                var to = Bytes.U16(b, 0); var hit = Plan.FirstOrDefault(x => x.At == to);
                if (!_joined.Contains(to)) { await Say(Mid.PathDiscoveryConfirm, 0, [.. Bytes.U16(to), 0xA0]); break; }
                byte M(bool radio) => (byte)(HasRadio && radio ? 0x0C : 0);
                byte[] hops = hit.Via == to ? [0, (byte)to, M(hit.Radio), 9] : [0, (byte)hit.Via, M(FirstByRadio(hit.Via)), 9, 0, (byte)to, M(hit.Radio), 14];
                await Say(Mid.PathDiscoveryConfirm, 0, [.. Bytes.U16(to), 0, 0xF0, 0, 0, (byte)to, .. hops, 0, (byte)hit.Via, 0, 9, 0, 0, 0, 9]); break;
            case Mid.Leave:
                var mac = Bytes.Mac(b); var who = _joined.FirstOrDefault(x => MacOf(x) == mac);
                if (who == 0) { await Say(Mid.LeaveConfirm, 0, [0x81, .. b]); break; }
                _joined.Remove(who); await Say(Mid.LeaveConfirm, 0, [0, .. b]); break;
            case Mid.FlashStart or Mid.FlashMiddle or Mid.FlashEnd:
                var at = ++_messages;
                if (at == PullCableAt) { DropLink(); break; }
                if (SectionTime > TimeSpan.Zero) await Task.Delay(SectionTime);
                var status = at == RefuseAt ? (byte)3 : Flash(f);
                if (at == LoseReplyAt) break;
                await Say(f.Mid, f.Mid == Mid.FlashMiddle ? f.Handle : (byte)0, [status]); break;
            case Mid.FlashRead: await Say(f.Mid, f.Handle, ReadFile(b)); break;
            case Mid.FlashPartitionRead:
                await Say(f.Mid, 0, b[0] switch
                {
                    4 or 5 => [(byte)(0x20 | b[0]), .. _slots[b[0]][0], .. _slots[b[0]][1]],
                    2 or 6 => Settings.TryGetValue(b[0], out var held)
                        ? [(byte)(0x10 | b[0]), (byte)(_settingsDone ? 0x50 : 0xFE), 0xFF, 0xFF, 0xFF, 0x26, 0x20, 0x12, 0x18, 0x00, 0x17, 0x11, 0, .. Bytes.U32(held.Length), 0, 0, 0, 0]
                        : [(byte)(0x10 | b[0]), .. Enumerable.Repeat((byte)0xFF, 20)],
                    0xAF => [(byte)(Locked ? 0x0A : 0)],
                    _ => [(byte)(b[0] & 15)],
                }); break;
        }
    }

    byte[] ReadFile(byte[] b)
    {
        if (SettingsUnreadable || !Settings.TryGetValue(b[0], out var d)) return [];
        var at = (int)Bytes.Number(b.AsSpan(1, 3));
        return d[Math.Min(at, d.Length)..Math.Min(d.Length, at + Bytes.U16(b, 4))];
    }

    /// <summary>Keeps to the status codes of PG-KD01 section 7.</summary>
    byte Flash(MipFrame f)
    {
        var b = f.Body;
        if (Locked) return 0x32;
        if (f.Mid == Mid.FlashStart)
        {
            if (b[0] == 0)
            {
                var want = new Dictionary<int, int>();
                foreach (var (type, word) in new[] { (4, b[(18 + 8)..(18 + 12)]), (5, b[(18 + 16)..(18 + 20)]) })
                {
                    var hit = Array.FindIndex(_slots[type], s => s[0] == 0x50 && s.AsSpan(20, 4).SequenceEqual(word));
                    if (hit < 0) return 0x14;
                    want[type] = hit;
                }
                _next = want; return 0;
            }
            if (b[0] is not (2 or 4 or 5 or 6)) return 0x20;
            (_fileType, _section) = (b[0], 0); _fileSize = (uint)Bytes.Number(b.AsSpan(10, 4));
            _file.Clear(); _file.AddRange(b[18..]);
            if (b[0] is 2 or 6) { Settings[b[0]] = [.. _file, 0xFF, 0xFF, 0xFF, 0xFF]; _settingsDone = false; return 0; }   // one copy: the old one is gone now
            if (FirmwareFolder.Xor(b.AsSpan(18, 16)) != 0) return 0x10;
            _slots[_fileType][1 - _running[_fileType]][0] = 0x40;   // the spare copy is incomplete from here on
            return 0;
        }
        if (b[0] != _fileType) return 0x20;
        if (f.Mid == Mid.FlashMiddle)
        {
            if (b[1] == (byte)_section && _section > 0) return 0x22;
            if (b[1] != (byte)(_section + 1)) return 0x21;
            _section++; _file.AddRange(b[2..]); return 0;
        }
        _file.AddRange(b[2..]);
        var d = _file.ToArray();
        if (d.Length != _fileSize || FirmwareFolder.Xor(d) != 0) return 0x30;
        Flashed[_fileType] = d;
        if (_fileType is 2 or 6) { if (CorruptSettings) d[4] ^= 1; Settings[_fileType] = d; _settingsDone = true; return 0; }
        _slots[_fileType][1 - _running[_fileType]] = Slot("261218", "140000", Convert.ToHexString(d[..16]));
        return 0;
    }

    static string MacOf(int at) => $"01:02:03:04:05:06:07:{at + 9:x2}";

    /// <summary>Puts a removed node back in the tables, as a real modem keeps it there for a while.</summary>
    public void Relist(int at) => _joined.Add(at);

    async Task Joins()
    {
        foreach (var n in Plan)
        {
            await Task.Delay(JoinGap);
            if (Status != 4 || _short != 0) return;
            _joined.Add(n.At);
            await Say(Mid.JoinIndication, 0, [.. Ipv6.LinkLocal(_pan, n.At).Reverse(), .. Bytes.MacBytes(MacOf(n.At)), 0]);
        }
    }

    async Task Data(MipFrame f)
    {
        var p = Ipv6.Parse(f.Body.AsSpan(1));
        await Say(Mid.PanDataConfirm, f.Handle, [(byte)(p == null ? 0x88 : 0)]);
        if (p == null || p.Destination[0] == 0xFF || !_joined.Contains(p.DestinationShort)) return;
        if (p.DestinationShort == 5) return;   // this node never answers, so the app's timeouts can be seen
        await Task.Delay(40);
        if (p.IsEchoRequest)
        {
            var r = p.Payload.ToArray(); r[0] = 129; r[2] = r[3] = 0;
            await Say(Mid.PanDataReceived, 0, [93, 1, .. Ipv6.Build(_pan, p.DestinationShort, p.SourceShort, Ipv6.Icmp, r)]);
        }
        else if (p.Next == Ipv6.Udp) await Say(Mid.PanDataReceived, 0, [93, 1, .. Ipv6.UdpPacket(_pan, p.DestinationShort, p.SourceShort, 0xF0B2, 0xF0B2, [.. "Got "u8, .. p.UdpData])]);
    }

    /// <summary>Table bytes captured from a real modem, by MAC or not, number and index. They win over the made-up ones.</summary>
    public Dictionary<(bool Mac, uint Id, int Index), byte[]> Replay { get; } = [];

    byte[] ReadMac(uint id, int index)
    {
        if (Replay.TryGetValue((true, id, index), out var real)) return Data(real);
        switch (id)
        {
            case Registers.PanId: return Data(Bytes.U32(_pan));
            case Registers.ShortAddress: return Data(Bytes.U32(_short));
            case Registers.ExtendedAddress: return Data(Bytes.MacBytes("01:02:03:04:05:06:07:09"));
            // As on the real board: two short tables counted from 0, and the old one is gone. Node 1 is heard over both.
            case Registers.LineNeighbours or Registers.RadioNeighbours when HasRadio:
                var radio = id == Registers.RadioNeighbours;
                var heard = Plan.Where(n => n.Hops == 1 && _joined.Contains(n.At) && (n.Radio == radio || radio && n.At == 1)).ToArray();
                if (index == 0xFFFF) return Data(Bytes.U32(heard.Length));
                if (index >= heard.Length) return [2];
                byte[] entry = [(byte)heard[index].At, 0, (byte)(heard[index].Radio == radio ? heard[index].Lqi : 90), 0xFA];
                return Data(radio ? [.. entry, 0, 0, 0, 0xFA, 0, 0, 0, 0, 0, 0] : entry);
            case Registers.LineNeighbours or Registers.NeighbourTable when HasRadio || id == Registers.LineNeighbours: return [1];
            case Registers.NeighbourTable:
                var near = Plan.Where(n => n.Hops == 1 && _joined.Contains(n.At)).ToArray();
                if (index == 0xFFFF) return Data(Bytes.U32(near.Length));
                if (index < 1 || index > near.Length) return [2];
                var e = new byte[23]; e[0] = (byte)near[index - 1].At; e[13] = (byte)near[index - 1].Lqi;
                return Data(e);
        }
        if (!HasRadio && id is >= 0x0200 and < 0x0300) return [1];
        return _reg.TryGetValue((true, id), out var v) ? Data(v) : [1];
    }

    byte[] ReadPan(uint id, int index)
    {
        if (Replay.TryGetValue((false, id, index), out var real)) return Data(real);
        if (id == Registers.RoutingTable)
        {
            var r = Plan.Where(n => _joined.Contains(n.At)).ToArray();
            if (index == 0xFFFF) return Data(Bytes.U16(r.Length));
            return index < r.Length ? Data([.. Bytes.U16(r[index].At), .. Bytes.U16(r[index].Via), 20, 0, (byte)(HasRadio ? r[index].Hops << 4 : r[index].Hops), 0, 0, (byte)(FirstByRadio(r[index].Via) ? 0x80 : 0)]) : [0xF1];
        }
        return _reg.TryGetValue((false, id), out var v) ? Data(v) : [0xF0, 0, 0];
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop(); _client?.Close();
    }
}
