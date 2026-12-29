import Foundation
import Testing
@testable import GitX

struct RepoTabBarVisibilityTests {
    @Test func defaultsShowRepoTabBar() {
        let settings = AppSettings(language: .zhHans)
        #expect(settings.showRepoTabBar)
    }

    @Test func decodesLegacyJSONAsVisibleAndRoundTripsHiddenFlag() throws {
        let legacyJSON = """
        {
          "themeMode": "dark",
          "language": "zh-Hans"
        }
        """
        let legacy = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(legacy.showRepoTabBar)

        let hidden = AppSettings(language: .en, showRepoTabBar: false)
        let encoded = try JSONEncoder().encode(hidden)
        let decoded = try JSONDecoder().decode(AppSettings.self, from: encoded)
        #expect(!decoded.showRepoTabBar)
    }

    @Test func layoutHelperMatchesSettingAndOpenTabCount() {
        #expect(!WorkspaceLayoutMetrics.shouldShowRepoTabBar(settingEnabled: false, openTabCount: 0))
        #expect(!WorkspaceLayoutMetrics.shouldShowRepoTabBar(settingEnabled: false, openTabCount: 2))
        #expect(!WorkspaceLayoutMetrics.shouldShowRepoTabBar(settingEnabled: true, openTabCount: 0))
        #expect(WorkspaceLayoutMetrics.shouldShowRepoTabBar(settingEnabled: true, openTabCount: 1))
        #expect(WorkspaceLayoutMetrics.shouldShowRepoTabBar(settingEnabled: true, openTabCount: 3))
    }

    @MainActor
    @Test func appStorePersistsTogglePreservesTabsAndClearsActiveDrag() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXRepoTabBarTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let store = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        let repoA = SavedRepository(name: "Alpha", path: tempDir.appendingPathComponent("alpha").path)
        let repoB = SavedRepository(name: "Beta", path: tempDir.appendingPathComponent("beta").path)
        store.repositories = [repoA, repoB]

        store.openRepository(repoA.id)
        store.openRepository(repoB.id)
        store.togglePinTab(repoA.id, in: store.activeSession)
        store.activeTabDrag = ActiveTabDragState(
            repoId: repoB.id,
            sourceSessionId: store.activeSession.id
        )

        store.setShowRepoTabBar(false)
        #expect(!store.settings.showRepoTabBar)
        #expect(store.activeTabDrag == nil)
        #expect(store.activeSession.openTabRepoIds == [repoA.id, repoB.id])
        #expect(store.activeSession.pinnedTabRepoIds == [repoA.id])
        #expect(store.activeSession.selectedDestination == .repository(repoB.id))
        #expect(!persistence.loadSettings(defaultLanguage: .zhHans).showRepoTabBar)

        store.setShowRepoTabBar(true)
        #expect(store.settings.showRepoTabBar)
        #expect(store.activeSession.openTabRepoIds == [repoA.id, repoB.id])
        #expect(store.activeSession.pinnedTabRepoIds == [repoA.id])
        #expect(store.activeSession.selectedDestination == .repository(repoB.id))
        #expect(persistence.loadSettings(defaultLanguage: .zhHans).showRepoTabBar)
    }
}
