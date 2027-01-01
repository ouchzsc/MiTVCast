import CastCore
import Foundation

@MainActor final class DesktopClient {
    private var stream: DesktopStream?
    private var receive: Task<Void, Never>?
    private var media: DesktopMedia?
    var frames: Int { media?.frames ?? 0 }
    var rtt: Int? { stream?.rtt }
    var encoderLabel: String? { stream?.encoderLabel }

    func start(_ invitation: DesktopInvitation, quality: DesktopQuality, viewport: DesktopViewport?,
               media: DesktopMedia, onResize: @escaping @MainActor (CGSize) -> Void,
               onFailure: @escaping @MainActor (String) -> Void) async throws -> CGSize {
        let channel = DesktopStream(invitation)
        stream = channel
        let size = try await channel.connect(quality: quality, viewport: viewport)
        try Task.checkCancellation()
        self.media = media
        // Reuse one worker for the session. Process each frame in wire
        // order before receiving the next one, with no extra frame queue.
        receive = Task.detached(priority: .userInitiated) {
            do {
                var current = size
                var waitingForKeyframe = false
                while !Task.isCancelled {
                    let packet = try await channel.nextPacket()
                    try Task.checkCancellation()
                    switch packet {
                    case .resized(let next):
                        if current == next {
                            await onResize(current)
                        } else {
                            media.prepareForResize()
                            current = next
                            waitingForKeyframe = true
                        }
                    case .frame(let frame):
                        if media.submitVideo(frame, size: current), waitingForKeyframe {
                            waitingForKeyframe = false
                            await onResize(current)
                        }
                    }
                }
            } catch {
                if !Task.isCancelled { await onFailure(error.localizedDescription) }
            }
        }
        return size
    }

    func requestResize(_ viewport: DesktopViewport) throws {
        guard let stream else { throw CancellationError() }
        try stream.requestResize(viewport)
    }

    func close() {
        receive?.cancel()
        receive = nil
        media = nil
        stream?.close()
        stream = nil
    }

    func move(_ x: Int16, _ y: Int16) { stream?.pointer(x, y) }
    func scroll(_ vertical: Int16, _ horizontal: Int16) { stream?.pointer(vertical, horizontal, wheel: true) }
    func button(_ button: Int32, _ down: Bool) { stream?.button(button, down) }
    func key(_ vk: UInt8, _ down: Bool, _ flags: UInt8) { stream?.key(vk, down, flags) }
}
