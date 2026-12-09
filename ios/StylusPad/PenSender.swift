import Foundation
import Network
import CoreGraphics
import QuartzCore

/// Sends pen samples to StylusHost over UDP.
/// Wire format: see windows/StylusHost/UdpReceiver.cs (keep the two in sync).
final class PenSender: ObservableObject {
    enum Kind: UInt8 {
        case hover = 0, down = 1, move = 2, up = 3, out = 4, hello = 5
    }

    struct Sample {
        var kind: Kind
        var x: Float = 0          // 0...1 across the active area
        var y: Float = 0
        var pressure: UInt16 = 0  // 0...1024
        var tiltX: Int8 = 0       // degrees
        var tiltY: Int8 = 0
        var eraser = false
        /// When the sample was taken, on the CACurrentMediaTime / UITouch.timestamp clock.
        var timestamp: TimeInterval = CACurrentMediaTime()
        /// True when `timestamp` is the hardware capture time (Pencil touches), false when it is just
        /// "now" (hover, keep-alive). Only captured samples are paced by the host.
        var captured = false
    }

    static let magic: UInt16 = 0x5053
    static let version: UInt8 = 2
    static let headerSize = 8
    static let sampleSize = 20
    static let maxSamplesPerDatagram = 64

    /// The PC monitor's size, learned from the host's reply. The pad uses it to shape the active area.
    @Published private(set) var monitorSize: CGSize?
    @Published private(set) var connected = false

    private var connection: NWConnection?
    private var seq: UInt32 = 0
    private var lastSample: Sample?
    private var lastSendTime = Date.distantPast
    private var lastReplyTime = Date.distantPast
    private var timer: Timer?

    func connect(host: String, port: UInt16) {
        disconnect()
        let trimmed = host.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty, let nwPort = NWEndpoint.Port(rawValue: port) else { return }

        let params = NWParameters.udp
        params.serviceClass = .interactiveVoice   // lowest-latency Wi-Fi queue
        let conn = NWConnection(host: NWEndpoint.Host(trimmed), port: nwPort, using: params)
        conn.stateUpdateHandler = { [weak self, weak conn] state in
            guard let self, let conn, self.connection === conn else { return }
            switch state {
            case .ready:
                self.sendHello()
            case .failed, .waiting:
                // Wi-Fi dropped or the PC went away: start over in a second.
                DispatchQueue.main.asyncAfter(deadline: .now() + 1) { [weak self] in
                    guard let self, self.connection === conn else { return }
                    self.connect(host: host, port: port)
                }
            default:
                break
            }
        }
        conn.start(queue: .main)
        connection = conn
        receive(on: conn)

        // 20 Hz: hellos keep the Wi-Fi radio out of power save and let the host track clock offset.
        let t = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in self?.tick() }
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    func disconnect() {
        timer?.invalidate()
        timer = nil
        connection?.cancel()
        connection = nil
        connected = false
    }

    /// Sends samples (e.g. all coalesced touches of one frame) in one datagram.
    func send(_ samples: [Sample]) {
        guard let last = samples.last else { return }
        lastSample = last
        lastSendTime = Date()
        var start = 0
        while start < samples.count {
            let chunk = samples[start..<min(start + Self.maxSamplesPerDatagram, samples.count)]
            seq &+= 1
            let data = encode(chunk, seq: seq)
            connection?.send(content: data, completion: .idempotent)
            if chunk.contains(where: { $0.kind == .up || $0.kind == .out }) {
                // Repeat end-of-stroke datagrams so one lost packet can't leave the pen down.
                // Same sequence number, so the host ignores the extras.
                connection?.send(content: data, completion: .idempotent)
                connection?.send(content: data, completion: .idempotent)
            }
            start += Self.maxSamplesPerDatagram
        }
    }

    func send(_ sample: Sample) { send([sample]) }

    // MARK: - Private

    private func tick() {
        sendHello()

        // A Pencil held perfectly still produces no touch events; repeat the last state so the
        // host's watchdog (250 ms) doesn't lift the pen.
        if var s = lastSample, s.kind != .up, s.kind != .out, Date().timeIntervalSince(lastSendTime) > 0.1 {
            if s.kind == .down { s.kind = .move }
            s.timestamp = CACurrentMediaTime()
            s.captured = false
            send(s)
        }

        let isConnected = Date().timeIntervalSince(lastReplyTime) < 3
        if isConnected != connected { connected = isConnected }
    }

    private func sendHello() {
        seq &+= 1
        connection?.send(content: encode([Sample(kind: .hello)][...], seq: seq), completion: .idempotent)
    }

    private func encode(_ samples: ArraySlice<Sample>, seq: UInt32) -> Data {
        var d = Data(count: Self.headerSize + Self.sampleSize * samples.count)
        d.withUnsafeMutableBytes { p in
            p.storeBytes(of: Self.magic.littleEndian, toByteOffset: 0, as: UInt16.self)
            p.storeBytes(of: Self.version, toByteOffset: 2, as: UInt8.self)
            p.storeBytes(of: UInt8(samples.count), toByteOffset: 3, as: UInt8.self)
            p.storeBytes(of: seq.littleEndian, toByteOffset: 4, as: UInt32.self)
            for (i, s) in samples.enumerated() {
                let o = Self.headerSize + i * Self.sampleSize
                let micros = UInt32(truncatingIfNeeded: Int64(s.timestamp * 1_000_000))
                p.storeBytes(of: s.kind.rawValue, toByteOffset: o, as: UInt8.self)
                let flags: UInt8 = (s.eraser ? 0x01 : 0) | (s.captured ? 0x80 : 0)
                p.storeBytes(of: flags, toByteOffset: o + 1, as: UInt8.self)
                p.storeBytes(of: s.tiltX, toByteOffset: o + 2, as: Int8.self)
                p.storeBytes(of: s.tiltY, toByteOffset: o + 3, as: Int8.self)
                p.storeBytes(of: s.x.bitPattern.littleEndian, toByteOffset: o + 4, as: UInt32.self)
                p.storeBytes(of: s.y.bitPattern.littleEndian, toByteOffset: o + 8, as: UInt32.self)
                p.storeBytes(of: s.pressure.littleEndian, toByteOffset: o + 12, as: UInt16.self)
                p.storeBytes(of: micros.littleEndian, toByteOffset: o + 16, as: UInt32.self)
            }
        }
        return d
    }

    private func receive(on conn: NWConnection) {
        conn.receiveMessage { [weak self] data, _, _, error in
            guard let self, self.connection === conn else { return }
            if let data, data.count >= 8 {
                let bytes = [UInt8](data)
                let magic = UInt16(bytes[0]) | UInt16(bytes[1]) << 8
                if magic == Self.magic, bytes[2] == Self.version, bytes[3] == 0x80 {
                    let w = UInt16(bytes[4]) | UInt16(bytes[5]) << 8
                    let h = UInt16(bytes[6]) | UInt16(bytes[7]) << 8
                    self.lastReplyTime = Date()
                    if !self.connected { self.connected = true }
                    let size = CGSize(width: Int(w), height: Int(h))
                    if size.width > 0, size.height > 0, size != self.monitorSize { self.monitorSize = size }
                }
            }
            if error == nil {
                self.receive(on: conn)
            } else {
                // e.g. ICMP "port unreachable" while the host isn't running yet: keep listening.
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in
                    guard let self, self.connection === conn else { return }
                    self.receive(on: conn)
                }
            }
        }
    }
}
