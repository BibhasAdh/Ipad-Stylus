import SwiftUI
import UIKit

/// Full-screen drawing surface. Only Apple Pencil input is used; fingers are ignored (palm rejection).
final class PadView: UIView, UIPencilInteractionDelegate {
    var sender: PenSender?
    var onEraserChanged: ((Bool) -> Void)?

    /// Width / height of the PC monitor. The active area takes that shape so the whole screen is reachable
    /// without stretching.
    var targetAspect: CGFloat? { didSet { setNeedsLayout() } }
    var eraser = false

    private(set) var activeRect: CGRect = .zero
    private let border = CAShapeLayer()
    private let ink = CAShapeLayer()
    private let inkPath = UIBezierPath()

    private weak var pencilTouch: UITouch?
    private var lastHoverTime = Date.distantPast

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = UIColor(white: 0.08, alpha: 1)
        isMultipleTouchEnabled = true

        border.fillColor = UIColor(white: 0.11, alpha: 1).cgColor
        border.strokeColor = UIColor(white: 0.3, alpha: 1).cgColor
        border.lineWidth = 1
        layer.addSublayer(border)

        ink.fillColor = nil
        ink.strokeColor = UIColor(white: 0.85, alpha: 0.7).cgColor
        ink.lineWidth = 2
        ink.lineCap = .round
        ink.lineJoin = .round
        layer.addSublayer(ink)

        let hover = UIHoverGestureRecognizer(target: self, action: #selector(hovered(_:)))
        addGestureRecognizer(hover)

        let pencil = UIPencilInteraction()
        pencil.delegate = self
        addInteraction(pencil)

        // ProMotion iPads drop to a low refresh rate when nothing animates, and touches are delivered
        // once per display frame. Asking for 120 Hz keeps touch delivery (and our sending) at 120 Hz.
        let link = CADisplayLink(target: DisplayLinkTarget(), selector: #selector(DisplayLinkTarget.tick))
        link.preferredFrameRateRange = CAFrameRateRange(minimum: 80, maximum: 120, preferred: 120)
        link.add(to: .main, forMode: .common)
        displayLink = link
    }

    private var displayLink: CADisplayLink?

    deinit { displayLink?.invalidate() }

    required init?(coder: NSCoder) { fatalError("not used") }

    override func layoutSubviews() {
        super.layoutSubviews()
        let area = bounds.insetBy(dx: 8, dy: 8)
        if let aspect = targetAspect, aspect > 0 {
            var size = area.size
            if size.width / size.height > aspect {
                size.width = size.height * aspect
            } else {
                size.height = size.width / aspect
            }
            activeRect = CGRect(x: area.midX - size.width / 2, y: area.midY - size.height / 2,
                                width: size.width, height: size.height)
        } else {
            activeRect = area
        }
        border.path = UIBezierPath(roundedRect: activeRect, cornerRadius: 6).cgPath
    }

    // MARK: - Pencil touches

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        guard pencilTouch == nil, let touch = touches.first(where: { $0.type == .pencil }) else { return }
        pencilTouch = touch
        ink.removeAllAnimations()
        ink.opacity = 1
        inkPath.removeAllPoints()
        inkPath.move(to: touch.location(in: self))
        sender?.send(makeSample(.down, touch))
    }

    override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) {
        guard let touch = pencilTouch, touches.contains(touch) else { return }
        // Coalesced touches carry every 240 Hz sample, not just one per display frame.
        // They go out as one datagram, each stamped with its own capture time, so the host can replay
        // them evenly spaced.
        let touches = event?.coalescedTouches(for: touch) ?? [touch]
        sender?.send(touches.map { makeSample(.move, $0) })
        for t in touches { inkPath.addLine(to: t.location(in: self)) }
        ink.path = inkPath.cgPath
    }

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) {
        endStroke(touches)
    }

    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) {
        endStroke(touches)
    }

    private func endStroke(_ touches: Set<UITouch>) {
        guard let touch = pencilTouch, touches.contains(touch) else { return }
        sender?.send([makeSample(.move, touch), makeSample(.up, touch)])
        pencilTouch = nil
        fadeInk()

        // Without Pencil hover (older iPads) the pen leaves range as soon as it lifts.
        let liftTime = Date()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.15) { [weak self] in
            guard let self, self.pencilTouch == nil, self.lastHoverTime < liftTime else { return }
            self.sender?.send(.init(kind: .out, eraser: self.eraser))
        }
    }

    private func makeSample(_ kind: PenSender.Kind, _ touch: UITouch) -> PenSender.Sample {
        let p = touch.preciseLocation(in: self)
        let max = touch.maximumPossibleForce
        let force = max > 0 ? touch.force / max : 0.5
        let pressure = kind == .up ? 0 : UInt16((min(Swift.max(force, 0), 1) * 1024).rounded())
        let (tx, ty) = tilt(altitude: touch.altitudeAngle, azimuth: touch.azimuthAngle(in: self))
        var s = sample(kind, at: p, pressure: pressure, tiltX: tx, tiltY: ty, time: touch.timestamp)
        s.captured = true
        return s
    }

    // MARK: - Hover (iPad Pro M2 and later)

    @objc private func hovered(_ g: UIHoverGestureRecognizer) {
        guard pencilTouch == nil else { return }
        lastHoverTime = Date()
        switch g.state {
        case .began, .changed:
            var tx: Int8 = 0, ty: Int8 = 0
            if #available(iOS 16.4, *) {
                (tx, ty) = tilt(altitude: g.altitudeAngle, azimuth: g.azimuthAngle(in: self))
            }
            sender?.send(sample(.hover, at: g.location(in: self), pressure: 0, tiltX: tx, tiltY: ty,
                                time: CACurrentMediaTime()))
        case .ended, .cancelled, .failed:
            sender?.send(.init(kind: .out, eraser: eraser))
        default:
            break
        }
    }

    // MARK: - Double-tap on Apple Pencil 2 / Pro toggles the eraser

    func pencilInteractionDidTap(_ interaction: UIPencilInteraction) {
        eraser.toggle()
        onEraserChanged?(eraser)
    }

    // MARK: - Helpers

    private func sample(_ kind: PenSender.Kind, at p: CGPoint, pressure: UInt16, tiltX: Int8, tiltY: Int8,
                        time: TimeInterval) -> PenSender.Sample {
        let r = activeRect.width > 0 ? activeRect : bounds
        let x = Float(min(max((p.x - r.minX) / r.width, 0), 1))
        let y = Float(min(max((p.y - r.minY) / r.height, 0), 1))
        return .init(kind: kind, x: x, y: y, pressure: pressure, tiltX: tiltX, tiltY: tiltY, eraser: eraser,
                     timestamp: time)
    }

    /// UIKit gives altitude (0 = flat, π/2 = upright) and azimuth (direction the pencil leans, in the view's
    /// coordinates, y down). Windows wants tilt along X and Y in degrees.
    private func tilt(altitude: CGFloat, azimuth: CGFloat) -> (Int8, Int8) {
        let t = tan(max(altitude, 0.01))
        let tx = atan(cos(azimuth) / t) * 180 / .pi
        let ty = atan(sin(azimuth) / t) * 180 / .pi
        return (Int8(clamping: Int(tx.rounded())), Int8(clamping: Int(ty.rounded())))
    }

    private func fadeInk() {
        let fade = CABasicAnimation(keyPath: "opacity")
        fade.fromValue = 1
        fade.toValue = 0
        fade.duration = 0.6
        ink.opacity = 0
        ink.add(fade, forKey: "fade")
    }
}

/// The display link only exists to hold the frame rate up; it has nothing to draw.
/// A separate target avoids the link retaining the view.
private final class DisplayLinkTarget: NSObject {
    @objc func tick() {}
}

struct PadRepresentable: UIViewRepresentable {
    let sender: PenSender
    let targetAspect: CGFloat?
    @Binding var eraser: Bool

    func makeUIView(context: Context) -> PadView {
        let view = PadView()
        view.sender = sender
        view.onEraserChanged = { value in eraser = value }
        return view
    }

    func updateUIView(_ view: PadView, context: Context) {
        view.targetAspect = targetAspect
        view.eraser = eraser
        view.onEraserChanged = { value in eraser = value }
    }
}
