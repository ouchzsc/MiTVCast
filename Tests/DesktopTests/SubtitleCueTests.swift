import Foundation
import Testing
@testable import MiTVCast

struct SubtitleCueTests {
    @Test func splitUTF8CRLFAndMarkup() {
        let input = "\u{feff}1\r\n00:00:01,005 --> 00:00:03,250 X1:1 X2:2\r\n"
            + ##"{\an8\i1}<font color="#ffffff"><i>你好，🌍！</i></font>"## + "\r\n"
            + #"<b>一 &amp; 二</b>\N三\h四<br />&lt;五&gt; < 6"# + "\r\n \t\r\n"
        var cues = SubtitleCues()
        for byte in input.utf8 { cues.append(Data([byte])) }
        #expect(cues.text(at: 1.004) == nil)
        #expect(cues.text(at: 1.005) == "你好，🌍！\n一 & 二\n三 四\n<五> < 6")
        #expect(cues.text(at: 3.249) != nil)
        #expect(cues.text(at: 3.25) == nil)
    }

    @Test func overlapsAndDuplicateCaptions() {
        var cues = SubtitleCues()
        cues.append(Data("""
        1
        00:00:00,000 --> 00:00:05,000
        外层

        2
        00:00:01,000 --> 00:00:02,000
        内层

        3
        00:00:01,200 --> 00:00:03,000
        <u>内层</u>

        4
        00:00:06,000 --> 00:00:07,000
        下一条
        """.utf8))
        #expect(cues.text(at: 0) == "外层")
        #expect(cues.text(at: 1.25) == "外层\n内层")
        #expect(cues.text(at: 2.5) == "外层\n内层")
        #expect(cues.text(at: 3) == "外层")
        #expect(cues.text(at: 5) == nil)
        cues.finish()
        cues.finish()
        #expect(cues.text(at: 6) == "下一条")
        #expect(cues.text(at: 7) == nil)
    }

    @Test func malformedBlocksDoNotPoisonLaterCaptions() {
        var cues = SubtitleCues()
        for bad in ["00:60:00,000", "00:00:62,000", "00:00:00,0000", "NaN", "00:00:02,000",
                    String(repeating: "9", count: 80) + ":00:00,000"] {
            cues.append(Data("1\n\(bad) --> 00:00:02,000\n错误\n\n".utf8))
        }
        cues.append(Data("1\n00:00:00,000 --> 00:00:02,000\n".utf8))
        cues.append(Data([0xff, 10, 10]))
        cues.append(Data("2\n00:00:00,000 --> 00:00:02,000\n{\\an8}<i></i>\n\n".utf8))
        cues.append(Data("-00:00:00.500 --> 00:00:01.000\r正确\r第二行\r\r".utf8))
        #expect(cues.text(at: .infinity) == nil)
        #expect(cues.text(at: .nan) == nil)
        #expect(cues.text(at: -1) == nil)
        #expect(cues.text(at: 0) == "正确\n第二行")
        #expect(cues.text(at: 1) == nil)
    }

    @Test func oversizedBlocksAreDiscardedUntilNextBoundary() {
        var cues = SubtitleCues()
        let header = "00:00:00,000 --> 00:00:01,000\n"
        cues.append(Data((header + String(repeating: "大", count: 2000) + "\n\n").utf8))
        cues.append(Data(repeating: 65, count: 1_000_000))
        cues.append(Data(("\n" + header + "尾部\n\n" + header + "正常字幕\n\n").utf8))
        #expect(cues.text(at: 0) == "正常字幕")
    }

    @Test func boundedQueueRecoversAsOldCuesExpire() {
        var cues = SubtitleCues()
        let first = "00:00:00,000 --> 00:00:01,000\n"
        for index in 0..<512 {
            let text = "\(index)" + String(repeating: "字", count: 50)
            cues.append(Data((first + text + "\n\n").utf8))
        }
        cues.append(Data("00:00:02,000 --> 00:00:03,000\n过量\n\n".utf8))
        let display = cues.text(at: 0)
        #expect(display?.hasPrefix("0字") == true)
        #expect((display?.utf8.count ?? 0) <= 4096)
        #expect(cues.text(at: 1) == nil)
        cues.append(Data(String(repeating: first + "迟到\n\n", count: 600).utf8))
        cues.append(Data("00:00:02,000 --> 00:00:03,000\n恢复\n\n".utf8))
        #expect(cues.text(at: 2) == "恢复")
    }
}
