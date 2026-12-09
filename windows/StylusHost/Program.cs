using System.Net.NetworkInformation;
using System.Net.Sockets;
using StylusHost;

int port = 4545;
int monitorIndex = 0;
bool demo = false;
bool smooth = true;
double maxBufferMs = 15;
bool dryRun = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
        case "--monitor" when i + 1 < args.Length: monitorIndex = int.Parse(args[++i]); break;
        case "--demo": demo = true; break;
        case "--no-smooth": smooth = false; break;
        case "--dry-run": dryRun = true; break;
        case "--max-buffer" when i + 1 < args.Length: maxBufferMs = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "-h":
        case "--help":
            Console.WriteLine("""
                StylusHost - turns an iPad running StylusPad into a Windows Ink pen tablet.

                  --port N       UDP port to listen on (default 4545)
                  --monitor N    monitor to map the pad to (default 0 = primary; see list below)
                  --demo         draw a test stroke with a pressure ramp, then exit
                  --no-smooth    inject samples the moment they arrive instead of replaying them
                                 evenly at 240 Hz (lowest latency, but choppier)
                  --max-buffer M most delay smoothing may add, in ms (default 15)
                """);
            return;
    }
}

var monitors = MonitorMapper.List();
Console.WriteLine("Monitors:");
for (int i = 0; i < monitors.Count; i++)
{
    var m = monitors[i];
    Console.WriteLine($"  [{i}] {m.Width}x{m.Height} at ({m.Left},{m.Top}){(m.Primary ? " primary" : "")}{(i == monitorIndex ? "  <- using" : "")}");
}
if (monitorIndex < 0 || monitorIndex >= monitors.Count)
{
    Console.Error.WriteLine($"No monitor {monitorIndex}.");
    return;
}
var monitor = monitors[monitorIndex];

using var pen = new PenInjector();

if (demo)
{
    Console.WriteLine("Demo: focus a drawing app (Paint, Krita, OneNote). Drawing in 3 seconds...");
    Thread.Sleep(3000);
    Demo.Run(pen, monitor);
    Console.WriteLine("Done. The stroke should go from thin to thick.");
    return;
}

Console.WriteLine();
Console.WriteLine($"Listening on UDP port {port}. Enter one of these addresses in the iPad app:");
foreach (var ip in LocalAddresses())
    Console.WriteLine($"  {ip}");
Console.WriteLine(smooth
    ? $"Smoothing on: samples replayed at their capture spacing, adding at most {maxBufferMs} ms."
    : "Smoothing off: samples injected as they arrive.");
Console.WriteLine("Press Ctrl+C to quit.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
using var pacer = new PenPacer(pen, monitor, smooth, maxBufferMs) { DryRun = dryRun };

// Live stats while drawing: pen sample rate, packets per second, Wi-Fi jitter and the delay smoothing adds.
const int statsSeconds = 2;
using var statsTimer = new Timer(_ =>
{
    var (samples, datagrams, jitter, buffer) = pacer.TakeStats();
    if (samples == 0) return;
    Console.Write($"\r  pen {samples / statsSeconds,4} Hz | {datagrams / statsSeconds,4} packets/s | jitter p95 {jitter,5:0.0} ms | buffer {buffer,5:0.0} ms {(dryRun ? pacer.TakeGapStats() : "")}   ");
}, null, statsSeconds * 1000, statsSeconds * 1000);

await new UdpReceiver(pacer, monitor, port).RunAsync(cts.Token);

static IEnumerable<string> LocalAddresses() =>
    NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => $"{a.Address}  ({n.Name})"));

static class Demo
{
    /// <summary>A wavy horizontal stroke across the middle of the monitor, pressure rising 0 -> max.</summary>
    public static void Run(PenInjector pen, MonitorRect m)
    {
        const int steps = 300;
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float nx = 0.25f + 0.5f * t;
            float ny = 0.5f + 0.05f * MathF.Sin(t * MathF.PI * 4);
            var (x, y) = MonitorMapper.Map(m, nx, ny);
            if (i == 0) { pen.Hover(x, y, 0, 0, false); Thread.Sleep(50); }
            pen.Contact(x, y, (uint)(50 + t * 974), (int)(t * 40), 0, false, false);
            Thread.Sleep(4);
        }
        pen.Lift(false);
        Thread.Sleep(20);
        pen.Leave(false);
    }
}
