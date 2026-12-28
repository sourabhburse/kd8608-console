using System.Buffers.Binary;

namespace Kd8608.Core;

/// <summary>One MAC or PHY image (.eif). The first 16 bytes are its header: version, size word, section count and their XOR.</summary>
public sealed record FirmwareImage(int Type, string Path, byte[] Data)
{
    public string File => System.IO.Path.GetFileName(Path);
    public const int Mac = 5, Phy = 4;
    public string Name => NameOf(Type);
    public static string NameOf(int type) => type == Mac ? "MAC" : "PHY";
    public ReadOnlySpan<byte> Header => Data.AsSpan(0, 16);
    public uint VersionWord => BinaryPrimitives.ReadUInt32LittleEndian(Data);
    public string Version => VersionText(Data);

    /// <summary>"5.0.46", or "5.0.46-1" when the fourth byte, the variant, is not 0.</summary>
    public static string VersionText(ReadOnlySpan<byte> v) => Names.Version(v) + (v[3] == 0 ? "" : $"-{v[3]:x}");
}

/// <summary>Two versions a supplier's activation record (.eaf) names together, as the first words of the two images.</summary>
public sealed record FirmwarePair(uint Phy, uint Mac);

/// <summary>Every firmware and settings file in a folder and the folders inside it. Looking here sends nothing to the modem.</summary>
public sealed class FirmwareFolder
{
    const int MaxImage = 256 * 1024 - 20, Deep = 3, MaxFolders = 5000;

    public string Folder { get; }
    /// <summary>Whole, undamaged images, newest version first. The same file in two folders is listed once.</summary>
    public List<FirmwareImage> Images { get; } = [];
    public List<FirmwarePair> Pairs { get; } = [];
    public List<string> Settings { get; private set; } = [];
    /// <summary>Files that are not offered, each with the reason.</summary>
    public List<string> LeftOut { get; } = [];
    /// <summary>The only complete pair here, or the one at the top. Null when there are several to choose from.</summary>
    public (FirmwareImage Mac, FirmwareImage Phy)? Suggested { get; private set; }

    FirmwareFolder(string folder) => Folder = folder;

    public static FirmwareFolder Scan(string path)
    {
        var f = new FirmwareFolder(Existing(path));
        RefuseSpi(f.Folder);
        var folders = f.Walk();
        foreach (var d in folders) f.Look(d);
        f.Images.Sort((a, b) => b.Type != a.Type ? b.Type - a.Type : Order(b.VersionWord).CompareTo(Order(a.VersionWord)));
        f.Settings = SettingsFile.Find([.. folders]).DistinctBy(p => (Path.GetFileName(p).ToLowerInvariant(), Hash(p))).ToList();
        if (f.Images.Count == 0 && f.Settings.Count == 0)
            throw new ModemException(f.LeftOut.Count == 0 ? "There are no firmware or settings files in this folder." : "Nothing in this folder can be used. " + string.Join(" ", f.LeftOut.Take(3)));
        var top = Files(f.Folder, ".eaf").Select(Record).OfType<FirmwarePair>().ToArray();
        var whole = f.Pairs.Where(p => f.Find(p) != null).ToArray();
        var best = whole.Length == 1 ? whole[0] : top.Length == 1 && whole.Contains(top[0]) ? top[0] : null;
        if (best != null) f.Suggested = f.Find(best);
        return f;
    }

    (FirmwareImage, FirmwareImage)? Find(FirmwarePair p) => One(FirmwareImage.Mac, p.Mac) is { } m && One(FirmwareImage.Phy, p.Phy) is { } h ? (m, h) : null;
    /// <summary>The image with this version, if there is exactly one build of it.</summary>
    public FirmwareImage? One(int type, uint version) => Images.Where(i => i.Type == type && i.VersionWord == version).Take(2).ToArray() is [var one] ? one : null;

    /// <summary>Major, minor and patch come first, the variant last.</summary>
    static uint Order(uint v) => (v & 0xFF) << 8 | (v >> 8 & 0xFF) << 16 | (v >> 16 & 0xFF) << 24 | v >> 24;
    static string Hash(string file) { try { return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return file; } }

    List<string> Walk()
    {
        var all = new List<string> { Folder }; var at = 0; var end = 1;
        for (var d = 0; d < Deep; d++, end = all.Count)
            for (; at < end; at++)
                foreach (var f in Folders(all[at]))
                {
                    if (all.Count >= MaxFolders) { LeftOut.Add("This folder is very large, so not all of it was searched."); return all; }
                    if (IsSpi(Path.GetFileName(f))) { if (Has(f)) LeftOut.Add($"{Path.GetFileName(f)}: for modems wired over SPI."); }
                    else all.Add(f);
                }
        return all;
    }

    void Look(string folder)
    {
        FirmwarePair[] records = [];
        try
        {
            foreach (var r in Files(folder, ".eaf"))
                if (Record(r) is { } p) { records = [.. records, p]; if (!Pairs.Contains(p)) Pairs.Add(p); }
                else LeftOut.Add($"{Path.GetFileName(r)}: damaged or not an activation record.");
            foreach (var file in Files(folder, ".eif"))
            {
                var name = Path.GetFileName(file);
                try
                {
                    var d = Read(file); Check(name, d);
                    var v = BinaryPrimitives.ReadUInt32LittleEndian(d);
                    int type = name.StartsWith("envdsp", StringComparison.OrdinalIgnoreCase) ? FirmwareImage.Phy : name.StartsWith("envsp", StringComparison.OrdinalIgnoreCase) ? FirmwareImage.Mac
                        : records.Any(r => r.Mac == v) != records.Any(r => r.Phy == v) ? records.Any(r => r.Mac == v) ? FirmwareImage.Mac : FirmwareImage.Phy : 0;
                    if (type == 0) LeftOut.Add($"{name}: nothing says whether it is MAC or PHY.");
                    else if (!Images.Any(i => i.Type == type && i.Data.AsSpan().SequenceEqual(d))) Images.Add(new(type, file, d));
                }
                catch (ModemException e) { LeftOut.Add(e.Message); }
            }
        }
        catch (ModemException) when (folder != Folder) { LeftOut.Add($"{Path.GetFileName(folder)}: cannot be read."); }
    }

    /// <summary>Reads a file from the list again, so a change on the disk since the scan is noticed.</summary>
    public FirmwareImage? Load(int type, string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!Images.Any(i => i.Type == type && i.Path == path)) throw new ModemException($"Choose a {FirmwareImage.NameOf(type)} file from the list.");
        var d = Read(path); Check(Path.GetFileName(path), d);
        return new(type, path, d);
    }

    static void Check(string name, byte[] d)
    {
        if (d.Length < 1024 || d.Length % 4 != 0 || Xor(d.AsSpan(0, 16)) != 0 || Xor(d) != 0) throw new ModemException($"{name} is damaged: its checksum is wrong.");
    }

    static FirmwarePair? Record(string file)
    {
        byte[] a;
        try { a = Read(file); } catch (ModemException) { return null; }
        uint W(int i) => BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(i * 4));
        return a.Length == 24 && Xor(a) == 0 && W(0) == 2 && W(1) == FirmwareImage.Phy && W(3) == FirmwareImage.Mac ? new(W(2), W(4)) : null;
    }

    /// <summary>The record that makes the modem run these two versions together. Byte for byte what the supplier's own files hold.</summary>
    public static byte[] Activation(FirmwarePair p)
    {
        var a = new byte[24]; uint[] w = [2, FirmwareImage.Phy, p.Phy, FirmwareImage.Mac, p.Mac];
        for (var i = 0; i < w.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(i * 4), w[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(20), Xor(a));
        return a;
    }

    static bool IsSpi(string name) => name.Split(' ', '_', '-', '.').Contains("SPI", StringComparer.OrdinalIgnoreCase);

    public static void RefuseSpi(string folder)
    {
        if (folder.Split('/', '\\').Any(IsSpi))
            throw new ModemException("This folder is for modems wired over SPI. After this firmware, the modem would no longer answer on its serial port.");
    }

    public static string Existing(string path)
    {
        path = path.Trim().Trim('"');
        if (path == "") throw new ModemException("Choose the folder with the firmware files.");
        if (!Directory.Exists(path)) throw new ModemException("That folder does not exist.");
        return Path.GetFullPath(path);
    }

    /// <summary>True when firmware or settings files lie directly in this folder.</summary>
    public static bool Has(string folder)
    {
        try { return Directory.EnumerateFiles(folder).Any(f => Path.GetExtension(f).Equals(".eif", StringComparison.OrdinalIgnoreCase) || SettingsFile.TypeOf(f) > 0); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Folders in this one, without hidden ones and links, which could lead round in a circle.</summary>
    public static string[] Folders(string path)
    {
        try { return new DirectoryInfo(path).GetDirectories().Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0 && !d.Name.StartsWith('.')).Select(d => d.FullName).Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static string[] Files(string folder, string extension)
    {
        try { return Directory.GetFiles(folder).Where(f => Path.GetExtension(f).Equals(extension, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ModemException("That folder cannot be read. " + e.Message); }
    }

    static byte[] Read(string file)
    {
        try
        {
            if (new FileInfo(file).Length > MaxImage) throw new ModemException($"{Path.GetFileName(file)} is too large for the modem.");
            return File.ReadAllBytes(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ModemException($"{Path.GetFileName(file)} cannot be read. {e.Message}"); }
    }

    /// <summary>All 32-bit words XORed together. Image files and activation records are built so that this is 0.</summary>
    public static uint Xor(ReadOnlySpan<byte> d)
    {
        uint x = 0;
        for (var i = 0; i + 4 <= d.Length; i += 4) x ^= BinaryPrimitives.ReadUInt32LittleEndian(d[i..]);
        return x;
    }
}

/// <summary>One settings file to write. Old is what the modem holds now; null when it holds none or does not let it be read.</summary>
public sealed record SettingsChange(SettingsFile File, byte[]? Old, bool Same);

/// <summary>What is chosen for an update. Each is the path of a file from the folder's list; empty leaves that part of the modem alone.</summary>
public sealed record UpdateChoice(string Folder, string? Mac = null, string? Phy = null, string? Pdt = null, string? Mip = null, bool Again = false);

/// <summary>What an update would do. Target is the pair of versions the modem will run; null when its firmware stays. Known is true when a supplier's record names that pair.</summary>
public sealed record UpdatePlan(FirmwareImage? Mac, FirmwareImage? Phy, IReadOnlyList<FirmwareImage> Send, FirmwarePair? Target, bool Known, IReadOnlyList<SettingsChange> Settings, string? Blocked, IReadOnlyList<string> Warnings)
{
    public IEnumerable<SettingsChange> Write => Settings.Where(s => !s.Same);
    public bool Nothing => Send.Count == 0 && !Write.Any();
    /// <summary>The work in order, in the words shown on the screen.</summary>
    public IReadOnlyList<string> Steps => [.. Send.Select(i => $"Send {i.Name} {i.Version}"), .. Write.Select(w => w.Old == null ? $"Write the {w.File.Name}" : $"Save the old {w.File.Name}, write the new one"), .. Send.Count > 0 ? ["Switch to the new firmware"] : Array.Empty<string>(), "Restart the modem"];
}

/// <summary>Where an update stands. Phase: send, settings, activate, restart, done, failed, stopped.</summary>
public sealed record UpdateState(string Phase, string Text, int Sent, int Total, IReadOnlyList<string> Steps, int Step)
{
    public bool Running => Phase is "send" or "settings" or "activate" or "restart";
}

/// <summary>Writes images to the spare copies, then switches with the activation record. Never sends a control bit, so it can neither lock nor unlock flash.</summary>
public static class FirmwareWriter
{
    const int Section = 1024;
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    public static int Messages(FirmwareImage i) => Math.Max(2, (i.Data.Length + Section - 1) / Section);

    public static MipFrame Start(int type, byte[] file, DateTime now)
    {
        static byte Bcd(int v) => (byte)(v / 10 << 4 | v % 10);
        return new(Mid.FlashStart, 0, [(byte)type, 0, Bcd(now.Year % 100), Bcd(now.Year / 100), Bcd(now.Month), Bcd(now.Day), Bcd(now.Second), Bcd(now.Minute), Bcd(now.Hour), 0,
            .. Bytes.U32(file.Length), 0, 0, 0, 0, .. file.AsSpan(0, Math.Min(Section, file.Length))]);
    }

    public static async Task SendImageAsync(ModemClient c, FirmwareImage image, Action sent, CancellationToken stop)
    {
        var d = image.Data;
        await Step(c, Start(image.Type, d, DateTime.Now), 1);
        sent();
        int at = Section, n = 1;
        for (; d.Length - at > Section; at += Section, n++)
        {
            stop.ThrowIfCancellationRequested();
            // Repeating a section is safe: the modem answers "duplicate section" when it already has it.
            await Step(c, new(Mid.FlashMiddle, (byte)n, [(byte)image.Type, (byte)n, .. d.AsSpan(at, Section)]), 2);
            sent();
        }
        stop.ThrowIfCancellationRequested();
        await Step(c, new(Mid.FlashEnd, (byte)n, [(byte)image.Type, 0, .. d.AsSpan(Math.Min(at, d.Length))]), 1);
        sent();
    }

    /// <summary>These partitions have one copy, so the old content is gone once this starts. Written in the two steps known to work on real boards.</summary>
    public static async Task SendSettingsAsync(ModemClient c, int type, byte[] data)
    {
        var first = Math.Min(Section, data.Length - 4);
        var start = Start(type, data, DateTime.Now);
        await Step(c, start with { Body = start.Body[..(18 + first)] }, 1);
        await Step(c, new(Mid.FlashEnd, 1, [(byte)type, 0, .. data.AsSpan(first)]), 1);
    }

    /// <summary>The modem switches only if both versions in the record are in its flash.</summary>
    public static Task ActivateAsync(ModemClient c, FirmwarePair p) => Step(c, Start(0, FirmwareFolder.Activation(p), DateTime.Now), 1);

    static async Task Step(ModemClient c, MipFrame f, int attempts)
    {
        for (var i = 1; ; i++)
        {
            MipFrame r;
            try { r = await c.WriteFlashAsync(f, Wait); }
            catch (TimeoutException) when (i < attempts) { continue; }
            catch (TimeoutException) { throw new ModemException("The modem stopped confirming the transfer."); }
            var status = r.Body.Length > 0 ? r.Body[0] : 0xFF;
            if (status == 0 || status == 0x22 && i > 1) return;
            throw new ModemException(StatusText(status));
        }
    }

    public static string StatusText(int s) => s switch
    {
        >= 1 and <= 5 => "The modem could not write its flash.",
        0x10 => "The modem rejected the image: its header is damaged.",
        0x11 => "The modem rejected the position of the file.",
        0x14 => "The modem does not have both images, so it did not switch.",
        0x15 => "The modem could not store the activation record.",
        0x16 => "The image is too large for the modem.",
        0x20 => "The modem does not accept this kind of file.",
        0x21 => "The modem missed a part of the file.",
        0x30 => "The image arrived damaged.",
        0x32 => "The flash is write protected.",
        _ => $"The modem refused with status 0x{s:x2}.",
    };
}
