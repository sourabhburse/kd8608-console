using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Kd8608.App;
using Kd8608.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;

// kd8608-console [--port N] [--no-window]
// The screens are web pages that this program serves to itself. It listens on 127.0.0.1 only, and every start has a new secret key.
var port = 0;
var window = true;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var p)) port = p;
    else if (args[i] == "--no-window") window = false;
    else { Console.WriteLine("Usage: kd8608-console [--port N] [--no-window]"); return 1; }
}

var data = Environment.GetEnvironmentVariable("KD8608_DATA")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "kd8608-console");
var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port, l => l.Protocols = HttpProtocols.Http1));
await using var app = builder.Build();
await using var session = new Session(data);
var bridge = new Bridge(session, data);

app.Use(async (ctx, next) =>
{
    // A web page elsewhere must not be able to reach this server under another name.
    if (ctx.Request.Host.Host is not ("127.0.0.1" or "localhost")) { ctx.Response.StatusCode = 403; return; }
    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self' ws://127.0.0.1:* ws://localhost:*; frame-ancestors 'none'";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseWebSockets();
var files = new ManifestEmbeddedFileProvider(typeof(Program).Assembly, "wwwroot");
// The page already knows light or dark when it arrives, so the window does not flash the other one first.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.Value is not ("/" or "/index.html")) { await next(); return; }
    using var reader = new StreamReader(files.GetFileInfo("index.html").CreateReadStream());
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.WriteAsync((await reader.ReadToEndAsync()).Replace("{theme}", bridge.Theme));
});
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
app.Map("/ws", async ctx =>
{
    var origin = ctx.Request.Headers.Origin.ToString();
    var given = ctx.Request.Query["key"].ToString();
    var ok = CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(given), System.Text.Encoding.ASCII.GetBytes(key));
    if (!ctx.WebSockets.IsWebSocketRequest || !ok || origin != $"http://{ctx.Request.Host}") { ctx.Response.StatusCode = 403; return; }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await bridge.Serve(ws, app.Lifetime.ApplicationStopping);
});

try { await app.StartAsync(); }
catch (IOException e) { Console.Error.WriteLine($"Could not start: {e.Message}"); return 1; }

var url = $"{app.Urls.First()}/#{key}";
Console.WriteLine($"KD8608 console: {url}");
if (window)
{
    if (!AppWindow.Open(url)) Console.WriteLine("No browser was found. Open the address above by hand.");
    // Closing the last window ends the program. A reload reconnects well within the wait.
    _ = bridge.WaitUntilUnused(TimeSpan.FromSeconds(5)).ContinueWith(_ => app.Lifetime.StopApplication());
}
else Console.WriteLine("Press Ctrl+C to stop.");
await app.WaitForShutdownAsync();
return 0;

static class AppWindow
{
    public static bool Open(string url)
    {
        string[] browsers = OperatingSystem.IsWindows()
            ? [.. from root in new[] { "ProgramFiles(x86)", "ProgramFiles", "LocalAppData" }.Select(Environment.GetEnvironmentVariable)
                  from exe in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" }
                  where !string.IsNullOrEmpty(root) select Path.Combine(root!, exe)]
            : [.. from name in new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable", "brave-browser" }
                  from dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries) select Path.Combine(dir, name)];
        foreach (var b in browsers.Where(File.Exists))
            if (Start(b, $"--app={url}", "--window-size=1440,940")) return true;
        return OperatingSystem.IsWindows() ? Start(url) : Start("xdg-open", url);
    }

    static bool Start(string file, params string[] args)
    {
        try
        {
            var i = new ProcessStartInfo(file) { UseShellExecute = args.Length == 0 };
            foreach (var a in args) i.ArgumentList.Add(a);
            if (!i.UseShellExecute) { i.RedirectStandardError = i.RedirectStandardOutput = true; }
            return Process.Start(i) != null || args.Length == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException) { return false; }
    }
}
