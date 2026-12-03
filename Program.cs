using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Reflection;
using Microsoft.Extensions.FileProviders;
using PhoneRemote;
using PhoneRemote.Input;
using PhoneRemote.Media;

// A one-shot maintenance flag, handled before any server setup: adding the
// firewall rule needs elevation, so it cannot happen during a normal run.
// The QR code uses block drawing characters, which the Windows console
// mangles unless the output encoding says UTF-8.
try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
}
catch
{
    // Some redirected or embedded consoles refuse. The QR degrades, nothing else.
}

// Diagnostic: prints the QR module grid so the encoding can be checked
// without scanning a screenshot.
if (args is ["--qr-matrix", var qrUrl])
{
    ConsoleQr.WriteMatrix(qrUrl, Console.Out);
    return;
}

if (args.Contains("--setup-firewall"))
{
    var requestedPort = new ConfigurationBuilder()
        .AddJsonFile("appsettings.json", optional: true)
        .Build()
        .GetValue("PhoneRemote:Port", 5005);

    Console.WriteLine(FirewallCheck.TryAddRule(requestedPort)
        ? $"  Firewall rule added for port {requestedPort}."
        : "  Could not add the rule. Accept the prompt, or run as administrator.");
    return;
}

var builder = WebApplication.CreateBuilder(args);

var port = builder.Configuration.GetValue("PhoneRemote:Port", 5005);
// A PIN stops anything else on the Wi-Fi from driving the cursor. Pin it in
// appsettings.json (PhoneRemote:Pin) to keep it stable between restarts;
// otherwise a fresh one is minted each run.
var pin = builder.Configuration["PhoneRemote:Pin"]
          ?? RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton<ClientRegistry>();
builder.Services.AddSingleton<MediaMonitor>();

var app = builder.Build();

var clients = app.Services.GetRequiredService<ClientRegistry>();
var media = app.Services.GetRequiredService<MediaMonitor>();

var guard = new AccessGuard(pin);

var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

// Snapshots are pushed as JSON rather than the terse pipe format used upstream.
// These are infrequent and structured, so clarity beats the few bytes saved --
// the opposite tradeoff from the per-frame cursor deltas.
media.Changed += async snapshot =>
    await clients.BroadcastAsync(JsonSerializer.Serialize(snapshot, jsonOptions));

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

// The page is embedded in the assembly so a single-file exe is genuinely a
// single file. On disk wwwroot still wins when it exists, which keeps editing
// the page a save-and-reload during development rather than a rebuild.
var embedded = new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "wwwroot");
var webRoot = app.Environment.WebRootPath;

IFileProvider pageFiles = !string.IsNullOrEmpty(webRoot) && Directory.Exists(webRoot)
    ? new CompositeFileProvider(new PhysicalFileProvider(webRoot), embedded)
    : embedded;

app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = pageFiles });
app.UseStaticFiles(new StaticFileOptions { FileProvider = pageFiles });

// Lets the phone validate a PIN over plain HTTP before opening the socket, so a
// wrong PIN can be reported as such instead of looking like a network failure.
app.MapGet("/auth", (HttpContext context) => Respond(guard.Check(context)));

// Diagnostic: every player SMTC can see, and which one is playing. Useful when
// the panel shows a different app than expected.
app.MapGet("/sessions", (HttpContext context) =>
{
    // One check only: calling the guard twice would count a single failed
    // request as two attempts against the rate limiter.
    var verdict = guard.Check(context);
    return verdict == AccessGuard.Verdict.Allowed
        ? Results.Json(media.DescribeSessions())
        : Respond(verdict);
});

app.Map("/ws", async (HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var verdict = guard.Check(context);
    if (verdict != AccessGuard.Verdict.Allowed)
    {
        if (verdict == AccessGuard.Verdict.ForeignOrigin)
        {
            Console.WriteLine(
                $"  ! rejected cross-origin handshake from {context.Request.Headers.Origin}");
        }

        context.Response.StatusCode = verdict == AccessGuard.Verdict.Throttled
            ? StatusCodes.Status429TooManyRequests
            : StatusCodes.Status403Forbidden;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var registration = clients.Add(socket);

    var peer = context.Connection.RemoteIpAddress;
    Console.WriteLine($"  + connected   {peer}");

    // Push current state immediately so the phone is not blank until the next
    // track change.
    await media.PublishAsync();

    try
    {
        await PumpAsync(socket, media, context.RequestAborted);
    }
    catch (OperationCanceledException)
    {
        // Shutdown or client vanished -- nothing to report.
    }
    catch (WebSocketException)
    {
        // Wi-Fi dropped mid-frame. The phone reconnects on its own.
    }

    Console.WriteLine($"  - disconnected {peer}");
});

try
{
    await media.StartAsync();
}
catch (Exception ex)
{
    // No media session support is survivable: the cursor and keyboard are the
    // point, and the phone just shows an empty now-playing panel.
    Console.WriteLine($"  ! media session unavailable: {ex.Message}");
}

PrintBanner(port, pin);
app.Run();

/// <summary>
/// Reads frames off the socket and executes them until the client goes away.
/// Frames are small enough to fit one buffer, but a fragmented message is
/// reassembled rather than dropped.
/// </summary>
static async Task PumpAsync(WebSocket socket, MediaMonitor media, CancellationToken cancellationToken)
{
    var buffer = new byte[1024];
    var partial = new StringBuilder();

    while (socket.State == WebSocketState.Open)
    {
        var result = await socket.ReceiveAsync(buffer, cancellationToken);

        if (result.MessageType == WebSocketMessageType.Close)
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
            return;
        }

        partial.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        if (!result.EndOfMessage) continue;

        // Releasing every held button on a malformed frame would be safer still,
        // but the dispatcher simply ignores anything it cannot parse.
        CommandDispatcher.Execute(partial.ToString(), media);
        partial.Clear();
    }
}

/// <summary>Maps a guard verdict onto the status code the phone expects.</summary>
static IResult Respond(AccessGuard.Verdict verdict) => verdict switch
{
    AccessGuard.Verdict.Allowed => Results.Ok(),
    AccessGuard.Verdict.Throttled => Results.StatusCode(StatusCodes.Status429TooManyRequests),
    _ => Results.StatusCode(StatusCodes.Status403Forbidden)
};

static void PrintBanner(int port, string pin)
{
    Console.WriteLine();
    Console.WriteLine("  PhoneRemote -- your phone is the trackpad");
    Console.WriteLine("  ------------------------------------------");
    Console.WriteLine($"  PIN: {pin}");
    Console.WriteLine();
    Console.WriteLine("  Open on your phone (same Wi-Fi):");
    Console.WriteLine();

    // Scanning beats typing an IP address on a phone keyboard, so the first
    // address gets a QR code and any others are listed as a fallback.
    var addresses = LocalAddresses().ToList();
    foreach (var address in addresses)
        Console.WriteLine($"    http://{address}:{port}");

    if (addresses.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine("  Or point your camera at this:");
        Console.WriteLine();
        ConsoleQr.Write($"http://{addresses[0]}:{port}", Console.Out);
        Console.WriteLine();
    }

    FirewallCheck.WarnIfMissing(port, Console.Out);

    Console.WriteLine("  Ctrl+C to stop.");
    Console.WriteLine();
}

/// <summary>Every usable IPv4 address this machine answers on, loopback aside.</summary>
static IEnumerable<IPAddress> LocalAddresses() =>
    NetworkInterface.GetAllNetworkInterfaces()
        .Where(nic => nic.OperationalStatus == OperationalStatus.Up
                      && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
        .Select(unicast => unicast.Address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork
                          && !IPAddress.IsLoopback(address));
