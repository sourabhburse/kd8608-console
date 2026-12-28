using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kd8608.Core;

namespace Kd8608.App;

public sealed record Settings
{
    public LinkSettings Link { get; init; } = new() { Host = "", TcpPort = 5001 };
    public bool Auto { get; init; } = true;
    public bool Expert { get; init; }
    /// <summary>True once a connection has worked, so the app never opens a port nobody chose.</summary>
    public bool Known { get; init; }
    public string Firmware { get; init; } = "";
    /// <summary>How the network is drawn: Table or Map.</summary>
    public string View { get; init; } = "Table";
    public string Theme { get; init; } = "Dark";
}

/// <summary>Carries calls from the screens to the session, and state and messages back.</summary>
public sealed class Bridge
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly Session _s;
    readonly string _file;
    readonly Lock _gate = new();
    readonly HashSet<Channel<string>> _screens = new();
    readonly LinkedList<LogEntry> _log = new();
    readonly TaskCompletionSource _first = new();
    Settings _settings;
    int _pending;
    const int Keep = 3000;

    public Bridge(Session s, string dir)
    {
        _s = s; _file = Path.Combine(dir, "settings.json");
        try { _settings = File.Exists(_file) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(_file), Json) ?? new() : new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { _settings = new(); }
        s.Changed += () =>
        {
            // Many changes arrive in bursts; the screens only need the last one.
            if (Interlocked.Exchange(ref _pending, 1) == 1) return;
            _ = Task.Delay(40).ContinueWith(_ => { Interlocked.Exchange(ref _pending, 0); Tell("state", State()); });
        };
        s.Logged += e =>
        {
            lock (_gate) { _log.AddLast(e); if (_log.Count > Keep) _log.RemoveFirst(); }
            Tell("log", Row(e));
        };
        if (_settings is { Auto: true, Known: true }) _ = TryConnect(_settings.Link);
    }

    async Task TryConnect(LinkSettings l) { try { await _s.ConnectAsync(l); } catch (Exception e) when (e is ModemException or OperationCanceledException) { } }

    /// <summary>In lower case, for the page itself.</summary>
    public string Theme => _settings.Theme == "Light" ? "light" : "dark";

    object State() => new { session = _s.Snapshot(), settings = _settings };
    static object Row(LogEntry e) => new { n = e.N, time = e.Time.ToString("HH:mm:ss.fff"), sent = e.Out, name = Names.Of(e.Frame.Mid), sum = Names.Summary(e.Frame, e.Out), hex = e.Frame.Hex, routine = e.Routine };

    void Tell(string what, object data)
    {
        var text = JsonSerializer.Serialize(new { @event = what, data }, Json);
        lock (_gate) foreach (var s in _screens) s.Writer.TryWrite(text);
    }

    void Save(Settings s)
    {
        _settings = s;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(s, Json)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Tell("state", State());
    }

    public async Task WaitUntilUnused(TimeSpan grace)
    {
        await _first.Task;
        while (true)
        {
            await Task.Delay(1000);
            // Closing the window must not cut off a firmware update.
            if (_s.Update is { Running: true }) continue;
            lock (_gate) if (_screens.Count > 0) continue;
            await Task.Delay(grace);
            if (_s.Update is { Running: true }) continue;
            lock (_gate) if (_screens.Count == 0) return;
        }
    }

    public async Task Serve(WebSocket ws, CancellationToken stop)
    {
        var outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest });
        outbox.Writer.TryWrite(JsonSerializer.Serialize(new { @event = "state", data = State() }, Json));
        lock (_gate)
        {
            outbox.Writer.TryWrite(JsonSerializer.Serialize(new { @event = "history", data = _log.Select(Row) }, Json));
            _screens.Add(outbox);
        }
        _first.TrySetResult();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var send = Task.Run(async () =>
        {
            try { await foreach (var t in outbox.Reader.ReadAllAsync(end.Token)) await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(t), WebSocketMessageType.Text, true, end.Token); }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        });
        try
        {
            var buf = new byte[64 * 1024];
            while (true)
            {
                var n = 0; WebSocketReceiveResult r;
                do { r = await ws.ReceiveAsync(buf.AsMemory(n).ToArraySegment(), end.Token); n += r.Count; } while (!r.EndOfMessage && n < buf.Length);
                if (r.MessageType == WebSocketMessageType.Close || !r.EndOfMessage) break;
                var call = JsonNode.Parse(buf.AsSpan(0, n))!;
                // Not awaited: a slow ping must not hold up the next click.
                _ = Answer(call, outbox);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or JsonException) { }
        finally { lock (_gate) _screens.Remove(outbox); end.Cancel(); await send; }
    }

    async Task Answer(JsonNode call, Channel<string> outbox)
    {
        var id = call["id"]?.GetValue<int>() ?? 0;
        object reply;
        try { reply = new { id, ok = true, data = await Run(call["cmd"]!.GetValue<string>(), call["args"] ?? new JsonObject()) }; }
        catch (OperationCanceledException) { reply = new { id, ok = false, error = "Stopped, because the connection was closed." }; }
        catch (Exception e) when (e is ModemException) { reply = new { id, ok = false, error = e.Message }; }
        catch (Exception e) { reply = new { id, ok = false, error = "Something went wrong in the app: " + e.Message }; }
        outbox.Writer.TryWrite(JsonSerializer.Serialize(reply, Json));
    }

    static int Hex(JsonNode a, string key)
    {
        var t = (a[key]?.GetValue<string>() ?? "").Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : throw new ModemException("Enter a hex number, such as 0x11.");
    }

    static int Port(JsonNode a, string key) { var v = Hex(a, key); return v is > 0 and <= 0xFFFF ? v : throw new ModemException("A UDP port is 0x0001 to 0xFFFF."); }

    SetupOptions Options(JsonNode a) => a.Deserialize<SetupOptions>(Json) is { } o ? o with { Pan = o.Coordinator || !o.AnyNetwork ? Hex(a, "panHex") : 0xFFFF } : throw new ModemException("Nothing to set up.");

    async Task<object?> Run(string cmd, JsonNode a)
    {
        switch (cmd)
        {
            case "ports": return await Task.Run(Links.Ports);
            case "connect":
                var l = a["link"].Deserialize<LinkSettings>(Json)!;
                var auto = a["auto"]!.GetValue<bool>();
                NotUpdating();
                await _s.ConnectAsync(l);
                Save(_settings with { Link = l, Auto = auto, Known = true });
                return null;
            case "disconnect": NotUpdating(); await _s.DisconnectAsync(); return null;
            case "expert": Save(_settings with { Expert = a["on"]!.GetValue<bool>() }); return null;
            case "theme": Save(_settings with { Theme = a["to"]!.GetValue<string>() == "Light" ? "Light" : "Dark" }); return null;
            case "view": Save(_settings with { View = a["to"]!.GetValue<string>() == "Map" ? "Map" : "Table" }); return null;
            case "refresh": await _s.RefreshNetworkAsync(); return null;
            case "ping": return await _s.PingAsync(a["at"]!.GetValue<int>());
            case "pingAll": return await _s.PingAllAsync();
            case "path": return await _s.FindPathAsync(a["at"]!.GetValue<int>());
            case "remove": await _s.RemoveNodeAsync(a["at"]!.GetValue<int>()); return null;
            case "send":
                var text = a["text"]!.GetValue<string>();
                await _s.SendDataAsync(a["at"]!.GetValue<int>(), a["hex"]?.GetValue<bool>() == true ? Bytes.FromHex(text) : System.Text.Encoding.UTF8.GetBytes(text), Port(a, "from"), Port(a, "to"));
                return null;
            case "registers": return (await _s.ReadRegistersAsync()).Select(Reg);
            case "write": return Reg(await _s.WriteRegisterAsync(a["name"]!.GetValue<string>(), a["value"]!.GetValue<long>()));
            case "readAny":
                var (t, raw) = await _s.ReadAnyAsync(a["mac"]!.GetValue<bool>(), (uint)Hex(a, "reg"), a["index"]!.GetValue<int>());
                return new { text = t, raw };
            case "previewSetup": return _s.PreviewSetup(Options(a)).Select(x => new { name = x.Name, hex = x.Hex });
            case "setup": await _s.RunSetupAsync(Options(a)); return null;
            case "firmware":
                _s.Quiet();
                var (slots, locked) = await _s.ReadFirmwareAsync();
                return new { slots = slots.Select(x => new { image = x.Image, copy = x.Copy, version = x.Full, written = x.Written, complete = x.Complete, running = x.Running }), locked, settings = new[] { await Held(SettingsFile.Pdt), await Held(SettingsFile.Mip) } };
            case "browse": return Browse(a["path"]?.GetValue<string>() ?? "");
            case "scan":
                var found = await _s.ScanFirmwareAsync(a["folder"]!.GetValue<string>());
                Save(_settings with { Firmware = found.Folder });
                string Place(string path) => Path.GetRelativePath(found.Folder, Path.GetDirectoryName(path)!) is var p && p == "." ? "" : p;
                var usable = new List<object>(); var left = found.LeftOut.ToList();
                foreach (var p in found.Settings)
                    try { var x = SettingsFile.Load(p); usable.Add(new { kind = x.Name, path = p, name = x.FileName, does = x.Short, place = Place(p) }); }
                    catch (ModemException e) { left.Add(e.Message); }
                return new
                {
                    folder = found.Folder, leftOut = left,
                    images = found.Images.Select(i => new { kind = i.Name, path = i.Path, name = i.File, version = i.Version, place = Place(i.Path), mate = found.Pairs.Where(p => i.Type == FirmwareImage.Mac && p.Mac == i.VersionWord).Select(p => found.One(FirmwareImage.Phy, p.Phy)?.Path).FirstOrDefault(p => p != null) }),
                    settings = usable,
                    mac = found.Suggested?.Mac.Path ?? "", phy = found.Suggested?.Phy.Path ?? "",
                };
            case "planUpdate":
                var pl = await _s.PlanUpdateAsync(Choice(a));
                string V(uint w) => FirmwareImage.VersionText(Bytes.U32(w));
                return new
                {
                    nothing = pl.Nothing, blocked = pl.Blocked, warnings = pl.Warnings, pair = pl.Known ? $"MAC {V(pl.Target!.Mac)} and PHY {V(pl.Target.Phy)} are a matched pair from the supplier." : "",
                    images = new[] { pl.Mac, pl.Phy }.OfType<FirmwareImage>().Select(i => new { kind = i.Name, version = i.Version, send = pl.Send.Contains(i) }),
                    settings = pl.Settings.Select(x => new { kind = x.File.Name, contents = x.File.Contents, same = x.Same }),
                };
            // Not awaited: progress arrives with the state, and the window may be reloaded meanwhile.
            case "update":
                var up = _s.UpdateFirmwareAsync(Choice(a));
                while (!up.IsCompleted && _s.Update is not { Running: true }) await Task.Delay(50);
                if (up.IsFaulted) await up;
                return null;
            case "stopUpdate": _s.StopUpdate(); return null;
            case "explain":
                var f = new MipParser().Feed(Bytes.FromHex(a["hex"]!.GetValue<string>())).FirstOrDefault() ?? throw new ModemException("That is not a whole message.");
                return Names.Explain(f, a["sent"]!.GetValue<bool>());
            case "compose":
                var (mid, body) = Message(a);
                return new MipFrame(mid, 0, body).Hex;
            case "raw":
                var (m, b) = Message(a);
                return await _s.SendRawAsync(m, b) is { } got ? new { name = Names.Of(got.Mid), sum = Names.Summary(got, false), hex = got.Hex, parts = Names.Explain(got, false) } : null;
            case "clearLog": lock (_gate) _log.Clear(); Tell("history", Array.Empty<object>()); return null;
            default: throw new ModemException("Unknown command.");
        }
    }

    static UpdateChoice Choice(JsonNode a) => a.Deserialize<UpdateChoice>(Json) is { Folder: not null } c ? c : throw new ModemException("Choose the folder with the firmware files.");

    /// <summary>What the modem holds now in a settings partition.</summary>
    async Task<object> Held(int type)
    {
        var (filled, written, data) = await _s.ReadSettingsAsync(type);
        IReadOnlyList<string> contents = []; var @short = filled ? "Cannot be read" : "Empty";
        try { if (data != null) { var f = new SettingsFile(type, "", data, SettingsFile.Parse(type, data, "It")); (contents, @short) = (f.Contents, f.Short); } }
        catch (ModemException) { contents = [@short = "Holds settings this app cannot take apart"]; }
        return new { kind = SettingsFile.NameOf(type), filled, written, contents, @short };
    }

    void NotUpdating() { if (_s.Update is { Running: true }) throw new ModemException("Wait until the firmware update has finished."); }

    static object Browse(string path)
    {
        path = path.Trim(); if (path.EndsWith(':')) path += Path.DirectorySeparatorChar;   // "D:" alone would mean the folder the app runs in
        // A typed folder that does not exist opens the nearest one above it that does.
        while (path != "" && !Directory.Exists(path)) path = Path.GetDirectoryName(path) ?? "";
        if (!Path.IsPathFullyQualified(path)) path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var top = path == "/" || path == Path.GetPathRoot(path);
        return new
        {
            path, parent = top ? null : Path.GetDirectoryName(path.TrimEnd('/', '\\')), files = FirmwareFolder.Has(path),
            drives = OperatingSystem.IsWindows() ? DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.Name).ToArray() : [],
            folders = FirmwareFolder.Folders(path).Select(f => new { name = Path.GetFileName(f), path = f, files = FirmwareFolder.Has(f) }),
        };
    }

    static (byte, byte[]) Message(JsonNode a)
    {
        var mid = Hex(a, "mid");
        if (mid > 0xFF) throw new ModemException("A message ID has 2 hex digits.");
        if (Mid.WritesFlash((byte)mid)) throw new ModemException("Blocked. This message writes to flash.");
        return ((byte)mid, Bytes.FromHex(a["body"]?.GetValue<string>() ?? ""));
    }

    object Reg(RegisterValue v) => new
    {
        group = v.Register.Group, what = v.Register.What, why = v.Register.Why, name = v.Register.Name, mac = v.Register.Mac, id = $"0x{v.Register.Id:X2}", unit = v.Register.Unit,
        def = _s.DefaultOf(v.Register), min = v.Register.Min, max = v.Register.Max, only = v.Register.Only, range = v.Register.Range, editable = v.Register.Editable, value = v.Value, text = v.Text, raw = v.Raw, error = v.Error,
    };
}

static class Memories
{
    public static ArraySegment<byte> ToArraySegment(this Memory<byte> m) =>
        System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(m, out var s) ? s : throw new InvalidOperationException();
}
