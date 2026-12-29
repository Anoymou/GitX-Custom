import Foundation
import Testing
@testable import GitX

struct MergeInsightTests {
    let root = FileManager.default.temporaryDirectory.appending(path: "gitx-merges-\(UUID())")

    @discardableResult
    private func git(_ args: String...) async throws -> String {
        try await GitRunner.shared.run(args: args, in: root.path).stdout.trimmingCharacters(in: .newlines)
    }

    private func add(_ name: String) async throws {
        try name.write(to: root.appending(path: name), atomically: true, encoding: .utf8)
        try await git("add", name)
        try await git("commit", "-m", name)
    }

    private func prepare(_ count: Int = 3) async throws -> String {
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try await git("init", "-b", "main")
        try await git("config", "user.name", "Test")
        try await git("config", "user.email", "test@example.invalid")
        try await git("config", "commit.gpgsign", "false")
        try await git("config", "core.hooksPath", ".git/no-hooks")
        try await add("base")
        try await git("switch", "-c", "feature")
        for i in 1...count { try await add("part\(i)") }
        let tip = try await git("rev-parse", "HEAD")
        try await git("switch", "main")
        return tip
    }

    private func record(_ head: String, _ base: String, _ result: String) -> MergeRecord {
        MergeRecord(repository: "owner/repo", number: 21, source: "feature", target: "main",
                    head: head, base: base, result: result, mergedAt: "2026-01-01T12:00:00Z")
    }

    private func analyze(_ records: [MergeRecord]) async throws -> BranchMerge? {
        let context = BranchMergeAnalysis(path: root.path, branches: try await GitService.branches(at: root.path))
        return await context.analyze(records, native: context.native())["feature"]
    }

    @Test func squashNeedsEvidenceAndPinsOriginalHeadAfterNewWork() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        let head = try await prepare()
        let base = try await git("rev-parse", "main")
        try await git("merge", "--squash", "feature")
        try await git("commit", "-m", "Combined (#21)")
        let result = try await git("rev-parse", "main")
        let pr = record(head, base, result)
        #expect(try await analyze([]) == nil)
        let match = try #require(try await analyze([pr]))
        #expect(match.method == .squash && match.state == .merged && match.commitCount == 3)
        #expect(match.virtual && match.record?.head == head)
        try await add("later")
        try await git("switch", "feature")
        try await add("more")
        let advanced = try #require(try await analyze([pr]))
        #expect(advanced.state == .advanced)
        let rows = CommitGraphLayout.build(commits: try await GitService.commitLog(at: root.path))
        let layout = VirtualMergeLayout(rows: rows, merges: [advanced])
        #expect(layout.segments[result]?.count == 1 && layout.segments[head]?.count == 1)
        let current = try await git("rev-parse", "HEAD")
        #expect(layout.segments[current] == nil)
        #expect(rows.first { $0.id == result }?.commit.parents == [base])
        let hidden = VirtualMergeLayout(rows: rows, merges: [advanced], showLines: false)
        #expect(hidden.segments.isEmpty && hidden.badges[result] != nil)
        #expect(VirtualMergeLayout(rows: rows.filter { $0.id != head }, merges: [advanced]).segments.isEmpty)
        try await git("switch", "main")
        try await git("branch", "-f", "feature", base)
        try await git("switch", "feature")
        try await add("unrelated")
        #expect(try await analyze([pr])?.state == .unverified)
        #expect(try await git("status", "--porcelain") == "")
    }

    @Test func rebaseMatchesPatchesAndOrdinaryMergeKeepsRealEdges() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        let head = try await prepare(2)
        try await add("on-main")
        let base = try await git("rev-parse", "HEAD")
        try await git("cherry-pick", "feature~1", "feature")
        let rebased = try await git("rev-parse", "HEAD")
        let info = try #require(try await analyze([record(head, base, rebased)]))
        #expect(info.method == .rebase && info.virtual)
        try await git("merge", "--no-ff", "feature", "-m", "merged")
        let result = try await git("rev-parse", "HEAD")
        #expect(try await analyze([])?.method == .native)
        let normal = try #require(try await analyze([record(head, rebased, result)]))
        #expect(normal.method == .merge && !normal.virtual)
        try await git("branch", "-f", "feature", "main")
        let fastForwarded = try #require(try await analyze([record(head, rebased, result)]))
        #expect(fastForwarded.state == .merged && fastForwarded.method == .merge)
        try await git("switch", "feature")
        try await add("after-merge")
        let advanced = try #require(try await analyze([record(head, rebased, result)]))
        #expect(advanced.state == .advanced && advanced.method == .merge)
    }

    @Test func singleCommitIsAmbiguousAndWrongTargetStaysUnverified() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        let head = try await prepare(1)
        let base = try await git("rev-parse", "main")
        try await git("merge", "--squash", "feature")
        try await git("commit", "-m", "combined")
        let result = try await git("rev-parse", "main")
        let pr = record(head, base, result)
        #expect(try await analyze([pr])?.method == .unspecified)
        try await git("switch", "feature")
        try await git("branch", "-f", "main", base)
        let unknown = try #require(try await analyze([pr]))
        #expect(unknown.state == .unverified && !unknown.virtual)
    }

    @Test func overlappingLinksUseDistinctLanesAndRespectVisibleRows() throws {
        let commits = (0..<6).map { i in
            GitCommit(hash: "\(i)", shortHash: "\(i)", parents: [], authorName: "", authorEmail: "",
                      authorDate: Date(), subject: "", body: "", refs: [])
        }
        let rows = CommitGraphLayout.build(commits: commits)
        let links = [record("3", "base", "0"), record("1", "base", "4")].map {
            BranchMerge(state: .merged, method: .squash, target: "main", record: $0, commitCount: 2)
        }
        let layout = VirtualMergeLayout(rows: rows, merges: links)
        let middle = try #require(layout.segments["2"])
        #expect(Set(middle.map(\.lane)).count == 2)
        #expect(middle.allSatisfy { $0.part == .middle })
        #expect(layout.segments["0"]?.first?.part == .top)
        #expect(layout.segments["4"]?.first?.part == .bottom)
        #expect(layout.segments["5"] == nil)
        #expect(rows.allSatisfy { $0.commit.parents.isEmpty && $0.incomingEdges.isEmpty })
    }

    @Test func remoteOnlySourceStillSupportsGraph() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        let head = try await prepare()
        let base = try await git("rev-parse", "main")
        try await git("merge", "--squash", "feature")
        try await git("commit", "-m", "combined")
        let pr = record(head, base, try await git("rev-parse", "main"))
        try await git("remote", "add", "origin", "https://github.com/owner/repo.git")
        try await git("update-ref", "refs/remotes/origin/feature", head)
        try await git("branch", "-D", "feature")
        #expect(try await analyze([pr])?.method == .squash)
    }

    @Test func acceptsOnlyVerifiedGitHubRepositoriesAndMergedRecords() throws {
        let project = try #require(GitHubProject("git@github.com:Owner/Repo.git"))
        #expect(project.name == "owner/repo")
        #expect(GitHubProject("https://github.com/Owner/Repo/") == project)
        #expect(GitHubProject("ssh://git@github.com/owner/repo.git") == project)
        for bad in ["https://github.com.evil.invalid/org/repo", "https://github.com/org/repo/pulls",
                    "file:///repo", "https://github.com/o/../", "https://github.com/o/r?token=test"] {
            #expect(GitHubProject(bad) == nil)
        }
        let sha = String(repeating: "b", count: 40)
        let json = """
        [{"number":21,"merged_at":"2026-01-01","merge_commit_sha":"\(sha)",
          "base":{"ref":"main","sha":"\(sha)","repo":{"full_name":"owner/repo"}},
          "head":{"ref":"feature","sha":"\(sha)","repo":{"full_name":"Owner/Repo"}}}]
        """
        #expect(try project.records(from: Data(json.utf8)).count == 1)
        for invalid in [json.replacingOccurrences(of: "Owner/Repo", with: "fork/repo"),
                        json.replacingOccurrences(of: "\"2026-01-01\"", with: "null"),
                        json.replacingOccurrences(of: sha, with: "--invalid")] {
            #expect(try project.records(from: Data(invalid.utf8)).isEmpty)
        }
        let legacy = try JSONDecoder().decode(AppSettings.self, from: Data("{}".utf8))
        #expect(legacy.mergeDisplay.enabled && legacy.mergeDisplay.lines && !legacy.mergeDisplay.hideMerged)
        var settings = legacy
        settings.mergeDisplay.lines = false
        let data = try JSONEncoder().encode(settings)
        #expect(try JSONDecoder().decode(AppSettings.self, from: data).mergeDisplay == settings.mergeDisplay)
    }

    @Test func offlineCacheIsScopedToTheRepository() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        struct Cache: Codable { let date: Date; let records: [MergeRecord] }
        let pr = record(String(repeating: "a", count: 40), String(repeating: "b", count: 40), String(repeating: "c", count: 40))
        let cache = Cache(date: .distantPast, records: [pr])
        try JSONEncoder().encode(cache).write(to: root.appending(path: "owner+repo.json"))
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [OfflineMergeProtocol.self]
        let client = GitHubMergeRecords(directory: root, session: URLSession(configuration: config))
        let project = try #require(GitHubProject("https://github.com/owner/repo"))
        let response = await client.load(project)
        #expect(response.offline && response.records == [pr])
        let other = try #require(GitHubProject("https://github.com/owner/other"))
        #expect(await client.load(other).records.isEmpty)
    }
}

private final class OfflineMergeProtocol: URLProtocol {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func startLoading() { client?.urlProtocol(self, didFailWithError: URLError(.notConnectedToInternet)) }
    override func stopLoading() {}
}
