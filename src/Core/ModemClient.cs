namespace Kd8608.Core;

public sealed record LogEntry(long N, DateTime Time, bool Out, MipFrame Frame, bool Routine);

/// <summary>Sends messages over one open link and pairs replies with requests.</summary>
public sealed class ModemClient : IAsyncDisposable
{
    sealed class Waiter(Func<MipFrame, bool> match, bool routine)
    {
        public readonly Func<MipFrame, bool> Match = match;
        public readonly bool Routine = routine;
        public readonly TaskCompletionSource<MipFrame> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Stream _stream;
    readonly TimeSpan _timeout;
    readonly List<Waiter> _waiters = new();
    readonly SemaphoreSlim _turn = new(1, 1), _write = new(1, 1);
    readonly CancellationTokenSource _stop = new();
    Task _reader = Task.CompletedTask;
    static long _n;
    byte _handle;

    public event Action<LogEntry>? Logged;
    public event Action<MipFrame>? Received;
    /// <summary>Raised once when the link ends by itself, not when this object is disposed.</summary>
    public event Action<Exception?>? Closed;

    public ModemClient(Stream stream, TimeSpan timeout) { _stream = stream; _timeout = timeout; }

    public void Start() => _reader = Task.Run(ReadLoop);

    async Task ReadLoop()
    {
        var parser = new MipParser();
        var buf = new byte[4096];
        Exception? why = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var n = await _stream.ReadAsync(buf, _stop.Token);
                if (n == 0) break;
                foreach (var f in parser.Feed(buf.AsSpan(0, n))) Dispatch(f);
            }
        }
        catch (Exception e) { why = e; }
        var self = _stop.IsCancellationRequested;
        Waiter[] left;
        lock (_waiters) { left = _waiters.ToArray(); _waiters.Clear(); _dead = true; }
        foreach (var w in left) w.Done.TrySetException(new ModemException("The connection was lost."));
        if (!self) Closed?.Invoke(why);
    }
    bool _dead;

    void Dispatch(MipFrame f)
    {
        Waiter? hit;
        lock (_waiters)
        {
            hit = _waiters.FirstOrDefault(w => w.Match(f));
            if (hit != null) _waiters.Remove(hit);
        }
        Logged?.Invoke(new(Interlocked.Increment(ref _n), DateTime.Now, false, f,
            // A modem that looks for a network repeats its status by itself, over and over. Nobody asked, so it counts as routine.
            hit?.Routine ?? f.Mid == Mid.ModemStatus));
        // The rest of the app sees every message before the caller that waited for it goes on.
        Received?.Invoke(f);
        hit?.Done.TrySetResult(f);
    }

    public byte NextHandle() { unchecked { return ++_handle; } }

    public async Task SendAsync(MipFrame f, bool routine = false, CancellationToken ct = default)
    {
        if (Mid.WritesFlash(f.Mid)) throw new ModemException("Blocked. This message writes to flash.");
        await WriteAsync(f, routine, ct);
    }

    /// <summary>The only way to write flash, for <see cref="FirmwareWriter"/>. Refuses anything that could lock, unlock or erase.</summary>
    internal async Task<MipFrame> WriteFlashAsync(MipFrame f, TimeSpan timeout)
    {
        if (!Mid.IsPlainUpdate(f)) throw new ModemException("Blocked. This is not a plain firmware update message.");
        // The modem answers start and end with handle 0, and repeats the handle for the sections between them.
        var w = new Waiter(r => r.Mid == f.Mid && (r.Handle == f.Handle || r.Handle == 0), true);
        lock (_waiters) { if (_dead) throw new ModemException("The connection was lost."); _waiters.Add(w); }
        try { await WriteAsync(f, true, CancellationToken.None); return await w.Done.Task.WaitAsync(timeout); }
        finally { lock (_waiters) _waiters.Remove(w); }
    }

    async Task WriteAsync(MipFrame f, bool routine, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            Logged?.Invoke(new(Interlocked.Increment(ref _n), DateTime.Now, true, f, routine));
            // Not cancellable: half a message would confuse the modem's parser.
            await _stream.WriteAsync(f.ToBytes(), CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            throw new ModemException("The connection was lost.");
        }
        finally { _write.Release(); }
    }

    /// <summary>Asks one question at a time. Repeat only questions that change nothing.</summary>
    public async Task<MipFrame> AskAsync(MipFrame request, byte reply, bool matchHandle = false, int attempts = 1, bool routine = false, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        await _turn.WaitAsync(ct);
        try
        {
            for (var i = 1; ; i++)
            {
                try { return await ExchangeAsync(request, f => f.Mid == reply && (!matchHandle || f.Handle == request.Handle), timeout ?? _timeout, routine, ct); }
                catch (TimeoutException) when (i < attempts) { }
                catch (TimeoutException) { throw new ModemException($"The modem did not answer {Names.Of(request.Mid)}."); }
            }
        }
        finally { _turn.Release(); }
    }

    /// <summary>Sends and waits without holding up other questions. For answers that come from the power line and take seconds.</summary>
    public async Task<MipFrame> ExchangeAsync(MipFrame request, Func<MipFrame, bool> match, TimeSpan timeout, bool routine = false, CancellationToken ct = default)
    {
        var w = new Waiter(match, routine);
        lock (_waiters)
        {
            if (_dead) throw new ModemException("The connection was lost.");
            _waiters.Add(w);
        }
        try
        {
            await SendAsync(request, routine, ct);
            return await w.Done.Task.WaitAsync(timeout, ct);
        }
        finally { lock (_waiters) _waiters.Remove(w); }
    }

    /// <summary>Waits for something the modem says by itself.</summary>
    public async Task<MipFrame?> WaitForAsync(Func<MipFrame, bool> match, TimeSpan timeout, CancellationToken ct)
    {
        var w = new Waiter(match, false);
        lock (_waiters) { if (_dead) return null; _waiters.Add(w); }
        try { return await w.Done.Task.WaitAsync(timeout, ct); }
        catch (TimeoutException) { return null; }
        finally { lock (_waiters) _waiters.Remove(w); }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _stream.DisposeAsync();
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
    }
}
