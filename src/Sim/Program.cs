using Kd8608.Sim;

var port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 5001;
await using var sim = new SimModem(port) { JoinGap = TimeSpan.FromSeconds(1), SectionTime = TimeSpan.FromMilliseconds(25) };
Console.WriteLine($"Simulated KD8608 on 127.0.0.1:{sim.Port}. Press Ctrl+C to stop.");
var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
await done.Task;
