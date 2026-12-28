import Foundation

/// Only the immutable parts of a merged, same-repository PR are retained.
struct MergeRecord: Codable, Hashable, Sendable {
    let repository: String
    let number: Int
    let source: String
    let target: String
    let head: String
    let base: String
    let result: String
    let mergedAt: String

    var url: URL? { URL(string: "https://github.com/\(repository)/pull/\(number)") }

    var valid: Bool {
        number > 0 && !source.isEmpty && !target.isEmpty && source != target && !mergedAt.isEmpty &&
            [head, base, result].allSatisfy { $0.count == 40 && $0.allSatisfy(\.isHexDigit) }
    }
}

struct GitHubProject: Hashable, Sendable {
    let name: String

    init?(_ origin: String?) {
        guard var value = origin else { return nil }
        if value.hasPrefix("git@github.com:") {
            value = "ssh://git@github.com/" + value.dropFirst("git@github.com:".count)
        }
        guard let url = URLComponents(string: value),
              ["https", "ssh", "git"].contains(url.scheme?.lowercased()),
              url.host?.lowercased() == "github.com", url.port == nil,
              url.query == nil, url.fragment == nil else { return nil }
        let parts = url.path.split(separator: "/")
        guard parts.count == 2 else { return nil }
        let owner = String(parts[0])
        let repo = parts[1].hasSuffix(".git") ? String(parts[1].dropLast(4)) : String(parts[1])
        guard [owner, repo].allSatisfy({ part in
            !["", ".", ".."].contains(part) && part.allSatisfy {
                $0.isASCII && ($0.isLetter || $0.isNumber || "-._".contains($0))
            }
        }) else { return nil }
        name = "\(owner)/\(repo)".lowercased()
    }

    func records(from data: Data) throws -> [MergeRecord] {
        struct Pull: Decodable {
            struct Ref: Decodable {
                struct Repo: Decodable { let full_name: String }
                let repo: Repo?
                let ref: String
                let sha: String
            }
            let number: Int
            let merged_at: String?
            let merge_commit_sha: String?
            let head: Ref
            let base: Ref
        }
        return try JSONDecoder().decode([Pull].self, from: data).compactMap { pr in
            guard let date = pr.merged_at, let result = pr.merge_commit_sha,
                  pr.head.repo?.full_name.lowercased() == name,
                  pr.base.repo?.full_name.lowercased() == name else { return nil }
            let record = MergeRecord(repository: name, number: pr.number, source: pr.head.ref, target: pr.base.ref,
                                     head: pr.head.sha, base: pr.base.sha, result: result, mergedAt: date)
            return record.valid ? record : nil
        }
    }
}

actor GitHubMergeRecords {
    static let shared = GitHubMergeRecords()
    struct Response: Sendable {
        let records: [MergeRecord]
        let offline: Bool
    }
    private struct Cache: Codable {
        let date: Date
        let records: [MergeRecord]
    }
    private let directory: URL
    private let session: URLSession
    private var retryAfter: [String: Date] = [:]

    init(directory: URL = URL.cachesDirectory.appending(path: "GitX/MergedPulls"), session: URLSession? = nil) {
        self.directory = directory
        let config = URLSessionConfiguration.ephemeral
        config.urlCredentialStorage = nil
        config.httpCookieStorage = nil
        config.urlCache = nil
        config.timeoutIntervalForResource = 12
        self.session = session ?? URLSession(configuration: config)
    }

    func load(_ project: GitHubProject, force: Bool = false) async -> Response {
        let file = directory.appendingPathComponent(project.name.replacingOccurrences(of: "/", with: "+") + ".json")
        let cache = (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Cache.self, from: $0) }
        let cached = cache?.records.filter { $0.repository == project.name && $0.valid } ?? []
        if !force, let cache, Date().timeIntervalSince(cache.date) < 900 {
            return Response(records: cached, offline: false)
        }
        if !force, let next = retryAfter[project.name], next > Date() {
            return Response(records: cached, offline: true)
        }
        do {
            // Never send a local path, branch name, Git credential or remote URL to the API.
            let url = URL(string: "https://api.github.com/repos/\(project.name)/pulls?state=closed&sort=updated&direction=desc&per_page=100")!
            var request = URLRequest(url: url)
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            request.setValue("GitX", forHTTPHeaderField: "User-Agent")
            let (data, response) = try await session.data(for: request)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw URLError(.badServerResponse) }
            let fresh = try project.records(from: data)
            try Task.checkCancellation()
            let seen = Set(fresh.map(\.number))
            let records = Array((fresh + cached.filter { !seen.contains($0.number) })
                .sorted { $0.mergedAt > $1.mergedAt }.prefix(500))
            retryAfter[project.name] = nil
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            try? JSONEncoder().encode(Cache(date: Date(), records: records)).write(to: file, options: .atomic)
            return Response(records: records, offline: false)
        } catch {
            if !Task.isCancelled { retryAfter[project.name] = Date().addingTimeInterval(120) }
            return Response(records: cached, offline: true)
        }
    }
}
