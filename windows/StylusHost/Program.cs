using System.Net.NetworkInformation;
using System.Net.Sockets;
using StylusHost;

int port = 4545;
int monitorIndex = 0;
bool demo = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length: port = int.Parse(args[++i]); break;
        case "--monitor" when i + 1 < args.Length: monitorIndex = int.Parse(args[++i]); break;
        case "--demo": demo = true; break;
        case "-h":
        case "--help":
            Console.WriteLine("""
                StylusHost - turns an iPad running StylusPad into a Windows Ink pen tablet.

                  --port N       UDP port to listen on (default 4545)
                  --monitor N    monitor to map the pad to (default 0 = primary; see list below)
                  --demo         draw a test stroke with a pressure ramp, then exit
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
Console.WriteLine("Press Ctrl+C to quit.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await new UdpReceiver(pen, monitor, port).RunAsync(cts.Token);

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
