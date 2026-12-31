import Foundation

public struct Renderer: Identifiable, Hashable, Sendable {
    public let name: String
    public let manufacturer: String
    public let model: String
    public let ip: String
    public let localIP: String
    public let controlURL: URL
    public let serviceType: String
    public let receiverID: String?
    public var id: String { controlURL.absoluteString }
    public var isReceiver: Bool { serviceType == "MiTVCast/1" }

    public init(name: String, manufacturer: String, model: String, ip: String,
                localIP: String, controlURL: URL, serviceType: String, receiverID: String? = nil) {
        self.name = name
        self.manufacturer = manufacturer
        self.model = model
        self.ip = ip
        self.localIP = localIP
        self.controlURL = controlURL
        self.serviceType = serviceType
        self.receiverID = receiverID
    }

    public var isXiaomi: Bool {
        guard !isReceiver else { return false }
        let text = "\(manufacturer) \(model) \(name)".lowercased()
        return ["xiaomi", "小米", "redmi", "mitv", "mi tv", "hyperdlna"].contains { text.contains($0) }
    }
}
