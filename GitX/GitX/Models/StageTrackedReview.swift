import Foundation

/// Shared path protection matching for changelist rules (exact file paths and trailing-`/` directory prefixes).
enum PathProtection {
    static func matches(_ path: String, oldPath: String? = nil, protectedPaths: Set<String>) -> Bool {
        guard !protectedPaths.isEmpty else { return false }
        let protectedDirs = protectedPaths.filter { $0.hasSuffix("/") }
        func isProtected(_ candidate: String) -> Bool {
            protectedPaths.contains(candidate) || protectedDirs.contains { candidate.hasPrefix($0) }
        }
        if isProtected(path) { return true }
        if let oldPath, !oldPath.isEmpty, isProtected(oldPath) { return true }
        return false
    }
}

/// A one-shot confirmation snapshot for "Stage Tracked Only" (`git add -u`).
struct StageTrackedReview: Identifiable, Sendable {
    let id = UUID()
    let modifiedFiles: [GitFileChange]
    let deletedFiles: [GitFileChange]
    let protectedFiles: [GitFileChange]
    let untrackedFiles: [GitFileChange]
    let conflictedFiles: [GitFileChange]
    let hiddenToStagePaths: [String]
    let branch: String
    let head: String?
    let isDetachedHead: Bool

    var filesToStage: [GitFileChange] { modifiedFiles + deletedFiles }
    var totalToStageCount: Int { filesToStage.count }
    var excludedCount: Int { protectedFiles.count + untrackedFiles.count + conflictedFiles.count }
    var canStage: Bool { !filesToStage.isEmpty }
    var hasAnythingToReview: Bool { totalToStageCount > 0 || excludedCount > 0 }

    func scopeMatches(_ other: Self) -> Bool {
        modifiedFiles == other.modifiedFiles
            && deletedFiles == other.deletedFiles
            && protectedFiles == other.protectedFiles
            && untrackedFiles == other.untrackedFiles
            && conflictedFiles == other.conflictedFiles
            && branch == other.branch
            && head == other.head
            && isDetachedHead == other.isDetachedHead
    }

    static func evaluate(
        changes: [GitFileChange],
        protectedPaths: Set<String>,
        filterQuery: String,
        branch: String,
        head: String?,
        isDetachedHead: Bool
    ) -> StageTrackedReview {
        var renamedFrom: [String: String] = [:]
        for change in changes {
            if let oldPath = change.oldPath, !oldPath.isEmpty {
                renamedFrom[change.path] = oldPath
            }
        }

        var modified: [GitFileChange] = []
        var deleted: [GitFileChange] = []
        var protected: [GitFileChange] = []
        var untracked: [GitFileChange] = []
        var conflicted: [GitFileChange] = []

        for change in changes {
            if change.isConflicted {
                conflicted.append(change)
            } else if change.isUntracked {
                untracked.append(change)
            } else if change.isUnstaged {
                let oldPath = change.oldPath ?? renamedFrom[change.path]
                if PathProtection.matches(change.path, oldPath: oldPath, protectedPaths: protectedPaths) {
                    protected.append(change)
                } else if change.workTreeKind == .deleted {
                    deleted.append(change)
                } else {
                    modified.append(change)
                }
            }
        }

        let normalizedQuery = filterQuery.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let toStage = modified + deleted
        let hidden = normalizedQuery.isEmpty
            ? []
            : toStage.compactMap { $0.path.lowercased().contains(normalizedQuery) ? nil : $0.path }

        return StageTrackedReview(
            modifiedFiles: modified,
            deletedFiles: deleted,
            protectedFiles: protected,
            untrackedFiles: untracked,
            conflictedFiles: conflicted,
            hiddenToStagePaths: hidden,
            branch: branch,
            head: head,
            isDetachedHead: isDetachedHead
        )
    }
}
