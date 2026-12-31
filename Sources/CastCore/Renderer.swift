import Foundation

public struct Renderer: Identifiable, Hashable, Sendable {
    public let name: String
    public let manufacturer: String
    public let model: String
    public let ip: String
    public let localIP: String
    public let controlURL: URL
    public let serviceType: String
    public var id: String { controlURL.absoluteString }

    public init(name: String, manufacturer: String, model: String, ip: String,
                localIP: String, controlURL: URL, serviceType: String) {
        self.name = name
        self.manufacturer = manufacturer
        self.model = model
        self.ip = ip
        self.localIP = localIP
        self.controlURL = controlURL
        self.serviceType = serviceType
    }

    public var isXiaomi: Bool {
        let text = "\(manufacturer) \(model) \(name)".lowercased()
        return ["xiaomi", "小米", "redmi", "mitv", "mi tv", "hyperdlna"].contains { text.contains($0) }
    }
}
