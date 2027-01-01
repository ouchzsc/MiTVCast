import CastCore
import Foundation

@MainActor final class DesktopClient {
    private var stream: DesktopStream?
    private var receive: Task<Void, Never>?
    private(set) var frames = 0
    var rtt: Int? { stream?.rtt }
    var encoderLabel: String? { stream?.encoderLabel }

    func start(_ invitation: DesktopInvitation, width: Int, height: Int, fps: Int, media: DesktopMedia,
               onFailure: @escaping @MainActor (String) -> Void) async throws -> CGSize {
        let channel = DesktopStream(invitation)
        stream = channel
        let size = try await channel.connect(width: width, height: height, fps: fps)
        try Task.checkCancellation()
        receive = Task { [weak self] in
            do {
                while !Task.isCancelled {
                    let frame = try await channel.nextFrame()
                    let accepted = await Task.detached(priority: .userInitiated) {
                        media.submitVideo(frame)
                    }.value
                    if accepted { self?.frames += 1 }
                }
            } catch {
                if !Task.isCancelled { onFailure(error.localizedDescription) }
            }
        }
        return size
    }

    func close() {
        receive?.cancel()
        receive = nil
        stream?.close()
        stream = nil
    }

    func move(_ x: Int16, _ y: Int16) { stream?.pointer(x, y) }
    func scroll(_ vertical: Int16, _ horizontal: Int16) { stream?.pointer(vertical, horizontal, wheel: true) }
    func button(_ button: Int32, _ down: Bool) { stream?.button(button, down) }
    func key(_ vk: UInt8, _ down: Bool, _ flags: UInt8) { stream?.key(vk, down, flags) }
}
