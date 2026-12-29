import Foundation
import Testing
@testable import GitX

struct GlobalNavVisibilityTests {
    @Test func defaultsShowBothGlobalEntries() {
        let settings = AppSettings(language: .zhHans)
        #expect(settings.showGlobalOverview)
        #expect(settings.showGlobalStats)
        #expect(settings.hasAnyGlobalNavigationEntry)
    }

    @Test func decodesLegacyJSONAsVisibleAndRoundTripsHiddenFlags() throws {
        let legacyJSON = """
        {
          "themeMode": "dark",
          "language": "zh-Hans"
        }
        """
        let legacy = try JSONDecoder().decode(AppSettings.self, from: Data(legacyJSON.utf8))
        #expect(legacy.showGlobalOverview)
        #expect(legacy.showGlobalStats)
        #expect(legacy.hasAnyGlobalNavigationEntry)

        let partialJSON = """
        {
          "showGlobalOverview": false,
          "language": "en"
        }
        """
        let partial = try JSONDecoder().decode(AppSettings.self, from: Data(partialJSON.utf8))
        #expect(!partial.showGlobalOverview)
        #expect(partial.showGlobalStats)
        #expect(partial.hasAnyGlobalNavigationEntry)

        let bothHidden = AppSettings(
            language: .en,
            showGlobalOverview: false,
            showGlobalStats: false
        )
        #expect(!bothHidden.hasAnyGlobalNavigationEntry)
        let encoded = try JSONEncoder().encode(bothHidden)
        let decoded = try JSONDecoder().decode(AppSettings.self, from: encoded)
        #expect(!decoded.showGlobalOverview)
        #expect(!decoded.showGlobalStats)
        #expect(!decoded.hasAnyGlobalNavigationEntry)
    }

    @MainActor
    @Test func appStorePersistsVisibilityAndNavigatesOnlyToVisibleEntries() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXGlobalNavPersistTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let store = AppStore(persistence: persistence, defaultLanguage: .zhHans)

        store.setShowGlobalOverview(false)
        #expect(!store.settings.showGlobalOverview)
        #expect(store.settings.showGlobalStats)
        #expect(store.activeSession.selectedDestination == .globalStats)

        store.navigateTo(.dashboard)
        #expect(store.activeSession.selectedDestination == .globalStats)

        store.setShowGlobalStats(false)
        #expect(!store.settings.showGlobalStats)
        #expect(store.activeSession.selectedDestination == .empty)

        store.navigateTo(.globalStats)
        #expect(store.activeSession.selectedDestination == .empty)

        let reloaded = persistence.loadSettings(defaultLanguage: .zhHans)
        #expect(!reloaded.showGlobalOverview)
        #expect(!reloaded.showGlobalStats)

        store.setShowGlobalStats(true)
        #expect(store.activeSession.selectedDestination == .globalStats)
        store.setShowGlobalOverview(true)
        #expect(store.activeSession.selectedDestination == .globalStats)
    }

    @MainActor
    @Test func hidingActiveGlobalPageFollowsFallbackPriority() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXGlobalNavFallbackTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let store = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        let repoA = SavedRepository(name: "Alpha", path: tempDir.appendingPathComponent("alpha").path)
        let repoB = SavedRepository(name: "Beta", path: tempDir.appendingPathComponent("beta").path)
        store.repositories = [repoA, repoB]

        // Recent open tab takes precedence over catalog order
        store.openRepository(repoB.id)
        store.activeSession.selectedDestination = .dashboard
        store.setShowGlobalOverview(false)
        #expect(store.activeSession.selectedDestination == .repository(repoB.id))

        // Already on a repository: hiding stats too keeps user on that repository
        store.setShowGlobalStats(false)
        #expect(store.activeSession.selectedDestination == .repository(repoB.id))

        // No open tabs, remembered repos exist: hiding overview falls back to first remembered repo and opens tab
        store.setShowGlobalOverview(true)
        store.activeSession.openTabRepoIds = []
        store.activeSession.recentRepoIds = []
        store.activeSession.selectedDestination = .dashboard
        store.setShowGlobalOverview(false)
        #expect(store.activeSession.selectedDestination == .repository(repoA.id))
        #expect(store.activeSession.openTabRepoIds == [repoA.id])

        // No repos at all: falls back to remaining visible entry, then .empty
        store.repositories = []
        store.activeSession.openTabRepoIds = []
        store.activeSession.recentRepoIds = []
        store.setShowGlobalOverview(true)
        store.setShowGlobalStats(true)
        store.activeSession.selectedDestination = .dashboard
        store.setShowGlobalOverview(false)
        #expect(store.activeSession.selectedDestination == .globalStats)

        store.setShowGlobalStats(false)
        #expect(store.activeSession.selectedDestination == .empty)
    }

    @MainActor
    @Test func closingLastTabRemovingRepoAndNewWindowRespectHiddenSettings() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXGlobalNavCloseTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let store = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        let repoA = SavedRepository(name: "Alpha", path: tempDir.appendingPathComponent("alpha").path)
        let repoB = SavedRepository(name: "Beta", path: tempDir.appendingPathComponent("beta").path)
        store.repositories = [repoA, repoB]

        store.setShowGlobalOverview(false)
        store.openRepository(repoA.id)
        store.closeTab(repoA.id)
        #expect(store.activeSession.openTabRepoIds.isEmpty)
        #expect(store.activeSession.selectedDestination == .globalStats)

        let secondaryWithStats = store.openNewWindow(with: nil)
        #expect(store.session(for: secondaryWithStats)?.selectedDestination == .globalStats)

        store.setShowGlobalStats(false)
        store.openRepository(repoA.id)
        store.closeTab(repoA.id)
        #expect(store.activeSession.openTabRepoIds.isEmpty)
        #expect(store.activeSession.selectedDestination == .empty)

        store.openRepository(repoB.id)
        store.removeRepository(repoB.id)
        #expect(store.activeSession.selectedDestination == .empty)

        let secondaryEmpty = store.openNewWindow(with: nil)
        #expect(store.session(for: secondaryEmpty)?.selectedDestination == .empty)
    }

    @MainActor
    @Test func coldStartRespectsHiddenGlobalSettingsAndRestoredTabs() throws {
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("GitXGlobalNavStartupTests-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempDir) }

        let persistence = RepoStorePersistence(baseDirectory: tempDir)
        let repo = SavedRepository(name: "Alpha", path: tempDir.appendingPathComponent("alpha").path)

        // Overview hidden + restored open tab -> opens tab
        persistence.saveCatalog(PersistedRepoCatalog(groups: [], repositories: [repo], openTabRepoIds: [repo.id], pinnedTabRepoIds: []))
        persistence.saveSettings(AppSettings(language: .zhHans, showGlobalOverview: false, showGlobalStats: true))
        let storeWithTab = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        #expect(storeWithTab.primarySession.selectedDestination == .repository(repo.id))

        // Overview hidden + no open tabs + stats visible -> .globalStats
        persistence.saveCatalog(PersistedRepoCatalog(groups: [], repositories: [repo], openTabRepoIds: [], pinnedTabRepoIds: []))
        let storeWithStats = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        #expect(storeWithStats.primarySession.selectedDestination == .globalStats)

        // Both hidden + no open tabs -> .empty
        persistence.saveSettings(AppSettings(language: .zhHans, showGlobalOverview: false, showGlobalStats: false))
        let storeEmpty = AppStore(persistence: persistence, defaultLanguage: .zhHans)
        #expect(storeEmpty.primarySession.selectedDestination == .empty)
    }
}
