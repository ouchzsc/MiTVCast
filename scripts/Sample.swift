// Generate a five-second H.264 video without an audio track. No external media is read.
import AVFoundation
import AppKit

let url = URL(fileURLWithPath: ".build/MiTVCast-Test.mp4")
if FileManager.default.fileExists(atPath: url.path) {
    print(url.path)
    exit(0)
}
let output = url.deletingLastPathComponent().appendingPathComponent("\(UUID()).mp4")
let writer = try AVAssetWriter(outputURL: output, fileType: .mp4)
writer.shouldOptimizeForNetworkUse = true
let input = AVAssetWriterInput(mediaType: .video, outputSettings: [
    AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: 1280, AVVideoHeightKey: 720,
    AVVideoCompressionPropertiesKey: [AVVideoAverageBitRateKey: 1_500_000, AVVideoMaxKeyFrameIntervalKey: 25]
])
let adaptor = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input, sourcePixelBufferAttributes: [
    kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
    kCVPixelBufferWidthKey as String: 1280, kCVPixelBufferHeightKey as String: 720
])
writer.add(input)
guard writer.startWriting() else { throw writer.error ?? CocoaError(.fileWriteUnknown) }
writer.startSession(atSourceTime: .zero)
for index in 0..<125 {
    try autoreleasepool {
        while !input.isReadyForMoreMediaData {
            if let error = writer.error { throw error }
            Thread.sleep(forTimeInterval: 0.005)
        }
        var storage: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, adaptor.pixelBufferPool!, &storage)
        let frame = storage!
        CVPixelBufferLockBaseAddress(frame, [])
        let cg = CGContext(data: CVPixelBufferGetBaseAddress(frame), width: 1280, height: 720, bitsPerComponent: 8,
                           bytesPerRow: CVPixelBufferGetBytesPerRow(frame), space: CGColorSpaceCreateDeviceRGB(),
                           bitmapInfo: CGImageAlphaInfo.premultipliedFirst.rawValue | CGBitmapInfo.byteOrder32Little.rawValue)!
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(cgContext: cg, flipped: false)
        let mint = NSColor(srgbRed: 0.4, green: 0.97, blue: 0.82, alpha: 1)
        let background = NSGradient(starting: NSColor(srgbRed: 0.02, green: 0.065, blue: 0.11, alpha: 1),
                                    ending: NSColor(srgbRed: 0.04, green: 0.21, blue: 0.26, alpha: 1))!
        background.draw(in: NSRect(x: 0, y: 0, width: 1280, height: 720), angle: 60)
        func label(_ text: String, _ y: CGFloat, _ size: CGFloat, _ color: NSColor) {
            let attr: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: size, weight: .semibold), .foregroundColor: color]
            text.draw(at: CGPoint(x: (1280 - text.size(withAttributes: attr).width) / 2, y: y), withAttributes: attr)
        }
        label("MiTVCast", 382, 86, .white)
        label("局域网投屏测试    ·    \(5 - index / 25) 秒", 297, 34, mint)
        NSColor.white.withAlphaComponent(0.14).setFill()
        NSBezierPath(roundedRect: NSRect(x: 420, y: 223, width: 440, height: 8), xRadius: 4, yRadius: 4).fill()
        mint.setFill()
        NSBezierPath(roundedRect: NSRect(x: 420, y: 223, width: 440 * CGFloat(index + 1) / 125, height: 8), xRadius: 4, yRadius: 4).fill()
        NSGraphicsContext.restoreGraphicsState()
        CVPixelBufferUnlockBaseAddress(frame, [])
        guard adaptor.append(frame, withPresentationTime: CMTime(value: Int64(index), timescale: 25)) else {
            throw writer.error ?? CocoaError(.fileWriteUnknown)
        }
    }
}
writer.endSession(atSourceTime: CMTime(value: 5, timescale: 1))
input.markAsFinished()
let complete = DispatchSemaphore(value: 0)
writer.finishWriting { complete.signal() }
complete.wait()
guard writer.status == .completed else { throw writer.error ?? CocoaError(.fileWriteUnknown) }
try FileManager.default.moveItem(at: output, to: url)
print(url.path)
