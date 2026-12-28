using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Kd8608.Core;

public sealed record SetupOptions
{
    public bool Coordinator { get; init; } = true;
    public string Band { get; init; } = "FCC";          // FCC | CENELEC-A | ARIB
    public int Pan { get; init; } = 0x4406;
    public bool AnyNetwork { get; init; }
    public bool KeyFromSeed { get; init; } = true;
    public string Seed { get; init; } = "01020304";
    public int PowerBackoff { get; init; } = 4;
    public int Modulation { get; init; }
    public bool Adapt { get; init; } = true;
}

public sealed record SetupStep(string Name, string? Hex) { public string State { get; set; } = ""; public string Note { get; set; } = ""; }
/// <summary>One message to or from a node. At is 0xFFFF for a message to all. Failed means that it did not go out.</summary>
public sealed record Talk(int N, DateTime Time, int At, bool Out, string Text, bool Failed = false);
public sealed record Activity(DateTime Time, string Text, bool Attention = false);
public sealed record RegisterValue(Register Register, long? Value, string Text, string Raw, string? Error);

public sealed class Node
{
    public int Short { get; init; }
    public string? Mac { get; set; }
    public int? NextHop { get; set; }
    public int? Hops { get; set; }
    /// <summary>What carries the first hop towards this node: true is radio, false is power line, null when the modem did not say.</summary>
    public bool? Radio { get; set; }
    /// <summary>Link quality of a direct neighbour. A hybrid modem can hear the same node over both.</summary>
    public int? LineLqi { get; set; }
    public int? RadioLqi { get; set; }
    /// <summary>The modem itself counts this direct link as weak.</summary>
    public bool Weak { get; set; }
    public bool Direct => NextHop == Short;
    /// <summary>Quality of the link in use. A node behind another one has none of its own here.</summary>
    public int? Lqi => !Direct ? null : Radio switch { true => RadioLqi, false => LineLqi, _ => LineLqi ?? RadioLqi };
    public int[]? Path { get; set; }
    /// <summary>What carries each hop of <see cref="Path"/>, one fewer than the addresses.</summary>
    public bool?[]? PathRadio { get; set; }
    public int PingsSent { get; set; }
    public int PingsAnswered { get; set; }
    public int? LastMs { get; set; }
    public bool Reachable => NextHop != null;
}

/// <summary>Everything the app knows and can do with one modem. Screens read <see cref="Snapshot"/> and call the methods.</summary>
public sealed class Session : IAsyncDisposable
{
    readonly string _dataDir;
    readonly Lock _gate = new();
    readonly SemaphoreSlim _connecting = new(1, 1), _busy = new(1, 1);
    readonly SortedDictionary<int, Node> _nodes = new();
    readonly LinkedList<Activity> _activity = new();
    readonly List<Talk> _talk = [];
    int _talkN;
    readonly ConcurrentDictionary<int, TaskCompletionSource> _echo = new();
    CancellationTokenSource _life = new();
    ModemClient? _c;
    int _seq, _missed;
    /// <summary>Tables this firmware turned out not to have, so they are not asked for again.</summary>
    readonly HashSet<uint> _missing = [];
    /// <summary>Nodes that left. The modem's own tables still list them for a while.</summary>
    readonly HashSet<int> _gone = [];
    /// <summary>True for a modem with power line and radio.</summary>
    public bool Hybrid { get; private set; }

    public string LinkState { get; private set; } = "idle";   // idle | opening | live | lost
    public LinkSettings? Link { get; private set; }
    public string? ErrorTitle { get; private set; }
    public string? ErrorText { get; private set; }
    public bool Answering { get; private set; }
    public int Status { get; private set; } = -1;
    public int Pan { get; private set; } = 0xFFFF;
    public int Short { get; private set; } = 0xFFFF;
    public string Mac { get; private set; } = "";
    public string MacVersion { get; private set; } = "";
    public string PhyVersion { get; private set; } = "";
    public string BootVersion { get; private set; } = "";
    public byte[] Config { get; private set; } = [];
    public List<SetupStep> Setup { get; private set; } = [];
    public bool SetupRunning { get; private set; }
    public UpdateState? Update { get; private set; }
    public int WeakBelow { get; private set; } = 52;

    public event Action? Changed;
    public event Action<LogEntry>? Logged;

    /// <summary>How often to look again. Tests shorten these.</summary>
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan RetryEvery { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RawWait { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan RestartWait { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan AnswerWait { get; init; } = TimeSpan.FromSeconds(20);

    public Session(string dataDir) { _dataDir = dataDir; Directory.CreateDirectory(dataDir); }

    public bool Connected => Status == 4;
    public bool IsCoordinator => Connected && Short == 0;
    ModemClient Client => LinkState == "live" && _c != null ? _c : throw new ModemException("No modem is connected.");
    /// <summary>Call before anything that talks to the modem: an update must not be disturbed.</summary>
    public void Quiet() { if (Update is { Running: true }) throw new ModemException("Wait until the firmware update has finished."); _ = Client; }
    void Touch() => Changed?.Invoke();

    void Note(string text, bool attention = false)
    {
        lock (_gate)
        {
            _activity.AddFirst(new Activity(DateTime.Now, text, attention));
            while (_activity.Count > 100) _activity.RemoveLast();
        }
        Touch();
    }

    // ---- connection -------------------------------------------------------------------------------------------

    public async Task ConnectAsync(LinkSettings s)
    {
        await DisconnectAsync();
        var life = _life;
        Link = s; LinkState = "opening"; ErrorTitle = ErrorText = null; Touch();
        try { await OpenAsync(s, life); }
        catch (Exception e)
        {
            if (life != _life) return;
            LinkState = "idle";
            SetError(e);
            Touch();
            if (e is ModemException) throw;
            throw new ModemException(ErrorTitle + " " + ErrorText);
        }
    }

    void SetError(Exception e)
    {
        (ErrorTitle, ErrorText) = e is LinkException l ? (l.Title, l.Text) : ("The connection failed.", e.Message);
    }

    async Task OpenAsync(LinkSettings s, CancellationTokenSource life)
    {
        await _connecting.WaitAsync(life.Token);
        ModemClient? c = null;
        try
        {
            var stream = await Links.OpenAsync(s, life.Token);
            c = new ModemClient(stream, s.IsTcp ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(700));
            Exception? ended = null; var closed = false;
            void Early(Exception? e) { ended = e; closed = true; }
            c.Closed += Early;
            c.Logged += e => Logged?.Invoke(e);
            c.Received += OnReceived;
            c.Start();
            MipFrame info;
            try { info = await c.AskAsync(new(Mid.SystemInfo, 0, []), Mid.SystemInfo, attempts: 3, ct: life.Token); }
            catch (ModemException)
            {
                if (closed && s.IsTcp) throw new LinkException("The DCU closed the connection.", "Another program may already be using this ser2net port.");
                throw s.IsTcp
                    ? new LinkException("No modem answered.", "The DCU accepted the connection. Check the baud rate in ser2net, and that nothing else on the DCU is using the modem.")
                    : new LinkException("No modem answered.", $"{s.Port} opened, but nothing replied. Try another baud rate or port.");
            }
            if (info.Body.Length < 6) throw new LinkException("The modem's answer was too short.", "Check the baud rate and the cable.");
            MacVersion = Names.Version(info.Body); PhyVersion = Names.Version(info.Body.AsSpan(3));
            _c = c; _missed = 0; Hybrid = false; lock (_gate) { _missing.Clear(); _gone.Clear(); } Answering = true;
            c.Closed -= Early;
            c.Closed += e => OnLost(c, s, life);
            LinkState = "live"; ErrorTitle = ErrorText = null;
            await ReadIdentityAsync(c, life.Token);
            if (closed) OnLost(c, s, life);
            _ = Task.Run(() => PollLoop(c, life.Token));
            Touch();
        }
        catch
        {
            if (c != null) { if (_c == c) _c = null; await c.DisposeAsync(); }
            throw;
        }
        finally { _connecting.Release(); }
    }

    async Task ReadIdentityAsync(ModemClient c, CancellationToken ct)
    {
        var boot = await c.AskAsync(new(Mid.ExtendedInfo, 0, []), Mid.ExtendedInfo, attempts: 2, ct: ct);
        if (boot.Body.Length >= 3) BootVersion = Names.Version(boot.Body);
        var cfg = await c.AskAsync(new(Mid.GetDeviceConfig, 0, []), Mid.GetDeviceConfig, attempts: 2, ct: ct);
        if (cfg.Body.Length >= 22 && cfg.Body[0] == 0) Config = cfg.Body[1..22];
        var (st, mac) = await ReadRawAsync(true, Registers.ExtendedAddress, 0, false, ct);
        if (st == 0 && mac.Length == 8) Mac = Bytes.Mac(mac);
        await RefreshNetworkAsync(false, ct);
    }

    void OnLost(ModemClient c, LinkSettings s, CancellationTokenSource life)
    {
        lock (_gate)
        {
            if (_c != c || life != _life || life.IsCancellationRequested) return;
            _c = null;
        }
        LinkState = "lost"; Answering = false; Status = -1;
        Note($"The link to {s.Label} dropped. Trying again.", true);
        _ = Task.Run(async () =>
        {
            await c.DisposeAsync();
            while (!life.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(RetryEvery, life.Token);
                    await OpenAsync(s, life);
                    Note($"Connected to {s.Label} again.");
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { SetError(e); Touch(); }
            }
        });
    }

    public async Task DisconnectAsync()
    {
        if (Update is { Running: false }) Update = null;
        var old = _life;
        _life = new CancellationTokenSource();
        old.Cancel();
        ModemClient? c;
        lock (_gate) { c = _c; _c = null; _nodes.Clear(); _talk.Clear(); }
        LinkState = "idle"; Answering = false; Status = -1; Pan = Short = 0xFFFF; Mac = MacVersion = PhyVersion = BootVersion = ""; Config = []; Setup = [];
        ErrorTitle = ErrorText = null;
        if (c != null) await c.DisposeAsync();
        Touch();
    }

    async Task PollLoop(ModemClient c, CancellationToken ct)
    {
        var round = 0;
        while (!ct.IsCancellationRequested && _c == c)
        {
            try
            {
                await Task.Delay(PollEvery, ct);
                if (SetupRunning || Update is { Running: true }) continue;
                await c.AskAsync(new(Mid.ModemStatus, 0, []), Mid.ModemStatus, routine: true, ct: ct);
                if (_missed > 0) { _missed = 0; if (!Answering) { Answering = true; Note("The modem answers again."); } }
                if (++round % 3 == 0) await RefreshNetworkAsync(true, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (ModemException)
            {
                if (_c != c) return;
                if (++_missed == 3) { Answering = false; Note("The modem stopped answering.", true); }
            }
        }
    }

    // ---- what the modem says by itself ------------------------------------------------------------------------

    void OnReceived(MipFrame f)
    {
        var b = f.Body;
        switch (f.Mid)
        {
            case Mid.ModemStatus:
                if (Status == f.Handle) return;
                var before = Status; Status = f.Handle;
                if (Status != 4) lock (_gate) _nodes.Clear();
                if (before >= 0) Note(Status switch { 0 => "The modem restarted.", 4 => "The modem is connected to the network.", _ => $"The modem is {Names.ModemState(Status).ToLowerInvariant()}." }, Status == 0 && !SetupRunning);
                else Touch();
                if (Status == 4 && LinkState == "live") _ = Quietly(() => RefreshNetworkAsync(true, _life.Token));
                break;
            case Mid.JoinIndication when b.Length >= 24:
                var ip = Ipv6.Normalize(b.AsSpan(0, 16)); var mac = Bytes.Mac(b.AsSpan(16, 8)); var at = ip[14] << 8 | ip[15];
                lock (_gate)
                {
                    foreach (var same in _nodes.Values.Where(n => n.Mac == mac && n.Short != at).ToList()) _nodes.Remove(same.Short);
                    _gone.Remove(at); Get(at).Mac = mac;
                    Remember(mac, at);
                }
                Note($"Node 0x{at:X4} joined ({mac}).");
                _ = RefreshSoon();
                break;
            case Mid.LeaveIndication when b.Length >= 8:
                var gone = Bytes.Mac(b.AsSpan(0, 8));
                lock (_gate) foreach (var n in _nodes.Values.Where(n => n.Mac == gone).ToList()) { _nodes.Remove(n.Short); _gone.Add(n.Short); }
                Note($"A node left the network ({gone}).");
                break;
            case Mid.RouteError when b.Length >= 5: Note($"No route to 0x{Bytes.U16(b, 3):X4}. Seen at 0x{Bytes.U16(b, 0):X4}.", true); break;
            case Mid.NetworkStatus when b.Length >= 1: Note(b[0] == 0x99 ? "Another network uses the same PAN ID." : "Network: " + Names.Status(b[0]), true); break;
            case Mid.AutoJoinConfirm when b.Length >= 1 && b[0] is not (0 or 0xFF): Note("Joining: " + Names.Status(b[0]), true); break;
            case Mid.Event when f.Handle == 0x80 && b.Length >= 9:
                Note($"Node {Bytes.Mac(b.AsSpan(1, 8))} was turned away: " + b[0] switch { 0 => "the coordinator was busy.", 1 => "it is not on the access list.", _ => "its join key does not match." }, true);
                break;
            case Mid.Event when f.Handle is 0x18 or 0x19: Note(Names.EventName(f.Handle) + ".", true); break;
            case Mid.PanDataReceived: OnData(b); break;
        }
    }

    void OnData(byte[] body)
    {
        var (_, p) = Ipv6.ReceivedBody(body);
        if (p == null) return;
        if (p.IsEchoReply && p.EchoId == EchoId) { if (_echo.TryRemove(p.EchoSeq, out var t)) t.TrySetResult(); return; }
        if (p.Next != Ipv6.Udp) return;
        var d = p.UdpData;
        Say(p.SourceShort, false, d);
        Note($"From 0x{p.SourceShort:X4}: {Readable(d)}");
    }

    static string Readable(byte[] d) => Names.Printable(d) is { Length: > 0 } text ? text : d.Length > 32 ? d.Take(32).ToHex() + $" and {d.Length - 32} more bytes" : d.ToHex();

    /// <summary>Adds a message to what was said with a node, and returns its number.</summary>
    int Say(int at, bool sent, byte[] data)
    {
        lock (_gate)
        {
            _talk.Add(new(++_talkN, DateTime.Now, at, sent, Readable(data)));
            if (_talk.Count > 500) _talk.RemoveAt(0);
            return _talkN;
        }
    }

    int _soon;

    /// <summary>Reads routes again shortly after a join. Many joins close together cause one read.</summary>
    async Task RefreshSoon()
    {
        if (Interlocked.Exchange(ref _soon, 1) == 1) return;
        var life = _life;
        await Quietly(() => Task.Delay(1500, life.Token));
        Interlocked.Exchange(ref _soon, 0);
        if (LinkState == "live" && !life.IsCancellationRequested) await Quietly(() => RefreshNetworkAsync(true, life.Token));
    }

    static async Task Quietly(Func<Task> work) { try { await work(); } catch (Exception e) when (e is ModemException or OperationCanceledException) { } }

    // ---- network ----------------------------------------------------------------------------------------------

    Node Get(int at) { if (!_nodes.TryGetValue(at, out var n)) _nodes[at] = n = new Node { Short = at, Mac = Recall(at) }; return n; }

    public Task RefreshNetworkAsync() => RefreshNetworkAsync(false, _life.Token);

    async Task RefreshNetworkAsync(bool routine, CancellationToken ct)
    {
        // Join messages can arrive during an update; their follow-up reads can wait.
        if (Update is { Phase: "send" or "settings" or "activate" }) return;
        var c = _c ?? throw new ModemException("No modem is connected.");
        await c.AskAsync(new(Mid.ModemStatus, 0, []), Mid.ModemStatus, attempts: 3, routine: routine, ct: ct);
        var (s1, pan) = await ReadRawAsync(true, Registers.PanId, 0, routine, ct);
        var (s2, own) = await ReadRawAsync(true, Registers.ShortAddress, 0, routine, ct);
        if (s1 == 0 && pan.Length >= 2) Pan = Bytes.U16(pan, 0);
        if (s2 == 0 && own.Length >= 2) Short = Bytes.U16(own, 0);
        if (Status == 4)
        {
            var line = await ReadNeighboursAsync(Registers.LineNeighbours, routine, ct);
            var radio = await ReadNeighboursAsync(Registers.RadioNeighbours, routine, ct);
            Hybrid = radio != null;
            // Older firmware has one table under another number.
            line ??= await ReadNeighboursAsync(Registers.NeighbourTable, routine, ct) ?? [];
            var routes = new List<(int To, int Via, int Hops, bool Weak, bool? Radio)>();
            var (s3, count) = await ReadRawAsync(false, Registers.RoutingTable, 0xFFFF, routine, ct);
            var n = s3 == 0 ? (int)Math.Min(Bytes.Number(count), 1024) : 0;
            for (var i = 0; i < n; i++)
            {
                var (s, e) = await ReadRawAsync(false, Registers.RoutingTable, i, routine, ct);
                if (s != 0 || e.Length < 7) continue;
                // A hybrid modem has the hops in the high half and the weak links in the low half. The guide shows it the other way round, which is right for the others.
                var (hops, weak) = Hybrid ? (e[6] >> 4, e[6] & 15) : (e[6] & 15, e[6] >> 4);
                routes.Add((Bytes.U16(e, 0), Bytes.U16(e, 2), hops, weak > 0, Hybrid && e.Length >= 10 ? (e[9] & 0x80) != 0 : null));
            }
            lock (_gate)
            {
                foreach (var x in _nodes.Values) { x.NextHop = null; x.Hops = null; x.Radio = null; x.LineLqi = x.RadioLqi = null; x.Weak = false; }
                bool Known(int at) => at != Short && at < 0xFFF0 && !_gone.Contains(at);
                foreach (var r in routes.Where(r => Known(r.To))) { var x = Get(r.To); x.NextHop = r.Via; x.Hops = Math.Max(1, r.Hops); x.Radio = r.Radio; x.Weak = r.Weak && x.Direct; }
                foreach (var (at, lqi) in line.Where(r => Known(r.At))) { var x = Get(at); x.LineLqi = lqi; x.Hops ??= 1; x.NextHop ??= at; }
                foreach (var (at, lqi) in (radio ?? []).Where(r => Known(r.At))) { var x = Get(at); x.RadioLqi = lqi; x.Hops ??= 1; x.NextHop ??= at; }
                foreach (var x in _nodes.Values)
                {
                    // Heard directly without a route entry: clear only when it is in one of the two tables.
                    if (Hybrid && x is { Direct: true, Radio: null } && x.LineLqi == null != (x.RadioLqi == null)) x.Radio = x.RadioLqi != null;
                    // A path from before the route changed would show the wrong way.
                    if (x is { Path.Length: > 1, NextHop: { } next } && x.Path[1] != next) { x.Path = null; x.PathRadio = null; }
                }
            }
        }
        Touch();
    }

    /// <summary>Everyone the modem hears directly, from one of its tables. Null when the firmware does not have that table.</summary>
    async Task<List<(int At, int Lqi)>?> ReadNeighboursAsync(uint table, bool routine, CancellationToken ct)
    {
        lock (_gate) if (_missing.Contains(table)) return null;
        var (s, count) = await ReadRawAsync(true, table, 0xFFFF, routine, ct);
        if (s != 0) { lock (_gate) _missing.Add(table); return null; }
        var near = new List<(int, int)>();
        var n = (int)Math.Min(Bytes.Number(count), 512);
        // The old table keeps entry 0 for broadcasts. Its entries are longer on FCC and ARIB, where the tone map takes more bytes.
        var old = table == Registers.NeighbourTable;
        for (var i = old ? 1 : 0; i < (old ? n + 1 : n); i++)
        {
            var (st, e) = await ReadRawAsync(true, table, i, routine, ct);
            if (st == 0 && e.Length >= (old ? 18 : 4)) near.Add((Bytes.U16(e, 0), !old ? e[2] : e.Length >= 23 ? e[13] : e[8]));
        }
        return near;
    }

    const int EchoId = 0x4B44;

    void NeedNetwork() { Quiet(); if (!Connected) throw new ModemException("The modem is not in a network yet."); }

    async Task SendPacketAsync(byte[] packet)
    {
        var c = Client;
        var h = c.NextHandle();
        MipFrame r;
        try { r = await c.ExchangeAsync(new(Mid.PanDataSend, h, Ipv6.SendBody(packet)), f => f.Mid == Mid.PanDataConfirm && f.Handle == h, AnswerWait, ct: _life.Token); }
        catch (TimeoutException) { throw new ModemException("The modem did not confirm the message."); }
        if (r.Body.Length > 0 && r.Body[0] != 0) throw new ModemException(Names.Status(r.Body[0]));
    }

    public async Task<int> PingAsync(int to)
    {
        NeedNetwork();
        var seq = Interlocked.Increment(ref _seq) & 0xFFFF;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _echo[seq] = done;
        lock (_gate) Get(to).PingsSent++;
        var watch = Stopwatch.StartNew();
        try
        {
            await SendPacketAsync(Ipv6.EchoRequest(Pan, Short, to, EchoId, seq, "KD8608 ping"u8.ToArray()));
            await done.Task.WaitAsync(AnswerWait, _life.Token);
            var ms = (int)watch.ElapsedMilliseconds;
            lock (_gate) { var n = Get(to); n.PingsAnswered++; n.LastMs = ms; }
            return ms;
        }
        catch (TimeoutException) { throw new ModemException($"0x{to:X4} did not answer in {AnswerWait.TotalSeconds:0} s. Ping answering may be off on that node."); }
        finally { _echo.TryRemove(seq, out _); Touch(); }
    }

    public async Task<string> PingAllAsync()
    {
        NeedNetwork();
        int[] all;
        lock (_gate) all = _nodes.Keys.ToArray();
        if (all.Length == 0) throw new ModemException("There are no nodes to ping.");
        var ok = 0;
        foreach (var n in all) { try { await PingAsync(n); ok++; } catch (ModemException) when (LinkState == "live") { } }
        return $"{ok} of {all.Length} nodes answered.";
    }

    public async Task SendDataAsync(int to, byte[] data, int fromPort, int toPort)
    {
        NeedNetwork();
        if (data.Length == 0) throw new ModemException("There is nothing to send.");
        // Listed before it goes out, because a quick node can answer before the modem confirms.
        var n = Say(to, true, data);
        try { await SendPacketAsync(Ipv6.UdpPacket(Pan, Short, to, fromPort, toPort, data)); }
        catch (Exception e) when (e is ModemException or TimeoutException)
        {
            lock (_gate) if (_talk.FindIndex(t => t.N == n) is >= 0 and var i) _talk[i] = _talk[i] with { Failed = true };
            throw;
        }
        finally { Touch(); }
    }

    public async Task<int[]> FindPathAsync(int to)
    {
        NeedNetwork();
        MipFrame r;
        try { r = await Client.ExchangeAsync(new(Mid.PathDiscovery, 0, [.. Bytes.U16(to), 0x0F]), f => f.Mid == Mid.PathDiscoveryConfirm && (f.Body.Length < 2 || Bytes.U16(f.Body, 0) == to), AnswerWait, ct: _life.Token); }
        catch (TimeoutException) { throw new ModemException("The network did not report a path in time."); }
        var (path, radio) = ParsePath(r.Body, Short, to);
        lock (_gate) { var x = Get(to); x.Path = path; x.PathRadio = Hybrid ? radio : null; }
        Touch();
        return path;
    }

    /// <summary>The way out and what carries each hop: true is radio. The addresses in this one message are most significant byte first, unlike the rest of the protocol.</summary>
    public static (int[] Path, bool?[] Radio) ParsePath(byte[] b, int self, int to)
    {
        if (b.Length < 3) throw new ModemException(Names.Status(0xA0));
        if (b[2] != 0) throw new ModemException(Names.Status(b[2]));
        var path = new List<int> { self }; var radio = new List<bool?>();
        for (var i = 7; i + 4 <= b.Length; i += 4)
        {
            var hop = b[i] << 8 | b[i + 1];
            // Bit 3 says how this node received the message, so it belongs to the hop that ends here.
            if (hop != path[^1]) { path.Add(hop); radio.Add((b[i + 2] & 8) != 0); }
            if (hop == to) break;
        }
        if (path[^1] != to) { path.Add(to); radio.Add(null); }
        return (path.ToArray(), radio.ToArray());
    }

    public async Task RemoveNodeAsync(int at)
    {
        if (!IsCoordinator) throw new ModemException("Only the coordinator can remove a node.");
        string? mac;
        lock (_gate) mac = _nodes.GetValueOrDefault(at)?.Mac;
        if (mac == null) throw new ModemException("This node's MAC address is not known yet. It appears when the node joins again.");
        var key = Bytes.MacBytes(mac);
        MipFrame r;
        try { r = await Client.ExchangeAsync(new(Mid.Leave, 0, key), f => f.Mid == Mid.LeaveConfirm, AnswerWait, ct: _life.Token); }
        catch (TimeoutException) { throw new ModemException("The node did not confirm that it left."); }
        if (r.Body.Length > 0 && r.Body[0] != 0) throw new ModemException(Names.Status(r.Body[0]));
        lock (_gate) { _nodes.Remove(at); _gone.Add(at); }
        Note($"Node 0x{at:X4} was removed.");
    }

    // ---- registers --------------------------------------------------------------------------------------------

    async Task<(int Status, byte[] Data)> ReadRawAsync(bool mac, uint id, int index, bool routine, CancellationToken ct)
    {
        var c = _c ?? throw new ModemException("No modem is connected.");
        var r = await c.AskAsync(Registers.ReadRequest(mac, id, index, c.NextHandle()), mac ? Mid.GetPib : Mid.GetIb, true, 3, routine, ct: ct);
        return Registers.ParseRead(r.Body);
    }

    static RegisterValue Value(Register r, int status, byte[] data) => status != 0
        ? new(r, null, "", "", Registers.StatusText(r.Mac, status))
        : r.Editable ? new(r, Bytes.Number(data), Bytes.Number(data).ToString(), data.ToHex(), null) : new(r, null, data.Length == 8 ? Bytes.Mac(data) : data.Length <= 4 ? Bytes.Number(data).ToString() : data.ToHex(), data.ToHex(), null);

    /// <summary>Two radio defaults depend on the modem: a coordinator may send longer, and hopping needs a shorter beacon window.</summary>
    public long? DefaultOf(Register r) => r.Name switch { Registers.SendingTime when IsCoordinator => 360, Registers.RadioBeacons when _hopping => 50, _ => r.Default };
    bool _hopping;

    public async Task<List<RegisterValue>> ReadRegistersAsync()
    {
        Quiet();
        var all = new List<RegisterValue>();
        foreach (var r in Registers.All)
        {
            var (s, d) = await ReadRawAsync(r.Mac, r.Id, 0, false, _life.Token);
            // A modem without radio says "no such register" to all of these, so they are left out.
            if (s == 1 && r.Group is (Registers.Radio or Registers.RadioTiming)) continue;
            all.Add(Value(r, s, d));
            if (r.Name == Registers.Hopping) _hopping = s == 0 && Bytes.Number(d) == 1;
        }
        if (all.FirstOrDefault(v => v.Register.Name == "adpWeakLQIValue")?.Value is { } weak) { WeakBelow = (int)weak; Touch(); }
        return all;
    }

    /// <summary>Writes one register, then reads it back so the screen shows what the modem really holds.</summary>
    public async Task<RegisterValue> WriteRegisterAsync(string name, long value)
    {
        var r = Registers.Find(name);
        if (!r.Accepts(value)) throw new ModemException($"{r.What} takes {r.Range}.");
        Quiet();
        var (s, old) = await ReadRawAsync(r.Mac, r.Id, 0, false, _life.Token);
        if (s != 0) throw new ModemException(Registers.StatusText(r.Mac, s));
        await WriteRawAsync(r, value, old.Length);
        (s, old) = await ReadRawAsync(r.Mac, r.Id, 0, false, _life.Token);
        var now = Value(r, s, old);
        if (now.Value != value) throw new ModemException($"The modem kept {now.Text}.");
        if (name == Registers.Hopping) _hopping = value == 1;
        if (name == "adpWeakLQIValue") { WeakBelow = (int)value; Touch(); }
        return now;
    }

    async Task WriteRawAsync(Register r, long value, int size)
    {
        var data = Bytes.U32(value)[..Math.Clamp(size, 1, 4)];
        var c = Client;
        var reply = await c.AskAsync(Registers.WriteRequest(r.Mac, r.Id, 0, data, c.NextHandle()), r.Mac ? Mid.SetPib : Mid.SetIb, true, ct: _life.Token);
        if (reply.Body.Length > 0 && reply.Body[0] != 0) throw new ModemException(Registers.StatusText(r.Mac, reply.Body[0]));
    }

    public async Task<(string Text, string Raw)> ReadAnyAsync(bool mac, uint id, int index)
    {
        Quiet();
        var (s, d) = await ReadRawAsync(mac, id, index, false, _life.Token);
        if (s != 0) throw new ModemException(Registers.StatusText(mac, s));
        return (d.Length <= 4 ? Bytes.Number(d).ToString() : "", d.ToHex());
    }

    // ---- set up -----------------------------------------------------------------------------------------------

    /// <summary>The 21 configuration bytes. Keeps the tone settings the modem has when the band stays the same.</summary>
    public byte[] BuildConfig(SetupOptions o)
    {
        byte[] c;
        if (Config.Length == 21 && Names.Band(Config[0]) == o.Band && (Config[0] & 0x06) == 0) c = Config.ToArray();
        else
        {
            c = new byte[21];
            var (cfg, offset, mask) = o.Band switch { "FCC" => (0x19, 33, 0xFFFFFFL), "CENELEC-A" => (0x08, 23, 0x3FL), "ARIB" => (0x38, 33, 0x3FFFFL), _ => throw new ModemException("Unknown band.") };
            c[0] = (byte)cfg; c[1] = (byte)offset; Bytes.U32(mask).CopyTo(c, 2);
            c[20] = 0x0C;
        }
        c[18] = (byte)(sbyte)o.PowerBackoff; c[19] = (byte)o.Modulation;
        c[20] = (byte)(c[20] & 0xFE | (o.Adapt ? 0 : 1));
        return c;
    }

    List<(SetupStep Step, MipFrame? Frame)> Plan(SetupOptions o)
    {
        if ((o.Coordinator || !o.AnyNetwork) && (o.Pan is < 0 or > 0xFFFE)) throw new ModemException("Enter a PAN ID of 4 hex digits, such as 4406.");
        if (o.Coordinator && (o.Pan & 0x0300) != 0) throw new ModemException("The second digit of the PAN ID must be 0, 4, 8 or C.");
        if (o.PowerBackoff is < -30 or > 4) throw new ModemException("Power back-off takes -30 to 4.");
        if (o.Modulation is < 0 or > 5) throw new ModemException("Unknown modulation.");
        var list = new List<(SetupStep, MipFrame?)>();
        void Add(string name, MipFrame? f) => list.Add((new(name, f?.Hex), f));
        Add("Remember register values", null);
        if (Config.Length == 21 && (Names.Band(Config[0]) != o.Band || (Config[0] & 0x06) != 0)) Add("Restart the modem", new(Mid.SystemReset, 0, []));
        Add("Reset the 6LoWPAN stack", new(Mid.PanReset, 0, []));
        Add("Set band and signal", new(Mid.SetDeviceConfig, 0, BuildConfig(o)));
        Add("Initialize", new(Mid.Init, 0, []));
        Add("Put register values back", null);
        if (o.Coordinator && o.KeyFromSeed)
        {
            var seed = Bytes.FromHex(o.Seed);
            if (seed.Length != 4) throw new ModemException("The seed takes 8 hex digits.");
            // Control byte 0 = pseudo random: the same seed gives the same key after a restart.
            Add("Set the key seed", Registers.WriteRequest(false, Registers.KeyControl, 0, [0, .. seed.Reverse()], 0));
        }
        Add(o.Coordinator ? "Start the network" : "Join the network", o.Coordinator
            ? new(Mid.StartNetwork, 0, Bytes.U16(o.Pan))
            : new(Mid.AutoJoin, 0, [0x00, 0xC0, .. Bytes.U16(o.AnyNetwork ? 0xFFFF : o.Pan), 0xFF, 0xFF, 0, 0, 0x32, 1, 1]));
        return list;
    }

    public List<SetupStep> PreviewSetup(SetupOptions o) => Plan(o).Select(x => x.Step).ToList();

    public async Task RunSetupAsync(SetupOptions o)
    {
        Quiet();
        var plan = Plan(o);
        var c = Client;
        if (!await _busy.WaitAsync(0)) throw new ModemException("Set up is already running.");
        var ct = _life.Token;
        Setup = plan.Select(x => x.Step).ToList(); SetupRunning = true; Touch();
        SetupStep? at = null;
        try
        {
            var kept = new List<(Register R, long Value, int Size)>();
            foreach (var (step, frame) in plan)
            {
                at = step; step.State = "working"; Touch();
                if (frame == null && kept.Count == 0 && step == plan[0].Step)
                    foreach (var r in Registers.All.Where(r => r.Editable && (r.Name != Registers.SendingTime || o.Coordinator == IsCoordinator)))   // a node may not keep a coordinator's sending time
                    { var (s, d) = await ReadRawAsync(r.Mac, r.Id, 0, false, ct); if (s == 0) kept.Add((r, Bytes.Number(d), d.Length)); }
                else if (frame == null) step.Note = await RestoreAsync(kept, ct);
                else await RunStepAsync(c, frame, ct);
                step.State = "done"; Touch();
            }
            lock (_gate) _nodes.Clear();
            var cfg = await c.AskAsync(new(Mid.GetDeviceConfig, 0, []), Mid.GetDeviceConfig, attempts: 3, ct: ct);
            if (cfg.Body.Length >= 22 && cfg.Body[0] == 0) Config = cfg.Body[1..22];
            await RefreshNetworkAsync(false, ct);
        }
        catch (Exception e) when (at != null && e is ModemException or OperationCanceledException)
        {
            at!.State = at.State == "done" ? "done" : "failed"; at.Note = e is ModemException ? e.Message : "Stopped.";
            throw;
        }
        finally { SetupRunning = false; _busy.Release(); Touch(); }
    }

    async Task<string> RestoreAsync(List<(Register R, long Value, int Size)> kept, CancellationToken ct)
    {
        int changed = 0, failed = 0;
        foreach (var (r, value, size) in kept)
        {
            var (s, d) = await ReadRawAsync(r.Mac, r.Id, 0, false, ct);
            if (s != 0 || Bytes.Number(d) == value) continue;
            try { await WriteRawAsync(r, value, size); changed++; }
            catch (ModemException) when (LinkState == "live") { failed++; }
        }
        return failed > 0 ? $"{failed} could not be restored. Check Registers." : changed == 0 ? "" : $"{changed} restored";
    }

    static async Task RunStepAsync(ModemClient c, MipFrame f, CancellationToken ct)
    {
        if (f.Mid == Mid.SystemReset)
        {
            // There is no direct answer. The modem reports state 0 once it is up again.
            var up = c.WaitForAsync(x => x.Mid == Mid.ModemStatus && x.Handle == 0, TimeSpan.FromSeconds(8), ct);
            await c.SendAsync(f, ct: ct);
            await up;
            await c.AskAsync(new(Mid.ModemStatus, 0, []), Mid.ModemStatus, attempts: 10, timeout: TimeSpan.FromSeconds(1), ct: ct);
            return;
        }
        // Joining can take minutes, so the modem reports it later as a state change.
        if (f.Mid == Mid.AutoJoin) { await c.SendAsync(f, ct: ct); return; }
        var reply = f.Mid switch { Mid.PanReset => Mid.PanResetConfirm, Mid.Init => Mid.InitConfirm, Mid.StartNetwork => Mid.StartNetworkConfirm, _ => f.Mid };
        var r = await c.AskAsync(f, reply, timeout: TimeSpan.FromSeconds(f.Mid == Mid.StartNetwork ? 20 : 5), ct: ct);
        if (r.Body.Length == 0 || r.Body[0] == 0) return;
        throw new ModemException(f.Mid == Mid.SetDeviceConfig ? "The modem rejected the band or signal settings." : f.Mid == Mid.SetIb ? Registers.StatusText(false, r.Body[0]) : Names.Status(r.Body[0]));
    }

    // ---- firmware (read only) ---------------------------------------------------------------------------------

    public sealed record Slot(string Image, int Copy, string Version, string Written, bool Complete, bool Running)
    {
        /// <summary>The version with its variant, such as 5.0.46-1.</summary>
        public string Full => Header.Length < 4 ? Version : FirmwareImage.VersionText(Header);
        /// <summary>The first 16 bytes of the image in this copy. They tell apart two builds with one version number.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public byte[] Header { get; init; } = [];
    }

    public async Task<(List<Slot> Slots, bool? Locked)> ReadFirmwareAsync()
    {
        var c = Client;
        var slots = new List<Slot>();
        foreach (var (type, name, running) in new[] { (5, "MAC", MacVersion), (4, "PHY", PhyVersion) })
        {
            var r = await c.AskAsync(new(Mid.FlashPartitionRead, 0, [(byte)type]), Mid.FlashPartitionRead, attempts: 2, ct: _life.Token);
            slots.AddRange(ParseSlots(r.Body, type, name, running));
        }
        var l = await c.AskAsync(new(Mid.FlashPartitionRead, 0, [0xAF]), Mid.FlashPartitionRead, attempts: 2, ct: _life.Token);
        return (slots, l.Body.Length == 0 ? null : l.Body[^1] != 0);
    }

    /// <summary>The guide leaves this layout open ("TBD"). These offsets come from a real KD8608 on firmware 5.0.46.</summary>
    public static List<Slot> ParseSlots(byte[] b, int type, string name, string running)
    {
        const int size = 36;
        var slots = new List<Slot>();
        if (b.Length < 1 || (b[0] & 15) != type) return slots;
        for (int i = 0, at = 1; i < b[0] >> 4 && at + size <= b.Length; i++, at += size)
        {
            var e = b.AsSpan(at, size);
            var version = Names.Version(e[20..]);
            var written = e[5] == 0x20 && e[6] is > 0 and <= 0x12 ? $"20{e[4]:x2}-{e[6]:x2}-{e[7]:x2} {e[10]:x2}:{e[9]:x2}" : "";
            slots.Add(new(name, i + 1, version, written, e[0] == 0x50, version == running) { Header = e[20..36].ToArray() });
        }
        return slots;
    }

    /// <summary>Reads one settings partition. Data is null when it is empty or cannot be read.</summary>
    public async Task<(bool Filled, string Written, byte[]? Data)> ReadSettingsAsync(int type)
    {
        var c = Client;
        var r = (await c.AskAsync(new(Mid.FlashPartitionRead, 0, [(byte)type]), Mid.FlashPartitionRead, attempts: 2, ct: _life.Token)).Body;
        if (r.Length < 21 || (r[0] & 15) != type || r[1] != 0x50) return (false, "", null);
        var written = r[6] == 0x20 && r[7] is > 0 and <= 0x12 ? $"20{r[5]:x2}-{r[7]:x2}-{r[8]:x2} {r[11]:x2}:{r[10]:x2}" : "";
        var size = (int)Bytes.Number(r.AsSpan(13, 4));
        if (size is < 8 or > 4096) return (true, written, null);
        var all = new List<byte>();
        while (all.Count < size)
        {
            var n = Math.Min(512, size - all.Count);
            var p = (await c.AskAsync(new(Mid.FlashRead, 0, [(byte)type, .. Bytes.U32(all.Count)[..3], .. Bytes.U16(n)]), Mid.FlashRead, attempts: 2, ct: _life.Token)).Body;
            if (p.Length != n) return (true, written, null);
            all.AddRange(p);
        }
        return (true, written, all.ToArray());
    }

    FirmwareFolder? _folder;

    /// <summary>Lists the firmware and settings files in a folder. The plan then takes files from this list only.</summary>
    public async Task<FirmwareFolder> ScanFirmwareAsync(string folder) => _folder = await Task.Run(() => FirmwareFolder.Scan(folder));

    /// <summary>The firmware that runs now, or null when two different builds carry its number and the modem does not say which one it is.</summary>
    static Slot? RunningOf(List<Slot> slots, int type)
    {
        var all = slots.Where(s => s.Image == FirmwareImage.NameOf(type) && s.Running && s.Complete).ToArray();
        return all.Length > 0 && all.All(s => s.Header.AsSpan().SequenceEqual(all[0].Header)) ? all[0] : null;
    }

    /// <summary>Compares the chosen files with what the modem holds. Only reads.</summary>
    public async Task<UpdatePlan> PlanUpdateAsync(UpdateChoice choice)
    {
        Quiet();
        var folder = FirmwareFolder.Existing(choice.Folder);
        var from = _folder is { } f0 && f0.Folder == folder ? f0 : await ScanFirmwareAsync(folder);
        var settings = new List<SettingsChange>();
        var warn = new List<string>();
        foreach (var (path, type) in new[] { (choice.Pdt, SettingsFile.Pdt), (choice.Mip, SettingsFile.Mip) })
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!from.Settings.Contains(path) || SettingsFile.TypeOf(path) != type) throw new ModemException($"Choose a {SettingsFile.NameOf(type)} file from the list.");
            var f = SettingsFile.Load(path);
            var (filled, _, old) = await ReadSettingsAsync(type);
            settings.Add(new(f, old, !choice.Again && old != null && old.AsSpan().SequenceEqual(f.Data)));
            if (filled && old == null) warn.Add($"The {f.Name} on the modem cannot be read, so there will be no copy of it to go back to.");
        }
        var (slots, locked) = await ReadFirmwareAsync();
        var mac = from.Load(FirmwareImage.Mac, choice.Mac); var phy = from.Load(FirmwareImage.Phy, choice.Phy);
        var nowMac = RunningOf(slots, FirmwareImage.Mac); var nowPhy = RunningOf(slots, FirmwareImage.Phy);
        Slot? Now(FirmwareImage i) => i.Type == FirmwareImage.Mac ? nowMac : nowPhy;
        bool Has(FirmwareImage i) => Now(i) is { } s && s.Header.AsSpan().SequenceEqual(i.Header);
        var chosen = new[] { phy, mac }.OfType<FirmwareImage>().ToArray();
        var send = choice.Again ? chosen : chosen.Where(i => !Has(i)).ToArray();
        FirmwarePair? target = null; var known = false;
        if (send.Length > 0)
        {
            // The modem runs a pair, so the part that stays has to be named too, with its exact version.
            uint Word(FirmwareImage? i, Slot? s, string name) => i?.VersionWord ?? (s != null ? (uint)Bytes.Number(s.Header.AsSpan(0, 4)) : throw new ModemException($"The app cannot tell exactly which {name} the modem runs now. Choose a {name} file too."));
            target = new(Word(phy, nowPhy, "PHY"), Word(mac, nowMac, "MAC"));
            known = from.Pairs.Contains(target);
            if (!known) warn.Add($"The supplier has not paired MAC {FirmwareImage.VersionText(Bytes.U32(target.Mac))} with PHY {FirmwareImage.VersionText(Bytes.U32(target.Phy))}. Check that they belong together.");
        }
        foreach (var i in send)
        {
            var running = i.Type == FirmwareImage.Mac ? MacVersion : PhyVersion; var now = Now(i);
            var next = Names.Version(i.Data);
            if (string.CompareOrdinal(Sortable(next), Sortable(running)) < 0) warn.Add($"{i.Name} goes back from {running} to {next}.");
            else if (next == running && !Has(i))
                warn.Add(now != null && now.Full != i.Version ? $"The modem reports both {now.Full} and {i.Version} as {running}, so the app cannot confirm afterwards which {i.Name} runs."
                    : $"{i.Name} has the same version number as the running one, {running}, but is a different build. The modem picks images by version, so it may keep the old one.");
        }
        foreach (var f in settings.Where(s => !s.Same).Select(s => s.File))
        {
            if (f.MacAddress is { } own) warn.Add($"{f.FileName} gives the modem the MAC address {own}{(Mac != "" && Mac != own ? $" in place of {Mac}" : "")}. Every modem in a network needs its own, so do not write this file to two of them.");
            if (f.ChangesPort) warn.Add($"{f.FileName} changes the speed of the serial port. Connect again with the new speed afterwards.");
        }
        var blocked = locked switch { true => "The flash on this board is write protected. This app does not change that.", null => "The modem did not say whether its flash is write protected.", _ => null };
        return new(mac, phy, send, target, known, settings, blocked, warn);
    }

    static string Sortable(string v) => string.Concat(v.Split('.').Select(x => x.PadLeft(4, '0')));

    CancellationTokenSource? _stopUpdate;

    /// <summary>Stops between two sections. The running firmware stays in use, because the modem has not been told to switch.</summary>
    public void StopUpdate() { if (Update?.Phase == "send") _stopUpdate?.Cancel(); }

    public async Task UpdateFirmwareAsync(UpdateChoice choice)
    {
        var plan = await PlanUpdateAsync(choice);
        if (plan.Blocked != null) throw new ModemException(plan.Blocked);
        if (plan.Nothing) throw new ModemException("There is nothing new to write.");
        if (!await _busy.WaitAsync(0)) throw new ModemException("Wait until set up has finished.");
        var c = Client;
        using var stop = _stopUpdate = new CancellationTokenSource();
        int total = plan.Send.Sum(FirmwareWriter.Messages) + plan.Write.Count(), sent = 0, step = 0;
        var steps = plan.Steps;
        void Say(string phase, string text) { Update = new(phase, text, sent, total, steps, step); Touch(); }
        // What is true of the modem if it stops right now.
        var safe = "The modem keeps its current firmware.";
        var switched = false;
        Say("send", "Starting");
        Note("Firmware update started.");
        try
        {
            foreach (var i in plan.Send)
            {
                Say("send", $"Sending {i.Name} {i.Version}");
                await FirmwareWriter.SendImageAsync(c, i, () => { sent++; Say("send", $"Sending {i.Name} {i.Version}"); }, stop.Token);
                step++;
            }
            stop.Token.ThrowIfCancellationRequested();
            foreach (var s in plan.Write)
            {
                var f = s.File;
                Say("settings", $"Writing {f.FileName}");
                var copy = s.Old == null ? null : Backup(f.Type, s.Old);
                safe = $"The modem keeps its current firmware, but its {f.Name} settings are incomplete. Write them again before you restart it.{(copy == null ? "" : $" The old ones are saved in {copy}.")}";
                await FirmwareWriter.SendSettingsAsync(c, f.Type, f.Data);
                if ((await ReadSettingsAsync(f.Type)).Data is not { } now || !now.AsSpan().SequenceEqual(f.Data)) throw new ModemException($"The modem does not hold the {f.Name} settings that were sent.");
                sent++; step++;
                safe = $"The modem keeps its current firmware. Its new {f.Name} settings are written and count from its next start.{(copy == null ? "" : $" The old ones are saved in {copy}.")}";
                Note($"{f.FileName} written.{(copy == null ? "" : $" The old {f.Name} settings are saved in {copy}.")}");
            }
            if (plan.Send.Count > 0)
            {
                Say("activate", "Switching to the new firmware");
                switched = true;
                await FirmwareWriter.ActivateAsync(c, plan.Target!);
                step++;
            }
            Say("restart", "Restarting the modem");
            await c.SendAsync(new(Mid.SystemReset, 0, []));
            var (mac, phy) = await VersionsAfterRestartAsync();
            switched = true;
            var (wantMac, wantPhy) = plan.Target is { } t ? (Names.Version(Bytes.U32(t.Mac)), Names.Version(Bytes.U32(t.Phy))) : (mac, phy);
            if (mac == null) throw new ModemException("The modem accepted everything but does not answer yet. Switch its power off and on, then connect again.");
            if (mac != wantMac || phy != wantPhy) throw new ModemException($"The modem restarted with MAC {mac} and PHY {phy}, not with the new firmware.");
            var names = string.Join(" and ", plan.Write.Select(s => s.File.FileName));
            step = steps.Count;
            Say("done", $"The modem now runs MAC {mac} and PHY {phy}{(names == "" ? "" : $", with {names}")}.");
            if (plan.Send.Count > 0) Note($"Firmware updated to MAC {mac} and PHY {phy}.");
        }
        catch (OperationCanceledException) { Say("stopped", "Stopped. " + safe); Note("Firmware update stopped."); }
        catch (Exception e)
        {
            var why = e is ModemException ? e.Message : "Something went wrong in the app: " + e.Message;
            Say("failed", switched ? why + " Check the versions above before you try again." : $"{why} {safe}");
            Note("Firmware update failed. " + why, true);
        }
        finally { _stopUpdate = null; _busy.Release(); Touch(); }
    }

    /// <summary>Saves the modem's old settings in a folder of their own, which can be chosen here again to write them back.</summary>
    string Backup(int type, byte[] data)
    {
        var folder = Path.Combine(_dataDir, "backups", $"{Mac.Replace(":", "")} {DateTime.Now:yyyy-MM-dd HH.mm.ss}");
        try { Directory.CreateDirectory(folder); File.WriteAllBytes(Path.Combine(folder, type == SettingsFile.Mip ? "MIP.ecf" : "PDT.pdt"), data); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ModemException($"The old {SettingsFile.NameOf(type)} settings could not be saved, so nothing was written over them. {e.Message}"); }
        return folder;
    }

    async Task<(string? Mac, string? Phy)> VersionsAfterRestartAsync()
    {
        // The link may drop and come back while the modem starts, so look at the current client each time.
        await Task.Delay(RestartWait);
        for (var i = 0; i < 15; i++)
        {
            try
            {
                if (_c is { } c)
                {
                    var r = await c.AskAsync(new(Mid.SystemInfo, 0, []), Mid.SystemInfo, timeout: TimeSpan.FromSeconds(1));
                    if (r.Body.Length >= 6)
                    {
                        (MacVersion, PhyVersion) = (Names.Version(r.Body), Names.Version(r.Body.AsSpan(3)));
                        await Quietly(() => ReadIdentityAsync(c, _life.Token));
                        return (MacVersion, PhyVersion);
                    }
                }
            }
            catch (ModemException) { }
            await Task.Delay(1000);
        }
        return (null, null);
    }

    // ---- console ----------------------------------------------------------------------------------------------

    /// <summary>Sends any message that does not write flash. Returns the answer, or null when none came.</summary>
    public async Task<MipFrame?> SendRawAsync(byte mid, byte[] body)
    {
        if (Mid.WritesFlash(mid)) throw new ModemException("Blocked. This message writes to flash.");
        if (body.Length > 2048) throw new ModemException("The body is too long.");
        Quiet();
        var reply = mid switch { Mid.PanDataSend => Mid.PanDataConfirm, Mid.PanReset => Mid.PanResetConfirm, Mid.Init => Mid.InitConfirm, Mid.StartNetwork => Mid.StartNetworkConfirm, Mid.Leave => Mid.LeaveConfirm, Mid.PathDiscovery => Mid.PathDiscoveryConfirm, Mid.AutoJoin => Mid.AutoJoinConfirm, Mid.SystemReset => Mid.ModemStatus, _ => mid };
        try { return await Client.ExchangeAsync(new(mid, 0, body), f => f.Mid == reply, RawWait, ct: _life.Token); }
        catch (TimeoutException) { return null; }
    }

    // ---- node book: MAC addresses are only told once, when a node joins -------------------------------------------

    string BookPath => Path.Combine(_dataDir, $"nodes-{Pan:x4}-{Mac.Replace(":", "")}.json");

    Dictionary<int, string> Book()
    {
        try { return File.Exists(BookPath) ? JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllText(BookPath)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    string? Recall(int at) => Book().GetValueOrDefault(at);

    void Remember(string mac, int at)
    {
        if (Pan == 0xFFFF) return;
        var b = Book();
        foreach (var k in b.Where(x => x.Value == mac).Select(x => x.Key).ToList()) b.Remove(k);
        b[at] = mac;
        try { File.WriteAllText(BookPath, JsonSerializer.Serialize(b)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- what the screens see ---------------------------------------------------------------------------------

    public object Snapshot()
    {
        lock (_gate)
        {
            return new
            {
                link = new { state = LinkState, kind = Link?.Kind, label = Link?.Label ?? "", full = Link?.FullLabel ?? "", errorTitle = ErrorTitle, errorText = ErrorText },
                modem = new
                {
                    answering = Answering, status = Status, statusText = Status < 0 ? "Unknown" : Names.ModemState(Status), mac = Mac, macVersion = MacVersion, phyVersion = PhyVersion, bootVersion = BootVersion,
                    pan = Pan, shortAddress = Short, role = !Connected ? "none" : Short == 0 ? "coordinator" : "node", weakBelow = WeakBelow, hybrid = Hybrid,
                    band = Config.Length > 0 ? Names.Band(Config[0]) : "", power = Config.Length == 21 ? (sbyte)Config[18] : 4, modulation = Config.Length == 21 ? Config[19] & 7 : 0, adapt = Config.Length != 21 || (Config[20] & 1) == 0,
                },
                nodes = _nodes.Values.Select(n => new { at = n.Short, mac = n.Mac, via = n.NextHop, hops = n.Hops, lqi = n.Lqi, radio = n.Radio, lineLqi = n.LineLqi, radioLqi = n.RadioLqi, weak = n.Weak, path = n.Path, pathRadio = n.PathRadio, sent = n.PingsSent, answered = n.PingsAnswered, ms = n.LastMs, reachable = n.Reachable, ip = Ipv6.Text(Ipv6.LinkLocal(Pan, n.Short)) }).ToArray(),
                talk = _talk.TakeLast(200).Select(t => new { n = t.N, time = t.Time.ToString("HH:mm:ss"), at = t.At, sent = t.Out, text = t.Text, failed = t.Failed }).ToArray(),
                activity = _activity.Take(50).Select(a => new { time = a.Time.ToString("HH:mm:ss"), text = a.Text, attention = a.Attention }).ToArray(),
                update = Update == null ? null : new { phase = Update.Phase, text = Update.Text, sent = Update.Sent, total = Update.Total, running = Update.Running, steps = Update.Steps, step = Update.Step },
                setup = new { running = SetupRunning, steps = Setup.Select(s => new { name = s.Name, hex = s.Hex, state = s.State, note = s.Note }).ToArray() },
            };
        }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
