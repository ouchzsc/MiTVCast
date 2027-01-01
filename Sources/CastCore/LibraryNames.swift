import Foundation

/// Classify a leaf from the filename stem, without changing the title or ID sent to the player.
enum LibraryNames {
    private static let episodePattern = try! NSRegularExpression(
        pattern: #"(?i)s[0-9]{1,3}[ ._-]*e[0-9]{1,4}(?![0-9])|(?<![a-z0-9])(?:episode|ep|e)[ ._-]*[0-9]{1,4}(?![0-9])|第\s*[0-9零〇一二三四五六七八九十百千两]+\s*[集话話]|^[0-9]{1,3}$"#)
    private static let seasonPattern = try! NSRegularExpression(
        pattern: #"(?i)(?<![a-z0-9])(?:season|s)[ ._-]*[0-9]{1,3}(?![a-z0-9])|第\s*[0-9零〇一二三四五六七八九十百千两]+\s*季"#)
    private static let recordingPattern = try! NSRegularExpression(
        pattern: #"(?i)录屏|屏幕录制|桌面录[像制]|(?<![a-z])(?:screen|desktop)[ ._-]*record|(?<![a-z])obs(?![a-z])|(?:19|20)[0-9]{2}[-_.]?[0-9]{2}[-_.]?[0-9]{2}[ T_-]+[0-9]{2}[:._-]?[0-9]{2}[:._-]?[0-9]{2}"#)
    private static let yearPattern = try! NSRegularExpression(pattern: #"(?<![0-9])(?:19|20)[0-9]{2}(?![0-9])"#)
    private static let extraPattern = try! NSRegularExpression(
        pattern: #"(?i)预告|花絮|特辑|(?<![a-z])(?:trailer|extras?|featurette)(?![a-z])"#)

    static func episode(_ stem: String) -> Bool { matches(episodePattern, stem) }
    static func season(_ name: String) -> Bool { matches(seasonPattern, name) }
    static func recording(_ text: String) -> Bool { matches(recordingPattern, text) }
    static func hasYear(_ stem: String) -> Bool { matches(yearPattern, stem) }
    static func extra(_ stem: String) -> Bool { matches(extraPattern, stem) }

    private static func matches(_ pattern: NSRegularExpression, _ text: String) -> Bool {
        pattern.firstMatch(in: text, range: NSRange(location: 0, length: text.utf16.count)) != nil
    }
}
