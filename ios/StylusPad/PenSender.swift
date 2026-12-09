import Foundation
import Network
import CoreGraphics

/// Sends pen samples to StylusHost over UDP.
/// Wire format: see windows/StylusHost/UdpReceiver.cs (keep the two in sync).
final class PenSender: ObservableObject {
    enum Kind: UInt8 {
        case hover = 0, down = 1, move = 2, up = 3, out = 4, hello = 5
    }

    struct Sample {
        var kind: Kind
        var x: Float          // 0...1 across the active area
        var y: Float
        var pressure: UInt16  // 0...1024
        var tiltX: Int8       // degrees
        var tiltY: Int8
        var eraser: Bool
    }

    static let magic: UInt16 = 0x5053
    static let version: UInt8 = 1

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

        timer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in self?.tick() }
    }

    func disconnect() {
        timer?.invalidate()
        timer = nil
        connection?.cancel()
        connection = nil
        connected = false
    }

    func send(_ sample: Sample) {
        lastSample = sample
        transmit(sample)
        if sample.kind == .up || sample.kind == .out {
            // Repeat end-of-stroke packets so one lost datagram can't leave the pen down.
            // They share a sequence number, so the host ignores the extras.
            let data = encode(sample, seq: seq)
            connection?.send(content: data, completion: .idempotent)
            connection?.send(content: data, completion: .idempotent)
        }
    }

    // MARK: - Private

    private var tickCount = 0

    private func tick() {
        tickCount += 1
        if tickCount % 10 == 0 { sendHello() }

        // A Pencil held perfectly still produces no touch events; repeat the last state so the
        // host's watchdog (250 ms) doesn't lift the pen.
        if let s = lastSample, s.kind != .up, s.kind != .out, Date().timeIntervalSince(lastSendTime) > 0.1 {
            var repeatSample = s
            if repeatSample.kind == .down { repeatSample.kind = .move }
            transmit(repeatSample)
        }

        let isConnected = Date().timeIntervalSince(lastReplyTime) < 3
        if isConnected != connected { connected = isConnected }
    }

    private func sendHello() {
        let hello = Sample(kind: .hello, x: 0, y: 0, pressure: 0, tiltX: 0, tiltY: 0, eraser: false)
        transmit(hello, remember: false)
    }

    private func transmit(_ sample: Sample, remember: Bool = true) {
        seq &+= 1
        if remember { lastSendTime = Date() }
        connection?.send(content: encode(sample, seq: seq), completion: .idempotent)
    }

    private func encode(_ s: Sample, seq: UInt32) -> Data {
        var d = Data(count: 24)
        d.withUnsafeMutableBytes { p in
            p.storeBytes(of: Self.magic.littleEndian, toByteOffset: 0, as: UInt16.self)
            p.storeBytes(of: Self.version, toByteOffset: 2, as: UInt8.self)
            p.storeBytes(of: s.kind.rawValue, toByteOffset: 3, as: UInt8.self)
            p.storeBytes(of: seq.littleEndian, toByteOffset: 4, as: UInt32.self)
            p.storeBytes(of: s.x.bitPattern.littleEndian, toByteOffset: 8, as: UInt32.self)
            p.storeBytes(of: s.y.bitPattern.littleEndian, toByteOffset: 12, as: UInt32.self)
            p.storeBytes(of: s.pressure.littleEndian, toByteOffset: 16, as: UInt16.self)
            p.storeBytes(of: s.tiltX, toByteOffset: 18, as: Int8.self)
            p.storeBytes(of: s.tiltY, toByteOffset: 19, as: Int8.self)
            p.storeBytes(of: UInt8(s.eraser ? 1 : 0), toByteOffset: 20, as: UInt8.self)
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
