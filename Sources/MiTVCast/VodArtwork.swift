import CastCore
import Foundation
import Observation

struct VodEnrichment: Equatable, Sendable {
    let backdrop: URL?
    let poster: URL?
    let logo: URL?
    let overview: String
    let rating: Double?
}

@MainActor @Observable
final class VodArtwork {
    private static let enabled = "VodTMDBConfigured"
    private(set) var configured = UserDefaults.standard.bool(forKey: enabled)
    private(set) var revision = 0
    private(set) var warning: String?
    @ObservationIgnored private var credential: String?
    private var results = [VodTMDB.Query: VodEnrichment?]()

    /// Cards reuse matches made while browsing a title. Scrolling past a
    /// hundred posters should not send a hundred title searches to TMDB.
    func poster(for item: VodTitle) -> URL? {
        guard configured, let query = VodTMDB.Query(title: item.title, year: item.year, movie: item.movie),
              let cached = results[query] else { return nil }
        return cached?.poster
    }

    func lookup(title: String, year: Int?, movie: Bool) async -> VodEnrichment? {
        guard configured, warning == nil, !Task.isCancelled,
              let query = VodTMDB.Query(title: title, year: year, movie: movie) else { return nil }
        if let result = results[query] { return result }
        let generation = revision
        do {
            if credential == nil {
                let value = try await VodArtworkKeychain.shared.read()
                guard revision == generation, !Task.isCancelled else { return nil }
                credential = value
            }
            guard let credential else { return nil }
            let result = try await VodTMDB.lookup(query, credential: credential)
            guard revision == generation, !Task.isCancelled else { return nil }
            if results.count >= 256 { results.removeAll(keepingCapacity: true) }
            results[query] = .some(result)
            return result
        } catch let error as VodArtworkError {
            if generation == revision && !Task.isCancelled { warning = error.localizedDescription }
        } catch { /* A transient network error leaves the source's own artwork in place. */ }
        return nil
    }

    func setCredential(_ input: String?) async throws {
        let value = input?.trimmingCharacters(in: .whitespacesAndNewlines)
        if let value { try await VodTMDB.validate(value) }
        try Task.checkCancellation()
        try await VodArtworkKeychain.shared.write(value)
        credential = value
        configured = value != nil
        UserDefaults.standard.set(configured, forKey: Self.enabled)
        warning = nil
        reset()
    }

    func reset() {
        results.removeAll()
        revision += 1
    }
}

enum VodArtworkError: LocalizedError {
    case keychain, authentication

    var errorDescription: String? {
        switch self {
        case .keychain: return "无法访问钥匙串。请解锁登录钥匙串后重新保存。"
        case .authentication: return "TMDB 凭证无效，请检查后重试。"
        }
    }
}

enum VodTMDB {
    struct Query: Hashable, Sendable {
        let title: String
        let year: Int
        let movie: Bool
        var kind: String { movie ? "movie" : "tv" }

        init?(title: String, year: Int?, movie: Bool) {
            // Missing years and ambiguous remakes use the original poster.
            let text = title.trimmingCharacters(in: .whitespacesAndNewlines)
            guard let year, (1880...2100).contains(year), text.utf8.count <= 480,
                  !text.isEmpty, !text.contains("://"), !text.contains("//"), !text.contains("="),
                  !text.contains("@"), text.rangeOfCharacter(from: .controlCharacters) == nil else { return nil }
            let name = text.replacingOccurrences(of: #"\s*[（(]?\#(year)[）)]?$"#,
                                                 with: "", options: .regularExpression)
            self.title = name.isEmpty ? text : name
            self.year = year
            self.movie = movie
        }
    }

    struct Hit: Decodable {
        let id: Int
        let title, originalTitle, name, originalName, releaseDate, firstAirDate: String?
        let posterPath, backdropPath, overview: String?
        let voteAverage: Double?
        let voteCount: Int?
    }

    struct Images: Decodable {
        struct Entry: Decodable {
            let filePath: String
            let iso6391: String?
            let width, height: Int
        }
        let logos, backdrops: [Entry]
    }

    private static func decoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        return decoder
    }

    static func match(_ query: Query, data: Data) throws -> Hit? {
        struct Search: Decodable { let results: [Hit] }
        func normalize(_ text: String) -> String {
            text.folding(options: [.widthInsensitive, .caseInsensitive], locale: Locale(identifier: "zh_CN"))
                .filter { !$0.isWhitespace && !$0.isPunctuation }
        }
        let wanted = normalize(query.title)
        guard !wanted.isEmpty else { return nil }
        let matches = try decoder().decode(Search.self, from: data).results.filter { hit in
            let date = query.movie ? hit.releaseDate : hit.firstAirDate
            let names = query.movie ? [hit.title, hit.originalTitle] : [hit.name, hit.originalName]
            return hit.id > 0 && date?.prefix(5) == "\(query.year)-" &&
                names.compactMap { $0 }.contains { normalize($0) == wanted }
        }
        return matches.count == 1 ? matches[0] : nil
    }

    static func enrich(_ hit: Hit, images: Data?) -> VodEnrichment {
        func url(_ path: String?, _ size: String) -> URL? {
            guard let path, path.range(of: #"^/[A-Za-z0-9_-]{1,128}\.(jpg|png|webp)$"#,
                                       options: .regularExpression) != nil else { return nil }
            return URL(string: "https://image.tmdb.org/t/p/" + size + path)
        }
        let art = images.flatMap { try? decoder().decode(Images.self, from: $0) }
        let wide = art?.backdrops.first { $0.iso6391 == nil && (1600...2560).contains($0.width)
            && (900...1440).contains($0.height) && Double($0.width) / Double($0.height) > 1.5 }
        let logo = art?.logos.first { $0.iso6391 == "zh" } ?? art?.logos.first { $0.iso6391 == "en" }
        let rating = hit.voteAverage.flatMap { $0 > 0 && $0 <= 10 && (hit.voteCount ?? 0) > 0 ? $0 : nil }
        return VodEnrichment(backdrop: url(wide?.filePath, "original") ?? url(hit.backdropPath, "w1280"),
                             poster: url(hit.posterPath, "w500"), logo: url(logo?.filePath, "w500"),
                             overview: String((hit.overview ?? "").prefix(2000)), rating: rating)
    }

    static func lookup(_ query: Query, credential: String) async throws -> VodEnrichment? {
        let parameters = [URLQueryItem(name: "query", value: query.title),
                          URLQueryItem(name: "language", value: "zh-CN"),
                          URLQueryItem(name: query.movie ? "primary_release_year" : "first_air_date_year",
                                       value: String(query.year))]
        let data = try await fetch("search/" + query.kind, credential, parameters)
        guard let hit = try match(query, data: data) else { return nil }
        let images = try? await fetch("\(query.kind)/\(hit.id)/images", credential, [
            URLQueryItem(name: "include_image_language", value: "zh,en,null")
        ])
        try Task.checkCancellation()
        return enrich(hit, images: images)
    }

    static func validate(_ credential: String) async throws {
        struct Validation: Decodable { let success: Bool }
        let data = try await fetch("authentication", credential, [])
        guard try decoder().decode(Validation.self, from: data).success else { throw VodArtworkError.authentication }
    }

    static func request(_ path: String, _ credential: String, _ items: [URLQueryItem]) throws -> URLRequest {
        guard credential.range(of: #"^[a-zA-Z0-9_.-]{16,2048}$"#, options: .regularExpression) != nil,
              credential.rangeOfCharacter(from: .controlCharacters) == nil else { throw VodArtworkError.authentication }
        var components = URLComponents(string: "https://api.themoviedb.org/3/")!
        components.path += path
        let key = credential.count == 32 && credential.allSatisfy(\.isHexDigit)
        let query = key ? items + [URLQueryItem(name: "api_key", value: credential)] : items
        if !query.isEmpty {
            components.queryItems = query
            components.percentEncodedQuery = components.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        }
        guard let url = components.url else { throw OnlineError.invalidURL }
        var request = URLRequest(url: url)
        if !key { request.setValue("Bearer " + credential, forHTTPHeaderField: "Authorization") }
        return request
    }

    /// Keep authentication confined to TMDB. The shared image loader and
    /// subscription client never receive the credential or authenticated URL.
    private static func fetch(_ path: String, _ credential: String, _ items: [URLQueryItem]) async throws -> Data {
        let request = try request(path, credential, items)
        try Task.checkCancellation()
        let (bytes, raw) = try await session.bytes(for: request)
        defer { bytes.task.cancel() }
        guard let response = raw as? HTTPURLResponse, response.url == request.url else { throw OnlineError.network }
        if response.statusCode == 401 { throw VodArtworkError.authentication }
        let limit = 1024 * 1024
        guard response.statusCode == 200, response.expectedContentLength <= limit else { throw OnlineError.network }
        var data = Data()
        for try await byte in bytes {
            guard data.count < limit else { throw OnlineError.tooLarge }
            data.append(byte)
        }
        return data
    }

    private static let session: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.httpShouldSetCookies = false
        config.httpMaximumConnectionsPerHost = 3
        config.timeoutIntervalForRequest = 5
        config.timeoutIntervalForResource = 8
        return URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
    }()

    private final class NoRedirect: NSObject, URLSessionTaskDelegate {
        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest) async -> URLRequest? { nil }
    }
}
