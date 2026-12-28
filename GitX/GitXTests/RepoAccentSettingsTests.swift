import Foundation
import Testing
@testable import GitX

struct RepoAccentSettingsTests {
    @Test func defaultsToPerRepositoryAndRespectsEachRepoAccent() {
        let settings = AppSettings(language: .zhHans)
        let repoA = SavedRepository(name: "RepoA", path: "/tmp/a", accentIndex: 0)
        let repoB = SavedRepository(name: "RepoB", path: "/tmp/b", accentIndex: 5)
        let repoNeg = SavedRepository(name: "RepoNeg", path: "/tmp/n", accentIndex: -3)
        let repoOverflow = SavedRepository(name: "RepoOver", path: "/tmp/o", accentIndex: 11)

        #expect(settings.repoAccentMode == .perRepository)
        #expect(settings.fixedRepoAccentIndex == GitXTheme.defaultFixedAccentIndex)
        #expect(settings.resolvedAccentIndex(for: repoA) == 0)
        #expect(settings.resolvedAccentIndex(for: repoB) == 5)
        #expect(settings.resolvedAccentIndex(for: repoNeg) == 3)
        #expect(settings.resolvedAccentIndex(for: repoOverflow) == 3)
    }

    @Test func fixedModeOverridesAllReposAndNormalizesIndex() {
        var settings = AppSettings(
            repoAccentMode: .fixed,
            fixedRepoAccentIndex: 10,
            language: .zhHans
        )
        let repoA = SavedRepository(name: "RepoA", path: "/tmp/a", accentIndex: 0)
        let repoB = SavedRepository(name: "RepoB", path: "/tmp/b", accentIndex: 6)

        #expect(settings.fixedRepoAccentIndex == 2)
        #expect(settings.resolvedAccentIndex(for: repoA) == 2)
        #expect(settings.resolvedAccentIndex(for: repoB) == 2)

        settings.fixedRepoAccentIndex = -5
        #expect(settings.resolvedAccentIndex(for: repoA) == 5)
        #expect(settings.resolvedAccentIndex(for: repoB) == 5)
        #expect(settings.resolvedAccentIndex(for: 7) == 5)
    }

    @Test func decodesLegacySettingsJSONAndRoundTripsNewFields() throws {
        let legacyJSON = """
        {
          "themeMode": "dark",
          "language": "zh-Hans"
        }
        """
        let decodedLegacy = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(decodedLegacy.themeMode == .dark)
        #expect(decodedLegacy.repoAccentMode == .perRepository)
        #expect(decodedLegacy.fixedRepoAccentIndex == GitXTheme.defaultFixedAccentIndex)

        var custom = AppSettings(
            repoAccentMode: .fixed,
            fixedRepoAccentIndex: 4,
            language: .en
        )
        custom.fixedRepoAccentIndex = 6
        let encoded = try JSONEncoder().encode(custom)
        let decoded = try JSONDecoder().decode(AppSettings.self, from: encoded)
        #expect(decoded.repoAccentMode == .fixed)
        #expect(decoded.fixedRepoAccentIndex == 6)

        let outOfRangeJSON = """
        {
          "repoAccentMode": "fixed",
          "fixedRepoAccentIndex": -13,
          "language": "en"
        }
        """
        let decodedOutOfRange = try JSONDecoder().decode(AppSettings.self, from: Data(outOfRangeJSON.utf8))
        #expect(decodedOutOfRange.repoAccentMode == .fixed)
        #expect(decodedOutOfRange.fixedRepoAccentIndex == 5)
    }

    @Test func accentNamesCoverEveryPaletteEntryInBothLanguages() {
        for idx in 0..<GitXTheme.accentPairs.count {
            let zh = GitXTheme.accentName(for: idx, language: .zhHans)
            let en = GitXTheme.accentName(for: idx, language: .en)
            #expect(!zh.isEmpty)
            #expect(!en.isEmpty)
            #expect(zh != en)
        }
    }

    @MainActor
    @Test func appStorePersistsAccentSettingsAndWorkspaceModelTracksChangesLive() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXRepoAccentTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let store = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        let repoA = SavedRepository(name: "Alpha", path: tempDir.appendingPathComponent("alpha").path, accentIndex: 0)
        let repoB = SavedRepository(name: "Beta", path: tempDir.appendingPathComponent("beta").path, accentIndex: 6)
        store.repositories = [repoA, repoB]

        let modelA = store.workspaceModel(for: repoA)
        let modelB = store.workspaceModel(for: repoB)

        #expect(modelA.effectiveAccentIndex == 0)
        #expect(modelB.effectiveAccentIndex == 6)

        store.setFixedRepoAccentIndex(12)
        #expect(store.settings.repoAccentMode == .fixed)
        #expect(store.settings.fixedRepoAccentIndex == 4)
        #expect(modelA.effectiveAccentIndex == 4)
        #expect(modelB.effectiveAccentIndex == 4)
        #expect(store.accentIndex(for: repoA) == 4)
        #expect(store.accentIndex(forRepositoryAccentIndex: 2) == 4)

        let reloaded = persistence.loadSettings(defaultLanguage: .zhHans)
        #expect(reloaded.repoAccentMode == .fixed)
        #expect(reloaded.fixedRepoAccentIndex == 4)

        store.setRepoAccentMode(.perRepository)
        #expect(modelA.effectiveAccentIndex == 0)
        #expect(modelB.effectiveAccentIndex == 6)
        #expect(persistence.loadSettings(defaultLanguage: .zhHans).repoAccentMode == .perRepository)
    }
}
