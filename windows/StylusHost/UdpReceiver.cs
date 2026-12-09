using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace StylusHost;

/// <summary>
/// Wire protocol v2 (little-endian). Keep in sync with ios/StylusPad/PenSender.swift.
///
/// iPad -> PC: 8-byte header followed by `count` 20-byte samples (all coalesced samples of one frame).
///   header: 0 u16 magic 0x5053 ("SP")   2 u8 version (2)   3 u8 count   4 u32 seq
///   sample: 0 u8 kind (0 hover, 1 down, 2 move, 3 up, 4 out of range, 5 hello)
///           1 u8 flags (bit0 eraser, bit7 timestamp is the hardware capture time)
///           2 i8 tiltX   3 i8 tiltY   (degrees)
///           4 f32 x   8 f32 y         (0..1 across the pad's active area)
///           12 u16 pressure (0..1024)   14 u16 reserved
///           16 u32 timestamp, microseconds on the iPad's clock (wraps)
///
/// PC -> iPad, 8 bytes, in reply to each datagram containing a hello:
///   0 u16 magic   2 u8 version   3 u8 type 0x80   4 u16 monitor width   6 u16 monitor height
/// </summary>
public sealed class UdpReceiver
{
    public const ushort Magic = 0x5053;
    public const byte Version = 2;
    const int HeaderSize = 8, SampleSize = 20;
    const byte TypeHelloReply = 0x80;

    readonly PenPacer _pacer;
    readonly MonitorRect _monitor;
    readonly int _port;

    uint _lastSeq;
    long _lastPacketTicks;
    IPEndPoint? _client;
    bool _warnedVersion;

    public UdpReceiver(PenPacer pacer, MonitorRect monitor, int port)
    {
        _pacer = pacer;
        _monitor = monitor;
        _port = port;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, _port));
        // Don't let an ICMP "port unreachable" from a sleeping iPad kill the socket.
        const int SIO_UDP_CONNRESET = -1744830452;
        udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);

        var samples = new List<PenSample>(64);
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { continue; }

            samples.Clear();
            if (!Parse(r.Buffer, r.RemoteEndPoint, samples, out bool hello))
                continue;

            if (samples.Count > 0) _pacer.Add(samples);
            if (hello)
            {
                try { await udp.SendAsync(HelloReply(), r.RemoteEndPoint, ct); } catch (SocketException) { }
            }
        }
    }

    bool Parse(byte[] b, IPEndPoint from, List<PenSample> samples, out bool hello)
    {
        hello = false;
        if (b.Length < HeaderSize || BinaryPrimitives.ReadUInt16LittleEndian(b) != Magic)
            return false;
        if (b[2] != Version)
        {
            if (!_warnedVersion)
                Console.WriteLine($"\nThe iPad app speaks protocol v{b[2]}, this host v{Version}: update {(b[2] < Version ? "the iPad app" : "StylusHost")}.");
            _warnedVersion = true;
            return false;
        }

        int count = b[3];
        if (b.Length < HeaderSize + count * SampleSize) return false;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
        long now = Environment.TickCount64;

        if (_client == null || !_client.Equals(from))
        {
            Console.WriteLine($"\niPad connected from {from.Address}");
            _client = from;
            _lastSeq = seq - 1; // new sender: accept whatever sequence it is on
        }

        // Drop duplicates and stale datagrams. A big backwards jump or a long gap means the app restarted.
        bool restarted = now - _lastPacketTicks > 2000 || unchecked(_lastSeq - seq) > 100_000;
        if (!restarted && unchecked((int)(seq - _lastSeq)) <= 0)
            return false;
        _lastSeq = seq;
        _lastPacketTicks = now;

        for (int i = 0; i < count; i++)
        {
            var s = b.AsSpan(HeaderSize + i * SampleSize, SampleSize);
            var kind = (PenKind)s[0];
            if (kind == PenKind.Hello) { hello = true; continue; }
            if (kind > PenKind.Out) continue;
            samples.Add(new PenSample(
                kind,
                BinaryPrimitives.ReadSingleLittleEndian(s[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(s[8..]),
                Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(s[12..]), (ushort)1024),
                (sbyte)s[2],
                (sbyte)s[3],
                (s[1] & 0x01) != 0,
                BinaryPrimitives.ReadUInt32LittleEndian(s[16..]),
                (s[1] & 0x80) != 0));
        }
        return true;
    }

    byte[] HelloReply()
    {
        var reply = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(reply, Magic);
        reply[2] = Version;
        reply[3] = TypeHelloReply;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(4), (ushort)_monitor.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(6), (ushort)_monitor.Height);
        return reply;
    }
}
