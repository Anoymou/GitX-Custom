import AppKit
import Foundation
import SwiftUI
import Testing
@testable import GitX

struct StageTrackedTests {
    private let root = FileManager.default.temporaryDirectory
        .appendingPathComponent("GitX-stage-tracked-\(UUID().uuidString)")
    private var path: String { root.appendingPathComponent("repo").path }

    @discardableResult
    private func git(_ args: String...) async throws -> String {
        try await GitRunner.shared.run(args: args, in: path).stdout
    }

    private func write(_ name: String, _ text: String) throws {
        let url = URL(fileURLWithPath: path).appendingPathComponent(name)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: url, atomically: true, encoding: .utf8)
    }

    private func prepare() async throws {
        try write("tracked.txt", "base\n")
        try write("remove-me.txt", "gone\n")
        try write("-file [1].txt", "special\n")
        try write("secret.env", "base-secret\n")
        try write("private-dir/config.txt", "base-config\n")
        try await git("init", "-b", "main")
        try await git("config", "user.name", "Tester")
        try await git("config", "user.email", "tester@example.invalid")
        try await git("config", "commit.gpgsign", "false")
        try await git("config", "core.hooksPath", ".git/no-hooks")
        try await git("add", "-A")
        try await git("commit", "-m", "base")
    }

    @Test func stagesModificationsDeletionsAndSpecialPathsWhileRespectingProtectionAndUntracked() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        try await prepare()

        try write("tracked.txt", "updated\n")
        try FileManager.default.removeItem(atPath: path + "/remove-me.txt")
        try write("-file [1].txt", "special updated\n")
        try write("debug.log", "untracked debug\n")
        try write("secret.env", "changed-secret\n")
        try write("private-dir/config.txt", "changed-config\n")

        let protectedPaths: Set<String> = ["secret.env", "private-dir/"]
        let status = try await GitService.workingChanges(at: path)
        let review = StageTrackedReview.evaluate(
            changes: status.changes,
            protectedPaths: protectedPaths,
            filterQuery: "tracked",
            branch: status.branch,
            head: status.headOID,
            isDetachedHead: status.isDetachedHead
        )

        #expect(Set(review.modifiedFiles.map(\.path)) == ["tracked.txt", "-file [1].txt"])
        #expect(review.deletedFiles.map(\.path) == ["remove-me.txt"])
        #expect(Set(review.protectedFiles.map(\.path)) == ["secret.env", "private-dir/config.txt"])
        #expect(review.untrackedFiles.map(\.path) == ["debug.log"])
        #expect(review.conflictedFiles.isEmpty)
        #expect(Set(review.hiddenToStagePaths) == ["-file [1].txt", "remove-me.txt"])
        #expect(review.canStage)

        try await GitService.stageTrackedFiles(at: path, review: review, protectedPaths: protectedPaths)

        let after = try await GitService.workingChanges(at: path)
        let byPath = Dictionary(uniqueKeysWithValues: after.changes.map { ($0.path, $0) })
        #expect(byPath["tracked.txt"]?.isStaged == true && byPath["tracked.txt"]?.isUnstaged == false)
        #expect(byPath["-file [1].txt"]?.isStaged == true && byPath["-file [1].txt"]?.isUnstaged == false)
        #expect(byPath["remove-me.txt"]?.indexKind == .deleted && byPath["remove-me.txt"]?.isUnstaged == false)
        #expect(byPath["debug.log"]?.isUntracked == true && byPath["debug.log"]?.isStaged == false)
        #expect(byPath["secret.env"]?.isStaged == false && byPath["secret.env"]?.isUnstaged == true)
        #expect(byPath["private-dir/config.txt"]?.isStaged == false && byPath["private-dir/config.txt"]?.isUnstaged == true)
    }

    @Test func rejectsStaleSnapshotWhenWorkspaceBranchOrProtectionChanges() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        try await prepare()

        try write("tracked.txt", "v2\n")
        let status = try await GitService.workingChanges(at: path)
        let review = StageTrackedReview.evaluate(
            changes: status.changes,
            protectedPaths: [],
            filterQuery: "",
            branch: status.branch,
            head: status.headOID,
            isDetachedHead: status.isDetachedHead
        )

        // External untracked file invalidates snapshot
        try write("debug.log", "new\n")
        await #expect(throws: GitError.self) {
            try await GitService.stageTrackedFiles(at: path, review: review, protectedPaths: [])
        }
        #expect(try await git("diff", "--cached", "--name-only") == "")

        // Restored status, then branch switch invalidates snapshot
        try FileManager.default.removeItem(atPath: path + "/debug.log")
        try await git("switch", "-c", "other")
        await #expect(throws: GitError.self) {
            try await GitService.stageTrackedFiles(at: path, review: review, protectedPaths: [])
        }
        #expect(try await git("diff", "--cached", "--name-only") == "")

        // Back on main, protection change prevents staging
        try await git("switch", "main")
        await #expect(throws: GitError.self) {
            try await GitService.stageTrackedFiles(at: path, review: review, protectedPaths: ["tracked.txt"])
        }
        #expect(try await git("diff", "--cached", "--name-only") == "")
    }

    @Test @MainActor func linksWithFilteredCommitReviewAndPreservesDrafts() async throws {
        defer { try? FileManager.default.removeItem(at: root) }
        try await prepare()

        try write("tracked.txt", "changed\n")
        try FileManager.default.removeItem(atPath: path + "/remove-me.txt")
        try write("debug.log", "stay untracked\n")
        try write("secret.env", "protected\n")

        let store = AppStore(persistence: RepoStorePersistence(baseDirectory: root.appendingPathComponent("store")))
        store.settings.changesViewMode = .staging
        let model = RepositoryWorkspaceModel(repository: SavedRepository(name: "Test", path: path), appStore: store)
        defer { model.stopWatching() }
        await model.refreshStatusAndChanges()

        model.createChangeList(
            name: "private",
            comment: "",
            accentIndex: 0,
            setActive: false,
            excludeFromCommit: true,
            initialPaths: ["secret.env"]
        )
        model.commitSummary = "keep summary"
        model.commitBody = "keep body"
        model.fileFilterText = "tracked"

        // Cancel & Show All preserve index and drafts
        model.requestStageTracked()
        let first = try #require(model.pendingStageTracked)
        #expect(first.hiddenToStagePaths == ["remove-me.txt"])
        model.pendingStageTracked = nil
        #expect(model.commitSummary == "keep summary" && model.commitBody == "keep body")
        #expect(try await git("diff", "--cached", "--name-only") == "")

        model.requestStageTracked()
        #expect(model.pendingStageTracked != nil)
        model.showAllStageTrackedFiles()
        #expect(model.pendingStageTracked == nil && model.fileFilterText.isEmpty)
        #expect(model.commitSummary == "keep summary" && model.commitBody == "keep body")
        #expect(try await git("diff", "--cached", "--name-only") == "")

        // Confirm with active filter recomputes P0-A-01 hidden commit review immediately
        model.fileFilterText = "tracked"
        model.requestStageTracked()
        let review = try #require(model.pendingStageTracked)
        await model.confirmStageTracked(review)
        #expect(model.pendingStageTracked == nil && model.errorMessage == nil)
        #expect(model.commitSummary == "keep summary" && model.commitBody == "keep body")
        #expect(model.filteredCommitReview?.hiddenPaths == ["remove-me.txt"])
        #expect(Set(model.stagedFiles.map(\.path)) == ["tracked.txt"])

        let untracked = try await git("ls-files", "--others", "--exclude-standard")
        #expect(untracked.trimmingCharacters(in: .whitespacesAndNewlines) == "debug.log")
    }

    @Test func reviewMarksOnlyUntrackedOrProtectedAsNonStageable() {
        let untracked = GitFileChange(
            path: "debug.log", oldPath: nil, indexKind: nil, workTreeKind: .untracked,
            isStaged: false, isUnstaged: false, isUntracked: true, isConflicted: false
        )
        let guarded = GitFileChange(
            path: "private-dir/local.env", oldPath: nil, indexKind: nil, workTreeKind: .modified,
            isStaged: false, isUnstaged: true, isUntracked: false, isConflicted: false
        )
        let review = StageTrackedReview.evaluate(
            changes: [untracked, guarded],
            protectedPaths: ["private-dir/"],
            filterQuery: "",
            branch: "main",
            head: "1111111111111111111111111111111111111111",
            isDetachedHead: false
        )
        #expect(!review.canStage)
        #expect(review.hasAnythingToReview)
        #expect(review.excludedCount == 2)
        #expect(review.protectedFiles.map(\.path) == ["private-dir/local.env"])
        #expect(review.untrackedFiles.map(\.path) == ["debug.log"])
    }

    @Test @MainActor func stageTrackedReviewSheetFitsShortAndLongLists() {
        defer { try? FileManager.default.removeItem(at: root) }
        let store = AppStore(persistence: RepoStorePersistence(baseDirectory: root.appendingPathComponent("store")))
        let model = RepositoryWorkspaceModel(repository: SavedRepository(name: "Test", path: path), appStore: store)

        let shortReview = StageTrackedReview.evaluate(
            changes: [
                GitFileChange(path: "a.swift", oldPath: nil, indexKind: nil, workTreeKind: .modified,
                              isStaged: false, isUnstaged: true, isUntracked: false, isConflicted: false),
                GitFileChange(path: "debug.log", oldPath: nil, indexKind: nil, workTreeKind: .untracked,
                              isStaged: false, isUnstaged: false, isUntracked: true, isConflicted: false)
            ],
            protectedPaths: [],
            filterQuery: "missing",
            branch: "main",
            head: "abc",
            isDetachedHead: false
        )
        let longChanges = (0..<100).map { i in
            GitFileChange(path: String(repeating: "nested/", count: 6) + "file_\(i).swift",
                          oldPath: nil, indexKind: nil, workTreeKind: .modified,
                          isStaged: false, isUnstaged: true, isUntracked: false, isConflicted: false)
        }
        let longReview = StageTrackedReview.evaluate(
            changes: longChanges,
            protectedPaths: [],
            filterQuery: "missing",
            branch: "main",
            head: "abc",
            isDetachedHead: false
        )

        for language in AppLanguage.allCases {
            for scheme in [ColorScheme.light, .dark] {
                for review in [shortReview, longReview] {
                    let sheet = StageTrackedReviewSheet(model: model, review: review)
                        .environment(\.appLanguage, language)
                        .environment(\.colorScheme, scheme)
                    let size = NSHostingView(rootView: sheet).fittingSize
                    #expect(size.width == 500 && size.height >= 260 && size.height <= 500)
                }
            }
        }
    }
}
