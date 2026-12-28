using Kd8608.Core;
using Kd8608.Sim;
using Xunit;

public class FrameTests
{
    static byte[] H(string s) => Bytes.FromHex(s);

    // Exchanges printed in PG-KD01 section 6.2.1, and replies read from a real board.
    [Theory]
    [InlineData("16 02 12 00 00 00 12")]
    [InlineData("16 02 35 05 02 00 32 34 10 24")]
    [InlineData("16 02 46 02 00 00 44")]
    [InlineData("16 02 18 00 16 00 0e 00 19 21 ff ff ff 00 00 00 00 00 00 00 00 00 00 00 00 00 04 00 0c cf")]
    public void Known_messages_survive_a_round_trip(string hex)
    {
        var f = Assert.Single(new MipParser().Feed(H(hex)));
        Assert.Equal(hex, f.Hex);
    }

    [Fact]
    public void Parser_copes_with_split_joined_noisy_and_damaged_input()
    {
        var good = new MipFrame(0x22, 1, [0, 2, 0, 5, 0]).ToBytes();
        var bad = good.ToArray(); bad[9] ^= 0xFF;
        var p = new MipParser(); var got = new List<MipFrame>();
        byte[] all = [.. "ser2net banner\r\n"u8, .. good, .. bad, 0x16, .. good, .. good];
        foreach (var b in all) got.AddRange(p.Feed([b]));
        Assert.Equal(3, got.Count);
        Assert.Equal(3, new MipParser().Feed(all).Count);
    }

    [Fact]
    public void Parser_recovers_when_bytes_go_missing_inside_a_message()
    {
        var good = new MipFrame(0x22, 1, [0, 2, 0, 5, 0]).ToBytes();
        Assert.Equal(2, new MipParser().Feed([.. good[..9], .. good, .. good]).Count);
    }

    [Fact]
    public void Udp_packet_matches_the_one_printed_in_the_guide()
    {
        byte[] data = [0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2a, 0x2b, 0x2c];
        Assert.Equal(H("60 00 00 00 00 12 11 0f fe 80 00 00 00 00 00 00 10 34 00 ff fe 00 00 00 fe 80 00 00 00 00 00 00 10 34 00 ff fe 00 00 01 f0 b0 f0 b6 00 12 3f 2f 23 24 25 26 27 28 29 2a 2b 2c"),
            Ipv6.UdpPacket(0x1034, 0, 1, 0xF0B0, 0xF0B6, data));
    }

    [Fact]
    public void Received_packet_from_the_guide_is_understood()
    {
        var (lqi, p) = Ipv6.ReceivedBody(H("5d 00 60 00 00 00 00 12 11 0f fe 80 00 00 00 00 00 00 10 34 00 ff fe 00 00 01 fe 80 00 00 00 00 00 00 10 34 00 ff fe 00 00 00 f0 b0 f0 b6 00 12 21 11 29 2a 2b 2c 2d 2e 2f 30 31 32"));
        Assert.Equal(0x5d, lqi); Assert.Equal(1, p!.SourceShort); Assert.Equal(10, p.UdpData.Length);
    }

    [Fact]
    public void Path_reply_is_read_most_significant_byte_first()
    {
        Assert.Equal([0, 2, 4], Session.ParsePath([4, 0, 0, 0xF0, 0, 0, 4, 0, 2, 0, 9, 0, 4, 0, 14, 0, 2, 0, 9, 0, 0, 0, 9], 0, 4).Path);
        // Replies from the user's board: 0x0009 is on the power line, 0x000A on radio.
        var line = Session.ParsePath([9, 0, 0, 0xF0, 0x7E, 0, 9, 0, 9, 0x10, 0, 0, 0, 0x10, 0], 0, 9); Assert.Equal([0, 9], line.Path); Assert.Equal([false], line.Radio);
        var radio = Session.ParsePath([0x0A, 0, 0, 0xF0, 0x4B, 0, 0x0A, 0, 0x0A, 0x7C, 4, 0, 0, 0x78, 4], 0, 10); Assert.Equal([0, 10], radio.Path); Assert.Equal([true], radio.Radio);
    }

    [Fact]
    public void Every_register_default_is_accepted_and_nonsense_is_not()
    {
        foreach (var r in Registers.All.Where(r => r.Editable)) { Assert.True(r.Accepts(r.Default!.Value), r.Name); Assert.False(r.Accepts(r.Max + 1), r.Name); }
        Assert.False(Registers.Find("adpSecurityLevel").Accepts(3));
        Assert.False(Registers.Find("devExtendedAddress").Accepts(0));
    }

    [Fact]
    public void Explaining_never_throws_on_short_or_odd_bodies()
    {
        for (var m = 0; m < 256; m++)
            foreach (var n in new[] { 0, 1, 2, 3, 7, 25, 60 })
                foreach (var sent in new[] { true, false }) { var f = new MipFrame((byte)m, 0, new byte[n]); Names.Summary(f, sent); Assert.NotEmpty(Names.Explain(f, sent)); }
    }
}

public class SessionTests : IAsyncLifetime
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "kd8608-test-" + Guid.NewGuid().ToString("n"));
    SimModem _sim = null!; Session _s = null!;
    LinkSettings Tcp(int port) => new() { Kind = "tcp", Host = "127.0.0.1", TcpPort = port };

    public Task InitializeAsync()
    {
        _sim = new SimModem { JoinGap = TimeSpan.FromMilliseconds(20) };
        _s = new Session(_dir) { PollEvery = TimeSpan.FromMilliseconds(100), RetryEvery = TimeSpan.FromMilliseconds(100), AnswerWait = TimeSpan.FromMilliseconds(600) };
        return Task.CompletedTask;
    }
    public async Task DisposeAsync() { await _s.DisposeAsync(); await _sim.DisposeAsync(); Directory.Delete(_dir, true); }

    static async Task Until(Func<bool> ok, string what)
    {
        for (var i = 0; i < 100; i++) { if (ok()) return; await Task.Delay(50); }
        Assert.Fail("Timed out waiting for: " + what);
    }

    async Task StartNetwork()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        await _s.RunSetupAsync(new SetupOptions());
        await Until(() => System.Text.Json.JsonSerializer.Serialize(_s.Snapshot()).Contains("01:02:03:04:05:06:07:0e"), "all nodes");
        await _s.RefreshNetworkAsync();
    }

    [Fact]
    public async Task Connecting_only_reads()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        Assert.Equal(("5.0.46", "5.0.42", "2.3.1", "01:02:03:04:05:06:07:09"), (_s.MacVersion, _s.PhyVersion, _s.BootVersion, _s.Mac));
        await Task.Delay(500);
        await _s.ReadRegistersAsync(); await _s.ReadFirmwareAsync();
        byte[] reads = [0x14, 0x18, 0x1F, 0x20, 0x22, 0x46, 0x73];
        Assert.All(_sim.SeenCopy(), f => Assert.Contains(f.Mid, reads));
    }

    [Fact]
    public async Task Set_up_starts_a_network_and_keeps_register_values()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        var before = await _s.ReadRegistersAsync();
        await _s.RunSetupAsync(new SetupOptions { Pan = 0x4406 });
        var after = await _s.ReadRegistersAsync();
        Assert.Equal(before.Select(x => (x.Register.Name, x.Text)), after.Select(x => (x.Register.Name, x.Text)));
        Assert.True(_s.IsCoordinator); Assert.Equal(0x4406, _s.Pan);
        Assert.All(_s.Setup, x => Assert.Equal("done", x.State));
        Assert.Contains(_s.Setup, x => x.Note == "14 restored");
        Assert.DoesNotContain(_sim.SeenCopy(), f => f.Mid == Mid.SystemReset);
    }

    [Fact]
    public async Task Changing_band_restarts_the_modem_first()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        await _s.RunSetupAsync(new SetupOptions { Band = "CENELEC-A" });
        Assert.Contains(_sim.SeenCopy(), f => f.Mid == Mid.SystemReset);
        Assert.Equal("CENELEC-A", Names.Band(_s.Config[0]));
    }

    [Fact]
    public async Task Nodes_paths_pings_and_data_work()
    {
        await StartNetwork();
        Assert.True(await _s.PingAsync(1) >= 0);
        var path = await _s.FindPathAsync(4); Assert.Equal(new[] { 0, 2, 4 }, path);
        Assert.Contains("did not answer", (await Assert.ThrowsAsync<ModemException>(() => _s.PingAsync(5))).Message);
        Assert.Equal("4 of 5 nodes answered.", await _s.PingAllAsync());
        await _s.SendDataAsync(3, "Hello"u8.ToArray(), 0xF0B2, 0xF0B2);
        await Until(() => System.Text.Json.JsonSerializer.Serialize(_s.Snapshot()).Contains("From 0x0003: Got Hello"), "reply");
        await _s.RemoveNodeAsync(2);
        Assert.DoesNotContain("01:02:03:04:05:06:07:0b", System.Text.Json.JsonSerializer.Serialize(_s.Snapshot()).Split("activity")[0]);
    }

    System.Text.Json.JsonElement NodeOf(Session s, int at) => System.Text.Json.JsonSerializer.SerializeToElement(s.Snapshot()).GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("at").GetInt32() == at);
    static string Way(System.Text.Json.JsonElement e) => e.ValueKind switch { System.Text.Json.JsonValueKind.True => "RF", System.Text.Json.JsonValueKind.False => "PLC", _ => "?" };

    [Fact]
    public async Task Radio_and_power_line_links_are_told_apart()
    {
        await StartNetwork(); await _s.RefreshNetworkAsync();
        string Link(int at) { var n = NodeOf(_s, at); return $"{Way(n.GetProperty("radio"))} {n.GetProperty("lqi")} {n.GetProperty("lineLqi")} {n.GetProperty("radioLqi")} {n.GetProperty("hops")}".TrimEnd(); }
        // Node 1 is heard over both and uses the power line. Nodes 3 and 4 are behind node 2, which is on radio.
        Assert.Equal(["PLC 120 120 90 1", "RF 96  96 1", "RF    2", "RF    2", "PLC 44 44  1"], Enumerable.Range(1, 5).Select(Link));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, NodeOf(_s, 3).GetProperty("pathRadio").ValueKind);
        await _s.FindPathAsync(3); await _s.FindPathAsync(4); await _s.RefreshNetworkAsync();
        string Hops(int at) => string.Join(" ", NodeOf(_s, at).GetProperty("pathRadio").EnumerateArray().Select(Way));
        Assert.Equal(("RF PLC", "RF RF"), (Hops(3), Hops(4)));
    }

    [Fact]
    public async Task Tables_read_from_the_users_board_show_9_on_the_power_line_and_10_on_radio()
    {
        void Real(bool mac, uint id, params string[] rows) { _sim.Replay[(mac, id, 0xFFFF)] = [(byte)rows.Length, 0, 0, 0]; for (var i = 0; i < rows.Length; i++) _sim.Replay[(mac, id, i)] = Convert.FromHexString(rows[i].Replace(" ", "")); }
        Real(true, Registers.LineNeighbours, "09 00 a1 fa");
        Real(true, Registers.RadioNeighbours, "09 00 7b ff 02 00 00 f9 ec 01 2e 14 64 00", "0a 00 79 82 03 0c 0c fa 8f 02 27 14 64 fa");
        Real(false, Registers.RoutingTable, "09 00 09 00 04 00 10 9b 05 00", "0a 00 0a 00 06 00 10 9b 05 80");
        _sim.Replay[(false, Registers.RoutingTable, 0xFFFF)] = [2, 0];
        await StartNetwork(); await _s.RefreshNetworkAsync();
        string Seen(int at) { var n = NodeOf(_s, at); return $"{Way(n.GetProperty("radio"))} lqi {n.GetProperty("lqi")} hops {n.GetProperty("hops")} weak {n.GetProperty("weak")}"; }
        Assert.Equal(("PLC lqi 161 hops 1 weak False", "RF lqi 121 hops 1 weak False"), (Seen(9), Seen(10)));
    }

    [Fact]
    public async Task A_removed_node_stays_away_while_the_modem_still_lists_it_and_plain_modems_show_no_radio()
    {
        await StartNetwork(); await _s.RemoveNodeAsync(1); _sim.Relist(1); await _s.RefreshNetworkAsync();
        Assert.DoesNotContain(System.Text.Json.JsonSerializer.SerializeToElement(_s.Snapshot()).GetProperty("nodes").EnumerateArray(), n => n.GetProperty("at").GetInt32() == 1);
        await using var plain = new SimModem { HasRadio = false, JoinGap = TimeSpan.FromMilliseconds(20) }; await using var s = new Session(Path.Combine(_dir, "plain"));
        await s.ConnectAsync(Tcp(plain.Port)); await s.RunSetupAsync(new SetupOptions());
        await Until(() => System.Text.Json.JsonSerializer.SerializeToElement(s.Snapshot()).GetProperty("nodes").GetArrayLength() == 5, "nodes"); await s.RefreshNetworkAsync();
        Assert.False(s.Hybrid); Assert.Equal((120, 2, "?"), (NodeOf(s, 1).GetProperty("lqi").GetInt32(), NodeOf(s, 3).GetProperty("hops").GetInt32(), Way(NodeOf(s, 1).GetProperty("radio"))));
    }

    [Fact]
    public async Task Radio_settings_use_the_size_the_modem_has()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        var all = await _s.ReadRegistersAsync();
        Assert.Equal(25, all.Count(v => v.Register.Group.StartsWith("Radio")));
        Assert.Equal(("4", false), all.Where(v => v.Register.Name == "macDutyCycleUsage_RF").Select(v => (v.Text, v.Register.Editable)).Single());
        Assert.Equal((90L, 50L), (_s.DefaultOf(Registers.Find(Registers.SendingTime)), _s.DefaultOf(Registers.Find(Registers.RadioBeacons))));
        Assert.Equal(30, (await _s.WriteRegisterAsync("macChannelNumber_RF", 30)).Value);
        Assert.Equal("1f 02 00 00 00 00 02 00 1e 00", _sim.SeenCopy().Last(f => f.Mid == Mid.SetPib).Body.ToHex());
        await _s.WriteRegisterAsync(Registers.Hopping, 0);
        Assert.Equal(12000, _s.DefaultOf(Registers.Find(Registers.RadioBeacons)));
        await _s.RunSetupAsync(new SetupOptions { Pan = 0x4406 });
        Assert.Equal(360, _s.DefaultOf(Registers.Find(Registers.SendingTime)));
        Assert.Equal(30, (await _s.ReadRegistersAsync()).Single(v => v.Register.Name == "macChannelNumber_RF").Value);
    }

    [Fact]
    public async Task A_modem_without_radio_shows_no_radio_settings()
    {
        await using var plain = new SimModem { HasRadio = false };
        await _s.ConnectAsync(Tcp(plain.Port));
        var all = await _s.ReadRegistersAsync();
        Assert.Equal(20, all.Count); Assert.All(all, v => Assert.Null(v.Error));
    }

    [Fact]
    public void Auto_join_rest_steps_are_explained()
    {
        var p = Names.Explain(new(Mid.AutoJoin, 0, [0, 0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0x64, 1, 3, 0, 5, 0x58, 2]), true);
        Assert.Contains(p, x => x.Value == "Blacklisting off, 1 rest step"); Assert.Contains(p, x => x.Label == "Rest" && x.Value == "600 s"); Assert.DoesNotContain(p, x => x.Label == "Rest of body");
    }

    [Fact]
    public async Task Writing_a_register_is_checked_and_read_back()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        Assert.Equal(10, (await _s.WriteRegisterAsync("adpNetTraversalTime", 10)).Value);
        var n = _sim.SeenCopy().Length;
        await Assert.ThrowsAsync<ModemException>(() => _s.WriteRegisterAsync("adpMaxHops", 99));
        await Assert.ThrowsAsync<ModemException>(() => _s.WriteRegisterAsync("devExtendedAddress", 1));
        Assert.DoesNotContain(_sim.SeenCopy().Skip(n), f => f.Mid is Mid.SetIb or Mid.SetPib);
    }

    [Theory]
    [InlineData(0x70)] [InlineData(0x71)] [InlineData(0x72)] [InlineData(0x74)] [InlineData(0x77)]
    public async Task Flash_writes_never_leave_the_app(byte mid)
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        await Assert.ThrowsAsync<ModemException>(() => _s.SendRawAsync(mid, [0]));
        var c = new ModemClient(new MemoryStream(), TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ModemException>(() => c.SendAsync(new(mid, 0, [0])));
        await Task.Delay(50);
        Assert.DoesNotContain(_sim.SeenCopy(), f => f.Mid == mid);
    }

    [Fact]
    public async Task Link_comes_back_by_itself()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        _sim.DropLink();
        await Until(() => _s.LinkState == "lost", "lost");
        await Until(() => _s.LinkState == "live", "live again");
        Assert.Equal("5.0.46", _s.MacVersion);
    }

    [Fact]
    public async Task Disconnecting_stops_retries()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        _sim.DropLink();
        await Until(() => _s.LinkState == "lost", "lost");
        await _s.DisconnectAsync();
        await Task.Delay(400);
        Assert.Equal("idle", _s.LinkState);
    }

    [Fact]
    public async Task Failures_say_what_to_do()
    {
        _sim.Mute = true;
        var mute = await Assert.ThrowsAsync<LinkException>(() => _s.ConnectAsync(Tcp(_sim.Port)));
        Assert.Equal("No modem answered.", mute.Title); Assert.Contains("ser2net", mute.Text);
        var port = _sim.Port; await _sim.DisposeAsync();
        Assert.Contains("refused", (await Assert.ThrowsAsync<LinkException>(() => _s.ConnectAsync(Tcp(port)))).Title);
        Assert.Contains("not there", (await Assert.ThrowsAsync<LinkException>(() => _s.ConnectAsync(new() { Port = OperatingSystem.IsWindows() ? "COM250" : "/dev/ttyUSB250" }))).Title);
        Assert.Equal("idle", _s.LinkState);
    }

    [Fact]
    public async Task Firmware_is_read_with_both_copies()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        var (slots, locked) = await _s.ReadFirmwareAsync();
        Assert.False(locked);
        Assert.Equal(["MAC 1 5.0.1 False", "MAC 2 5.0.46 True", "PHY 1 5.0.40 False", "PHY 2 5.0.42 True"], slots.Select(x => $"{x.Image} {x.Copy} {x.Version} {x.Running}"));
        Assert.Equal("2026-12-18 11:15", slots[1].Written);
    }

    [Fact]
    public async Task Repeated_status_is_routine_and_a_sent_message_returns_its_reply()
    {
        await _s.ConnectAsync(Tcp(_sim.Port));
        var log = new List<LogEntry>(); _s.Logged += e => { lock (log) log.Add(e); };
        for (var i = 0; i < 5; i++) await _sim.Say(Mid.ModemStatus, 2, []);
        var r = await _s.SendRawAsync(Mid.SystemInfo, []);
        Assert.Equal("5.0.46", Names.Version(r!.Body));
        lock (log) { Assert.All(log.Where(e => e.Frame.Mid == Mid.ModemStatus), e => Assert.True(e.Routine)); Assert.Equal(2, log.Count(e => !e.Routine)); }
    }
}
