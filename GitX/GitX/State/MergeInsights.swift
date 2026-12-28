import Foundation
import Observation

@Observable @MainActor
final class MergeInsights {
    struct Input: Equatable {
        let path: String
        let branches: [GitBranch]
        let project: GitHubProject?
        let refresh: Int
    }

    private(set) var byBranch: [String: BranchMerge] = [:]
    private(set) var layout = VirtualMergeLayout()
    private(set) var loading = false
    private(set) var offline = false
    var revealHidden = false
    var refresh = 0
    private var generation = 0
    private var lastRefresh = 0

    func info(for branch: GitBranch) -> BranchMerge? {
        if !branch.isRemote { return byBranch[branch.localName] }
        guard branch.remoteName == "origin", let info = byBranch[branch.remoteBranchName],
              info.state == .merged, info.record?.head == branch.tipOID else { return nil }
        return info
    }

    func updateGraph(rows: [CommitGraphRow], showLines: Bool) {
        layout = VirtualMergeLayout(rows: rows, merges: Array(byBranch.values), showLines: showLines)
    }

    func load(_ input: Input, model: RepositoryWorkspaceModel, client: GitHubMergeRecords = .shared) async {
        generation += 1
        let token = generation
        byBranch = [:]
        layout = VirtualMergeLayout()
        offline = false
        loading = !input.branches.isEmpty
        guard loading else { return }
        defer { if generation == token { loading = false } }
        let analyzer = BranchMergeAnalysis(path: input.path, branches: input.branches)
        let native = await analyzer.native()
        guard !Task.isCancelled, generation == token else { return }
        byBranch = native
        guard let project = input.project else { return }
        let response = await client.load(project, force: input.refresh != lastRefresh)
        guard !Task.isCancelled, generation == token else { return }
        lastRefresh = input.refresh
        let merges = await analyzer.analyze(response.records, native: native)
        guard !Task.isCancelled, generation == token else { return }
        byBranch = merges
        offline = response.offline
        updateGraph(rows: model.graphRows, showLines: model.mergeOptions.lines)
    }
}
