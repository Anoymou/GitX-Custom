import AppKit
import SwiftUI
import Testing
@testable import GitX

struct InterfaceLayoutTests {
    @Test func defaultsPreserveExistingMeasurements() throws {
        for json in ["{}", #"{"interfaceLayout":{"preset":"future"},"themeMode":"dark"}"#] {
            let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
            let layout = settings.interfaceLayout
            #expect(layout.preset == .standard)
            #expect(LayoutMetric.allCases.allSatisfy { layout[$0] == 100 })
            #expect(layout.title(16.5) == 16.5)
            #expect(layout.body(12) == 12)
            #expect(layout.detailGap(2.5) == 2.5)
            #expect(layout.historyRowHeight == 34)
            #expect(layout.codeRowHeight == 22)
            if json.contains("dark") { #expect(settings.themeMode == .dark) }
        }
    }

    @Test func presetsIncreaseAndCustomStartsFromTheCurrentValues() {
        var layout = InterfaceLayout()
        let keys = LayoutMetric.pairs.flatMap { [$0.font, $0.spacing] }
        #expect(Set(keys) == Set(LayoutMetric.allCases))
        for key in keys {
            let values = [LayoutPreset.small, .medium, .standard, .large].map { preset in
                layout.preset = preset
                return layout[key]
            }
            #expect(values == values.sorted())
            #expect(Set(values).count == 4)
            let original = layout
            layout[key] = 87
            #expect(layout.preset == .custom)
            #expect(layout[key] == 87)
            #expect(keys.filter { $0 != key }.allSatisfy { original[$0] == layout[$0] })
            layout.preset = .standard
            #expect(layout[key] == 100)
            layout.preset = .custom
            #expect(layout[key] == 87)
        }
    }

    @Test func customStartsAtFirstChosenPresetAndKeepsEdits() {
        var layout = InterfaceLayout()
        layout.select(.small)
        let original = layout
        layout.select(.custom)
        #expect(LayoutMetric.allCases.allSatisfy { layout[$0] == original[$0] })
        layout[.body] = 109
        layout.select(.large)
        layout.select(.custom)
        #expect(layout[.body] == 109)
        #expect(layout[.rowGap] == original[.rowGap])
    }

    @Test func commitDescriptionCanBeCompactWithoutChangingOtherText() {
        var layout = InterfaceLayout()
        layout[.subject] = 85
        layout[.historyGap] = 50
        #expect(layout.subjectSize < 12)
        #expect(layout.historyRowHeight == 27)
        #expect(layout.detail(11) == 11)
        #expect(layout.body(12) == 12)
        #expect(layout.row(6) == 6)
        #expect(layout.codeRowHeight == 22)
        layout[.subject] = 100
        #expect(layout[.historyGap] == 50)
    }

    @Test func malformedScalesAreBoundedAndLargeTextFitsTightRows() throws {
        let json = #"{"preset":"custom","custom":{"subject":999,"historyGap":-5,"code":800,"codeGap":0}}"#
        var layout = try JSONDecoder().decode(InterfaceLayout.self, from: Data(json.utf8))
        #expect(layout[.subject] == 125)
        #expect(layout[.historyGap] == 40)
        #expect(layout[.detail] == 100)
        #expect(layout.historyRowHeight >= layout.subjectSize * 1.5)
        let type = CodeTypography(layout)
        #expect(type.rowHeight >= type.font.pointSize * 1.35)
        #expect(type.charAdvance > CodeTypography().charAdvance)
        layout[.code] = -10
        #expect(layout[.code] == 80)
        #expect(!type.matches(layout))
        layout[.detailGap] = 900
        #expect(layout[.detailGap] == 160)
    }

    @MainActor
    @Test func liveChangesPersistOnReleaseAndCustomSurvivesPresetSwitch() {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: dir) }
        let persistence = RepoStorePersistence(baseDirectory: dir)
        let store = AppStore(persistence: persistence)
        var layout = InterfaceLayout()
        layout[.detailGap] = 58
        layout[.detail] = 90
        store.setInterfaceLayout(layout, persist: false)
        #expect(store.settings.interfaceLayout == layout)
        #expect(persistence.loadSettings().interfaceLayout.preset == .standard)
        store.setInterfaceLayout(layout)
        #expect(persistence.loadSettings().interfaceLayout == layout)
        layout.preset = .medium
        store.setInterfaceLayout(layout)
        var restored = AppStore(persistence: persistence).settings.interfaceLayout
        #expect(restored.preset == .medium)
        restored.preset = .custom
        #expect(restored[.detail] == 90)
        #expect(restored[.detailGap] == 58)
    }

    @MainActor
    @Test func settingsFitBothLanguagesAndAppearances() {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: dir) }
        let store = AppStore(persistence: RepoStorePersistence(baseDirectory: dir))
        for language in AppLanguage.allCases {
            for scheme in [ColorScheme.light, .dark] {
                for metric in LayoutMetric.allCases {
                    store.settings.interfaceLayout[metric] = metric.range.upperBound
                }
                let view = InterfaceLayoutSettings()
                    .environment(store)
                    .environment(\.appLanguage, language)
                    .environment(\.colorScheme, scheme)
                    .frame(width: 580)
                    .fixedSize(horizontal: false, vertical: true)
                let size = NSHostingView(rootView: view).fittingSize
                #expect(size.width == 580)
                #expect(size.height > 300)
                #expect(size.height <= 444)
            }
        }
    }

    @MainActor
    @Test func resizingDiffUpdatesAllColumnsWithoutDroppingTheSelection() throws {
        let files = DiffParser.parse(diffText: """
        diff --git a/file b/file
        --- a/file
        +++ b/file
        @@ -1 +1 @@
        -before
        +after

        """)
        func tables(in view: NSView) -> [NSTableView] {
            if let table = view as? NSTableView { return [table] }
            return view.subviews.flatMap { tables(in: $0) }
        }
        let suite = UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        for style in ["unified", "sideBySide"] {
            defaults.set(style, forKey: "gitx.diffDisplayStyle")
            func diff(_ layout: InterfaceLayout) -> some View {
                DiffView(files: files)
                    .defaultAppStorage(defaults)
                    .environment(\.interfaceLayout, layout)
                    .frame(width: 840, height: 320)
            }
            var layout = InterfaceLayout()
            let host = NSHostingView(rootView: diff(layout))
            host.frame.size = host.fittingSize
            host.layoutSubtreeIfNeeded()
            let original = tables(in: host)
            try #require(original.count == (style == "unified" ? 1 : 3))
            let first = try #require(original.first)
            #expect(first.rect(ofRow: 1).height == 22)
            first.selectRowIndexes(IndexSet(integer: 1), byExtendingSelection: false)
            try #require(original.allSatisfy { $0.selectedRow == 1 }, "Selection before resizing \(style)")
            layout.preset = .small
            host.rootView = diff(layout)
            host.layoutSubtreeIfNeeded()
            try #require(tables(in: host) == original)
            for table in original {
                #expect(table.rect(ofRow: 1).height == layout.codeRowHeight)
                #expect(table.selectedRow == 1)
            }
        }
    }
}
