import AVFoundation
import Testing
@testable import MiTVCast

struct DesktopThroughputTests {
    @Test func bulkScanPreservesEscapesAndSliceBoundaries() throws {
        let first = Data([0x41, 1, 0, 0, 3, 1, 0, 1, 0x80])
        let second = Data([0x01, 0x81]) + Data(repeating: 0x55, count: 131_072)
        var stream = Data([0xff, 0, 0, 0, 1, 9, 0x10, 0, 0, 1])
        stream.append(first)
        stream.append(contentsOf: [0, 0, 0, 0, 1])
        stream.append(second)
        stream.append(contentsOf: [0, 0])
        let unit = try #require(DesktopFrame(stream.dropFirst()))
        let size = CGSize(width: 3840, height: 2160)
        var format: CMVideoFormatDescription?
        // Dependent slices cannot be used before an IDR establishes the format.
        #expect(try unit.makeSample(format: &format, size: size) == nil)
        format = try CMVideoFormatDescription(videoCodecType: .h264, width: 3840, height: 2160)
        let sample = try #require(unit.makeSample(format: &format, size: size))
        let block = try #require(sample.dataBuffer)
        let actual = try block.dataBytes()
        let expected = Data([0, 0, 0, 9]) + first + Data([0, 2, 0, 2]) + second
        #expect(actual == expected)
    }

    @Test func rejectsMalformedAnnexBUnits() {
        for bytes: [UInt8] in [
            [0, 0, 0, 0, 0], [0, 1, 0x41, 1, 1], [1, 0, 0, 1, 0x41, 1],
            [0, 0, 1, 0, 0, 1, 0x41, 1], [0, 0, 1, 0x41, 1, 0, 0, 1],
            [0, 0, 1, 0x41, 0, 0], [0, 0, 1, 0x65, 1, 0, 0, 1, 0x41, 1]
        ] {
            #expect(DesktopFrame(Data(bytes)) == nil)
        }
    }
}
