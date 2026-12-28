using System.IO.Ports;
using System.Net.Sockets;

namespace Kd8608.Core;

public sealed record LinkSettings
{
    public string Kind { get; init; } = "serial";       // serial | tcp
    public string Port { get; init; } = "";
    public int Baud { get; init; } = 115200;
    public string Frame { get; init; } = "8N1";
    public string Flow { get; init; } = "none";         // none | rtscts
    public string Host { get; init; } = "";
    public int TcpPort { get; init; } = 5001;

    public bool IsTcp => Kind == "tcp";
    public string Label => IsTcp ? $"{Host}:{TcpPort}" : Port;
    public string FullLabel => IsTcp ? Label : $"{Port} · {Baud} {Frame}";
}

public sealed record PortInfo(string Name, string Description, bool Usb);

/// <summary>A link failure, worded for the person.</summary>
public sealed class LinkException(string title, string text) : ModemException(title + " " + text)
{
    public string Title { get; } = title;
    public string Text { get; } = text;
}

public static class Links
{
    public static async Task<Stream> OpenAsync(LinkSettings s, CancellationToken ct) =>
        s.IsTcp ? await OpenTcpAsync(s, ct) : OpenSerial(s);

    static Stream OpenSerial(LinkSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.Port)) throw new LinkException("No port chosen.", "Pick the port the modem is plugged into.");
        if (s.Frame.Length != 3 || s.Frame[0] is not ('7' or '8') || s.Frame[2] is not ('1' or '2')) throw new LinkException("Unknown frame format.", "Use a format such as 8N1.");
        var port = new SerialPort(s.Port, s.Baud, s.Frame[1] switch { 'E' => Parity.Even, 'O' => Parity.Odd, _ => Parity.None },
            s.Frame[0] - '0', s.Frame[2] == '2' ? StopBits.Two : StopBits.One)
        {
            Handshake = s.Flow == "rtscts" ? Handshake.RequestToSend : Handshake.None,
            // Opening the port must not reset or re-strap the board.
            DtrEnable = false,
        };
        if (s.Flow != "rtscts") port.RtsEnable = false;
        try
        {
            port.Open();
            port.DiscardInBuffer();
            return new SerialLink(port);
        }
        catch (Exception e)
        {
            port.Dispose();
            throw Explain(s.Port, e);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "access")]
    static extern int CheckAccess(string path, int mode);

    static LinkException Explain(string port, Exception e)
    {
        // On Linux .NET reports a missing, a forbidden and a busy port all as "access denied", so look at the device itself.
        var linux = !OperatingSystem.IsWindows();
        if (linux && !File.Exists(port)) e = new FileNotFoundException();
        if (linux && e is UnauthorizedAccessException && CheckAccess(port, 6) != 0)
            return new($"No permission to open {port}.", "Add your user to the dialout group with: sudo usermod -aG dialout $USER. Then sign out and back in.");
        if (e is UnauthorizedAccessException || e.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
            return new($"{port} is in use.", "Another program has it open, such as the KD8K app. Close it there and try again.");
        if (e is FileNotFoundException or DirectoryNotFoundException || !SerialPort.GetPortNames().Contains(port))
            return new($"{port} is not there.", "Check the USB cable, then pick the port again.");
        return new($"{port} could not be opened.", e.Message);
    }

    static async Task<Stream> OpenTcpAsync(LinkSettings s, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Host)) throw new LinkException("No DCU address.", "Enter the address of the DCU that runs ser2net.");
        if (s.TcpPort is < 1 or > 65535) throw new LinkException("That port number is not valid.", "Use 1 to 65535.");
        var tcp = new TcpClient { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await tcp.ConnectAsync(s.Host.Trim(), s.TcpPort, limit.Token);
            tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            tcp.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            return tcp.GetStream();
        }
        catch (Exception e)
        {
            tcp.Dispose();
            ct.ThrowIfCancellationRequested();
            throw e switch
            {
                OperationCanceledException => new LinkException($"{s.Host} did not answer.", "Check the DCU address and that this PC can reach it."),
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } => new LinkException($"The DCU refused port {s.TcpPort}.", "Check that ser2net is running there and uses this port."),
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => new LinkException($"{s.Host} was not found.", "Check the DCU address."),
                SocketException x => new LinkException($"{s.Host} could not be reached.", x.Message),
                _ => new LinkException($"{s.Host} could not be reached.", e.Message),
            };
        }
    }

    /// <summary>Serial ports on this computer, USB ones first.</summary>
    public static List<PortInfo> Ports()
    {
        var names = SerialPort.GetPortNames().Distinct()
            // Some drivers leave broken entries such as "COM#" in the registry.
            .Where(n => !OperatingSystem.IsWindows() || n.Length > 3 && n.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0).ToList();
        var known = OperatingSystem.IsWindows() ? WindowsNames() : new Dictionary<string, (string, bool)>();
        return names.Select(n =>
            {
                if (OperatingSystem.IsWindows())
                    return known.TryGetValue(n, out var k) ? new PortInfo(n, k.Item1, k.Item2) : new PortInfo(n, "Serial port", false);
                return LinuxPort(n);
            })
            .Where(p => p.Description != "")
            .OrderByDescending(p => p.Usb).ThenBy(p => p.Name.Length).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static PortInfo LinuxPort(string path)
    {
        var tty = Path.GetFileName(path);
        var usb = tty.StartsWith("ttyUSB") || tty.StartsWith("ttyACM");
        var dir = new DirectoryInfo($"/sys/class/tty/{tty}/device");
        // Unused ttyS entries have no driver behind them; listing 32 of them helps nobody.
        if (!dir.Exists && !usb) return new(path, tty.StartsWith("ttyS") ? "" : "Serial port", false);
        try
        {
            for (var d = dir.ResolveLinkTarget(true); d != null; d = Directory.GetParent(d.FullName))
                if (File.Exists(Path.Combine(d.FullName, "product")))
                    return new(path, File.ReadAllText(Path.Combine(d.FullName, "product")).Trim(), true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new(path, usb ? "USB serial" : "Serial port", usb);
    }

    static Dictionary<string, (string, bool)> WindowsNames()
    {
        var found = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return found;
        foreach (var bus in new[] { "USB", "FTDIBUS", "BTHENUM" })
        {
            try
            {
                using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{bus}");
                if (root == null) continue;
                foreach (var device in root.GetSubKeyNames())
                {
                    using var d = root.OpenSubKey(device);
                    foreach (var instance in d?.GetSubKeyNames() ?? [])
                    {
                        using var i = d!.OpenSubKey(instance);
                        using var p = i?.OpenSubKey("Device Parameters");
                        if (p?.GetValue("PortName") is not string name || !name.StartsWith("COM")) continue;
                        var friendly = (i!.GetValue("FriendlyName") as string ?? "").Replace($"({name})", "").Trim();
                        found[name] = bus == "BTHENUM" ? ("Bluetooth serial", false) : (friendly == "" ? "USB serial" : friendly, true);
                    }
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return found;
    }

    /// <summary>Keeps the SerialPort alive as long as its stream and closes both together.</summary>
    sealed class SerialLink(SerialPort port) : Stream
    {
        readonly Stream _s = port.BaseStream;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _s.Flush();
        public override int Read(byte[] b, int o, int c) => _s.Read(b, o, c);
        public override void Write(byte[] b, int o, int c) => _s.Write(b, o, c);
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => _s.ReadAsync(b, o, c, ct);
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => _s.WriteAsync(b, o, c, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => _s.ReadAsync(b, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => _s.WriteAsync(b, ct);
        public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { try { port.Dispose(); } catch (IOException) { } }
            base.Dispose(disposing);
        }
    }
}
