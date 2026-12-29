import Foundation

struct BranchMerge: Hashable, Sendable {
    enum State { case merged, advanced, unverified }
    enum Method: String { case native = "Git", merge = "Merge", squash = "Squash", rebase = "Rebase", unspecified = "PR" }

    let state: State
    let method: Method
    let target: String
    let record: MergeRecord?
    let commitCount: Int?

    var virtual: Bool {
        state != .unverified && (method == .squash || method == .rebase || method == .unspecified)
    }
}

/// All checks use immutable object IDs. No checkout, fetch, rewrite or branch deletion.
struct BranchMergeAnalysis: Sendable {
    let path: String
    let branches: [GitBranch]

    private func git(_ args: String...) async -> String? {
        guard !Task.isCancelled, let result = try? await GitRunner.shared.run(
            args: args, in: path, allowFailure: true, extraEnvironment: ["GIT_NO_LAZY_FETCH": "1"]
        ), result.succeeded else { return nil }
        return result.stdout.trimmingCharacters(in: .newlines)
    }

    private func contains(_ tip: String, _ ancestor: String) async -> Bool {
        if tip == ancestor { return true }
        return await git("merge-base", "--is-ancestor", ancestor, tip) != nil
    }

    private func target(_ name: String) -> GitBranch? {
        branches.first { $0.fullRef == "refs/heads/" + name } ??
            branches.first { $0.fullRef == "refs/remotes/origin/" + name }
    }

    func native() async -> [String: BranchMerge] {
        let symbolic = await git("symbolic-ref", "-q", "refs/remotes/origin/HEAD")
        let preferred = symbolic.map { String($0.dropFirst("refs/remotes/origin/".count)) }
        guard let base = [preferred, "main", "master"].compactMap({ $0 }).compactMap(target).first,
              let refs = await git("for-each-ref", "--merged=\(base.tipOID)", "--format=%(objectname)%09%(refname)", "refs/heads")
        else { return [:] }
        let reachable = Set(refs.components(separatedBy: "\n"))
        let name = base.isRemote ? base.remoteBranchName : base.localName
        var result: [String: BranchMerge] = [:]
        for branch in branches where !branch.isRemote && branch.localName != name {
            if reachable.contains(branch.tipOID + "\t" + branch.fullRef) {
                result[branch.localName] = BranchMerge(state: .merged, method: .native, target: name,
                                                       record: nil, commitCount: nil)
            }
        }
        return result
    }

    func analyze(_ records: [MergeRecord], native: [String: BranchMerge]) async -> [String: BranchMerge] {
        var result = native
        let grouped = Dictionary(grouping: records.filter(\.valid), by: \.source)
        // Prefer the local tip, but allow a still-visible origin branch after local deletion.
        for (name, candidates) in grouped {
            if Task.isCancelled { break }
            guard let branch = target(name),
                  let pr = candidates.max(by: { $0.mergedAt < $1.mergedAt }) else { continue }
            let tip = branch.tipOID
            let unknown = BranchMerge(state: .unverified, method: .unspecified, target: pr.target,
                                      record: pr, commitCount: nil)
            guard let base = target(pr.target), await contains(base.tipOID, pr.result),
                  await contains(tip, pr.head),
                  let parents = await git("show", "-s", "--format=%P", pr.result) else {
                if result[name] == nil { result[name] = unknown }
                continue
            }

            let parentIDs = parents.split(separator: " ").map(String.init)
            let count = await git("rev-list", "--count", "\(pr.base)..\(pr.head)").flatMap { Int($0) }
            let method: BranchMerge.Method
            if await contains(pr.result, pr.head) {
                method = parentIDs.count > 1 ? .merge : .native
            } else if parentIDs.count == 1, let count, count > 1, parents == pr.base {
                // A multi-commit PR became exactly one new commit on its recorded base.
                method = .squash
            } else if parentIDs.count == 1, let count, count > 1,
                      await git("rev-list", "--count", "--first-parent", "\(pr.base)..\(pr.result)") == "\(count)",
                      await contains(pr.result, pr.base),
                      let cherry = await git("cherry", pr.result, pr.head, pr.base),
                      cherry.split(separator: "\n").filter({ $0.hasPrefix("- ") }).count == count {
                method = .rebase
            } else {
                // A single rewritten commit alone cannot distinguish Squash from Rebase.
                method = .unspecified
            }
            let isMerged: Bool
            if tip == pr.head {
                isMerged = true
            } else {
                isMerged = await contains(base.tipOID, tip)
            }
            result[name] = BranchMerge(
                state: isMerged ? .merged : .advanced,
                method: method, target: pr.target, record: pr, commitCount: count
            )
        }
        return result
    }
}
