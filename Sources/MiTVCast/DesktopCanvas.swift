import AppKit
import Carbon.HIToolbox

/// A local responder, never a system-wide keyboard or pointer monitor.
@MainActor final class DesktopCanvas: NSView {
    private let client: DesktopClient
    private let media: DesktopMedia
    private(set) var videoSize: CGSize
    private let normalized: Bool
    private(set) var resizing = false
    private var tracking: NSTrackingArea?
    private var buttons = Set<Int32>()
    private var keys = Set<Int>()
    private var modifiers: UInt8 = 0
    private var clickedToControl = false

    init(client: DesktopClient, media: DesktopMedia, size: CGSize, normalized: Bool = false) {
        self.client = client
        self.media = media
        self.videoSize = size
        self.normalized = normalized
        super.init(frame: .zero)
        wantsLayer = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError() }

    override func layout() {
        super.layout()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        if let layer, media.layer.superlayer !== layer { layer.addSublayer(media.layer) }
        media.layer.frame = bounds
        media.layer.contentsScale = window?.backingScaleFactor ?? 1
        CATransaction.commit()
    }

    override var acceptsFirstResponder: Bool { true }

    private var focused: Bool {
        guard let window else { return false }
        return !resizing && NSApp.isActive && window.isKeyWindow && window.attachedSheet == nil &&
            window.firstResponder === self && !isHiddenOrHasHiddenAncestor
    }

    override func viewWillMove(toWindow newWindow: NSWindow?) {
        releaseInput()
        let nc = NotificationCenter.default
        nc.removeObserver(self, name: NSWindow.didResignKeyNotification, object: window)
        nc.removeObserver(self, name: NSApplication.didResignActiveNotification, object: nil)
        if let newWindow {
            nc.addObserver(self, selector: #selector(lostFocus), name: NSWindow.didResignKeyNotification, object: newWindow)
            nc.addObserver(self, selector: #selector(lostFocus), name: NSApplication.didResignActiveNotification, object: nil)
        }
        super.viewWillMove(toWindow: newWindow)
    }

    @objc private func lostFocus(_ note: Notification) { releaseInput() }

    override func resignFirstResponder() -> Bool {
        releaseInput()
        return super.resignFirstResponder()
    }

    override func viewDidHide() {
        releaseInput()
        super.viewDidHide()
    }

    var hasHeldInputs: Bool { !buttons.isEmpty || !keys.isEmpty || modifiers != 0 }

    func beginResize() {
        resizing = true
        releaseHeldInputs()
    }

    func finishResize(_ size: CGSize) {
        videoSize = size
        resizing = false
    }

    func releaseInput() {
        clickedToControl = false
        releaseHeldInputs()
    }

    private func releaseHeldInputs() {
        for button in buttons { client.button(button, false) }
        buttons.removeAll()
        for key in keys { send(key, down: false) }
        keys.removeAll()
        adjustModifiers([])
    }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let tracking { removeTrackingArea(tracking) }
        let area = NSTrackingArea(rect: .zero, options: [.mouseMoved, .activeInKeyWindow, .inVisibleRect],
                                  owner: self, userInfo: nil)
        addTrackingArea(area)
        tracking = area
    }

    // The AV layer aspect-fits the video. Ignore the bars, except that a drag
    // extending beyond an edge should still reach that edge and release there.
    static func position(_ point: CGPoint, in bounds: CGRect, video: CGSize, dragging: Bool,
                         normalized: Bool = false) -> (Int16, Int16)? {
        guard video.width >= 1, video.height >= 1, video.width <= 32767, video.height <= 32767,
              bounds.width > 0, bounds.height > 0, bounds.width.isFinite, bounds.height.isFinite,
              bounds.midX.isFinite, bounds.midY.isFinite, point.x.isFinite, point.y.isFinite else { return nil }
        let scale = min(bounds.width / video.width, bounds.height / video.height)
        let x = (point.x - bounds.midX) / scale + video.width / 2
        let y = (bounds.midY - point.y) / scale + video.height / 2
        guard dragging || (x >= 0 && x <= video.width && y >= 0 && y <= video.height) else { return nil }
        if normalized {
            func coordinate(_ position: CGFloat, _ length: CGFloat) -> Int16 {
                Int16((min(1, max(0, position / length)) * 32767).rounded())
            }
            return (coordinate(x, video.width), coordinate(y, video.height))
        }
        return (Int16(min(video.width - 1, max(0, x))), Int16(min(video.height - 1, max(0, y))))
    }

    @discardableResult private func move(_ event: NSEvent, clicked: Bool = false) -> Bool {
        guard !resizing, event.window === window, !event.modifierFlags.contains(.command),
              let (x, y) = Self.position(convert(event.locationInWindow, from: nil), in: bounds,
                                        video: videoSize, dragging: !buttons.isEmpty, normalized: normalized) else { return false }
        if clicked {
            window?.makeFirstResponder(self)
            clickedToControl = focused
        }
        guard clickedToControl, focused else { return false }
        client.move(x, y)
        return true
    }

    private func press(_ event: NSEvent, _ button: Int32) {
        guard move(event, clicked: true), buttons.insert(button).inserted else { return }
        adjustModifiers(event.modifierFlags)
        client.button(button, true)
    }

    private func release(_ event: NSEvent, _ button: Int32) {
        guard buttons.contains(button) else { return }
        move(event)
        buttons.remove(button)
        client.button(button, false)
    }

    override func mouseMoved(with event: NSEvent) { move(event) }
    override func mouseDragged(with event: NSEvent) { move(event) }
    override func rightMouseDragged(with event: NSEvent) { move(event) }
    override func otherMouseDragged(with event: NSEvent) { move(event) }
    override func mouseDown(with event: NSEvent) { press(event, 1) }
    override func mouseUp(with event: NSEvent) { release(event, 1) }
    override func rightMouseDown(with event: NSEvent) { press(event, 3) }
    override func rightMouseUp(with event: NSEvent) { release(event, 3) }
    override func otherMouseDown(with event: NSEvent) { if event.buttonNumber == 2 { press(event, 2) } }
    override func otherMouseUp(with event: NSEvent) { if event.buttonNumber == 2 { release(event, 2) } }

    override func scrollWheel(with event: NSEvent) {
        guard move(event) else { return }
        let units: CGFloat = event.hasPreciseScrollingDeltas ? 4 : 120
        func convert(_ delta: CGFloat) -> Int16 {
            Int16(min(32767, max(-32767, (delta * units).rounded())))
        }
        client.scroll(convert(event.scrollingDeltaY), convert(-event.scrollingDeltaX))
    }

    // Keep Command shortcuts and app switching local. Only repeat keys
    // originally pressed while this canvas had focus.
    override func flagsChanged(with event: NSEvent) {
        guard clickedToControl, focused, !event.modifierFlags.contains(.command) else { releaseHeldInputs(); return }
        adjustModifiers(event.modifierFlags)
    }

    private func adjustModifiers(_ flags: NSEvent.ModifierFlags) {
        func adjust(_ flag: NSEvent.ModifierFlags, _ bit: UInt8, _ key: UInt8) {
            let down = flags.contains(flag)
            if down == (modifiers & bit != 0) { return }
            modifiers ^= bit
            client.key(key, down, modifiers)
        }
        adjust(.shift, 1, 0xa0)
        adjust(.control, 2, 0xa2)
        adjust(.option, 4, 0xa4)
    }

    override func keyDown(with event: NSEvent) {
        guard clickedToControl, focused, !event.modifierFlags.contains(.command) else { return }
        let code = Int(event.keyCode)
        guard Self.virtualKey[code] != nil else { return }
        if event.isARepeat {
            guard keys.contains(code) else { return }
        } else if !keys.insert(code).inserted { return }
        adjustModifiers(event.modifierFlags)
        send(code, down: true)
    }

    override func keyUp(with event: NSEvent) {
        let code = Int(event.keyCode)
        if keys.remove(code) != nil { send(code, down: false) }
    }

    private func send(_ code: Int, down: Bool) {
        guard let vk = Self.virtualKey[code] else { return }
        client.key(vk, down, Self.extended.contains(code) ? modifiers | 16 : modifiers)
    }

    private static let extended: Set<Int> = [
        kVK_Help, kVK_ForwardDelete, kVK_Home, kVK_End, kVK_PageUp, kVK_PageDown,
        kVK_LeftArrow, kVK_RightArrow, kVK_UpArrow, kVK_DownArrow, kVK_ANSI_KeypadEnter, kVK_ANSI_KeypadDivide
    ]
    private static let virtualKey: [Int: UInt8] = {
        var map: [Int: UInt8] = [
            kVK_Delete: 0x08, kVK_Tab: 0x09, kVK_Return: 0x0d, kVK_Escape: 0x1b, kVK_Space: 0x20,
            kVK_PageUp: 0x21, kVK_PageDown: 0x22, kVK_End: 0x23, kVK_Home: 0x24, kVK_LeftArrow: 0x25,
            kVK_UpArrow: 0x26, kVK_RightArrow: 0x27, kVK_DownArrow: 0x28, kVK_Help: 0x2d, kVK_ForwardDelete: 0x2e,
            kVK_ANSI_KeypadEnter: 0x0d, kVK_ANSI_KeypadMultiply: 0x6a, kVK_ANSI_KeypadPlus: 0x6b,
            kVK_ANSI_KeypadMinus: 0x6d, kVK_ANSI_KeypadDecimal: 0x6e, kVK_ANSI_KeypadDivide: 0x6f,
            kVK_ANSI_Semicolon: 0xba, kVK_ANSI_Equal: 0xbb, kVK_ANSI_Comma: 0xbc, kVK_ANSI_Minus: 0xbd,
            kVK_ANSI_Period: 0xbe, kVK_ANSI_Slash: 0xbf, kVK_ANSI_Grave: 0xc0, kVK_ANSI_LeftBracket: 0xdb,
            kVK_ANSI_Backslash: 0xdc, kVK_ANSI_RightBracket: 0xdd, kVK_ANSI_Quote: 0xde
        ]
        func add(_ first: UInt8, _ codes: [Int]) {
            for (offset, code) in codes.enumerated() { map[code] = first + UInt8(offset) }
        }
        add(0x30, [kVK_ANSI_0, kVK_ANSI_1, kVK_ANSI_2, kVK_ANSI_3, kVK_ANSI_4, kVK_ANSI_5,
                   kVK_ANSI_6, kVK_ANSI_7, kVK_ANSI_8, kVK_ANSI_9])
        add(0x41, [kVK_ANSI_A, kVK_ANSI_B, kVK_ANSI_C, kVK_ANSI_D, kVK_ANSI_E, kVK_ANSI_F,
                   kVK_ANSI_G, kVK_ANSI_H, kVK_ANSI_I, kVK_ANSI_J, kVK_ANSI_K, kVK_ANSI_L,
                   kVK_ANSI_M, kVK_ANSI_N, kVK_ANSI_O, kVK_ANSI_P, kVK_ANSI_Q, kVK_ANSI_R,
                   kVK_ANSI_S, kVK_ANSI_T, kVK_ANSI_U, kVK_ANSI_V, kVK_ANSI_W, kVK_ANSI_X,
                   kVK_ANSI_Y, kVK_ANSI_Z])
        add(0x60, [kVK_ANSI_Keypad0, kVK_ANSI_Keypad1, kVK_ANSI_Keypad2, kVK_ANSI_Keypad3, kVK_ANSI_Keypad4,
                   kVK_ANSI_Keypad5, kVK_ANSI_Keypad6, kVK_ANSI_Keypad7, kVK_ANSI_Keypad8, kVK_ANSI_Keypad9])
        add(0x70, [kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9, kVK_F10, kVK_F11, kVK_F12])
        return map
    }()
}
