using System.Buffers.Binary;
using System.Text.Json;
using Kd8608.Core;
using Kd8608.Sim;
using Xunit;

public class UpdateTests : IAsyncLifetime
{
    /// <summary>The package from the user's disk. Tests that need it pass silently where it is missing.</summary>
    const string Real = @"D:\Avi\G3_PLC\SP5046DSP5042 KD8608";
    readonly string _dir = Path.Combine(Path.GetTempPath(), "kd8608-fw-" + Guid.NewGuid().ToString("n"));
    SimModem _sim = new(); Session _s = null!;

    public async Task InitializeAsync()
    {
        _s = new Session(Path.Combine(_dir, "data")) { PollEvery = TimeSpan.FromMilliseconds(100), RetryEvery = TimeSpan.FromMilliseconds(100), RestartWait = TimeSpan.FromMilliseconds(300) };
        await _s.ConnectAsync(new() { Kind = "tcp", Host = "127.0.0.1", TcpPort = _sim.Port });
    }
    public async Task DisposeAsync() { await _s.DisposeAsync(); await _sim.DisposeAsync(); Directory.Delete(_dir, true); }

    static byte[] Image(uint version, int size, int seed)
    {
        var d = new byte[size]; new Random(seed).NextBytes(d);
        void W(int i, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(i * 4), v);
        W(0, version); W(3, 0); W(3, FirmwareFolder.Xor(d.AsSpan(0, 16)));
        W(size / 4 - 1, 0); W(size / 4 - 1, FirmwareFolder.Xor(d));
        return d;
    }

    string Package(uint mac = 0x01000548, uint phy = 0x00000541, int size = 9000, string name = "fw")
    {
        // Versions are written as hex digits: 0x00050048 is 5.0.48.
        var f = Path.Combine(_dir, name); Directory.CreateDirectory(f);
        mac = mac & 0xFF000000 | (mac & 0xF00) << 8 | mac & 0xFF; phy = phy & 0xFF000000 | (phy & 0xF00) << 8 | phy & 0xFF;
        File.WriteAllBytes(Path.Combine(f, "envspfw_x.eif"), Image(mac, size, 1));
        File.WriteAllBytes(Path.Combine(f, "envdspfw_x.eif"), Image(phy, 6144, 2));
        var a = new byte[24]; uint[] w = [2, 4, phy, 5, mac];
        for (var i = 0; i < 5; i++) BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(i * 4), w[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(20), FirmwareFolder.Xor(a));
        File.WriteAllBytes(Path.Combine(f, "envactrecord.eaf"), a);
        return f;
    }

    /// <summary>Chooses as the screen does: the suggested pair, or no firmware at all.</summary>
    async Task<UpdateChoice> Pick(string folder, bool again = false, string? pdt = null, string? mip = null, bool firmware = true)
    {
        var f = await _s.ScanFirmwareAsync(folder);
        return new(folder, firmware ? f.Suggested?.Mac.Path : null, firmware ? f.Suggested?.Phy.Path : null, pdt, mip, again);
    }
    async Task Update(string folder, bool again = false, string? pdt = null, string? mip = null, bool firmware = true) => await _s.UpdateFirmwareAsync(await Pick(folder, again, pdt, mip, firmware));
    async Task<UpdatePlan> Plan(string folder, bool again = false, string? pdt = null, string? mip = null, bool firmware = true) => await _s.PlanUpdateAsync(await Pick(folder, again, pdt, mip, firmware));

    void NothingLocked() => Assert.All(_sim.SeenCopy().Where(f => Mid.WritesFlash(f.Mid)), f => Assert.True(Mid.IsPlainUpdate(f)));
    bool Switched => _sim.SeenCopy().Any(f => f.Mid == Mid.FlashStart && f.Body[0] == 0);

    [Fact]
    public async Task Update_arrives_whole_then_switches_then_restarts()
    {
        var folder = Package();
        await Update(folder);
        Assert.Equal("done", _s.Update!.Phase); Assert.Equal(_s.Update.Total, _s.Update.Sent);
        Assert.Equal(("5.0.48", "5.0.41"), (_s.MacVersion, _s.PhyVersion));
        Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "envspfw_x.eif")), _sim.Flashed[5]);
        Assert.Equal(File.ReadAllBytes(Path.Combine(folder, "envdspfw_x.eif")), _sim.Flashed[4]);
        var order = _sim.SeenCopy().Where(f => f.Mid is Mid.FlashStart or Mid.SystemReset).Select(f => f.Mid == Mid.SystemReset ? "reset" : f.Body[0].ToString());
        Assert.Equal(["4", "5", "0", "reset"], order);
        NothingLocked();
    }

    [Theory]
    [InlineData("refuse")] [InlineData("cable")] [InlineData("locked")]
    public async Task A_failed_transfer_never_switches(string fault)
    {
        if (fault == "refuse") _sim.RefuseAt = 9;
        if (fault == "cable") _sim.PullCableAt = 9;
        if (fault == "locked") { _sim.Locked = true; Assert.Contains("write protected", (await Assert.ThrowsAsync<ModemException>(() => Update(Package()))).Message); }
        else
        {
            await Update(Package());
            Assert.Equal("failed", _s.Update!.Phase); Assert.Contains("keeps its current firmware", _s.Update.Text);
        }
        Assert.False(Switched); NothingLocked();
        for (var i = 0; i < 60 && _s.LinkState != "live"; i++) await Task.Delay(50);
        Assert.Equal("5.0.46", _s.MacVersion);
        if (fault == "locked") return;
        _sim.RefuseAt = _sim.PullCableAt = -1;
        await Update(Package());
        Assert.Equal("done", _s.Update!.Phase);
    }

    [Fact]
    public async Task Stopping_never_switches()
    {
        await _sim.DisposeAsync(); await _s.DisposeAsync();
        _sim = new() { SectionTime = TimeSpan.FromMilliseconds(40) };
        await InitializeAsync();
        var run = Update(Package());
        while (_s.Update is not { Sent: > 3 }) await Task.Delay(10);
        await Assert.ThrowsAsync<ModemException>(() => _s.ReadRegistersAsync());
        await Assert.ThrowsAsync<ModemException>(() => _s.RunSetupAsync(new()));
        await Assert.ThrowsAsync<ModemException>(() => _s.SendRawAsync(0x46, []));
        _s.StopUpdate(); await run;
        Assert.Equal("stopped", _s.Update!.Phase); Assert.False(Switched);
    }

    [Fact]
    public async Task A_lost_reply_is_repeated_once()
    {
        _sim.LoseReplyAt = 4;
        await Update(Package());
        Assert.Equal("done", _s.Update!.Phase);
        Assert.Equal(File.ReadAllBytes(Path.Combine(_dir, "fw", "envspfw_x.eif")), _sim.Flashed[5]);
    }

    [Fact]
    public async Task Coming_back_with_old_firmware_is_not_called_success()
    {
        _sim.KeepOldOnRestart = true;
        await Update(Package());
        Assert.Equal("failed", _s.Update!.Phase); Assert.Contains("not with the new firmware", _s.Update.Text);
    }

    [Fact]
    public async Task Files_that_cannot_be_used_are_left_out_with_the_reason()
    {
        async Task Says(string part, string folder) => Assert.Contains(part, (await Assert.ThrowsAsync<ModemException>(() => _s.ScanFirmwareAsync(folder))).Message);
        var f = Package(name: "flip"); var mac = Path.Combine(f, "envspfw_x.eif"); var d = File.ReadAllBytes(mac); d[5000] ^= 1; File.WriteAllBytes(mac, d);
        var got = await _s.ScanFirmwareAsync(f);
        Assert.Equal("PHY", Assert.Single(got.Images).Name); Assert.Null(got.Suggested); Assert.Contains("checksum is wrong", Assert.Single(got.LeftOut));
        f = Package(name: "missing"); File.Delete(Path.Combine(f, "envdspfw_x.eif")); Assert.Null((await _s.ScanFirmwareAsync(f)).Suggested);
        f = Package(name: "record"); File.WriteAllBytes(Path.Combine(f, "envactrecord.eaf"), new byte[24]);
        got = await _s.ScanFirmwareAsync(f); Assert.Empty(got.Pairs); Assert.Equal(2, got.Images.Count); Assert.Contains("not an activation record", Assert.Single(got.LeftOut));
        f = Package(name: "unnamed"); File.Move(Path.Combine(f, "envspfw_x.eif"), Path.Combine(f, "loopback.eif")); File.WriteAllBytes(Path.Combine(f, "what.eif"), Image(0x77, 2048, 9));
        got = await _s.ScanFirmwareAsync(f); Assert.Equal("loopback.eif", got.Suggested!.Value.Mac.File); Assert.Contains("what.eif: nothing says", Assert.Single(got.LeftOut));
        await Says("wired over SPI", Package(name: "Raspberry SPI"));
        Directory.CreateDirectory(Path.Combine(_dir, "none")); await Says("no firmware or settings files", Path.Combine(_dir, "none"));
        await Says("does not exist", Path.Combine(_dir, "nowhere"));
        Assert.DoesNotContain(_sim.SeenCopy(), x => Mid.WritesFlash(x.Mid));
    }

    static string Show(byte[] image) => FirmwareImage.VersionText(image);

    [Fact]
    public async Task Several_firmwares_in_one_folder_can_be_told_apart_and_chosen()
    {
        var top = Path.Combine(_dir, "all"); Package(name: "all/new"); Package(0x00000543, 0x00000540, name: "all/deep/old"); Package(name: "all/copy"); Package(0x00000547, 0x00000541, name: "all/Raspberry SPI");
        // A second MAC that no record names, as in the user's 5046-04 folder.
        File.WriteAllBytes(Path.Combine(top, "new", "envspfw_y.eif"), Image(0x02050046, 9000, 7));
        var f = await _s.ScanFirmwareAsync(top);
        Assert.Equal(["5.0.48-1", "5.0.46-2", "5.0.43"], f.Images.Where(i => i.Name == "MAC").Select(i => i.Version)); Assert.Equal(["5.0.41", "5.0.40"], f.Images.Where(i => i.Name == "PHY").Select(i => i.Version));
        Assert.Null(f.Suggested); Assert.Contains("Raspberry SPI", Assert.Single(f.LeftOut));

        string At(string kind, string v) => f.Images.Single(i => i.Name == kind && i.Version == v).Path;
        var plan = await _s.PlanUpdateAsync(new(top, At("MAC", "5.0.43"), At("PHY", "5.0.40")));
        Assert.True(plan.Known); Assert.DoesNotContain(plan.Warnings, w => w.Contains("paired"));
        plan = await _s.PlanUpdateAsync(new(top, At("MAC", "5.0.48-1"), At("PHY", "5.0.40")));
        Assert.False(plan.Known); Assert.Contains("The supplier has not paired MAC 5.0.48-1 with PHY 5.0.40. Check that they belong together.", plan.Warnings);
        Assert.Contains((await _s.PlanUpdateAsync(new(top, At("MAC", "5.0.46-2")))).Warnings, w => w.Contains("cannot confirm"));
        await Assert.ThrowsAsync<ModemException>(() => _s.PlanUpdateAsync(new(top, At("PHY", "5.0.40"))));
        await Assert.ThrowsAsync<ModemException>(() => _s.PlanUpdateAsync(new(top, Path.Combine(top, "Raspberry SPI", "envspfw_x.eif"))));

        await _s.UpdateFirmwareAsync(new(top, At("MAC", "5.0.48-1"), At("PHY", "5.0.40")));
        Assert.Equal("done", _s.Update!.Phase); Assert.Equal(_s.Update.Steps.Count, _s.Update.Step); Assert.Equal(("5.0.48", "5.0.40"), (_s.MacVersion, _s.PhyVersion)); NothingLocked();
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task One_part_alone_is_paired_with_the_one_that_stays(bool mac)
    {
        var folder = Package(); var f = await _s.ScanFirmwareAsync(folder); var (m, p) = f.Suggested!.Value;
        await _s.UpdateFirmwareAsync(mac ? new(folder, m.Path) : new(folder, Phy: p.Path));
        Assert.Equal("done", _s.Update!.Phase); Assert.Equal(mac ? ("5.0.48", "5.0.42") : ("5.0.46", "5.0.41"), (_s.MacVersion, _s.PhyVersion));
        Assert.Equal([mac ? 5 : 4], _sim.Flashed.Keys.Where(k => k != 0)); NothingLocked();
        // The supplier made no record for this mix, so the app made one, naming the version that stays.
        var record = _sim.SeenCopy().Single(x => x.Mid == Mid.FlashStart && x.Body[0] == 0).Body[18..];
        Assert.Equal(mac ? "5.0.42" : "5.0.41", Show(record[8..12])); Assert.Equal(mac ? "5.0.48-1" : "5.0.46", Show(record[16..20]));
    }

    [Fact]
    public async Task Our_activation_record_is_the_suppliers_byte_for_byte()
    {
        var n = 0;
        foreach (var root in new[] { Real, @"D:\Avi\G3_PLC\Firmware Versions" }.Where(Directory.Exists))
        {
            var f = await _s.ScanFirmwareAsync(root);
            foreach (var file in Directory.GetFiles(root, "*.eaf", SearchOption.AllDirectories)) { Assert.Contains(f.Pairs, p => FirmwareFolder.Activation(p).AsSpan().SequenceEqual(File.ReadAllBytes(file))); n++; }
        }
        if (Directory.Exists(Real)) Assert.True(n > 0);
    }

    [Fact]
    public async Task Messages_to_and_from_a_node_are_kept_together()
    {
        await _s.RunSetupAsync(new()); for (var i = 0; i < 100 && JsonSerializer.SerializeToElement(_s.Snapshot()).GetProperty("nodes").GetArrayLength() == 0; i++) await Task.Delay(50);
        JsonElement Talk() => JsonSerializer.SerializeToElement(_s.Snapshot()).GetProperty("talk");
        await _s.SendDataAsync(1, "Hello"u8.ToArray(), 0xF0B2, 0xF0B2);
        for (var i = 0; i < 100 && Talk().GetArrayLength() < 2; i++) await Task.Delay(50);
        Assert.Equal([("Hello", true, 1), ("Got Hello", false, 1)], Talk().EnumerateArray().Select(t => (t.GetProperty("text").GetString()!, t.GetProperty("sent").GetBoolean(), t.GetProperty("at").GetInt32())));
    }

    [Fact]
    public async Task Going_back_and_rebuilt_versions_are_pointed_out()
    {
        Assert.Contains((await Plan(Package(mac: 0x00000543), false)).Warnings, w => w == "MAC goes back from 5.0.46 to 5.0.43.");
        Assert.Contains((await Plan(Package(mac: 0x00000546, name: "same"), false)).Warnings, w => w.Contains("different build"));
    }

    [Theory]
    [InlineData(0x70, 0, 0x40)] [InlineData(0x70, 5, 0x80)] [InlineData(0x70, 7, 0)] [InlineData(0x70, 8, 0)] [InlineData(0x70, 9, 0)]
    [InlineData(0x72, 5, 0x40)] [InlineData(0x70, 2, 0x80)] [InlineData(0x72, 6, 0x40)] [InlineData(0x71, 2, 0)] [InlineData(0x74, 0x60, 0)] [InlineData(0x74, 0, 0)] [InlineData(0x77, 0, 0)]
    public void Locking_erasing_and_other_files_are_not_plain_updates(byte mid, byte type, byte control) => Assert.False(Mid.IsPlainUpdate(new(mid, 0, [type, control, 0])));

    [Fact]
    public async Task Users_package_is_what_the_board_runs_and_can_be_written_again()
    {
        if (!Directory.Exists(Real)) return;
        var plan = await Plan(Real, false);
        Assert.EndsWith("SP5046DSP5042", Path.GetDirectoryName(plan.Mac!.Path));
        Assert.True(plan.Nothing); Assert.Empty(plan.Send); Assert.Empty(plan.Warnings); Assert.Null(plan.Blocked);
        await Assert.ThrowsAsync<ModemException>(() => Plan(Path.Combine(Real, "SP5046DSP5042", "Raspberry SPI"), false));
        await Update(Real, true);
        Assert.Equal("done", _s.Update!.Phase);
        Assert.Equal(plan.Mac.Data, _sim.Flashed[5]); Assert.Equal(plan.Phy!.Data, _sim.Flashed[4]);
        NothingLocked();
    }

    // ---- MIP and PDT ----------------------------------------------------------------------------------------------

    static string Line(MipFrame f) => $"set something = {f.Hex}  ";
    static readonly MipFrame Mac9 = new(Mid.SetPib, 1, [0xF1, 0xFF, 0, 1, 0, 0, 8, 0, 9, 7, 6, 5, 4, 3, 2, 1]), Join = new(Mid.AutoJoin, 0, [0, 0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0x64, 7, 1]);

    string Text(string folder, string name, params MipFrame[] frames)
    {
        Directory.CreateDirectory(Path.Combine(_dir, folder));
        var p = Path.Combine(_dir, folder, name);
        File.WriteAllLines(p, ["// comment = 16 02 14", "", .. frames.Select(Line), "//" + Line(new(Mid.StartNetwork, 0, [1, 0x44]))]);
        return p;
    }

    [Fact]
    public void Converted_files_match_the_vendors()
    {
        if (!Directory.Exists(Real)) return;
        var n = 0;
        foreach (var (text, made) in new[] { ("PDT_FCC_20251107 SC.pdtt", "PDT_FCC_20251107 SC.pdt"), (@"SP5046DSP5042\PDT_FCC_20251107.pdtt", @"SP5046DSP5042\PDT_FCC_20251107.pdt"), (@"SP5046DSP5042\Node_MIP 20min join for NO Num.ecft", @"SP5046DSP5042\Node_MIP 20min join for NO Num.ecf") })
        {
            var t = SettingsFile.Load(Path.Combine(Real, text)); var m = SettingsFile.Load(Path.Combine(Real, made));
            Assert.Equal(File.ReadAllBytes(m.Path), t.Data);
            Assert.Equal(t.Messages.Select(x => (x.Mid, x.Body.ToHex())), m.Messages.Select(x => (x.Mid, x.Body.ToHex()))); n++;
        }
        Assert.Equal(3, n);
        Assert.Equal(["Joins any network by itself, after a random wait of up to 21 minutes"], SettingsFile.Load(Path.Combine(Real, @"SP5046DSP5042\Node_MIP 20min join for NO Num.ecft")).Contents);
        Assert.Contains("Keeps the radio on one channel, without frequency hopping", SettingsFile.Load(Path.Combine(Real, "PDT_FCC_20251107 SC.pdtt")).Contents);
        var c = SettingsFile.Load(Path.Combine(Real, @"SP5046DSP5042\Coordinator_MIP-1.ecft"));
        Assert.Equal("01:02:03:04:05:06:07:08", c.MacAddress); Assert.Contains("Starts network 0x4401 as coordinator", c.Contents); Assert.Contains("Sets the network key", c.Contents);
    }

    [Fact]
    public async Task Settings_are_backed_up_written_and_read_back()
    {
        var f = Package(); var mip = Text("fw", "Node.ecft", Mac9, new(Mid.Init, 0, []), Join); var pdt = Text("fw", "P.pdtt", Mac9);
        var old = _sim.Settings[2];
        var plan = await Plan(f, false, pdt, mip);
        Assert.Equal(2, plan.Write.Count()); Assert.Equal(old, plan.Settings[1].Old);
        await Update(f, false, pdt, mip);
        Assert.Equal("done", _s.Update!.Phase); Assert.Equal(SettingsFile.Load(mip).Data, _sim.Settings[2]); Assert.Equal(SettingsFile.Load(pdt).Data, _sim.Settings[6]);
        Assert.Equal(["4", "5", "6", "2", "0", "reset"], _sim.SeenCopy().Where(x => x.Mid is Mid.FlashStart or Mid.SystemReset).Select(x => x.Mid == Mid.SystemReset ? "reset" : x.Body[0].ToString()));
        NothingLocked();
        // The copy can be chosen like any other folder, and puts the old settings back.
        var copy = Directory.GetDirectories(Path.Combine(_dir, "data", "backups")).Single();
        await Update(copy, false, null, Path.Combine(copy, "MIP.ecf"));
        Assert.Equal("done", _s.Update!.Phase); Assert.Equal(old, _sim.Settings[2]);
    }

    [Fact]
    public async Task Settings_alone_do_not_touch_the_firmware()
    {
        var mip = Text("fw", "Node.ecft", Join);
        await Update(Package(), false, null, mip, firmware: false);
        Assert.Equal("done", _s.Update!.Phase); Assert.False(Switched); Assert.Equal([2], _sim.Flashed.Keys); Assert.Equal("5.0.46", _s.MacVersion);
        Assert.True((await Plan(Path.Combine(_dir, "fw"), false, null, mip, false)).Nothing);
    }

    [Theory]
    [InlineData("refused")] [InlineData("cable")] [InlineData("corrupt")]
    public async Task Failed_settings_say_what_is_broken_and_where_the_copy_is(string fault)
    {
        var f = Package(); var mip = Text("fw", "Node.ecft", Join); var images = 9 + 6;
        if (fault == "refused") _sim.RefuseAt = images + 2; else if (fault == "cable") _sim.PullCableAt = images + 2; else _sim.CorruptSettings = true;
        await Update(f, false, null, mip);
        Assert.Equal("failed", _s.Update!.Phase); Assert.False(Switched);
        Assert.Contains("MIP settings are incomplete", _s.Update.Text); Assert.Contains("backups", _s.Update.Text);
        Assert.DoesNotContain(_sim.SeenCopy(), x => x.Mid == Mid.SystemReset);
    }

    [Fact]
    public async Task Dangerous_or_damaged_settings_files_are_refused()
    {
        var f = Package();
        async Task Says(string part, string name, params MipFrame[] frames) { var p = Text("fw", name, frames); Assert.Contains(part, (await Assert.ThrowsAsync<ModemException>(() => Plan(f, false, p.EndsWith("pdtt") ? p : null, p.EndsWith("pdtt") ? null : p))).Message); }
        await Says("writes flash", "a.ecft", new MipFrame(0x74, 0, [0x60])); await Says("writes flash", "a.pdtt", new MipFrame(0x77, 0, [1]));
        await Says("never stop restarting", "b.ecft", new MipFrame(Mid.SystemReset, 0, []));
        await Says("silences every reply", "c.ecft", new MipFrame(0x19, 1, []));
        await Says("no settings", "d.ecft");
        foreach (var (line, part) in new[] { ("set x = 16 02 16 00 00 00 17", "line 1"), ("set x = 16 02 23 01 08 00 2a 21 00 00 00 02 00 96 00 b4", "checksum"), ("set x", "line 1") })
        {
            var p = Path.Combine(f, "e.ecft"); File.WriteAllText(p, line);
            Assert.Contains(part, Assert.Throws<ModemException>(() => SettingsFile.Load(p)).Message);
        }
        var outside = Text("elsewhere", "Node.ecft", Join);
        await Assert.ThrowsAsync<ModemException>(() => Plan(f, false, null, outside));
        Assert.DoesNotContain(_sim.SeenCopy(), x => Mid.WritesFlash(x.Mid));
    }

    [Fact]
    public async Task Shared_mac_addresses_and_missing_copies_are_pointed_out()
    {
        _sim.SettingsUnreadable = true;
        var plan = await Plan(Package(), false, null, Text("fw", "Node.ecft", new MipFrame(Mid.SetPib, 1, [.. Mac9.Body[..8], 8, .. Mac9.Body[9..]])));
        Assert.Contains(plan.Warnings, w => w.Contains("01:02:03:04:05:06:07:08 in place of 01:02:03:04:05:06:07:09"));
        Assert.Contains(plan.Warnings, w => w.Contains("no copy"));
    }
}
