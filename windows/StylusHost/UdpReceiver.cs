using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace StylusHost;

/// <summary>
/// Wire protocol (little-endian). Keep in sync with ios/StylusPad/PenSender.swift.
///
/// iPad -> PC, 24 bytes:
///   0  u16 magic 0x5053 ("SP")   2 u8 version (1)   3 u8 type
///   4  u32 seq
///   8  f32 x (0..1)   12 f32 y (0..1)       relative to the pad's active area
///   16 u16 pressure (0..1024)
///   18 i8 tiltX   19 i8 tiltY              degrees
///   20 u8 flags (bit0 eraser, bit1 barrel)  21..23 reserved
///   type: 0 hover, 1 down, 2 move, 3 up, 4 out of range, 5 hello (keepalive)
///
/// PC -> iPad, 8 bytes, sent in reply to hello:
///   0 u16 magic   2 u8 version   3 u8 type 0x80   4 u16 monitor width   6 u16 monitor height
/// </summary>
public sealed class UdpReceiver
{
    public const ushort Magic = 0x5053;
    public const byte Version = 1;

    const byte TypeHover = 0, TypeDown = 1, TypeMove = 2, TypeUp = 3, TypeOut = 4, TypeHello = 5;
    const byte TypeHelloReply = 0x80;

    readonly PenInjector _pen;
    readonly MonitorRect _monitor;
    readonly int _port;
    readonly object _lock = new();

    uint _lastSeq;
    long _lastPacketTicks;
    long _lastPenPacketTicks;
    bool _eraser;
    IPEndPoint? _client;

    public UdpReceiver(PenInjector pen, MonitorRect monitor, int port)
    {
        _pen = pen;
        _monitor = monitor;
        _port = port;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, _port));
        // Don't let an ICMP "port unreachable" from a sleeping iPad kill the socket.
        const int SIO_UDP_CONNRESET = -1744830452;
        udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);

        using var watchdog = new Timer(_ => Watchdog(), null, 50, 50);

        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { continue; }

            var reply = Handle(r.Buffer, r.RemoteEndPoint);
            if (reply != null)
            {
                try { await udp.SendAsync(reply, r.RemoteEndPoint, ct); } catch (SocketException) { }
            }
        }

        lock (_lock) _pen.Leave(_eraser);
    }

    byte[]? Handle(byte[] b, IPEndPoint from)
    {
        if (b.Length < 24 || BinaryPrimitives.ReadUInt16LittleEndian(b) != Magic || b[2] != Version)
            return null;

        byte type = b[3];
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
        long now = Environment.TickCount64;

        lock (_lock)
        {
            if (_client == null || !_client.Equals(from))
            {
                Console.WriteLine($"iPad connected from {from.Address}");
                _client = from;
                _lastSeq = seq - 1; // new sender: accept whatever sequence it is on
            }

            // Drop duplicates and stale packets. A big backwards jump or a long gap means the app restarted.
            bool restarted = now - _lastPacketTicks > 2000 || unchecked(_lastSeq - seq) > 100_000;
            if (!restarted && unchecked((int)(seq - _lastSeq)) <= 0)
                return null;
            _lastSeq = seq;
            _lastPacketTicks = now;

            if (type == TypeHello)
                return HelloReply();

            float nx = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(8));
            float ny = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(12));
            uint pressure = Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(16)), (ushort)1024);
            int tiltX = (sbyte)b[18];
            int tiltY = (sbyte)b[19];
            _eraser = (b[20] & 1) != 0;
            bool barrel = (b[20] & 2) != 0;
            var (x, y) = MonitorMapper.Map(_monitor, nx, ny);
            _lastPenPacketTicks = now;

            switch (type)
            {
                case TypeHover: _pen.Hover(x, y, tiltX, tiltY, _eraser); break;
                case TypeDown:
                case TypeMove: _pen.Contact(x, y, pressure, tiltX, tiltY, _eraser, barrel); break;
                case TypeUp: _pen.Lift(_eraser); break;
                case TypeOut: _pen.Leave(_eraser); break;
            }
        }
        return null;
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

    /// <summary>Never leave the pen stuck down if the "up" packets got lost or Wi-Fi dropped.</summary>
    void Watchdog()
    {
        lock (_lock)
        {
            long idle = Environment.TickCount64 - _lastPenPacketTicks;
            if (_pen.InContact && idle > 250) _pen.Lift(_eraser);
            if (_pen.InRange && idle > 1000) _pen.Leave(_eraser);
        }
    }
}
